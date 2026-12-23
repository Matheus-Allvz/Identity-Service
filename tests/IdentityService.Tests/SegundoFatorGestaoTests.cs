using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Gestão do segundo fator (ADR-27 §2.6, EP-55 autenticado, EP-57 e EP-58) e o comando <c>recuperar-conta</c>.</summary>
[Trait("Fase", "Pessoal")]
[Collection("SharedContainers")]
public class SegundoFatorGestaoTests(TestcontainersFixture fixture) : IAsyncLifetime
{
    private const string Password = "PasswordSegura123!";
    private const string WrongPassword = "PasswordErrada123!";

    private const string Enroll = "POST /api/v1/auth/me/mfa/enroll";
    private const string Confirm = "POST /api/v1/auth/me/mfa/confirm";
    private const string NewCodes = "POST /api/v1/auth/me/mfa/recovery-codes";
    private const string Disable = "DELETE /api/v1/auth/me/mfa";

    private readonly TestTimeProvider _time = new();
    private readonly LogCapture _logs = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private IDatabase _redis = null!;

    private sealed record Conta(Guid Id, string Email);
    private sealed record Sessao(string Token, Guid Family);
    private sealed record Aparelho(byte[] Secret, string[] Codes);

    private sealed record Resposta(HttpStatusCode Status, string Text, CacheControlHeaderValue? Cache)
    {
        public JsonElement Body => JsonSerializer.Deserialize<JsonElement>(Text);
        public string? Code => Text != "" && Body.TryGetProperty("code", out var code) ? code.GetString() : null;
        public string Get(string name) => Body.GetProperty(name).GetString()!;
        public string[] Codes => Body.GetProperty("recovery_codes").EnumerateArray().Select(c => c.GetString()!).ToArray();
    }

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue(formatter(state, exception) + exception);
    }

    public async Task InitializeAsync()
    {
        await fixture.CleanDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01"));
                s.AddSingleton<TimeProvider>(_time);
            });
            builder.ConfigureLogging(l => l.AddProvider(_logs));
        });
        _client = _factory.CreateClient();
        _redis = _factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    // ---- apoio ----

    private async Task<Conta> CriarAsync(PlatformRole role = PlatformRole.NONE)
    {
        var conta = new Conta(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test");
        var now = _time.GetUtcNow();
        await using var db = fixture.CreateDbContext();
        db.UserAccounts.Add(new UserAccount
        {
            Id = conta.Id, Email = conta.Email, PasswordHash = new PasswordHasher().HashPassword(Password), Name = "Pessoa Teste",
            PlatformRole = role, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        return conta;
    }

    /// <summary>Um IP por pedido, para a cota não misturar testes; <paramref name="ip"/> fixa o endereço.</summary>
    private async Task<Resposta> PedirAsync(string route, object? body, Sessao? sessao = null, string? ip = null)
    {
        var parts = route.Split(' ');
        var request = new HttpRequestMessage(new HttpMethod(parts[0]), parts[1]);
        if (body != null)
            request.Content = body is string json ? new StringContent(json, Encoding.UTF8, "application/json") : JsonContent.Create(body);
        if (sessao != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessao.Token);
        request.Headers.Add("X-Forwarded-For", ip ?? SegundoFator.NovoIp());
        using var response = await _client.SendAsync(request);
        return new Resposta(response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.CacheControl);
    }

    private Task<Resposta> LoginAsync(Conta conta, string password = Password) =>
        PedirAsync("POST /api/v1/auth/login", new { email = conta.Email, password });

    private Task<Resposta> AnonimaAsync(string route, object body, string? ip = null) => PedirAsync($"POST /api/v1/auth/mfa/{route}", body, ip: ip);

    private static Sessao Abrir(Resposta login)
    {
        Assert.True(login.Status == HttpStatusCode.OK, login.Text);
        var token = login.Get("access_token");
        var payload = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(token.Split('.')[1]);
        return new Sessao(token, Guid.Parse(JsonSerializer.Deserialize<JsonElement>(payload).GetProperty("fid").GetString()!));
    }

    private async Task<Resposta> EntrarComCodigoAsync(Conta conta, string code) =>
        await AnonimaAsync("verify", new { mfa_token = (await LoginAsync(conta)).Get("mfa_token"), code });

    private async Task<(Conta Conta, Sessao Sessao)> ConvidadoAsync()
    {
        var conta = await CriarAsync();
        return (conta, Abrir(await LoginAsync(conta)));
    }

    private async Task<byte[]> CadastrarAsync(Sessao sessao, string? code = null)
    {
        var enroll = await PedirAsync(Enroll, code == null ? new { password = Password } : new { password = Password, code }, sessao);
        Assert.True(enroll.Status == HttpStatusCode.OK, enroll.Text);
        return SegundoFator.FromBase32(enroll.Get("secret_base32"));
    }

    /// <summary>Convidado que ligou o segundo fator pelas rotas da própria conta; o código usado já saiu da tolerância.</summary>
    private async Task<(Conta Conta, Sessao Sessao, Aparelho Aparelho)> ComSegundoFatorAsync()
    {
        var (conta, sessao) = await ConvidadoAsync();
        var secret = await CadastrarAsync(sessao);
        var confirm = await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao);
        Assert.True(confirm.Status == HttpStatusCode.OK, confirm.Text);
        _time.Advance(TimeSpan.FromMinutes(2));
        return (conta, sessao, new Aparelho(secret, confirm.Codes));
    }

    private async Task<(Conta Conta, Sessao Sessao, Aparelho Aparelho)> AdministradorAsync()
    {
        var conta = await CriarAsync(PlatformRole.PLATFORM_ADMIN);
        var token = (await LoginAsync(conta)).Get("mfa_token");
        var secret = SegundoFator.FromBase32((await AnonimaAsync("enroll", new { mfa_token = token })).Get("secret_base32"));
        var login = await AnonimaAsync("confirm", new { mfa_token = token, code = Codigo(secret) });
        _time.Advance(TimeSpan.FromMinutes(2));
        return (conta, Abrir(login), new Aparelho(secret, login.Codes));
    }

    private long Passo => _time.GetUtcNow().ToUnixTimeSeconds() / 30;
    private string Codigo(byte[] secret, int delta = 0) => Totp.Compute(secret, Passo + delta);

    private string CodigoErrado(params byte[][] secrets) => Enumerable.Range(0, 10).Select(i => new string((char)('0' + i), 6))
        .First(c => secrets.All(s => Totp.Match(s, c, _time.GetUtcNow(), 0) is null));

    private async Task<string> SqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
    }

    private Task<string> FalhasAsync(Conta conta) => SqlAsync($"SELECT failed_login_attempts || ':' || status FROM user_account WHERE id = '{conta.Id}'");

    private Task<string> AtivasAsync(Conta conta) => SqlAsync(
        $"SELECT coalesce(string_agg(family_id::text, ','), '') FROM refresh_token WHERE user_id = '{conta.Id}' AND status = 'ACTIVE'");

    /// <summary>Tudo o que a gestão grava na conta: segredo, data, passo e códigos.</summary>
    private Task<string> FatorAsync(Conta conta) => SqlAsync(
        "SELECT concat_ws('|', encode(totp_secret_enc, 'hex'), mfa_enabled_at::text, last_totp_step, " +
        $"(SELECT string_agg(r::text, ',' ORDER BY code_hash) FROM recovery_code r WHERE r.user_id = u.id)) FROM user_account u WHERE id = '{conta.Id}'");

    private const string SemFator = "0";

    private Task<string> EventosAsync(Conta conta, string filter = "event_type LIKE 'MFA%'") => SqlAsync(
        "SELECT coalesce(string_agg(event_type || ':' || coalesce(actor_user_id::text, '-') || ':' || metadata::text, ' ' ORDER BY created_at, event_type), '') " +
        $"FROM auth_audit_log WHERE user_id = '{conta.Id}' AND {filter}");

    private static void AssertErro(Resposta resposta, HttpStatusCode status, string code)
    {
        Assert.True((status, code) == (resposta.Status, resposta.Code), $"{resposta.Status} {resposta.Text}");
        Assert.True(resposta.Cache?.NoStore);
    }

    private static void AssertCodigoRecusado(Resposta resposta) => AssertErro(resposta, HttpStatusCode.Unauthorized, "ERR-AUTH-012");
    private static void AssertSenhaRecusada(Resposta resposta) => AssertErro(resposta, HttpStatusCode.Unauthorized, "ERR-AUTH-001");

    private async Task AssertViva(Sessao sessao) =>
        Assert.Equal(HttpStatusCode.OK, (await PedirAsync("GET /api/v1/auth/me/projects", null, sessao)).Status);

    private async Task AssertCaida(Sessao sessao) =>
        Assert.Contains((await PedirAsync("GET /api/v1/auth/me/projects", null, sessao)).Code, new[] { "ERR-AUTH-002", "ERR-AUTH-004" });

    private static void AssertCodigos(string[] codes)
    {
        Assert.Equal(10, codes.Distinct().Count());
        Assert.All(codes, c => Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$", c));
    }

    // ---- AC-006.5: ligar e desligar ----

    [Fact(Timeout = 60000)]
    public async Task AC_006_5_convidado_liga_o_segundo_fator_sem_perder_a_sessao()
    {
        var (conta, sessao) = await ConvidadoAsync();
        var outra = Abrir(await LoginAsync(conta));

        var enroll = await PedirAsync(Enroll, new { password = Password }, sessao);
        Assert.Equal(HttpStatusCode.OK, enroll.Status);
        Assert.Equal(["secret_base32", "otpauth_uri"], enroll.Body.EnumerateObject().Select(p => p.Name));
        Assert.True(enroll.Cache?.NoStore);
        Assert.StartsWith("otpauth://totp/Portal%20Allvz:" + Uri.EscapeDataString(conta.Email) + "?secret=" + enroll.Get("secret_base32"), enroll.Get("otpauth_uri"));

        // Pendente: nada na conta; no Redis, cifrado e com prazo.
        var secret = SegundoFator.FromBase32(enroll.Get("secret_base32"));
        Assert.Equal(SemFator, await FatorAsync(conta));
        await AssertViva(outra);
        var stored = (string?)await _redis.StringGetAsync($"mfa:device:{conta.Id}");
        Assert.NotNull(stored);
        foreach (var form in new[] { Totp.ToBase32(secret), Convert.ToBase64String(secret), Convert.ToHexStringLower(secret) })
            Assert.DoesNotContain(form, stored);
        Assert.InRange((await _redis.KeyTimeToLiveAsync($"mfa:device:{conta.Id}"))!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));

        var confirm = await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao);
        Assert.Equal(HttpStatusCode.OK, confirm.Status);
        Assert.Equal(["recovery_codes"], confirm.Body.EnumerateObject().Select(p => p.Name));
        Assert.True(confirm.Cache?.NoStore);
        AssertCodigos(confirm.Codes);

        // Nenhuma sessão nova: a atual continua e a outra caiu.
        Assert.Equal(sessao.Family.ToString(), await AtivasAsync(conta));
        await AssertViva(sessao);
        await AssertCaida(outra);
        Assert.Equal($"{Passo}", await SqlAsync($"SELECT last_totp_step FROM user_account WHERE id = '{conta.Id}'"));
        Assert.Equal($"MFA_ENABLED:{conta.Id}:{{}}", await EventosAsync(conta));

        // O pendente acabou, o código do cadastro não serve de novo e o login passa a pedir o segundo fator.
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(secret, 1) }, sessao));
        AssertCodigoRecusado(await EntrarComCodigoAsync(conta, Codigo(secret)));
        Assert.Equal(HttpStatusCode.OK, (await EntrarComCodigoAsync(conta, Codigo(secret, 1))).Status);
    }

    [Theory(Timeout = 60000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AC_006_5_convidado_desliga_o_segundo_fator(bool recovery)
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var outra = Abrir(await EntrarComCodigoAsync(conta, Codigo(aparelho.Secret, -1)));

        var response = await PedirAsync(Disable, new { password = Password, code = recovery ? aparelho.Codes[0] : Codigo(aparelho.Secret) }, sessao);

        Assert.Equal((HttpStatusCode.NoContent, ""), (response.Status, response.Text));
        Assert.True(response.Cache?.NoStore);
        Assert.Equal(SemFator, await FatorAsync(conta));
        Assert.Equal(sessao.Family.ToString(), await AtivasAsync(conta));
        await AssertViva(sessao);
        await AssertCaida(outra);
        Assert.EndsWith($" MFA_DISABLED:{conta.Id}:{{}}", await EventosAsync(conta));
        Abrir(await LoginAsync(conta)); // só com a senha
    }

    [Fact(Timeout = 60000)]
    public async Task AC_006_5_depois_de_desligar_da_para_ligar_no_mesmo_instante()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await PedirAsync(Disable, new { password = Password, code = Codigo(aparelho.Secret, 1) }, sessao)).Status);
        var secret = await CadastrarAsync(sessao);
        Assert.Equal(HttpStatusCode.OK, (await PedirAsync(Confirm, new { code = Codigo(secret, -1) }, sessao)).Status);
        Assert.Equal(1, Regex.Count(await EventosAsync(conta), "MFA_DISABLED"));
    }

    // ---- AC-006.6: aparelho e códigos ----

    [Fact(Timeout = 60000)]
    public async Task AC_006_6_aparelho_antigo_vale_ate_o_confirm_do_novo()
    {
        var (conta, sessao, antigo) = await ComSegundoFatorAsync();
        var before = await FatorAsync(conta);

        AssertCodigoRecusado(await PedirAsync(Enroll, new { password = Password }, sessao)); // com segundo fator, o código é obrigatório
        AssertCodigoRecusado(await PedirAsync(Enroll, new { password = Password, code = CodigoErrado(antigo.Secret) }, sessao));
        Assert.Equal(before, await FatorAsync(conta));

        var novo = await CadastrarAsync(sessao, Codigo(antigo.Secret, -1));
        Assert.NotEqual(antigo.Secret, novo);
        var outra = Abrir(await EntrarComCodigoAsync(conta, Codigo(antigo.Secret))); // o antigo ainda vale
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(antigo.Secret, 1) }, sessao));
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = antigo.Codes[0] }, sessao));

        // O código do aparelho novo serve no mesmo passo em que o antigo foi usado.
        var confirm = await PedirAsync(Confirm, new { code = Codigo(novo) }, sessao);
        Assert.True(confirm.Status == HttpStatusCode.OK, confirm.Text);
        AssertCodigos(confirm.Codes);
        Assert.Equal($"{Passo}", await SqlAsync($"SELECT last_totp_step FROM user_account WHERE id = '{conta.Id}'"));
        Assert.Equal(sessao.Family.ToString(), await AtivasAsync(conta));
        await AssertViva(sessao);
        await AssertCaida(outra);
        Assert.EndsWith($" MFA_DEVICE_CHANGED:{conta.Id}:{{}}", await EventosAsync(conta));

        // Aparelho e códigos antigos não servem mais; os novos, sim. O código do confirm não vale de novo.
        AssertCodigoRecusado(await EntrarComCodigoAsync(conta, Codigo(antigo.Secret, 1)));
        AssertCodigoRecusado(await EntrarComCodigoAsync(conta, antigo.Codes[1]));
        AssertCodigoRecusado(await EntrarComCodigoAsync(conta, Codigo(novo)));
        Assert.Equal(HttpStatusCode.OK, (await EntrarComCodigoAsync(conta, Codigo(novo, 1))).Status);
        Assert.Equal(HttpStatusCode.OK, (await EntrarComCodigoAsync(conta, confirm.Codes[0])).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task AC_006_6_novos_codigos_invalidam_os_antigos()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var outra = Abrir(await EntrarComCodigoAsync(conta, aparelho.Codes[0]));

        var response = await PedirAsync(NewCodes, new { password = Password, code = Codigo(aparelho.Secret) }, sessao);
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal(["recovery_codes"], response.Body.EnumerateObject().Select(p => p.Name));
        Assert.True(response.Cache?.NoStore);
        AssertCodigos(response.Codes);
        Assert.Empty(response.Codes.Intersect(aparelho.Codes));
        Assert.Equal("10", await SqlAsync($"SELECT count(*) FROM recovery_code WHERE user_id = '{conta.Id}' AND used_at IS NULL"));
        Assert.EndsWith($" MFA_RECOVERY_CODES_GENERATED:{conta.Id}:{{}}", await EventosAsync(conta));

        await AssertViva(sessao);
        await AssertViva(outra);
        AssertCodigoRecusado(await EntrarComCodigoAsync(conta, aparelho.Codes[1]));
        Assert.Equal(HttpStatusCode.OK, (await EntrarComCodigoAsync(conta, response.Codes[0])).Status);
        Assert.Equal(HttpStatusCode.OK, (await EntrarComCodigoAsync(conta, Codigo(aparelho.Secret, 1))).Status); // o aparelho é o mesmo
    }

    [Fact(Timeout = 60000)]
    public async Task AC_006_6_administrador_troca_de_aparelho_e_gera_codigos_mas_nao_desliga()
    {
        var (conta, sessao, aparelho) = await AdministradorAsync();
        var before = await FatorAsync(conta);
        AssertErro(await PedirAsync(Disable, new { password = Password, code = Codigo(aparelho.Secret, -1) }, sessao), HttpStatusCode.Conflict, "ERR-CTX-009");
        Assert.Equal(before, await FatorAsync(conta)); // nem o código foi gasto

        Assert.Equal(HttpStatusCode.OK, (await PedirAsync(NewCodes, new { password = Password, code = Codigo(aparelho.Secret, -1) }, sessao)).Status);
        var novo = await CadastrarAsync(sessao, Codigo(aparelho.Secret));
        Assert.Equal(HttpStatusCode.OK, (await PedirAsync(Confirm, new { code = Codigo(novo) }, sessao)).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task Papel_de_administrador_vem_do_banco_ao_desligar()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync(); // o token diz NONE
        await SqlAsync($"UPDATE user_account SET platform_role = 'PLATFORM_ADMIN' WHERE id = '{conta.Id}'");
        AssertErro(await PedirAsync(Disable, new { password = Password, code = Codigo(aparelho.Secret) }, sessao), HttpStatusCode.Conflict, "ERR-CTX-009");
    }

    // ---- AC-005.2: zerar pelo administrador ----

    [Theory(Timeout = 60000)]
    [InlineData(PlatformRole.NONE)]
    [InlineData(PlatformRole.PLATFORM_ADMIN)]
    public async Task AC_005_2_zerar_revoga_sessoes(PlatformRole role)
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var outra = Abrir(await EntrarComCodigoAsync(conta, Codigo(aparelho.Secret)));
        await SqlAsync($"UPDATE user_account SET platform_role = '{role}' WHERE id = '{conta.Id}'");
        var (admin, adminSessao, _) = await AdministradorAsync();

        var response = await PedirAsync($"DELETE /api/v1/users/{conta.Id}/mfa", role == PlatformRole.PLATFORM_ADMIN ? new { current_password = Password } : null, adminSessao);

        Assert.Equal((HttpStatusCode.NoContent, ""), (response.Status, response.Text));
        Assert.True(response.Cache?.NoStore);
        Assert.Equal(SemFator, await FatorAsync(conta));
        Assert.Equal("", await AtivasAsync(conta));
        await AssertCaida(sessao);
        await AssertCaida(outra);
        Assert.EndsWith($" MFA_DISABLED:{admin.Id}:{{}}", await EventosAsync(conta));
        await AssertViva(adminSessao);
        Assert.NotEqual(SemFator, await FatorAsync(admin));

        // O convidado volta a entrar só com a senha; o administrador cadastra de novo.
        _time.Advance(TimeSpan.FromSeconds(1));
        var login = await LoginAsync(conta);
        if (role == PlatformRole.NONE)
            await AssertViva(Abrir(login));
        else
            Assert.True(login.Body.GetProperty("enroll").GetBoolean());
    }

    [Fact(Timeout = 60000)]
    public async Task AC_005_2_zerar_segue_o_padrao_das_rotas_de_administracao()
    {
        var (admin, adminSessao, _) = await AdministradorAsync();
        var before = await FatorAsync(admin);
        AssertErro(await PedirAsync($"DELETE /api/v1/users/{admin.Id}/mfa", null, adminSessao), HttpStatusCode.Conflict, "ERR-CTX-009");
        Assert.Equal(before, await FatorAsync(admin));
        await AssertViva(adminSessao);

        var (excluida, _, _) = await ComSegundoFatorAsync();
        await SqlAsync($"UPDATE user_account SET status = 'DELETED', deleted_at = now(), status_before_delete = 'ACTIVE' WHERE id = '{excluida.Id}'");
        foreach (var id in new[] { excluida.Id, Guid.NewGuid() })
            AssertErro(await PedirAsync($"DELETE /api/v1/users/{id}/mfa", null, adminSessao), HttpStatusCode.NotFound, "ERR-CTX-008");
        AssertErro(await PedirAsync("DELETE /api/v1/users/nao-e-uuid/mfa", null, adminSessao), HttpStatusCode.BadRequest, "ERR-VAL-001");

        // Sem segundo fator: nada a fazer, sem auditoria e sem derrubar sessão. O cadastro em andamento, porém, cai.
        var (conta, sessao) = await ConvidadoAsync();
        var secret = await CadastrarAsync(sessao);
        Assert.Equal(HttpStatusCode.NoContent, (await PedirAsync($"DELETE /api/v1/users/{conta.Id}/mfa", null, adminSessao)).Status);
        Assert.Equal("", await EventosAsync(conta));
        await AssertViva(sessao);
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao));
        Assert.Equal(SemFator, await FatorAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Zerar_conta_suspensa_nao_a_reativa()
    {
        var (conta, _, _) = await ComSegundoFatorAsync();
        await SqlAsync($"UPDATE user_account SET status = 'SUSPENDED' WHERE id = '{conta.Id}'");
        var (_, adminSessao, _) = await AdministradorAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await PedirAsync($"DELETE /api/v1/users/{conta.Id}/mfa", null, adminSessao)).Status);
        Assert.Equal(SemFator, await FatorAsync(conta));
        Assert.Equal("0:SUSPENDED", await FalhasAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_005_2_dois_administradores_se_zeram_ao_mesmo_tempo_sem_impasse()
    {
        var (ana, anaSessao, _) = await AdministradorAsync();
        var (bia, biaSessao, _) = await AdministradorAsync();

        // Os dois pedidos passam pelo filtro e esperam: cada um trava a conta de quem pede e a do outro. Quem chega primeiro
        // encerra as sessões do outro, que então já não pode zerar ninguém.
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"UPDATE user_account SET updated_at = now() WHERE id IN ('{ana.Id}', '{bia.Id}')", conn, tx))
            await cmd.ExecuteNonQueryAsync();
        var requests = new[]
        {
            PedirAsync($"DELETE /api/v1/users/{bia.Id}/mfa", new { current_password = Password }, anaSessao),
            PedirAsync($"DELETE /api/v1/users/{ana.Id}/mfa", new { current_password = Password }, biaSessao)
        };
        while (requests.All(r => !r.IsCompleted) && await SqlAsync("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock'") != "2")
            await Task.Delay(20);
        await tx.CommitAsync();

        var responses = await Task.WhenAll(requests);
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Unauthorized], responses.Select(r => r.Status).Order());
        AssertErro(responses.Single(r => r.Status != HttpStatusCode.NoContent), HttpStatusCode.Unauthorized, "ERR-AUTH-002");
        var (cortada, inteira, inteiraSessao) = responses[0].Status == HttpStatusCode.NoContent ? (bia, ana, anaSessao) : (ana, bia, biaSessao);
        Assert.Equal(SemFator, await FatorAsync(cortada));
        Assert.Equal("", await AtivasAsync(cortada));
        Assert.NotEqual(SemFator, await FatorAsync(inteira));
        await AssertViva(inteiraSessao);
    }

    [Theory(Timeout = 60000)]
    [InlineData("DELETE /api/v1/users/{id}")]
    [InlineData("POST /api/v1/users/{id}/anonymize")]
    public async Task Excluir_e_anonimizar_apagam_o_cadastro_pendente(string route)
    {
        var (conta, sessao) = await ConvidadoAsync();
        var (_, adminSessao, _) = await AdministradorAsync();
        var secret = await CadastrarAsync(sessao);
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = CodigoErrado(secret) }, sessao)); // cria o contador de tentativas
        RedisKey[] keys = [$"mfa:device:{conta.Id}", $"mfa:device-attempts:{conta.Id}", $"mfa:wrong:{conta.Id}"];
        Assert.Equal(3, await _redis.KeyExistsAsync(keys));

        var response = await PedirAsync(route.Replace("{id}", $"{conta.Id}"), "{}", adminSessao);

        Assert.True(response.Status == HttpStatusCode.NoContent, response.Text);
        Assert.Equal(0, await _redis.KeyExistsAsync(keys));
    }

    [Fact(Timeout = 60000)]
    public async Task Token_do_login_usado_depois_de_anonimizar_nao_grava_nada_na_conta()
    {
        var (conta, _, aparelho) = await ComSegundoFatorAsync();
        var (_, adminSessao, _) = await AdministradorAsync();
        var token = (await LoginAsync(conta)).Get("mfa_token");
        Assert.Equal(HttpStatusCode.NoContent, (await PedirAsync($"POST /api/v1/users/{conta.Id}/anonymize", "{}", adminSessao)).Status);
        var before = await EventosAsync(conta, "true");

        AssertCodigoRecusado(await AnonimaAsync("verify", new { mfa_token = token, code = Codigo(aparelho.Secret) }, "203.0.113.77"));

        Assert.Equal(before, await EventosAsync(conta, "true"));
        Assert.Equal("0", await SqlAsync("SELECT count(*) FROM auth_audit_log WHERE ip_address = '203.0.113.77'"));
        Assert.False(await _redis.KeyExistsAsync($"mfa:wrong:{conta.Id}"));
    }

    [Fact(Timeout = 60000)]
    public async Task Conta_restaurada_volta_com_o_segundo_fator_que_tinha()
    {
        var (conta, _, aparelho) = await ComSegundoFatorAsync();
        var (_, adminSessao, _) = await AdministradorAsync();
        var before = await FatorAsync(conta);

        Assert.Equal(HttpStatusCode.NoContent, (await PedirAsync($"DELETE /api/v1/users/{conta.Id}", "{}", adminSessao)).Status);
        Assert.Equal(HttpStatusCode.OK, (await PedirAsync($"POST /api/v1/users/{conta.Id}/restore", null, adminSessao)).Status);

        Assert.Equal(before, await FatorAsync(conta));
        Assert.Equal(HttpStatusCode.OK, (await EntrarComCodigoAsync(conta, Codigo(aparelho.Secret))).Status);
        Assert.Equal(HttpStatusCode.OK, (await EntrarComCodigoAsync(conta, aparelho.Codes[0])).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task Ligar_pelo_login_descarta_o_cadastro_pendente_de_uma_sessao_aberta()
    {
        var (conta, sessao) = await ConvidadoAsync();
        var pendente = await CadastrarAsync(sessao);
        await SqlAsync($"UPDATE user_account SET platform_role = 'PLATFORM_ADMIN' WHERE id = '{conta.Id}'"); // nenhuma rota promove hoje
        var token = (await LoginAsync(conta)).Get("mfa_token");
        var secret = SegundoFator.FromBase32((await AnonimaAsync("enroll", new { mfa_token = token })).Get("secret_base32"));
        Assert.Equal(HttpStatusCode.OK, (await AnonimaAsync("confirm", new { mfa_token = token, code = Codigo(secret) })).Status);
        var before = await FatorAsync(conta);

        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(pendente) }, sessao));

        Assert.Equal(before, await FatorAsync(conta));
        Assert.DoesNotContain("MFA_DEVICE_CHANGED", await EventosAsync(conta));
    }

    // ---- teto de códigos errados por conta ----

    private static void AssertBloqueado(Resposta resposta) => AssertErro(resposta, HttpStatusCode.TooManyRequests, "ERR-REQ-005");

    [Fact(Timeout = 60000)]
    public async Task Teto_de_codigos_errados_vale_em_toda_a_gestao()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        await CadastrarAsync(sessao, aparelho.Codes[0]);
        var novo = await CadastrarAsync(sessao, aparelho.Codes[1]); // pendente, à espera do confirm
        var before = await FatorAsync(conta);
        var key = $"mfa:wrong:{conta.Id}";
        await _redis.StringSetAsync(key, 100, TimeSpan.FromHours(1));

        foreach (var route in new[] { Enroll, NewCodes, Disable })
        foreach (var code in new[] { Codigo(aparelho.Secret), CodigoErrado(aparelho.Secret) })
            AssertBloqueado(await PedirAsync(route, new { password = Password, code }, sessao));
        AssertBloqueado(await PedirAsync(Confirm, new { code = Codigo(novo) }, sessao));
        Assert.Equal(before, await FatorAsync(conta));
        Assert.Equal("100", (string?)await _redis.StringGetAsync(key));
        Assert.True(await _redis.KeyTimeToLiveAsync(key) <= TimeSpan.FromHours(1));
        await AssertViva(sessao);

        // O código de recuperação passa e zera; o confirm volta a valer.
        await CadastrarAsync(sessao, aparelho.Codes[2]);
        Assert.False(await _redis.KeyExistsAsync(key));
        Assert.Equal(HttpStatusCode.OK, (await PedirAsync(Confirm, new { code = Codigo(novo) }, sessao)).Status);
    }

    [Theory(Timeout = 60000)]
    [InlineData("login")]
    [InlineData("gestão")]
    [InlineData("confirm")]
    public async Task Codigo_certo_zera_os_errados(string where)
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var novo = where == "confirm" ? await CadastrarAsync(sessao, aparelho.Codes[0]) : [];
        var key = $"mfa:wrong:{conta.Id}";
        await _redis.StringSetAsync(key, 99, TimeSpan.FromHours(1));

        var response = where switch
        {
            "login" => await EntrarComCodigoAsync(conta, Codigo(aparelho.Secret)),
            "gestão" => await PedirAsync(NewCodes, new { password = Password, code = Codigo(aparelho.Secret) }, sessao),
            _ => await PedirAsync(Confirm, new { code = Codigo(novo) }, sessao)
        };

        Assert.True(response.Status == HttpStatusCode.OK, response.Text);
        Assert.False(await _redis.KeyExistsAsync(key));
    }

    [Theory(Timeout = 60000)]
    [InlineData("POST /api/v1/users/{id}/unlock", null, true)]
    [InlineData("PATCH /api/v1/users/{id}/status", """{"status":"ACTIVE","reason":"pedido da pessoa"}""", true)]
    [InlineData("PATCH /api/v1/users/{id}/status", """{"status":"SUSPENDED","reason":"pedido da pessoa"}""", false)]
    [InlineData("DELETE /api/v1/users/{id}/mfa", null, true)]
    public async Task Administrador_zera_os_codigos_errados(string route, string? body, bool clears)
    {
        var (conta, _, aparelho) = await ComSegundoFatorAsync();
        var (_, adminSessao, _) = await AdministradorAsync();
        var key = $"mfa:wrong:{conta.Id}";
        await _redis.StringSetAsync(key, 100, TimeSpan.FromHours(1));

        var response = await PedirAsync(route.Replace("{id}", $"{conta.Id}"), body, adminSessao);

        Assert.True((int)response.Status is 200 or 204, response.Text);
        Assert.Equal(!clears, await _redis.KeyExistsAsync(key));
        if (route.EndsWith("/unlock"))
        {
            // Sem falha de senha a zerar, o destravamento ainda mudou a conta, e fica na auditoria uma vez.
            await PedirAsync(route.Replace("{id}", $"{conta.Id}"), body, adminSessao);
            Assert.Equal(1, Regex.Count(await EventosAsync(conta, "true"), "USER_UNLOCKED"));
            Assert.Equal(HttpStatusCode.OK, (await EntrarComCodigoAsync(conta, Codigo(aparelho.Secret))).Status);
        }
    }

    // ---- mfa_enabled nas telas ----

    [Fact(Timeout = 60000)]
    public async Task Mfa_enabled_acompanha_a_conta_nas_duas_leituras()
    {
        var (_, adminSessao, _) = await AdministradorAsync();
        var (conta, sessao) = await ConvidadoAsync();

        async Task AssertLigadoAsync(bool expected)
        {
            var mine = await PedirAsync("GET /api/v1/auth/me/projects", null, sessao);
            Assert.Equal(expected, mine.Body.GetProperty("user").GetProperty("mfa_enabled").GetBoolean());
            var list = await PedirAsync($"GET /api/v1/users?q={conta.Email}", null, adminSessao);
            Assert.Equal(expected, Assert.Single(list.Body.GetProperty("items").EnumerateArray()).GetProperty("mfa_enabled").GetBoolean());
        }

        await AssertLigadoAsync(false);
        var secret = await CadastrarAsync(sessao);
        await AssertLigadoAsync(false); // pendente ainda não é ligado
        Assert.Equal(HttpStatusCode.OK, (await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao)).Status);
        await AssertLigadoAsync(true);
        Assert.Equal(HttpStatusCode.NoContent, (await PedirAsync(Disable, new { password = Password, code = Codigo(secret, 1) }, sessao)).Status);
        await AssertLigadoAsync(false);
    }

    [Fact(Timeout = 60000)]
    public async Task AC_006_6_refresh_de_outra_sessao_e_recusado_depois_do_confirm()
    {
        var (conta, _) = await ConvidadoAsync();
        var (mine, other) = (await LoginAsync(conta), await LoginAsync(conta));
        var sessao = Abrir(mine);
        var secret = await CadastrarAsync(sessao);
        Assert.Equal(HttpStatusCode.OK, (await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao)).Status);

        var refused = await PedirAsync("POST /api/v1/auth/refresh", new { refresh_token = other.Get("refresh_token") });
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-005"), (refused.Status, refused.Code));
        var renewed = await PedirAsync("POST /api/v1/auth/refresh", new { refresh_token = mine.Get("refresh_token") });
        Assert.True(renewed.Status == HttpStatusCode.OK, renewed.Text);
    }

    // ---- senha e código errados ----

    [Theory(Timeout = 60000)]
    [InlineData(Enroll)]
    [InlineData(NewCodes)]
    [InlineData(Disable)]
    public async Task Senha_errada_conta_como_no_login_ate_travar(string route)
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var before = await FatorAsync(conta);
        await fixture.SeedLoginFailuresAsync(conta.Id, 45, _time.GetUtcNow());
        for (var i = 1; i <= 5; i++)
        {
            AssertSenhaRecusada(await PedirAsync(route, new { password = WrongPassword, code = Codigo(aparelho.Secret) }, sessao));
            Assert.Equal(i < 5 ? $"{45 + i}:ACTIVE" : "50:LOCKED", await FalhasAsync(conta));
        }

        // Travada, nem a senha certa passa; o código não foi gasto e a sessão continua (ADR-27 §2.5).
        AssertSenhaRecusada(await PedirAsync(route, new { password = Password, code = Codigo(aparelho.Secret) }, sessao));
        AssertSenhaRecusada(await LoginAsync(conta) with { Cache = new CacheControlHeaderValue { NoStore = true } });
        Assert.Equal(before, await FatorAsync(conta));
        await AssertViva(sessao);
        Assert.Contains("USER_LOCKED", await EventosAsync(conta, "true"));

        // Quatro falhas e a recusa com a conta travada dizem que foi na gestão; a do login segue sem origem.
        var failures = await EventosAsync(conta, "event_type = 'LOGIN_FAILED'");
        Assert.Equal(5, Regex.Count(failures, "LOGIN_FAILED:-:{\"origin\": \"mfa_management\"}"));
        Assert.Equal(1, Regex.Count(failures, "LOGIN_FAILED:-:{}"));
    }

    [Theory(Timeout = 60000)]
    [InlineData(Enroll)]
    [InlineData(NewCodes)]
    [InlineData(Disable)]
    public async Task Codigo_errado_soma_no_mesmo_contador_do_login(string route)
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var before = await FatorAsync(conta);
        await fixture.SeedLoginFailuresAsync(conta.Id, 45, _time.GetUtcNow());
        for (var i = 0; i < 4; i++)
            AssertCodigoRecusado(await PedirAsync(route, new { password = Password, code = CodigoErrado(aparelho.Secret) }, sessao));
        Assert.Equal("45:ACTIVE", await FalhasAsync(conta));

        AssertCodigoRecusado(await EntrarComCodigoAsync(conta, CodigoErrado(aparelho.Secret)));
        Assert.Equal("46:ACTIVE", await FalhasAsync(conta));

        for (var i = 0; i < 20; i++)
            AssertCodigoRecusado(await PedirAsync(route, new { password = Password, code = CodigoErrado(aparelho.Secret) }, sessao));
        Assert.Equal("50:LOCKED", await FalhasAsync(conta));
        AssertSenhaRecusada(await PedirAsync(route, new { password = Password, code = Codigo(aparelho.Secret) }, sessao));
        Assert.Equal(before, await FatorAsync(conta));
        Assert.Equal(24, Regex.Count(await EventosAsync(conta, "true"), "LOGIN_FAILED:-:{\"origin\": \"mfa\"}")); // 25 códigos errados, o último é USER_LOCKED
    }

    [Theory(Timeout = 60000)]
    [InlineData(Enroll)]
    [InlineData(NewCodes)]
    [InlineData(Disable)]
    public async Task AC_002_8_origem_bloqueada_nao_administra_o_segundo_fator_e_outra_origem_sim(string route)
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var secret = await CadastrarAsync(sessao, Codigo(aparelho.Secret)); // troca de aparelho à espera do confirm
        _time.Advance(TimeSpan.FromSeconds(30));
        var ip = SegundoFator.NovoIp();
        for (var i = 0; i < 5; i++)
            AssertSenhaRecusada(await PedirAsync(route, new { password = WrongPassword, code = "1" }, sessao, ip));
        Assert.Equal("5:ACTIVE", await FalhasAsync(conta));
        Assert.Equal(1, Regex.Count(await EventosAsync(conta, "event_type = 'LOGIN_FAILED'"), "{\"origin\": \"mfa_management\", \"origin_blocked\": true}"));

        var before = await FatorAsync(conta);
        var body = new { password = Password, code = Codigo(aparelho.Secret) };
        AssertSenhaRecusada(await PedirAsync(route, body, sessao, ip));
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao, ip));
        Assert.Equal(before, await FatorAsync(conta));
        await AssertViva(sessao);

        Assert.True((int)(await PedirAsync(route, body, sessao)).Status is 200 or 204);
    }

    [Fact(Timeout = 60000)]
    public async Task Cinco_codigos_errados_no_confirm_encerram_o_cadastro_e_somam_uma_falha()
    {
        var (conta, sessao) = await ConvidadoAsync();
        var secret = await CadastrarAsync(sessao);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("0:ACTIVE", await FalhasAsync(conta));
            AssertCodigoRecusado(await PedirAsync(Confirm, new { code = CodigoErrado(secret) }, sessao));
        }

        Assert.Equal("1:ACTIVE", await FalhasAsync(conta));
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao));
        Assert.Equal(SemFator, await FatorAsync(conta));

        // Conta travada também não confirma.
        secret = await CadastrarAsync(sessao);
        await SqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '2100-01-01Z' WHERE id = '{conta.Id}'");
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao));
        Assert.Equal(SemFator, await FatorAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Cota_por_IP_e_uma_so_para_o_login_e_a_gestao()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var before = await FatorAsync(conta);
        var ip = SegundoFator.NovoIp();
        for (var i = 0; i < 10; i++)
        {
            AssertCodigoRecusado(await AnonimaAsync("verify", new { mfa_token = "x", code = "1" }, ip));
            AssertCodigoRecusado(await PedirAsync(Confirm, new { code = "1" }, sessao, ip));
        }

        var body = new { password = Password, code = Codigo(aparelho.Secret) };
        foreach (var route in new[] { Enroll, NewCodes, Disable })
            AssertErro(await PedirAsync(route, body, sessao, ip), HttpStatusCode.TooManyRequests, "ERR-REQ-005");
        AssertErro(await PedirAsync(Confirm, new { code = "1" }, sessao, ip), HttpStatusCode.TooManyRequests, "ERR-REQ-005");
        AssertErro(await AnonimaAsync("verify", new { mfa_token = "x", code = "1" }, ip), HttpStatusCode.TooManyRequests, "ERR-REQ-005");
        Assert.Equal(before, await FatorAsync(conta));
        Assert.Equal("0:ACTIVE", await FalhasAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Codigo_usado_na_gestao_nao_serve_de_novo()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var totp = Codigo(aparelho.Secret);
        await CadastrarAsync(sessao, totp);
        AssertCodigoRecusado(await PedirAsync(NewCodes, new { password = Password, code = totp }, sessao));
        AssertCodigoRecusado(await PedirAsync(Disable, new { password = Password, code = totp }, sessao));
        AssertCodigoRecusado(await EntrarComCodigoAsync(conta, totp));

        await CadastrarAsync(sessao, aparelho.Codes[0]);
        AssertCodigoRecusado(await PedirAsync(Enroll, new { password = Password, code = aparelho.Codes[0] }, sessao));
        AssertCodigoRecusado(await EntrarComCodigoAsync(conta, aparelho.Codes[0]));
    }

    [Fact(Timeout = 60000)]
    public async Task Mesmo_codigo_em_paralelo_gera_codigos_uma_vez()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var body = new { password = Password, code = Codigo(aparelho.Secret) };
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PedirAsync(NewCodes, body, sessao)));
        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        Assert.All(results.Where(r => r.Status != HttpStatusCode.OK), AssertCodigoRecusado);
        Assert.Equal("10", await SqlAsync($"SELECT count(*) FROM recovery_code WHERE user_id = '{conta.Id}'"));
    }

    [Fact(Timeout = 60000)]
    public async Task Sem_segundo_fator_nao_ha_o_que_desligar_nem_codigo_a_gerar()
    {
        var (conta, sessao) = await ConvidadoAsync();
        foreach (var route in new[] { NewCodes, Disable })
            AssertCodigoRecusado(await PedirAsync(route, new { password = Password, code = "123456" }, sessao));
        Assert.Equal(SemFator, await FatorAsync(conta));
        Assert.Equal("", await EventosAsync(conta));
    }

    // ---- o cadastro pendente ----

    [Fact(Timeout = 60000)]
    public async Task Cadastro_pendente_so_serve_a_sessao_que_pediu_com_a_mesma_senha_e_no_prazo()
    {
        var (conta, sessao) = await ConvidadoAsync();
        var outra = Abrir(await LoginAsync(conta));
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = "123456" }, sessao)); // nada pendente

        var secret = await CadastrarAsync(sessao);
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(secret) }, outra));

        // Repetir devolve o mesmo segredo, o do QR que a pessoa pode já ter lido, e recomeça o prazo.
        await _redis.KeyExpireAsync($"mfa:device:{conta.Id}", TimeSpan.FromMinutes(1));
        Assert.Equal(secret, await CadastrarAsync(sessao));
        Assert.True(await _redis.KeyTimeToLiveAsync($"mfa:device:{conta.Id}") > TimeSpan.FromMinutes(4));

        var hash = await SqlAsync($"SELECT password_hash FROM user_account WHERE id = '{conta.Id}'");
        await SqlAsync($"UPDATE user_account SET password_hash = password_hash || 'x' WHERE id = '{conta.Id}'");
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao));
        await SqlAsync($"UPDATE user_account SET password_hash = '{hash}' WHERE id = '{conta.Id}'");

        await _redis.KeyExpireAsync($"mfa:device:{conta.Id}", TimeSpan.Zero);
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(secret) }, sessao));
        Assert.Equal(SemFator, await FatorAsync(conta));
        Assert.Equal("0:ACTIVE", await FalhasAsync(conta)); // nenhuma dessas recusas é código errado
    }

    [Fact(Timeout = 60000)]
    public async Task Cadastro_pendente_nao_sobrevive_a_desligar()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var novo = await CadastrarAsync(sessao, Codigo(aparelho.Secret, -1));
        Assert.Equal(HttpStatusCode.NoContent, (await PedirAsync(Disable, new { password = Password, code = Codigo(aparelho.Secret) }, sessao)).Status);
        AssertCodigoRecusado(await PedirAsync(Confirm, new { code = Codigo(novo) }, sessao));
        Assert.Equal(SemFator, await FatorAsync(conta));
    }

    // ---- corridas ----

    [Theory(Timeout = 60000)]
    [InlineData("DELETE /api/v1/users/{id}/mfa", null)]
    [InlineData("PATCH /api/v1/users/{id}/status", """{"status":"SUSPENDED","reason":"Teste de corte"}""")]
    [InlineData("DELETE /api/v1/users/{id}", "{}")]
    [InlineData("DELETE /api/v1/users/{id}/sessions/{fid}", null)]
    [InlineData("DELETE /api/v1/users/{id}/sessions", null)]
    public async Task Acao_do_administrador_entre_enroll_e_confirm_impede_o_confirm(string route, string? body)
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var (_, adminSessao, _) = await AdministradorAsync();
        var novo = await CadastrarAsync(sessao, Codigo(aparelho.Secret));

        var action = await PedirAsync(route.Replace("{id}", $"{conta.Id}").Replace("{fid}", $"{sessao.Family}"), body, adminSessao);
        Assert.True((int)action.Status is 200 or 204, action.Text);
        var after = await FatorAsync(conta);

        var confirm = await PedirAsync(Confirm, new { code = Codigo(novo) }, sessao);
        Assert.Contains(confirm.Code, new[] { "ERR-AUTH-002", "ERR-AUTH-004" });
        Assert.Equal(after, await FatorAsync(conta));
        Assert.DoesNotContain("MFA_DEVICE_CHANGED", await EventosAsync(conta));
    }

    public static TheoryData<string, string, string> Corridas()
    {
        const string revoke = "UPDATE refresh_token SET status = 'REVOKED', revoked_at = now() WHERE user_id = '{id}'";
        const string clear = "DELETE FROM recovery_code WHERE user_id = '{id}'; UPDATE user_account SET totp_secret_enc = NULL, mfa_enabled_at = NULL, last_totp_step = 0 WHERE id = '{id}'; ";
        const string touch = "UPDATE user_account SET updated_at = now() WHERE id = '{id}'; "; // só a trava da conta
        var data = new TheoryData<string, string, string>();
        foreach (var route in new[] { Enroll, Confirm, NewCodes, Disable })
        {
            data.Add(route, touch + revoke, "ERR-AUTH-002");
            data.Add(route, clear + revoke, "ERR-AUTH-002");
            data.Add(route, "UPDATE user_account SET status = 'SUSPENDED' WHERE id = '{id}'; " + revoke, route == Confirm ? "ERR-AUTH-002" : "ERR-AUTH-004");
            data.Add(route, "UPDATE user_account SET status = 'DELETED', deleted_at = now(), status_before_delete = 'ACTIVE' WHERE id = '{id}'; " + revoke,
                route == Confirm ? "ERR-AUTH-002" : "ERR-AUTH-001");
        }

        data.Add(Disable, "UPDATE user_account SET platform_role = 'PLATFORM_ADMIN' WHERE id = '{id}'", "ERR-CTX-009");
        return data;
    }

    /// <summary>A mudança está gravada mas não confirmada quando o pedido chega: ele espera a trava da conta e relê.</summary>
    [Theory(Timeout = 60000)]
    [MemberData(nameof(Corridas))]
    public async Task Pedido_em_andamento_nao_vence_a_mudanca_na_conta(string route, string change, string code)
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        object body = new { password = Password, code = Codigo(aparelho.Secret, 1) };
        if (route == Confirm)
            body = new { code = Codigo(await CadastrarAsync(sessao, Codigo(aparelho.Secret))) };

        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand(change.Replace("{id}", $"{conta.Id}"), conn, tx))
            await cmd.ExecuteNonQueryAsync();

        var pending = PedirAsync(route, body, sessao);
        while (!pending.IsCompleted && await SqlAsync("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock'") == "0")
            await Task.Delay(20);
        Assert.False(pending.IsCompleted, pending.IsCompleted ? (await pending).Text : "");
        await tx.CommitAsync();
        var after = await FatorAsync(conta);

        Assert.Equal(code, (await pending).Code);
        Assert.Equal(after, await FatorAsync(conta));
        Assert.DoesNotMatch("MFA_(DISABLED|DEVICE_CHANGED|RECOVERY)", await EventosAsync(conta));
    }

    // ---- respostas ----

    [Theory(Timeout = 60000)]
    [InlineData(Enroll, "{}")]
    [InlineData(Enroll, """{"password":"a","outra":"b"}""")]
    [InlineData(Enroll, """{"password":"a","code":123456}""")]
    [InlineData(Enroll, """{"password":"a","code":null}""")]
    [InlineData(Confirm, "{}")]
    [InlineData(Confirm, """{"code":123456}""")]
    [InlineData(Confirm, """{"code":"1","password":"a"}""")]
    [InlineData(NewCodes, """{"password":"a"}""")]
    [InlineData(NewCodes, """{"password":"a","password":"b","code":"1"}""")]
    [InlineData(Disable, """{"code":"1"}""")]
    [InlineData(Disable, null)]
    public async Task Corpo_fora_do_contrato_da_400(string route, string? json)
    {
        var (_, sessao) = await ConvidadoAsync();
        AssertErro(await PedirAsync(route, json, sessao), HttpStatusCode.BadRequest, "ERR-VAL-001");
    }

    [Fact(Timeout = 60000)]
    public async Task Senha_fora_da_politica_da_422_como_no_login()
    {
        var (conta, sessao) = await ConvidadoAsync();
        AssertErro(await PedirAsync(Enroll, new { password = "curta" }, sessao), HttpStatusCode.UnprocessableEntity, "ERR-VAL-003");
        Assert.Equal("0:ACTIVE", await FalhasAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Log_auditoria_e_erro_nao_levam_segredo_codigo_nem_senha()
    {
        var (conta, sessao, aparelho) = await ComSegundoFatorAsync();
        var wrong = CodigoErrado(aparelho.Secret);
        var used = Codigo(aparelho.Secret, -1);
        var errors = (await PedirAsync(NewCodes, new { password = Password, code = wrong }, sessao)).Text +
                     (await PedirAsync(NewCodes, new { password = WrongPassword, code = wrong }, sessao)).Text;
        var codes = (await PedirAsync(NewCodes, new { password = Password, code = used }, sessao)).Codes;
        var novo = await CadastrarAsync(sessao, codes[0]);
        var confirmed = Codigo(novo);
        var last = (await PedirAsync(Confirm, new { code = confirmed }, sessao)).Codes;
        Assert.Equal(HttpStatusCode.NoContent, (await PedirAsync(Disable, new { password = Password, code = last[0] }, sessao)).Status);

        var text = string.Join('\n', _logs.Entries) + errors + await EventosAsync(conta, "true");
        Assert.Contains("MFA_DISABLED", text);
        foreach (var value in new[] { Password, WrongPassword, Totp.ToBase32(aparelho.Secret), Totp.ToBase32(novo), Convert.ToBase64String(novo), codes[0], last[0], last[0].Replace("-", "") })
            Assert.DoesNotContain(value, text);
        foreach (var code in new[] { wrong, used, confirmed })
            Assert.DoesNotMatch($@"\b{code}\b", text);
    }

    // ---- recuperar-conta ----

    /// <summary>O processo real, sem <c>MFA_ENCRYPTION_KEY</c>: quem o usa pode tê-la perdido.</summary>
    private async Task<(int Exit, string Out, string Error)> ComandoAsync(string arguments, string? database = null, string? redis = null)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{typeof(Program).Assembly.Location}\" recuperar-conta {arguments}")
        {
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        psi.Environment["DB_CONNECTION_STRING"] = database ?? fixture.GetConnectionString();
        psi.Environment["REDIS_CONNECTION_STRING"] = redis ?? fixture.GetRedisConnectionString();
        psi.Environment.Remove(AesGcmSecretProtector.KeyVariable);

        using var owned = OwnedProcess.Start(psi);
        var stdout = owned.Process.StandardOutput.ReadToEndAsync();
        var stderr = owned.Process.StandardError.ReadToEndAsync();
        Assert.True(owned.Process.WaitForExit(40000), "o comando deveria sair sozinho");
        return (owned.Process.ExitCode, await stdout, await stderr);
    }

    [Fact(Timeout = 90000)]
    public async Task Comando_recuperar_conta_zera_destrava_e_revoga_sem_a_chave()
    {
        var (conta, sessao, _) = await AdministradorAsync();
        var (vizinha, _, _) = await AdministradorAsync();
        await fixture.SeedLoginFailuresAsync(conta.Id, 5, DateTimeOffset.UtcNow); // uma origem bloqueada
        await SqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '2100-01-01Z' WHERE id = '{conta.Id}'");
        var hash = await SqlAsync($"SELECT password_hash FROM user_account WHERE id = '{conta.Id}'");
        await _redis.StringSetAsync($"mfa:wrong:{conta.Id}", 100, TimeSpan.FromHours(1));

        var result = await ComandoAsync(conta.Email.ToUpperInvariant());

        Assert.True(result.Exit == 0, result.Error);
        Assert.False(await _redis.KeyExistsAsync($"mfa:wrong:{conta.Id}"));
        Assert.Equal("", result.Out); // a saída é só da senha, e ela não foi pedida
        Assert.Equal(SemFator, await FatorAsync(conta));
        Assert.Equal("0:ACTIVE", await FalhasAsync(conta));
        Assert.Equal("", await SqlAsync($"SELECT login_failures FROM user_account WHERE id = '{conta.Id}'"));
        Assert.Equal("", await AtivasAsync(conta));
        await AssertCaida(sessao);
        Assert.Equal(hash, await SqlAsync($"SELECT password_hash FROM user_account WHERE id = '{conta.Id}'"));
        Assert.NotEqual(SemFator, await FatorAsync(vizinha));

        // Ação do servidor: sem ator, com a origem.
        var events = await EventosAsync(conta, "metadata->>'origin' = 'server'");
        Assert.Contains("MFA_DISABLED:-:", events);
        Assert.Contains("USER_UNLOCKED:-:", events);
        Assert.Matches("SESSION_REVOKED:-:.*\"sessions_revoked\": 1", events);

        var login = await LoginAsync(conta);
        Assert.True(login.Body.GetProperty("enroll").GetBoolean());
    }

    [Fact(Timeout = 90000)]
    public async Task Comando_recuperar_conta_com_nova_senha_imprime_uma_vez_e_exige_a_troca()
    {
        var (conta, sessao, _) = await ComSegundoFatorAsync();
        var pending = RedisUserPendingCodes.Keys(conta.Id); // convite, redefinição de senha, troca de e-mail
        foreach (var key in pending)
            await _redis.StringSetAsync(key, "x", TimeSpan.FromMinutes(10));

        var result = await ComandoAsync($"{conta.Email} --nova-senha");

        Assert.True(result.Exit == 0, result.Error);
        Assert.Equal(0, await _redis.KeyExistsAsync(pending));
        var temporary = result.Out.Trim();
        Assert.Matches(@"^\S{20}$", temporary);
        Assert.DoesNotContain(temporary, result.Error);
        Assert.DoesNotContain(temporary, await SqlAsync("SELECT string_agg(a::text, ' ') FROM auth_audit_log a"));
        Assert.Contains("TEMP_PASSWORD_REISSUED:-:{\"origin\": \"server\"}", await EventosAsync(conta, "true"));
        Assert.Equal("true", await SqlAsync(
            $"SELECT (must_change_password AND temporary_password_expires_at BETWEEN now() + interval '71 hours' AND now() + interval '72 hours')::text FROM user_account WHERE id = '{conta.Id}'"));
        Assert.Equal(SemFator, await FatorAsync(conta));
        await AssertCaida(sessao);

        Assert.Equal("ERR-AUTH-001", (await LoginAsync(conta)).Code);
        Assert.Equal("ERR-AUTH-011", (await LoginAsync(conta, temporary)).Code);
        const string chosen = "OutraSenha#2026";
        var change = await PedirAsync("POST /api/v1/auth/change-password", new { email = conta.Email, current_password = temporary, new_password = chosen });
        Assert.Equal(HttpStatusCode.NoContent, change.Status);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(conta, chosen)).Status);
    }

    [Fact(Timeout = 90000)]
    public async Task Comando_recuperar_conta_nao_reativa_suspensa_nem_excluida()
    {
        var (suspensa, _, _) = await ComSegundoFatorAsync();
        await SqlAsync($"UPDATE user_account SET status = 'SUSPENDED', failed_login_attempts = 2 WHERE id = '{suspensa.Id}'");
        var result = await ComandoAsync($"--nova-senha {suspensa.Email}");
        Assert.True(result.Exit == 0, result.Error);
        Assert.Contains("suspensa", result.Error);
        Assert.Equal("0:SUSPENDED", await FalhasAsync(suspensa));
        Assert.Equal(SemFator, await FatorAsync(suspensa));

        var (excluida, _, _) = await ComSegundoFatorAsync();
        await SqlAsync($"UPDATE user_account SET status = 'DELETED', deleted_at = now(), status_before_delete = 'ACTIVE' WHERE id = '{excluida.Id}'");
        var before = await FatorAsync(excluida);
        result = await ComandoAsync($"{excluida.Email} --nova-senha");
        Assert.Equal((1, ""), (result.Exit, result.Out));
        Assert.Contains("não encontrada", result.Error);
        Assert.Equal(before, await FatorAsync(excluida));
        Assert.Equal("0:DELETED", await FalhasAsync(excluida));
    }

    [Theory(Timeout = 60000)]
    [InlineData("", "uso:")]
    [InlineData("--nova-senha", "uso:")]
    [InlineData("a@example.test b@example.test", "uso:")]
    [InlineData("a@example.test --outra", "uso:")]
    [InlineData("nao-e-email", "uso:")]
    [InlineData("ninguem@example.test", "não encontrada")]
    public async Task Comando_recuperar_conta_uso_errado_ou_conta_inexistente_sai_com_1(string arguments, string message)
    {
        var result = await ComandoAsync(arguments);
        Assert.Equal((1, ""), (result.Exit, result.Out));
        Assert.Contains(message, result.Error);
    }

    [Fact(Timeout = 120000)]
    public async Task Comando_recuperar_conta_sem_conexao_sai_com_2_e_nada_muda()
    {
        var (conta, sessao, _) = await ComSegundoFatorAsync();
        var before = (await FatorAsync(conta), await AtivasAsync(conta), await SqlAsync($"SELECT password_hash FROM user_account WHERE id = '{conta.Id}'"));

        var result = await ComandoAsync($"{conta.Email} --nova-senha", database: "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=SEGREDO-DO-BANCO");
        Assert.Equal((2, ""), (result.Exit, result.Out));
        Assert.DoesNotContain("SEGREDO-DO-BANCO", result.Error);

        result = await ComandoAsync($"{conta.Email} --nova-senha", redis: "127.0.0.1:1,connectTimeout=300,syncTimeout=300,asyncTimeout=300");
        Assert.Equal((2, ""), (result.Exit, result.Out));
        Assert.Equal(before, (await FatorAsync(conta), await AtivasAsync(conta), await SqlAsync($"SELECT password_hash FROM user_account WHERE id = '{conta.Id}'")));
        await AssertViva(sessao);
    }

    /// <summary>O comando no processo do teste, para trocar a saída.</summary>
    private Task<int> ComandoLocalAsync(Conta conta, TextWriter output, TextWriter error) =>
        RecoverAccountCommand.RunAsync([conta.Email, "--nova-senha"], new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DB_CONNECTION_STRING"] = fixture.GetConnectionString(),
            ["REDIS_CONNECTION_STRING"] = fixture.GetRedisConnectionString()
        }).Build(), output, error);

    [Fact(Timeout = 60000)]
    public async Task Comando_recuperar_conta_falha_antes_do_commit_diz_que_o_banco_nao_mudou_e_manda_repetir()
    {
        var (conta, _, _) = await ComSegundoFatorAsync();
        var before = await SqlAsync($"SELECT u::text FROM user_account u WHERE id = '{conta.Id}'");
        await _redis.StringSetAsync($"invite:code:{conta.Id}", "x", TimeSpan.FromMinutes(10));
        var (output, error) = (new StringWriter(), new StringWriter());

        // O banco só falha na gravação, depois de a denylist e o convite mudarem no Redis.
        await SqlAsync("CREATE FUNCTION recusa_auditoria() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'VALOR-DO-BANCO'; END $$; " +
                       "CREATE TRIGGER recusa_auditoria BEFORE INSERT ON auth_audit_log EXECUTE FUNCTION recusa_auditoria()");
        try
        {
            Assert.Equal(2, await ComandoLocalAsync(conta, output, error));
        }
        finally
        {
            await SqlAsync("DROP FUNCTION recusa_auditoria CASCADE");
        }

        Assert.Equal("", output.ToString());
        Assert.Contains("o banco não mudou", error.ToString());
        Assert.Contains("Rode de novo", error.ToString());
        Assert.DoesNotContain("VALOR-DO-BANCO", error.ToString());
        Assert.Equal(before, await SqlAsync($"SELECT u::text FROM user_account u WHERE id = '{conta.Id}'"));
        Assert.False(await _redis.KeyExistsAsync($"invite:code:{conta.Id}"));

        Assert.Equal(0, await ComandoLocalAsync(conta, output, error));
        Assert.Contains("Troque-a em /trocar-senha, no portal,", error.ToString());
        Assert.DoesNotContain("/api/", error.ToString());
        Assert.Equal("ERR-AUTH-011", (await LoginAsync(conta, output.ToString().Trim())).Code);
    }

    private sealed class SaidaFechada : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException($"disco cheio ao escrever {value}");
    }

    [Fact(Timeout = 60000)]
    public async Task Comando_recuperar_conta_senha_que_nao_pode_ser_mostrada_diz_que_ela_mudou_e_manda_repetir()
    {
        var (conta, _, _) = await ComSegundoFatorAsync();
        var (output, error) = (new StringWriter(), new StringWriter());

        Assert.Equal(2, await ComandoLocalAsync(conta, new SaidaFechada(), error));

        Assert.Contains("a senha foi trocada", error.ToString());
        Assert.Contains("Rode de novo", error.ToString());
        Assert.DoesNotContain("não mudou", error.ToString());
        Assert.DoesNotContain("disco cheio", error.ToString()); // a mensagem pode trazer a senha
        Assert.Equal("ERR-AUTH-001", (await LoginAsync(conta)).Code);

        Assert.Equal(0, await ComandoLocalAsync(conta, output, error));
        Assert.Equal("ERR-AUTH-011", (await LoginAsync(conta, output.ToString().Trim())).Code);
    }

    [Fact(Timeout = 60000)]
    public async Task Comando_recuperar_conta_nao_aplica_migracao()
    {
        var name = $"vazio_{Guid.NewGuid():N}";
        await SqlAsync($"CREATE DATABASE {name}");
        var empty = new NpgsqlConnectionStringBuilder(fixture.GetConnectionString()) { Database = name }.ConnectionString;

        Assert.Equal(2, (await ComandoAsync("a@example.test", database: empty)).Exit);

        await using var conn = new NpgsqlConnection(empty);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM pg_tables WHERE schemaname = 'public'", conn);
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }
}
