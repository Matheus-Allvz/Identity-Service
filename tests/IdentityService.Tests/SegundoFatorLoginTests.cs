using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>REQ-006 no login (ADR-27 §2.6, EP-55 e EP-56): cadastro obrigatório do administrador, código e recuperação.</summary>
[Trait("Fase", "Pessoal")]
[Collection("SharedContainers")]
public class SegundoFatorLoginTests(TestcontainersFixture fixture) : IAsyncLifetime
{
    private const string Password = "PasswordSegura123!";

    private readonly TestTimeProvider _time = new();
    private readonly CaptureProvider _logs = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private IConnectionMultiplexer _redis = null!;

    private sealed record Conta(Guid Id, string Email);

    private sealed record Resposta(HttpStatusCode Status, string Text, JsonElement Body, CacheControlHeaderValue? Cache)
    {
        public string? Code => Body.TryGetProperty("code", out var code) ? code.GetString() : null;
        public string[] Keys => Body.EnumerateObject().Select(p => p.Name).ToArray();
        public string Get(string name) => Body.GetProperty(name).GetString()!;
    }

    private sealed record Aparelho(byte[] Secret, string[] Codes, Resposta Sessao);

    private sealed class CaptureProvider : ILoggerProvider, ILogger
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
        _redis = _factory.Services.GetRequiredService<IConnectionMultiplexer>();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    // ---- apoio ----

    private async Task<Conta> CriarAsync(PlatformRole role = PlatformRole.PLATFORM_ADMIN)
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

    private static async Task<Resposta> LerAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            return new Resposta(response.StatusCode, text, JsonSerializer.Deserialize<JsonElement>(text), response.Headers.CacheControl);
        }
    }

    private async Task<Resposta> LoginAsync(Conta conta, string password = Password, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login") { Content = JsonContent.Create(new { email = conta.Email, password }) };
        if (ip != null)
            request.Headers.Add("X-Forwarded-For", ip);
        return await LerAsync(await _client.SendAsync(request));
    }

    private async Task<Resposta> MfaAsync(string route, object body, string? ip = null) =>
        await LerAsync(await SegundoFator.PostAsync(_client, route, body, ip));

    private Task<Resposta> VerificarAsync(string token, string code) => MfaAsync("verify", new { mfa_token = token, code });

    /// <summary>Senha certa: devolve o <c>mfa_token</c> do segundo passo.</summary>
    private async Task<string> SenhaAsync(Conta conta)
    {
        var login = await LoginAsync(conta);
        Assert.Equal(HttpStatusCode.OK, login.Status);
        return login.Get("mfa_token");
    }

    private async Task<(string Token, byte[] Secret)> CadastrarAsync(Conta conta)
    {
        var token = await SenhaAsync(conta);
        var enroll = await MfaAsync("enroll", new { mfa_token = token });
        Assert.Equal(HttpStatusCode.OK, enroll.Status);
        return (token, SegundoFator.FromBase32(enroll.Get("secret_base32")));
    }

    /// <summary>Conta com segundo fator, pelo caminho real (convidado só o liga na T-011, então nasce administrador).</summary>
    private async Task<(Conta Conta, Aparelho Aparelho)> ComSegundoFatorAsync(PlatformRole role = PlatformRole.PLATFORM_ADMIN)
    {
        var conta = await CriarAsync();
        var (token, secret) = await CadastrarAsync(conta);
        var sessao = await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) });
        Assert.True(sessao.Status == HttpStatusCode.OK, sessao.Text);
        await SqlAsync($"UPDATE user_account SET platform_role = '{role}' WHERE id = '{conta.Id}'");
        _time.Advance(TimeSpan.FromMinutes(2)); // o código do cadastro sai da tolerância
        return (conta, new Aparelho(secret, sessao.Body.GetProperty("recovery_codes").EnumerateArray().Select(c => c.GetString()!).ToArray(), sessao));
    }

    private string Codigo(byte[] secret, int delta = 0) => Totp.Compute(secret, _time.GetUtcNow().ToUnixTimeSeconds() / 30 + delta);

    private string CodigoErrado(byte[] secret) => Enumerable.Range(0, 10).Select(i => new string((char)('0' + i), 6))
        .First(c => Totp.Match(secret, c, _time.GetUtcNow(), 0) is null);

    private async Task<string> SqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
    }

    private Task<string> FalhasAsync(Conta conta) => SqlAsync($"SELECT failed_login_attempts || ':' || status FROM user_account WHERE id = '{conta.Id}'");
    private Task<string> SessoesAsync(Conta conta) => SqlAsync($"SELECT count(*) FROM refresh_token WHERE user_id = '{conta.Id}'");

    private Task<string> EventosAsync(Conta conta) => SqlAsync(
        $"SELECT coalesce(string_agg(event_type || metadata::text, ' ' ORDER BY created_at, event_type), '') FROM auth_audit_log WHERE user_id = '{conta.Id}'");

    private static void AssertRecusado(Resposta resposta)
    {
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-012"), (resposta.Status, resposta.Code));
        Assert.Equal("Segundo fator inválido ou expirado", resposta.Get("title"));
        Assert.Equal("Segundo fator inválido ou expirado", resposta.Get("detail"));
        Assert.True(resposta.Cache?.NoStore);
    }

    // ---- AC-006.1 ----

    [Fact(Timeout = 60000)]
    public async Task AC_006_1_administrador_sem_segundo_fator_configura_antes_de_receber_a_sessao()
    {
        var conta = await CriarAsync();

        var login = await LoginAsync(conta);
        Assert.Equal(HttpStatusCode.OK, login.Status);
        Assert.Equal(["mfa_required", "mfa_token", "enroll"], login.Keys);
        Assert.True(login.Body.GetProperty("mfa_required").GetBoolean());
        Assert.True(login.Body.GetProperty("enroll").GetBoolean());
        Assert.Matches("^[A-Za-z0-9_-]{43}$", login.Get("mfa_token"));
        Assert.True(login.Cache?.NoStore);
        Assert.Equal("0", await SessoesAsync(conta));
        Assert.Equal("LOGIN_MFA_REQUIRED{}", await EventosAsync(conta));

        var token = login.Get("mfa_token");
        AssertRecusado(await MfaAsync("confirm", new { mfa_token = token, code = "123456" })); // antes do enroll não há segredo

        var enroll = await MfaAsync("enroll", new { mfa_token = token });
        Assert.Equal(HttpStatusCode.OK, enroll.Status);
        Assert.Equal(["secret_base32", "otpauth_uri"], enroll.Keys);
        Assert.True(enroll.Cache?.NoStore);
        var base32 = enroll.Get("secret_base32");
        Assert.Matches("^[A-Z2-7]{32}$", base32);
        Assert.StartsWith("otpauth://totp/Portal%20Allvz:" + Uri.EscapeDataString(conta.Email) + "?", enroll.Get("otpauth_uri"));
        Assert.Contains("secret=" + base32, enroll.Get("otpauth_uri"));
        Assert.Contains("issuer=Portal%20Allvz&", enroll.Get("otpauth_uri"));
        Assert.DoesNotContain("+", enroll.Get("otpauth_uri")); // há aplicativo que mostra o + como está
        Assert.Equal("true", await SqlAsync($"SELECT (totp_secret_enc IS NULL AND mfa_enabled_at IS NULL)::text FROM user_account WHERE id = '{conta.Id}'"));

        var secret = SegundoFator.FromBase32(base32);
        var sessao = await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) });
        Assert.Equal(HttpStatusCode.OK, sessao.Status);
        Assert.Equal(["access_token", "token_type", "expires_in", "refresh_token", "refresh_expires_in", "user", "recovery_codes"], sessao.Keys);
        Assert.True(sessao.Cache?.NoStore);
        var codes = sessao.Body.GetProperty("recovery_codes").EnumerateArray().Select(c => c.GetString()!).ToArray();
        Assert.Equal(10, codes.Distinct().Count());
        Assert.All(codes, c => Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$", c)); // 16 de 32 símbolos: 80 bits

        Assert.Equal("1", await SessoesAsync(conta));
        Assert.Equal("LOGIN_MFA_REQUIRED{} LOGIN_SUCCESS{\"second_factor\": \"totp\"} MFA_ENABLED{}", await EventosAsync(conta));

        var projects = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me/projects");
        projects.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessao.Get("access_token"));
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(projects)).StatusCode);
    }

    [Fact(Timeout = 60000)]
    public async Task AC_006_1_enroll_repetido_ou_simultaneo_devolve_o_mesmo_segredo()
    {
        var conta = await CriarAsync();
        var token = await SenhaAsync(conta);
        await _redis.GetDatabase().KeyExpireAsync($"mfa:token:{Hash(token)}", TimeSpan.FromMinutes(2)); // o token já não é novo

        var simultaneous = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => MfaAsync("enroll", new { mfa_token = token })));
        Assert.All(simultaneous, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        var enroll = Assert.Single(simultaneous.Select(r => r.Text).Distinct());
        Assert.Equal(enroll, (await MfaAsync("enroll", new { mfa_token = token })).Text);
        await AssertPrazoAsync($"mfa:token:{Hash(token)}", TimeSpan.FromMinutes(2)); // o enroll não tira nem estende o prazo

        // O QR lido na primeira resposta continua valendo.
        var secret = SegundoFator.FromBase32(simultaneous[0].Get("secret_base32"));
        Assert.Equal(HttpStatusCode.OK, (await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) })).Status);

        // Outro login, outro segredo.
        Assert.NotEqual(secret, (await CadastrarAsync(await CriarAsync())).Secret);
    }

    // ---- AC-006.2 e AC-006.5 (login) ----

    [Theory(Timeout = 60000)]
    [InlineData(PlatformRole.PLATFORM_ADMIN)]
    [InlineData(PlatformRole.NONE)]
    public async Task AC_006_2_senha_certa_sozinha_nao_cria_sessao(PlatformRole role)
    {
        var (conta, aparelho) = await ComSegundoFatorAsync(role);
        var events = await EventosAsync(conta);

        var login = await LoginAsync(conta);
        Assert.Equal(["mfa_required", "mfa_token", "enroll"], login.Keys);
        Assert.False(login.Body.GetProperty("enroll").GetBoolean());
        Assert.Equal("1", await SessoesAsync(conta)); // só a do cadastro
        Assert.Equal(events + " LOGIN_MFA_REQUIRED{}", await EventosAsync(conta));

        var sessao = await VerificarAsync(login.Get("mfa_token"), Codigo(aparelho.Secret));
        Assert.Equal(HttpStatusCode.OK, sessao.Status);
        Assert.Equal(["access_token", "token_type", "expires_in", "refresh_token", "refresh_expires_in", "user"], sessao.Keys);
        Assert.Equal(role.ToString(), sessao.Body.GetProperty("user").GetProperty("platform_role").GetString());
        Assert.Equal("2", await SessoesAsync(conta));
        Assert.Equal(events + " LOGIN_MFA_REQUIRED{} LOGIN_SUCCESS{\"second_factor\": \"totp\"}", await EventosAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_006_5_convidado_sem_segundo_fator_entra_direto()
    {
        var conta = await CriarAsync(PlatformRole.NONE);
        var login = await LoginAsync(conta);
        Assert.Equal(["access_token", "token_type", "expires_in", "refresh_token", "refresh_expires_in", "user"], login.Keys);
        Assert.Equal("LOGIN_SUCCESS{}", await EventosAsync(conta));
    }

    // ---- senha certa que para no segundo fator (T-014d) ----

    private string AdminToken(Conta conta) => _factory.Services.GetRequiredService<ITokenIssuer>()
        .Issue(new AccessTokenClaims(conta.Id, fixture.OpenSession(conta.Id), PlatformRole.PLATFORM_ADMIN)).AccessToken;

    private async Task<JsonElement> LerComoAdminAsync(string path, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var resposta = await LerAsync(await _client.SendAsync(request));
        Assert.True(resposta.Status == HttpStatusCode.OK, resposta.Text);
        return resposta.Body;
    }

    [Theory(Timeout = 60000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T014d_senha_certa_que_para_no_segundo_fator_aparece_na_auditoria_com_conta_hora_e_origem(bool enroll)
    {
        const string dono = "198.51.100.20", intruso = "203.0.113.7";
        var admin = await CriarAsync();
        var token = AdminToken(admin);
        var conta = enroll ? await CriarAsync() : (await ComSegundoFatorAsync()).Conta;
        var antes = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(10));

        // O intruso para no código; o dono entra logo depois, de outro endereço.
        var parado = await LoginAsync(conta, ip: intruso);
        Assert.Equal(enroll, parado.Body.GetProperty("enroll").GetBoolean());
        var hora = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromSeconds(30));
        var login = await LoginAsync(conta, ip: dono);
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.OK, (await TerminarAsync(conta, login.Get("mfa_token"), enroll, dono)).Status);

        var url = $"/api/v1/users/{conta.Id:D}/audit-events?from={Uri.EscapeDataString(antes.AddMinutes(1).ToString("O"))}&event_type=";
        var eventos = (await LerComoAdminAsync(url + "LOGIN_MFA_REQUIRED,LOGIN_SUCCESS", token)).GetProperty("items").EnumerateArray().ToArray();

        // Conta, hora e IP bastam para o painel separar os dois: só o do intruso fica sem LOGIN_SUCCESS do mesmo endereço.
        Assert.Equal([$"LOGIN_SUCCESS {dono}", $"LOGIN_MFA_REQUIRED {dono}", $"LOGIN_MFA_REQUIRED {intruso}"],
            eventos.Select(e => $"{e.GetProperty("event_type").GetString()} {e.GetProperty("ip_address").GetString()}"));
        var evento = eventos[2];
        Assert.Equal(conta.Id.ToString("D"), evento.GetProperty("user_id").GetString());
        Assert.Equal(JsonValueKind.Null, evento.GetProperty("actor_user_id").ValueKind);
        Assert.Equal(hora.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"), evento.GetProperty("created_at").GetString());
        Assert.Equal("{}", evento.GetProperty("metadata").GetRawText());

        Assert.Equal(2, (await LerComoAdminAsync(url + "LOGIN_MFA_REQUIRED", token)).GetProperty("total_items").GetInt32());
        var export = await LerComoAdminAsync($"/api/v1/users/{conta.Id:D}/data-export", token);
        Assert.Contains(export.GetProperty("audit_events").EnumerateArray(),
            e => e.GetProperty("event_type").GetString() == "LOGIN_MFA_REQUIRED" && e.GetProperty("ip_address").GetString() == intruso);
    }

    /// <summary>Segundo passo do login, do aparelho novo ou do que a conta já tem.</summary>
    private async Task<Resposta> TerminarAsync(Conta conta, string token, bool enroll, string ip)
    {
        if (enroll)
        {
            var secret = SegundoFator.FromBase32((await MfaAsync("enroll", new { mfa_token = token }, ip)).Get("secret_base32"));
            return await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) }, ip);
        }

        var stored = await SqlAsync($"SELECT encode(totp_secret_enc, 'base64') FROM user_account WHERE id = '{conta.Id}'");
        var plain = _factory.Services.GetRequiredService<ISecretProtector>().Unprotect(Convert.FromBase64String(stored.Replace("\n", "")), conta.Id);
        return await MfaAsync("verify", new { mfa_token = token, code = Codigo(plain) }, ip);
    }

    [Theory(Timeout = 60000)]
    [InlineData("sem segundo fator", 200)]
    [InlineData("senha temporaria", 403)]
    [InlineData("senha temporaria vencida", 401)]
    [InlineData("suspensa", 403)]
    [InlineData("excluida", 401)]
    [InlineData("travada", 401)]
    [InlineData("senha errada", 401)]
    [InlineData("origem bloqueada", 401)]
    public async Task T014d_quem_nao_para_no_segundo_fator_nao_gera_o_evento(string caso, int status)
    {
        var conta = caso == "sem segundo fator" ? await CriarAsync(PlatformRole.NONE) : (await ComSegundoFatorAsync()).Conta;
        var set = caso switch
        {
            "senha temporaria" => "must_change_password = true, temporary_password_expires_at = '2100-01-01Z'",
            "senha temporaria vencida" => "must_change_password = true, temporary_password_expires_at = '2000-01-01Z'",
            "suspensa" => "status = 'SUSPENDED'",
            "excluida" => "status = 'DELETED', status_before_delete = 'ACTIVE', deleted_at = now(), deleted_by = id",
            "travada" => "status = 'LOCKED', failed_login_attempts = 50, locked_until = '2100-01-01Z'",
            _ => "name = name"
        };
        await SqlAsync($"UPDATE user_account SET {set} WHERE id = '{conta.Id}'");
        if (caso == "origem bloqueada")
            for (var i = 0; i < 5; i++)
                await LoginAsync(conta, "PasswordErrada123!");
        await SqlAsync("DELETE FROM auth_audit_log WHERE event_type = 'LOGIN_MFA_REQUIRED'"); // o do cadastro

        var login = await LoginAsync(conta, caso == "senha errada" ? "PasswordErrada123!" : Password);

        Assert.Equal(status, (int)login.Status);
        Assert.DoesNotContain("LOGIN_MFA_REQUIRED", await EventosAsync(conta));
    }

    [Theory(Timeout = 60000)]
    [InlineData(PlatformRole.PLATFORM_ADMIN)]
    [InlineData(PlatformRole.NONE)]
    public async Task T014d_se_a_auditoria_falha_a_senha_certa_nao_segue_como_no_login_sem_segundo_fator(PlatformRole role)
    {
        var conta = await CriarAsync(role);
        await SqlAsync("ALTER TABLE auth_audit_log ADD CONSTRAINT recusa_login CHECK (event_type NOT IN ('LOGIN_MFA_REQUIRED', 'LOGIN_SUCCESS')) NOT VALID");
        try
        {
            var login = await LoginAsync(conta);
            Assert.Equal((HttpStatusCode.InternalServerError, "ERR-SYS-001"), (login.Status, login.Code));
            Assert.DoesNotContain("token\"", login.Text);
        }
        finally
        {
            await SqlAsync("ALTER TABLE auth_audit_log DROP CONSTRAINT recusa_login");
        }
    }

    // ---- AC-006.3 ----

    [Fact(Timeout = 60000)]
    public async Task AC_006_3_codigo_usado_nao_vale_de_novo()
    {
        var conta = await CriarAsync();
        var (token, secret) = await CadastrarAsync(conta);
        var code = Codigo(secret);
        Assert.Equal(HttpStatusCode.OK, (await MfaAsync("confirm", new { mfa_token = token, code })).Status);

        // O do cadastro não serve no login seguinte, nem o do passo anterior; o seguinte serve, uma vez.
        var next = await SenhaAsync(conta);
        AssertRecusado(await VerificarAsync(next, code));
        AssertRecusado(await VerificarAsync(next, Codigo(secret, -1)));
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(next, Codigo(secret, 1))).Status);

        AssertRecusado(await VerificarAsync(await SenhaAsync(conta), Codigo(secret, 1)));
        Assert.Equal("2", await SessoesAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Mesmo_codigo_em_paralelo_so_um_entra()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var tokens = new List<string>();
        for (var i = 0; i < 6; i++)
            tokens.Add(await SenhaAsync(conta));

        var code = Codigo(aparelho.Secret);
        var results = await Task.WhenAll(tokens.Select(t => VerificarAsync(t, code)));

        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        Assert.All(results.Where(r => r.Status != HttpStatusCode.OK), AssertRecusado);
        Assert.Equal("2", await SessoesAsync(conta));
    }

    [Theory(Timeout = 60000)]
    [InlineData("verify")]
    [InlineData("confirm")]
    public async Task Cinco_codigos_errados_encerram_e_contam_falha(string route)
    {
        Conta conta;
        string token;
        byte[] secret;
        if (route == "verify")
        {
            (conta, var aparelho) = await ComSegundoFatorAsync();
            (token, secret) = (await SenhaAsync(conta), aparelho.Secret);
        }
        else
        {
            conta = await CriarAsync();
            (token, secret) = await CadastrarAsync(conta);
        }

        for (var i = 1; i <= 5; i++)
        {
            Assert.Equal("0:ACTIVE", await FalhasAsync(conta));
            AssertRecusado(await MfaAsync(route, new { mfa_token = token, code = CodigoErrado(secret) }));
        }

        Assert.Equal("1:ACTIVE", await FalhasAsync(conta));
        AssertRecusado(await MfaAsync(route, new { mfa_token = token, code = Codigo(secret) }));
        Assert.Equal("1:ACTIVE", await FalhasAsync(conta));
        Assert.Equal(5, Regex.Count(await EventosAsync(conta), "LOGIN_FAILED{\"origin\": \"mfa\"}"));
    }

    [Fact(Timeout = 60000)]
    public async Task Quinta_tentativa_certa_ainda_entra_e_zera_o_contador()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(conta, "PasswordErrada123!")).Status);
        var token = await SenhaAsync(conta);
        Assert.Equal("1:ACTIVE", await FalhasAsync(conta)); // a senha certa sozinha não zera

        for (var i = 0; i < 4; i++)
            AssertRecusado(await VerificarAsync(token, CodigoErrado(aparelho.Secret)));
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(token, Codigo(aparelho.Secret))).Status);
        Assert.Equal("0:ACTIVE", await FalhasAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Codigos_errados_em_paralelo_gastam_so_cinco_tentativas_e_contam_uma_falha()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var token = await SenhaAsync(conta);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => VerificarAsync(token, CodigoErrado(aparelho.Secret))));

        Assert.All(results, AssertRecusado);
        Assert.Equal("1:ACTIVE", await FalhasAsync(conta));
        Assert.Equal(5, Regex.Count(await EventosAsync(conta), "LOGIN_FAILED"));
        AssertRecusado(await VerificarAsync(token, Codigo(aparelho.Secret)));
    }

    [Fact(Timeout = 60000)]
    public async Task Ciclo_de_senha_certa_e_cinco_codigos_errados_trava_a_conta()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        await fixture.SeedLoginFailuresAsync(conta.Id, 45, _time.GetUtcNow());
        for (var ciclo = 1; ciclo <= 5; ciclo++)
        {
            var token = await SenhaAsync(conta);
            for (var i = 0; i < 5; i++)
                AssertRecusado(await VerificarAsync(token, CodigoErrado(aparelho.Secret)));
            Assert.Equal(ciclo < 5 ? $"{45 + ciclo}:ACTIVE" : "50:LOCKED", await FalhasAsync(conta));
        }

        Assert.Contains("USER_LOCKED", await EventosAsync(conta));
        var login = await LoginAsync(conta);
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-001"), (login.Status, login.Code));
    }

    [Fact(Timeout = 60000)]
    public async Task Parar_no_quarto_codigo_e_pedir_outro_token_nao_escapa_da_trava()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        await fixture.SeedLoginFailuresAsync(conta.Id, 45, _time.GetUtcNow());
        for (var tentativa = 0; tentativa < 25; tentativa += 4)
        {
            var login = await LoginAsync(conta);
            Assert.Equal(HttpStatusCode.OK, login.Status);
            for (var i = 0; i < 4; i++)
                AssertRecusado(await VerificarAsync(login.Get("mfa_token"), CodigoErrado(aparelho.Secret)));
        }

        Assert.Equal("50:LOCKED", await FalhasAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Erros_de_codigo_somam_por_24_horas_desde_o_ultimo()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var key = $"mfa:wrong:{conta.Id}";
        AssertRecusado(await VerificarAsync(await SenhaAsync(conta), CodigoErrado(aparelho.Secret)));
        await AssertPrazoAsync(key, TimeSpan.FromHours(24));

        await _redis.GetDatabase().KeyExpireAsync(key, TimeSpan.FromHours(1));
        AssertRecusado(await VerificarAsync(await SenhaAsync(conta), CodigoErrado(aparelho.Secret)));
        await AssertPrazoAsync(key, TimeSpan.FromHours(24));
        Assert.Equal("2", (string?)await _redis.GetDatabase().StringGetAsync(key));
    }

    // ---- origem bloqueada (ADR-27 §2.5) ----

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_codigos_errados_bloqueiam_a_origem_e_o_codigo_certo_so_entra_de_outra()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var aberto = await SenhaAsync(conta); // a senha já passou antes do bloqueio
        var ip = SegundoFator.NovoIp();
        // Só com códigos a origem não chega a 5 falhas: a cota de 20 pedidos em 15 minutos vem antes.
        for (var i = 0; i < 4; i++)
            Assert.Equal("ERR-AUTH-001", (await LoginAsync(conta, "PasswordErrada123!", ip)).Code);
        var token = await SenhaAsync(conta);
        for (var i = 0; i < 5; i++)
            AssertRecusado(await MfaAsync("verify", new { mfa_token = token, code = CodigoErrado(aparelho.Secret) }, ip));

        Assert.Equal("5:ACTIVE", await FalhasAsync(conta));
        Assert.Equal(5, await ErradosAsync(conta));
        Assert.Equal(1, Regex.Count(await EventosAsync(conta), "LOGIN_FAILED{\"origin\": \"mfa\", \"origin_blocked\": true}"));
        Assert.DoesNotContain("USER_LOCKED", await EventosAsync(conta));

        // Certo ou errado, a recusa é a mesma, não conta código nem falha, e o código certo não é gasto.
        AssertRecusado(await MfaAsync("verify", new { mfa_token = aberto, code = Codigo(aparelho.Secret) }, ip));
        AssertRecusado(await MfaAsync("verify", new { mfa_token = aberto, code = CodigoErrado(aparelho.Secret) }, ip));
        Assert.Equal("5:ACTIVE", await FalhasAsync(conta));
        Assert.Equal(5, await ErradosAsync(conta));
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(aberto, Codigo(aparelho.Secret))).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_origem_bloqueada_nao_cadastra_o_segundo_fator_no_login()
    {
        var conta = await CriarAsync();
        var (token, secret) = await CadastrarAsync(conta);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(conta, "PasswordErrada123!")).Status);

        // Sem X-Forwarded-For, como o login acima.
        foreach (var (route, body) in new (string, object)[] { ("enroll", new { mfa_token = token }), ("confirm", new { mfa_token = token, code = Codigo(secret) }) })
            AssertRecusado(await LerAsync(await _client.PostAsJsonAsync($"/api/v1/auth/mfa/{route}", body)));
        Assert.Equal("0", await SessoesAsync(conta));

        Assert.Equal(HttpStatusCode.OK, (await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) })).Status);
        Assert.Equal("ERR-AUTH-001", (await LoginAsync(conta)).Code); // entrar de outra origem não solta esta
    }

    // ---- teto de códigos errados por conta ----

    private RedisKey Errados(Conta conta) => $"mfa:wrong:{conta.Id}";

    private async Task<long> ErradosAsync(Conta conta) => (long)await _redis.GetDatabase().StringGetAsync(Errados(conta));

    private static void AssertBloqueado(Resposta resposta)
    {
        Assert.Equal((HttpStatusCode.TooManyRequests, "ERR-REQ-005"), (resposta.Status, resposta.Code));
        Assert.True(resposta.Cache?.NoStore);
    }

    [Fact(Timeout = 60000)]
    public async Task Travas_sucessivas_chegam_ao_teto_de_100_codigos_e_nem_o_certo_entra()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        for (var trava = 1; trava <= 4; trava++)
        {
            for (var login = 0; login < 5; login++)
            {
                var token = await SenhaAsync(conta); // a senha certa desfaz a trava vencida, mas não zera os códigos errados
                if (login == 0)
                    await fixture.SeedLoginFailuresAsync(conta.Id, 45, _time.GetUtcNow());
                for (var i = 0; i < 5; i++)
                    AssertRecusado(await VerificarAsync(token, CodigoErrado(aparelho.Secret)));
            }

            Assert.Equal("50:LOCKED", await FalhasAsync(conta));
            Assert.Equal(25 * trava, await ErradosAsync(conta));
            _time.Advance(TimeSpan.FromMinutes(16));
        }

        // Certo ou errado, a recusa é a mesma: não soma, não renova o prazo, não audita e não gasta o código.
        await _redis.GetDatabase().KeyExpireAsync(Errados(conta), TimeSpan.FromHours(1));
        var blocked = await SenhaAsync(conta);
        var before = await EventosAsync(conta);
        AssertBloqueado(await VerificarAsync(blocked, CodigoErrado(aparelho.Secret)));
        AssertBloqueado(await VerificarAsync(blocked, Codigo(aparelho.Secret)));
        Assert.Equal(100, await ErradosAsync(conta));
        await AssertPrazoAsync(Errados(conta)!, TimeSpan.FromHours(1));
        Assert.Equal(before, await EventosAsync(conta));
        Assert.Equal("1", await SessoesAsync(conta));

        // Vencido o prazo, o mesmo código entra.
        await _redis.GetDatabase().KeyDeleteAsync(Errados(conta));
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(blocked, Codigo(aparelho.Secret))).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task Codigos_em_paralelo_perto_do_teto_nao_passam_dele()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        await _redis.GetDatabase().StringSetAsync(Errados(conta), 97, TimeSpan.FromHours(24));
        var tokens = new List<string>();
        for (var i = 0; i < 12; i++)
            tokens.Add(await SenhaAsync(conta));

        // Todos param na trava da conta: quem lesse a contagem antes dela leria 97.
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"UPDATE user_account SET updated_at = now() WHERE id = '{conta.Id}'", conn, tx))
            await cmd.ExecuteNonQueryAsync();
        var requests = tokens.Select(t => VerificarAsync(t, CodigoErrado(aparelho.Secret))).ToArray();
        while (requests.All(r => !r.IsCompleted) && await SqlAsync("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock'") != "12")
            await Task.Delay(20);
        Assert.DoesNotContain(requests, r => r.IsCompleted);
        await tx.CommitAsync();
        var results = await Task.WhenAll(requests);

        Assert.Equal(3, results.Count(r => r.Status == HttpStatusCode.Unauthorized));
        Assert.All(results.Where(r => r.Status != HttpStatusCode.Unauthorized), AssertBloqueado);
        Assert.Equal(100, await ErradosAsync(conta));
        Assert.Equal("1:ACTIVE", await FalhasAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Codigo_de_recuperacao_vale_no_bloqueio_e_so_o_certo_zera()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        await _redis.GetDatabase().StringSetAsync(Errados(conta), 100, TimeSpan.FromHours(1));

        // O errado conta para a trava da conta, mas não estica o bloqueio.
        var token = await SenhaAsync(conta);
        for (var i = 0; i < 5; i++)
            AssertRecusado(await VerificarAsync(token, "AAAA-AAAA-AAAA-AAAA"));
        Assert.Equal("1:ACTIVE", await FalhasAsync(conta));
        Assert.Equal(105, await ErradosAsync(conta));
        await AssertPrazoAsync(Errados(conta)!, TimeSpan.FromHours(1));
        AssertBloqueado(await VerificarAsync(await SenhaAsync(conta), Codigo(aparelho.Secret)));

        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(await SenhaAsync(conta), aparelho.Codes[0])).Status);
        Assert.False(await _redis.GetDatabase().KeyExistsAsync(Errados(conta)));
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(await SenhaAsync(conta), Codigo(aparelho.Secret))).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task Teto_vale_no_cadastro_do_login_e_o_confirm_certo_zera()
    {
        var conta = await CriarAsync();
        var (token, secret) = await CadastrarAsync(conta);
        await _redis.GetDatabase().StringSetAsync(Errados(conta), 100, TimeSpan.FromHours(1));
        AssertBloqueado(await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) }));
        Assert.Equal("0", await SessoesAsync(conta));

        await _redis.GetDatabase().StringSetAsync(Errados(conta), 99, TimeSpan.FromHours(1));
        Assert.Equal(HttpStatusCode.OK, (await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) })).Status);
        Assert.False(await _redis.GetDatabase().KeyExistsAsync(Errados(conta)));
    }

    // ---- AC-006.4 ----

    [Fact(Timeout = 60000)]
    public async Task AC_006_4_codigo_de_recuperacao_funciona_uma_vez()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();

        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(await SenhaAsync(conta), aparelho.Codes[0])).Status);
        Assert.EndsWith("LOGIN_SUCCESS{\"second_factor\": \"recovery_code\"}", await EventosAsync(conta));
        AssertRecusado(await VerificarAsync(await SenhaAsync(conta), aparelho.Codes[0]));

        // Digitado com espaço no lugar do hífen e nas pontas, e em minúsculas, também serve.
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(await SenhaAsync(conta), $" {aparelho.Codes[1].Replace("-", " ").ToLowerInvariant()} ")).Status);
        Assert.Equal("2", await SqlAsync($"SELECT count(*) FROM recovery_code WHERE user_id = '{conta.Id}' AND used_at IS NOT NULL"));

        // O de outra conta não serve.
        var (outra, _) = await ComSegundoFatorAsync();
        AssertRecusado(await VerificarAsync(await SenhaAsync(outra), aparelho.Codes[2]));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_006_4_mesmo_codigo_de_recuperacao_em_paralelo_so_um_entra()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var tokens = new List<string>();
        for (var i = 0; i < 6; i++)
            tokens.Add(await SenhaAsync(conta));

        var results = await Task.WhenAll(tokens.Select(t => VerificarAsync(t, aparelho.Codes[0])));
        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        Assert.Equal("2", await SessoesAsync(conta));
    }

    // ---- mfa_token ----

    [Fact(Timeout = 60000)]
    public async Task Token_de_verificacao_nao_serve_no_cadastro_nem_o_contrario()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var verify = await SenhaAsync(conta);
        AssertRecusado(await MfaAsync("enroll", new { mfa_token = verify }));
        AssertRecusado(await MfaAsync("confirm", new { mfa_token = verify, code = Codigo(aparelho.Secret) }));

        var (enroll, secret) = await CadastrarAsync(await CriarAsync());
        AssertRecusado(await VerificarAsync(enroll, Codigo(secret)));

        // Nenhuma das recusas gastou o token.
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(verify, Codigo(aparelho.Secret))).Status);
        Assert.Equal(HttpStatusCode.OK, (await MfaAsync("confirm", new { mfa_token = enroll, code = Codigo(secret) })).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task Cadastro_aberto_antes_nao_troca_o_segundo_fator_ja_ativo()
    {
        var conta = await CriarAsync();
        var (attacker, attackerSecret) = await CadastrarAsync(conta);
        var (token, secret) = await CadastrarAsync(conta);
        Assert.Equal(HttpStatusCode.OK, (await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) })).Status);

        AssertRecusado(await MfaAsync("enroll", new { mfa_token = attacker }));
        AssertRecusado(await MfaAsync("confirm", new { mfa_token = attacker, code = Codigo(attackerSecret) }));
        Assert.Equal("10", await SqlAsync($"SELECT count(*) FROM recovery_code WHERE user_id = '{conta.Id}'"));
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(await SenhaAsync(conta), Codigo(secret, 1))).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task Cadastros_simultaneos_so_um_ativa()
    {
        var conta = await CriarAsync();
        var pending = new List<(string Token, byte[] Secret)>();
        for (var i = 0; i < 4; i++)
            pending.Add(await CadastrarAsync(conta));

        var results = await Task.WhenAll(pending.Select(p => MfaAsync("confirm", new { mfa_token = p.Token, code = Codigo(p.Secret) })));
        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        Assert.Equal("10", await SqlAsync($"SELECT count(*) FROM recovery_code WHERE user_id = '{conta.Id}'"));
        Assert.Equal("1", await SessoesAsync(conta));
    }

    [Fact(Timeout = 60000)]
    public async Task Token_gasto_vencido_ou_desconhecido_da_a_mesma_recusa()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var spent = await SenhaAsync(conta);
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(spent, Codigo(aparelho.Secret))).Status);
        AssertRecusado(await VerificarAsync(spent, Codigo(aparelho.Secret, 1)));

        var expired = await SenhaAsync(conta);
        await AssertPrazoAsync($"mfa:token:{Hash(expired)}", TimeSpan.FromMinutes(5));
        await _redis.GetDatabase().KeyExpireAsync($"mfa:token:{Hash(expired)}", TimeSpan.Zero);

        AssertRecusado(await VerificarAsync(expired, Codigo(aparelho.Secret, 1)));
        AssertRecusado(await VerificarAsync("desconhecido", Codigo(aparelho.Secret, 1)));
        AssertRecusado(await MfaAsync("enroll", new { mfa_token = "desconhecido" }));
        AssertRecusado(await MfaAsync("confirm", new { mfa_token = "desconhecido", code = "123456" }));
    }

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private async Task AssertPrazoAsync(string key, TimeSpan ttl) =>
        Assert.InRange((await _redis.GetDatabase().KeyTimeToLiveAsync(key))!.Value, ttl - TimeSpan.FromMinutes(1), ttl);

    private string?[] Chaves() => _redis.GetServer(_redis.GetEndPoints()[0]).Keys(pattern: "mfa:*").Select(k => (string?)k).ToArray();

    // ---- estado relido na hora ----

    public static TheoryData<string, string> Mudancas()
    {
        var data = new TheoryData<string, string>();
        foreach (var route in new[] { "confirm", "verify" })
        {
            data.Add(route, "status = 'SUSPENDED'");
            data.Add(route, "status = 'DELETED', deleted_at = now(), status_before_delete = 'ACTIVE'");
            data.Add(route, "status = 'LOCKED', failed_login_attempts = 5, locked_until = '2100-01-01Z'");
            data.Add(route, "password_hash = password_hash || 'x'");
            data.Add(route, "must_change_password = true, temporary_password_expires_at = '2100-01-01Z'");
        }

        return data;
    }

    /// <summary>A mudança está gravada mas não confirmada quando o segundo passo chega: ele espera a trava e relê.</summary>
    [Theory(Timeout = 60000)]
    [MemberData(nameof(Mudancas))]
    public async Task Conta_que_mudou_depois_da_senha_nao_recebe_sessao(string route, string change)
    {
        Conta conta;
        string token;
        byte[] secret;
        if (route == "verify")
        {
            (conta, var aparelho) = await ComSegundoFatorAsync();
            (token, secret) = (await SenhaAsync(conta), aparelho.Secret);
        }
        else
        {
            conta = await CriarAsync();
            (token, secret) = await CadastrarAsync(conta);
        }

        var before = (await SessoesAsync(conta), await SqlAsync($"SELECT mfa_enabled_at::text FROM user_account WHERE id = '{conta.Id}'"));

        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"UPDATE user_account SET {change} WHERE id = '{conta.Id}'", conn, tx))
            await cmd.ExecuteNonQueryAsync();

        var pending = MfaAsync(route, new { mfa_token = token, code = Codigo(secret) });
        while (!pending.IsCompleted && await SqlAsync("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock'") == "0")
            await Task.Delay(20);
        Assert.False(pending.IsCompleted);
        await tx.CommitAsync();

        AssertRecusado(await pending);
        Assert.Equal(before, (await SessoesAsync(conta), await SqlAsync($"SELECT mfa_enabled_at::text FROM user_account WHERE id = '{conta.Id}'")));
    }

    // ---- ordem no login ----

    [Fact(Timeout = 60000)]
    public async Task Troca_de_senha_pendente_vem_antes_do_segundo_fator()
    {
        var (conta, _) = await ComSegundoFatorAsync();
        foreach (var id in new[] { conta, await CriarAsync() })
        {
            await SqlAsync($"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = '2100-01-01Z' WHERE id = '{id.Id}'");
            var login = await LoginAsync(id);
            Assert.Equal((HttpStatusCode.Forbidden, "ERR-AUTH-011"), (login.Status, login.Code));
        }
    }

    [Fact(Timeout = 60000)]
    public async Task Senha_errada_conta_inexistente_e_travada_respondem_como_antes()
    {
        var (conta, _) = await ComSegundoFatorAsync();
        var wrong = await LoginAsync(conta, "PasswordErrada123!");
        var unknown = await LoginAsync(new Conta(Guid.Empty, "ninguem@example.test"));
        await SqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '2100-01-01Z' WHERE id = '{conta.Id}'");
        var locked = await LoginAsync(conta);

        foreach (var login in new[] { wrong, unknown, locked })
            Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-001"), (login.Status, login.Code));
    }

    // ---- rotas ----

    [Theory(Timeout = 60000)]
    [InlineData("enroll", """{}""")]
    [InlineData("enroll", """{"mfa_token":"a","code":"123456"}""")]
    [InlineData("enroll", """{"mfa_token":1}""")]
    [InlineData("confirm", """{"mfa_token":"a"}""")]
    [InlineData("confirm", """{"mfa_token":"a","code":123456}""")]
    [InlineData("verify", """{"mfa_token":"a","code":null}""")]
    [InlineData("verify", """{"mfa_token":"a","mfa_token":"b","code":"1"}""")]
    [InlineData("verify", """{"mfa_token":"\ud800","code":"1"}""")]
    [InlineData("verify", """[]""")]
    public async Task Corpo_fora_do_contrato_da_400(string route, string json)
    {
        var response = await LerAsync(await _client.PostAsync($"/api/v1/auth/mfa/{route}", new StringContent(json, Encoding.UTF8, "application/json")));
        Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001"), (response.Status, response.Code));
        Assert.True(response.Cache?.NoStore);
    }

    private static object Corpo(string route, string token = "x", string code = "123456") =>
        route == "enroll" ? new { mfa_token = token } : new { mfa_token = token, code };

    private static void AssertProblema(Resposta resposta, HttpStatusCode status, string code, string title)
    {
        Assert.Equal((status, code), (resposta.Status, resposta.Code));
        Assert.Equal(["type", "title", "status", "code", "detail", "correlation_id"], resposta.Keys);
        Assert.Equal(title, resposta.Get("title"));
        Assert.True(resposta.Cache?.NoStore);
    }

    [Theory(Timeout = 60000)]
    [InlineData("enroll")]
    [InlineData("confirm")]
    [InlineData("verify")]
    public async Task Acima_da_cota_por_IP_responde_429_sem_gastar_o_token(string route)
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var ip = SegundoFator.NovoIp();
        for (var i = 0; i < 20; i++)
            AssertRecusado(await MfaAsync(route, Corpo(route), ip));

        // Uma cota para as três rotas; acima dela nem o token certo passa.
        var token = await SenhaAsync(conta);
        foreach (var other in new[] { "enroll", "confirm", "verify" })
            AssertProblema(await MfaAsync(other, Corpo(other, token, Codigo(aparelho.Secret)), ip), HttpStatusCode.TooManyRequests, "ERR-REQ-005", "Limite de pedidos excedido");
        await AssertPrazoAsync($"mfa:rl:ip:{LoginThrottle.Origin(ip)}", TimeSpan.FromMinutes(15));

        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(token, Codigo(aparelho.Secret))).Status);
    }

    [Theory(Timeout = 60000)]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:ffff:ffff:ffff:ffff:ffff", "2001:db8:2:2::1")]
    [InlineData("::ffff:192.0.2.77", "192.0.2.77", "::ffff:192.0.2.78")]
    public async Task Cota_vale_para_a_origem_inteira_e_nao_para_o_endereco(string first, string second, string other)
    {
        for (var i = 0; i < 20; i++)
            AssertRecusado(await MfaAsync("verify", Corpo("verify"), i % 2 == 0 ? first : second));

        foreach (var ip in new[] { first, second })
            Assert.Equal((HttpStatusCode.TooManyRequests, "ERR-REQ-005"), await StatusECodigoAsync(ip));
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-012"), await StatusECodigoAsync(other));

        async Task<(HttpStatusCode, string?)> StatusECodigoAsync(string ip)
        {
            var resposta = await MfaAsync("verify", Corpo("verify"), ip);
            return (resposta.Status, resposta.Code);
        }
    }

    [Fact(Timeout = 60000)]
    public async Task Cota_das_outras_rotas_de_codigo_esgotada_nao_barra_o_segundo_fator()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var ip = SegundoFator.NovoIp();
        for (var i = 0; i < 21; i++)
        {
            var invite = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/invite/accept")
            {
                Content = JsonContent.Create(new { email = "ninguem@example.test", code = "AAAA-AAAA", new_password = Password })
            };
            invite.Headers.Add("X-Forwarded-For", ip);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(invite)).StatusCode);
        }

        Assert.Equal("21", (string?)await _redis.GetDatabase().StringGetAsync($"pwreset:rl:confirm:ip:{LoginThrottle.Origin(ip)}")); // passou do limite de 20
        var body = new { mfa_token = await SenhaAsync(conta), code = Codigo(aparelho.Secret) };
        Assert.Equal(HttpStatusCode.OK, (await MfaAsync("verify", body, ip)).Status);
    }

    [Fact(Timeout = 60000)]
    public async Task Redis_fora_do_ar_responde_503_nas_tres_rotas()
    {
        await using var factory = _factory.WithWebHostBuilder(b =>
            b.UseSetting("REDIS_CONNECTION_STRING", "127.0.0.1:1,connectTimeout=300,syncTimeout=300,asyncTimeout=300"));
        var client = factory.CreateClient();
        foreach (var route in new[] { "enroll", "confirm", "verify" })
            AssertProblema(await LerAsync(await SegundoFator.PostAsync(client, route, Corpo(route))), HttpStatusCode.ServiceUnavailable, "ERR-SYS-002", "Dependência indisponível");
    }

    // ---- segredos ----

    [Fact(Timeout = 60000)]
    public async Task Segredo_nao_aparece_em_claro_no_banco()
    {
        var conta = await CriarAsync();
        var (token, secret) = await CadastrarAsync(conta);
        string[] forms = [Convert.ToHexStringLower(secret), Convert.ToBase64String(secret), Totp.ToBase32(secret), token];

        // Pendente: só no Redis, cifrado, e o token só como hash.
        var database = _redis.GetDatabase();
        var redis = string.Concat(Chaves().Select(k => k + (string?)database.StringGet(k)));
        Assert.Contains(conta.Id.ToString(), redis);
        Assert.All(forms, f => Assert.DoesNotContain(f, redis));

        var sessao = await MfaAsync("confirm", new { mfa_token = token, code = Codigo(secret) });
        var rows = await SqlAsync($"SELECT (SELECT u::text FROM user_account u WHERE id = '{conta.Id}') || (SELECT string_agg(r::text, ' ') FROM recovery_code r)");
        Assert.All(forms, f => Assert.DoesNotContain(f, rows));
        foreach (var code in sessao.Body.GetProperty("recovery_codes").EnumerateArray().Select(c => c.GetString()!))
        {
            Assert.DoesNotContain(code, rows);
            Assert.DoesNotContain(code.Replace("-", ""), rows);
        }

        Assert.Equal("10", await SqlAsync($"SELECT count(*) FROM recovery_code WHERE user_id = '{conta.Id}' AND code_hash ~ '^[0-9a-f]{{64}}$' AND used_at IS NULL"));
    }

    [Fact(Timeout = 60000)]
    public async Task Segredo_de_uma_conta_nao_serve_em_outra()
    {
        var (_, aparelho) = await ComSegundoFatorAsync();
        var (outra, _) = await ComSegundoFatorAsync();
        await SqlAsync($"UPDATE user_account SET totp_secret_enc = (SELECT totp_secret_enc FROM user_account WHERE id <> '{outra.Id}') WHERE id = '{outra.Id}'");

        var response = await VerificarAsync(await SenhaAsync(outra), Codigo(aparelho.Secret));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "ERR-SYS-002"), (response.Status, response.Code));
        Assert.Equal("1", await SessoesAsync(outra));
    }

    [Fact(Timeout = 60000)]
    public async Task Chave_trocada_da_503_e_o_log_aponta_a_cifra_sem_valores()
    {
        var (conta, aparelho) = await ComSegundoFatorAsync();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using var factory = _factory.WithWebHostBuilder(b => b.UseSetting(AesGcmSecretProtector.KeyVariable, key));
        var token = await SenhaAsync(conta);
        _logs.Entries.Clear();

        var response = await LerAsync(await SegundoFator.PostAsync(factory.CreateClient(), "verify", new { mfa_token = token, code = Codigo(aparelho.Secret) }));

        AssertProblema(response, HttpStatusCode.ServiceUnavailable, "ERR-SYS-002", "Dependência indisponível");
        var log = string.Join('\n', _logs.Entries);
        Assert.Contains("Segundo fator: falha ao decifrar", log);
        Assert.Contains(AesGcmSecretProtector.KeyVariable, log);
        var stored = await SqlAsync($"SELECT encode(totp_secret_enc, 'base64') FROM user_account WHERE id = '{conta.Id}'");
        foreach (var value in new[] { key, Environment.GetEnvironmentVariable(AesGcmSecretProtector.KeyVariable)!, token, stored, Totp.ToBase32(aparelho.Secret) })
            Assert.DoesNotContain(value, log + response.Text);
        Assert.DoesNotMatch($@"\b{Codigo(aparelho.Secret)}\b", log);
    }

    [Fact(Timeout = 60000)]
    public async Task Log_auditoria_e_erro_nao_levam_segredo_codigo_nem_token()
    {
        var conta = await CriarAsync();
        var (enroll, secret) = await CadastrarAsync(conta);
        var confirmCode = Codigo(secret);
        var wrong = CodigoErrado(secret);
        var refused = await MfaAsync("confirm", new { mfa_token = enroll, code = wrong });
        var sessao = await MfaAsync("confirm", new { mfa_token = enroll, code = confirmCode });
        var recovery = sessao.Body.GetProperty("recovery_codes")[0].GetString()!;
        var verify = await SenhaAsync(conta);
        Assert.Equal(HttpStatusCode.OK, (await VerificarAsync(verify, recovery)).Status);

        var text = string.Join('\n', _logs.Entries) + refused.Text + await EventosAsync(conta);
        Assert.Contains("LOGIN_FAILED", text);
        foreach (var value in new[] { Totp.ToBase32(secret), Convert.ToBase64String(secret), enroll, verify, recovery, recovery.Replace("-", "") })
            Assert.DoesNotContain(value, text);
        foreach (var code in new[] { wrong, confirmCode })
            Assert.DoesNotMatch($@"\b{code}\b", text);
    }

    // ---- ciclo de vida da conta ----

    [Fact(Timeout = 60000)]
    public async Task Anonimizar_apaga_o_segredo_e_os_codigos_e_a_exportacao_so_diz_se_ha()
    {
        var (admin, aparelhoAdmin) = await ComSegundoFatorAsync();
        var (conta, aparelho) = await ComSegundoFatorAsync(PlatformRole.NONE);
        _time.SetUtcNow(_time.GetUtcNow().AddMinutes(-4)); // o access token do administrador ainda vale
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", aparelhoAdmin.Sessao.Get("access_token"));

        var export = await LerAsync(await _client.GetAsync($"/api/v1/users/{conta.Id}/data-export"));
        Assert.True(export.Body.GetProperty("user").GetProperty("mfa_enabled").GetBoolean());
        Assert.DoesNotContain("secret", export.Text);
        Assert.DoesNotContain(await SqlAsync($"SELECT encode(totp_secret_enc, 'base64') FROM user_account WHERE id = '{conta.Id}'"), export.Text);
        Assert.DoesNotContain(await SqlAsync($"SELECT max(code_hash) FROM recovery_code WHERE user_id = '{conta.Id}'"), export.Text);
        Assert.DoesNotContain(aparelho.Codes[0], export.Text);

        var response = await _client.PostAsync($"/api/v1/users/{conta.Id}/anonymize", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("true", await SqlAsync(
            $"SELECT (totp_secret_enc IS NULL AND mfa_enabled_at IS NULL AND last_totp_step = 0)::text FROM user_account WHERE id = '{conta.Id}'"));
        Assert.Equal("0", await SqlAsync($"SELECT count(*) FROM recovery_code WHERE user_id = '{conta.Id}'"));
        Assert.Equal("10", await SqlAsync($"SELECT count(*) FROM recovery_code WHERE user_id = '{admin.Id}'"));
    }

    // ---- configuração ----

    [Theory(Timeout = 90000)]
    [InlineData("")]
    [InlineData("VALOR-QUE-NAO-PODE-APARECER")]
    public async Task Sem_chave_valida_o_servico_nao_sobe_e_cita_so_o_nome(string key)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{typeof(Program).Assembly.Location}\"")
        {
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        psi.Environment["DB_CONNECTION_STRING"] = fixture.GetConnectionString();
        psi.Environment["REDIS_CONNECTION_STRING"] = fixture.GetRedisConnectionString();
        psi.Environment[AesGcmSecretProtector.KeyVariable] = key;

        using var owned = OwnedProcess.Start(psi);
        var stdout = owned.Process.StandardOutput.ReadToEndAsync();
        var stderr = owned.Process.StandardError.ReadToEndAsync();
        Assert.True(owned.Process.WaitForExit(20000), "o serviço deveria encerrar na subida");
        Assert.Equal(1, owned.Process.ExitCode);
        var output = await stdout + await stderr;
        Assert.Contains(AesGcmSecretProtector.KeyVariable, output);
        Assert.DoesNotContain("VALOR-QUE-NAO-PODE-APARECER", output);
    }
}
