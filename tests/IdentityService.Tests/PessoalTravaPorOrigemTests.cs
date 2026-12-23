using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.UserCodes;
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

/// <summary>
/// T-012a (ADR-27 §2.5): a senha errada bloqueia a origem de onde veio, e só 50 falhas somadas travam a conta inteira. Tudo
/// pelas rotas, com o IP em <c>X-Forwarded-For</c>, que é de onde o serviço o lê.
/// </summary>
[Trait("Fase", "Pessoal")]
[Collection("SharedContainers")]
public class PessoalTravaPorOrigemTests(TestcontainersFixture fixture) : IAsyncLifetime
{
    private const string Password = "PasswordSegura123!";
    private const string NewPassword = "OutraSenha#2026";
    private const string WrongPassword = "SenhaErrada123!";
    private const string Email = "pessoa@example.test";
    private const string Atacante = "203.0.113.7";
    private const string Titular = "198.51.100.20";
    private static readonly TimeSpan Prazo = TimeSpan.FromMinutes(15);

    private readonly TestTimeProvider _time = new();
    private readonly CountingHasher _hasher = new();
    private readonly Avisos _avisos = new();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _adminId = Guid.NewGuid();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    /// <summary>Avisos do <see cref="LoginThrottle"/>.</summary>
    private sealed class Avisos : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(LoginThrottle).FullName ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue($"{logLevel}: {formatter(state, exception)}{exception}");
    }

    /// <summary>Hasher real que conta o trabalho feito; o gancho roda durante a conferência da senha.</summary>
    private sealed class CountingHasher : IPasswordHasher
    {
        private readonly PasswordHasher _inner = new();
        private int _verify, _dummy;
        public Action? OnVerify { get; set; }

        public (int Verify, int Dummy) Take() => (Interlocked.Exchange(ref _verify, 0), Interlocked.Exchange(ref _dummy, 0));
        public string HashPassword(string password) => _inner.HashPassword(password);

        public bool VerifyPassword(string password, string passwordHash)
        {
            Interlocked.Increment(ref _verify);
            OnVerify?.Invoke();
            return _inner.VerifyPassword(password, passwordHash);
        }

        public void VerifyPasswordDummy(string password)
        {
            Interlocked.Increment(ref _dummy);
            _inner.VerifyPasswordDummy(password);
        }
    }

    public async Task InitializeAsync()
    {
        await fixture.CleanDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.UseSetting(PasswordResetSettings.EnabledVariable, "true");
            builder.UseSetting(PasswordResetSettings.PortalUrlVariable, "https://portal.example.test");
            builder.UseSetting(PasswordResetSettings.ApiKeyVariable, "re_teste");
            builder.UseSetting(PasswordResetSettings.EmailFromVariable, "Remetente Teste <nao-responda@example.test>");
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01"));
                s.AddSingleton<TimeProvider>(_time);
                s.AddSingleton<IPasswordHasher>(_hasher);
                s.AddSingleton<IPasswordResetMailer>(new NoopPasswordResetMailer());
            });
            builder.ConfigureLogging(l => l.AddProvider(_avisos));
        });
        _client = _factory.CreateClient();

        var hash = _hasher.HashPassword(Password);
        var now = _time.GetUtcNow();
        await using var db = fixture.CreateDbContext();
        db.UserAccounts.AddRange(
            new UserAccount { Id = _userId, Email = Email, PasswordHash = hash, Name = "Pessoa Teste", CreatedAt = now, UpdatedAt = now },
            new UserAccount { Id = _adminId, Email = "admin@example.test", PasswordHash = hash, Name = "Admin Teste", PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    // ---- apoio ----

    private Task<HttpResponseMessage> SendAsync(string route, object? body, string? ip, string? bearer = null, HttpClient? client = null)
    {
        var parts = route.Split(' ');
        var request = new HttpRequestMessage(new HttpMethod(parts[0]), parts[1]);
        if (body != null) request.Content = JsonContent.Create(body);
        if (ip != null) request.Headers.Add("X-Forwarded-For", ip);
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return (client ?? _client).SendAsync(request);
    }

    private static async Task<string> ReadAsync(Task<HttpResponseMessage> call)
    {
        using var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        return $"{(int)response.StatusCode} {(response.IsSuccessStatusCode ? "" : JsonNode.Parse(text)!["code"])}".TrimEnd();
    }

    private Task<string> EntrarAsync(string? ip, string password = Password) =>
        ReadAsync(SendAsync("POST /api/v1/auth/login", new { email = Email, password }, ip));

    private Task<string> TrocarSenhaAsync(string ip, string current) =>
        ReadAsync(SendAsync("POST /api/v1/auth/change-password", new { email = Email, current_password = current, new_password = NewPassword }, ip));

    private async Task ErrarAsync(string? ip, int times = 1)
    {
        for (var i = 0; i < times; i++)
            Assert.Equal(Recusado, await EntrarAsync(ip, WrongPassword));
    }

    private const string Recusado = "401 ERR-AUTH-001";
    private const string Entrou = "200";

    private static string Ip(int n) => $"192.0.2.{n + 1}";

    private async Task<string> SqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
    }

    /// <summary>Soma da conta e status.</summary>
    private Task<string> ContaAsync() => SqlAsync($"SELECT failed_login_attempts || ':' || status FROM user_account WHERE id = '{_userId}'");

    private Task<string> EventosAsync(string filter) =>
        SqlAsync($"SELECT count(*) FROM auth_audit_log WHERE user_id = '{_userId}' AND {filter}");

    private Task<string> BloqueiosAsync() => EventosAsync("event_type = 'LOGIN_FAILED' AND metadata @> '{\"origin_blocked\": true}'");

    private string AdminToken() => _factory.Services.GetRequiredService<ITokenIssuer>()
        .Issue(new AccessTokenClaims(_adminId, fixture.OpenSession(_adminId), PlatformRole.PLATFORM_ADMIN)).AccessToken;

    // ---- por origem ----

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_cinco_falhas_bloqueiam_so_a_origem_e_o_titular_entra_de_outra()
    {
        await ErrarAsync(Atacante, 4);
        Assert.Equal("0", await BloqueiosAsync());
        await ErrarAsync(Atacante);

        Assert.Equal(Recusado, await EntrarAsync(Atacante)); // nem com a senha certa
        Assert.Equal("5:ACTIVE", await ContaAsync());
        Assert.Equal(Entrou, await EntrarAsync(Titular));

        // Um evento por bloqueio, e nenhum USER_LOCKED: a conta não travou.
        Assert.Equal("1", await BloqueiosAsync());
        Assert.Equal("6", await EventosAsync("event_type = 'LOGIN_FAILED'"));
        Assert.Equal("0", await EventosAsync("event_type = 'USER_LOCKED'"));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_tentativa_no_bloqueio_da_origem_nao_soma_nem_renova_o_prazo()
    {
        await ErrarAsync(Atacante, 5);
        _time.Advance(Prazo - TimeSpan.FromSeconds(1));
        await ErrarAsync(Atacante, 6);
        Assert.Equal(Recusado, await EntrarAsync(Atacante));
        Assert.Equal("5:ACTIVE", await ContaAsync());

        _time.Advance(TimeSpan.FromSeconds(1));
        await ErrarAsync(Atacante, 4); // contagem nova: as de antes já saíram da janela
        Assert.Equal("1", await BloqueiosAsync());
        Assert.Equal(Entrou, await EntrarAsync(Atacante));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_a_janela_da_origem_sao_os_ultimos_15_minutos()
    {
        await ErrarAsync(Atacante);
        _time.Advance(TimeSpan.FromMinutes(14));
        await ErrarAsync(Atacante, 3);
        _time.Advance(TimeSpan.FromMinutes(1)); // a primeira saiu da janela
        await ErrarAsync(Atacante);
        Assert.Equal("4:ACTIVE", await ContaAsync());
        Assert.Equal("0", await BloqueiosAsync());

        // Quinta falha em 2 minutos: a janela não recomeça do zero no meio do ataque.
        _time.Advance(TimeSpan.FromMinutes(1));
        await ErrarAsync(Atacante);
        Assert.Equal("1", await BloqueiosAsync());
        Assert.Equal(Recusado, await EntrarAsync(Atacante));
    }

    [Theory(Timeout = 60000)]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:ffff:ffff:ffff:ffff:ffff", true)]
    [InlineData("2001:db8:1:2::1", "2001:db8:2:2::1", false)]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7", true)]
    [InlineData("::ffff:203.0.113.7", "::ffff:203.0.113.8", false)]
    [InlineData(null, "nao-e-ip", true)]
    [InlineData(null, "0.0.0.0", true)]
    [InlineData(null, "::", true)]
    [InlineData(null, "203.0.113.7", false)]
    public async Task AC_002_8_origem_e_o_ipv4_ou_o_prefixo_48_e_sem_ip_e_uma_so(string? first, string second, bool same)
    {
        await ErrarAsync(first, 5);
        Assert.Equal(same ? Recusado : Entrou, await EntrarAsync(second));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_login_e_change_password_somam_na_mesma_origem_e_o_bloqueio_vale_nos_dois()
    {
        await SqlAsync($"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = '{_time.GetUtcNow().AddHours(72):O}' WHERE id = '{_userId}'");
        await ErrarAsync(Atacante, 3);
        for (var i = 0; i < 2; i++)
            Assert.Equal(Recusado, await TrocarSenhaAsync(Atacante, WrongPassword));

        Assert.Equal("1", await BloqueiosAsync());
        Assert.Equal(Recusado, await TrocarSenhaAsync(Atacante, Password));
        Assert.Equal(Recusado, await EntrarAsync(Atacante));
        Assert.Equal("5:ACTIVE", await ContaAsync());

        Assert.Equal("403 ERR-AUTH-011", await EntrarAsync(Titular));
        Assert.Equal("204", await TrocarSenhaAsync(Titular, Password));
        Assert.Equal(Recusado, await EntrarAsync(Atacante, NewPassword)); // trocar a temporária é entrar: não solta outra origem
        Assert.Equal(Entrou, await EntrarAsync(Titular, NewPassword));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_sessao_aberta_segue_na_origem_bloqueada()
    {
        using var login = await SendAsync("POST /api/v1/auth/login", new { email = Email, password = Password }, Atacante);
        var session = JsonNode.Parse(await login.Content.ReadAsStringAsync())!;
        await ErrarAsync(Atacante, 5);

        Assert.Equal(Entrou, await ReadAsync(SendAsync("GET /api/v1/auth/me/projects", null, Atacante, (string)session["access_token"]!)));
        Assert.Equal(Entrou, await ReadAsync(SendAsync("POST /api/v1/auth/refresh", new { refresh_token = (string)session["refresh_token"]! }, Atacante)));
    }

    // ---- resposta ----

    [Fact(Timeout = 60000)]
    public async Task AC_002_4_origem_bloqueada_responde_como_conta_travada_em_corpo_e_trabalho()
    {
        async Task<string> AssinaturaAsync(string email, string password)
        {
            _hasher.Take();
            using var response = await SendAsync("POST /api/v1/auth/login", new { email, password }, Atacante);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            foreach (var key in body.Select(p => p.Key).Where(k => k.Contains("correlation") || k.StartsWith("trace")).ToList())
                body.Remove(key);
            var headers = string.Join(",", response.Headers.Concat(response.Content.Headers).Select(h => h.Key).Order());
            return $"{(int)response.StatusCode} {body.ToJsonString()} {headers} {_hasher.Take()}";
        }

        await ErrarAsync(Atacante, 5);
        var blocked = await AssinaturaAsync(Email, Password);
        Assert.Contains("(0, 1)", blocked); // só a conferência fictícia
        Assert.Equal(blocked, await AssinaturaAsync(Email, WrongPassword));
        Assert.Equal(blocked, await AssinaturaAsync("ninguem@example.test", Password));

        await SqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 50, locked_until = '{_time.GetUtcNow().AddMinutes(15):O}' WHERE id = '{_userId}'");
        Assert.Equal(await AssinaturaAsync(Email, Password), blocked);
    }

    // ---- conta inteira ----

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_cinquenta_falhas_de_varias_origens_travam_a_conta_por_15_minutos()
    {
        for (var i = 0; i < 9; i++)
            await ErrarAsync(Ip(i), 5);
        await ErrarAsync(Ip(9), 4);
        Assert.Equal("49:ACTIVE", await ContaAsync());
        await ErrarAsync(Ip(9));

        Assert.Equal("50:LOCKED", await ContaAsync());
        Assert.Equal("1", await EventosAsync("event_type = 'USER_LOCKED' AND metadata = '{}'"));
        Assert.Equal("10", await BloqueiosAsync()); // a 50.ª também foi a 5.ª da origem dela
        Assert.Equal(Recusado, await EntrarAsync(Titular));

        _time.Advance(Prazo - TimeSpan.FromSeconds(1));
        Assert.Equal(Recusado, await EntrarAsync(Titular));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(Entrou, await EntrarAsync(Titular));
        Assert.Equal("0:ACTIVE", await ContaAsync());
        Assert.Equal(Entrou, await EntrarAsync(Ip(9)));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_uma_origem_so_nunca_trava_a_conta()
    {
        for (var ciclo = 0; ciclo < 11; ciclo++)
        {
            await ErrarAsync(Atacante, 6);
            Assert.Equal("5:ACTIVE", await ContaAsync());
            Assert.Equal(Entrou, await EntrarAsync(Titular));
            _time.Advance(Prazo);
        }

        Assert.Equal("11", await BloqueiosAsync());
        Assert.Equal("0", await EventosAsync("event_type = 'USER_LOCKED'"));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_a_janela_da_soma_sao_os_ultimos_15_minutos()
    {
        await ErrarAsync(Ip(0), 5);
        _time.Advance(TimeSpan.FromMinutes(1));
        for (var i = 1; i < 9; i++)
            await ErrarAsync(Ip(i), 5);
        await ErrarAsync(Ip(9), 4);
        _time.Advance(TimeSpan.FromMinutes(14)); // as 5 primeiras saíram

        await ErrarAsync(Ip(10));
        Assert.Equal("45:ACTIVE", await ContaAsync());
    }

    // ---- zerar ----

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_entrar_zera_a_origem_e_a_soma_mas_nao_o_que_e_de_outra_origem()
    {
        for (var i = 0; i < 9; i++)
            await ErrarAsync(Ip(i), 5);
        await ErrarAsync(Titular, 4);
        Assert.Equal("49:ACTIVE", await ContaAsync());

        Assert.Equal(Entrou, await EntrarAsync(Titular));
        Assert.Equal("0:ACTIVE", await ContaAsync());
        for (var i = 0; i < 9; i++)
            Assert.Equal(Recusado, await EntrarAsync(Ip(i)));

        await ErrarAsync(Titular, 4); // a da origem recomeçou, e a soma também
        Assert.Equal("4:ACTIVE", await ContaAsync());
        Assert.Equal(Entrou, await EntrarAsync(Titular));

        // Quatro falhas de outra origem continuam contando depois do acerto do titular.
        await ErrarAsync(Atacante, 4);
        Assert.Equal(Entrou, await EntrarAsync(Titular));
        await ErrarAsync(Atacante);
        Assert.Equal(Recusado, await EntrarAsync(Atacante));
    }

    [Theory(Timeout = 60000)]
    [InlineData("destravar")]
    [InlineData("reativar")]
    [InlineData("redefinir")]
    [InlineData("convite")]
    [InlineData("senha temporaria")]
    public async Task AC_002_8_zerar_tudo_solta_todas_as_origens(string how)
    {
        var password = how is "destravar" or "reativar" ? Password : NewPassword;
        if (how is "convite" or "senha temporaria")
            await SqlAsync($"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = '{_time.GetUtcNow().AddHours(72):O}' WHERE id = '{_userId}'");
        await ErrarAsync(Atacante, 5);
        await ErrarAsync(Ip(0), 5);
        await ErrarAsync(Ip(1), 4);

        password = await ZerarAsync(how, password);

        Assert.Equal("0:ACTIVE", await ContaAsync());
        await AssertSemRastroAsync();
        await ErrarAsync(Ip(1)); // seria a 5.ª
        var expected = how == "senha temporaria" ? "403 ERR-AUTH-011" : Entrou;
        foreach (var ip in new[] { Ip(1), Ip(0), Atacante })
            Assert.Equal(expected, await EntrarAsync(ip, password));
    }

    private async Task<string> ZerarAsync(string how, string password)
    {
        var user = $"/api/v1/users/{_userId:D}";
        var hash = await SqlAsync($"SELECT password_hash FROM user_account WHERE id = '{_userId}'");
        var code = PasswordResetCode.Generate();
        var body = new { email = Email, code = PasswordResetCode.Format(code), new_password = password };
        switch (how)
        {
            case "destravar":
                using (var response = await SendAsync($"POST {user}/unlock", null, Titular, AdminToken()))
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
                    Assert.Equal((0, "ACTIVE", null), ((int)json["failed_login_attempts"]!, (string)json["status"]!, json["locked_until"]));
                }

                Assert.Equal("1", await EventosAsync("event_type = 'USER_UNLOCKED'"));
                return password;
            case "reativar":
                Assert.Equal(Entrou, await ReadAsync(SendAsync($"PATCH {user}/status", new { status = "ACTIVE", reason = "motivo do teste" }, Titular, AdminToken())));
                return password;
            case "redefinir":
                await _factory.Services.GetRequiredService<IPasswordResetCodeStore>().StoreAsync(
                    _userId, new PasswordResetCodes(new PasswordHasher()).Protect(code, hash), TimeSpan.FromMinutes(30));
                Assert.Equal("204", await ReadAsync(SendAsync("POST /api/v1/auth/password-reset/confirm", body, SegundoFator.NovoIp())));
                return password;
            case "convite":
                await _factory.Services.GetRequiredService<IUserCodeStore>().StoreAsync(
                    UserCodeFamily.Invite, _userId, StoredUserCode.Create(new PasswordHasher().HashPassword(code), PasswordResetCode.Fingerprint(hash)), TimeSpan.FromMinutes(30));
                Assert.Equal("204", await ReadAsync(SendAsync("POST /api/v1/auth/invite/accept", body, SegundoFator.NovoIp())));
                return password;
            default:
                using (var response = await SendAsync($"POST {user}/temporary-password", new { }, Titular, AdminToken()))
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    return (string)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["temporary_password"]!;
                }
        }
    }

    /// <summary>Nenhum IP de quem errou na linha da conta nem no Redis. A auditoria tem regra própria.</summary>
    private async Task AssertSemRastroAsync()
    {
        var redis = _factory.Services.GetRequiredService<IConnectionMultiplexer>();
        var keys = redis.GetServer(redis.GetEndPoints()[0]).Keys(pattern: $"*{_userId:D}*").Select(k => k.ToString()).ToArray();
        var row = await SqlAsync($"SELECT to_jsonb(u)::text FROM user_account u WHERE id = '{_userId}'");
        foreach (var ip in new[] { Atacante, Ip(0), Ip(1) })
        {
            Assert.DoesNotContain(ip, row);
            Assert.DoesNotContain(keys, k => k.Contains(ip));
        }
    }

    [Theory(Timeout = 60000)]
    [InlineData("DELETE", "")]
    [InlineData("POST", "/anonymize")]
    public async Task AC_002_8_excluir_e_anonimizar_nao_deixam_contagem_nem_ip(string method, string suffix)
    {
        await ErrarAsync(Atacante, 5);
        await ErrarAsync(Ip(0), 2);
        Assert.Contains(Atacante, await SqlAsync($"SELECT to_jsonb(u)::text FROM user_account u WHERE id = '{_userId}'"));

        Assert.Equal("204", await ReadAsync(SendAsync($"{method} /api/v1/users/{_userId:D}{suffix}", null, Titular, AdminToken())));

        await AssertSemRastroAsync();
        await ErrarAsync(Atacante); // a conta excluída segue como inexistente, sem contar
        Assert.Equal("0:DELETED", await ContaAsync());
        await AssertSemRastroAsync();
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_destravar_audita_quando_so_ha_origem_bloqueada()
    {
        await ErrarAsync(Atacante, 5);
        Assert.Equal(Entrou, await EntrarAsync(Titular)); // a soma voltou a zero, o bloqueio não
        Assert.Equal("0:ACTIVE", await ContaAsync());

        Assert.Equal(Entrou, await ReadAsync(SendAsync($"POST /api/v1/users/{_userId:D}/unlock", null, Titular, AdminToken())));
        Assert.Equal("1", await EventosAsync("event_type = 'USER_UNLOCKED'"));
        Assert.Equal(Entrou, await EntrarAsync(Atacante));
    }

    // ---- conta suspensa (T-014d) ----

    private const string Suspensa = "403 ERR-AUTH-004";

    private Task SuspenderAsync() => SqlAsync($"UPDATE user_account SET status = 'SUSPENDED' WHERE id = '{_userId}'");

    [Fact(Timeout = 60000)]
    public async Task T014d_conta_suspensa_conta_a_falha_e_bloqueia_a_origem_sem_mudar_de_estado()
    {
        await SuspenderAsync();
        await ErrarAsync(Atacante, 4);
        Assert.Equal(Suspensa, await EntrarAsync(Atacante)); // dentro do limite, e a senha certa não zera a contagem
        Assert.Equal("4:SUSPENDED", await ContaAsync());
        await ErrarAsync(Atacante);

        _hasher.Take();
        Assert.Equal(Recusado, await EntrarAsync(Atacante)); // nem com a senha certa
        Assert.Equal((0, 1), _hasher.Take()); // só a conferência fictícia
        Assert.Equal("5:SUSPENDED", await ContaAsync());
        Assert.Equal("1", await BloqueiosAsync());
        Assert.Equal(Suspensa, await EntrarAsync(Titular));

        _time.Advance(Prazo);
        Assert.Equal(Suspensa, await EntrarAsync(Atacante));
        Assert.Equal("0", await EventosAsync("event_type = 'USER_LOCKED'"));
    }

    /// <summary>O dono precisa saber que alguém tem a senha, mesmo com a conta suspensa.</summary>
    [Fact(Timeout = 60000)]
    public async Task T014c_senha_certa_em_conta_suspensa_fica_na_auditoria_com_o_motivo_sem_contar_falha()
    {
        const string ComMotivo = "event_type = 'LOGIN_FAILED' AND metadata = '{\"reason\": \"account_suspended\"}'";
        await SuspenderAsync();
        await ErrarAsync(Atacante, 2);
        Assert.Equal("0", await EventosAsync(ComMotivo)); // a senha errada não leva o motivo

        var antes = await SqlAsync($"SELECT (u.login_failures, u.failed_login_attempts, u.updated_at)::text FROM user_account u WHERE id = '{_userId}'");
        Assert.Equal(Suspensa, await EntrarAsync(Atacante));
        Assert.Equal(Suspensa, await TrocarSenhaAsync(Titular, Password));
        Assert.Equal(antes, await SqlAsync($"SELECT (u.login_failures, u.failed_login_attempts, u.updated_at)::text FROM user_account u WHERE id = '{_userId}'"));
        Assert.Equal("4", await EventosAsync("event_type = 'LOGIN_FAILED'"));
        Assert.Equal("1", await EventosAsync(ComMotivo + $" AND ip_address = '{Atacante}'"));
        Assert.Equal("1", await EventosAsync(ComMotivo + $" AND ip_address = '{Titular}'"));

        // O painel lê o motivo.
        using var lidos = await SendAsync($"GET /api/v1/users/{_userId:D}/audit-events?event_type=LOGIN_FAILED", null, Titular, AdminToken());
        var itens = JsonNode.Parse(await lidos.Content.ReadAsStringAsync())!["items"]!.AsArray();
        // Com o relógio parado, a ordem entre eles não é fixa.
        Assert.Equal([null, null, "account_suspended", "account_suspended"], itens.Select(i => (string?)i!["metadata"]!["reason"]).Order());
    }

    /// <summary>Quem tem a senha temporária de outra pessoa não pode parecer, na auditoria, quem errou a senha.</summary>
    [Theory(Timeout = 60000)]
    [InlineData(72, "403 ERR-AUTH-011", "temporary_password", "0:ACTIVE")] // zera a contagem, como ao entrar
    [InlineData(-1, Recusado, "temporary_password_expired", "2:ACTIVE")]
    public async Task Senha_temporaria_certa_fica_na_auditoria_com_o_motivo_sem_mudar_a_resposta(int horas, string resposta, string motivo, string conta)
    {
        var comMotivo = $"event_type = 'LOGIN_FAILED' AND metadata = '{{\"reason\": \"{motivo}\"}}'";
        await SqlAsync($"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = '{_time.GetUtcNow().AddHours(horas):O}' WHERE id = '{_userId}'");
        await ErrarAsync(Atacante, 2);
        Assert.Equal("0", await EventosAsync("event_type = 'LOGIN_FAILED' AND metadata ? 'reason'"));

        Assert.Equal(resposta, await EntrarAsync(Titular));

        Assert.Equal("1", await EventosAsync(comMotivo + $" AND ip_address = '{Titular}'"));
        Assert.Equal("3", await EventosAsync("event_type = 'LOGIN_FAILED'"));
        Assert.Equal(conta, await ContaAsync());
    }

    [Fact(Timeout = 60000)]
    public async Task T014d_teto_da_conta_suspensa_recusa_todas_as_origens_por_15_minutos_sem_travar_nem_reativar()
    {
        await SuspenderAsync();
        for (var i = 0; i < 9; i++)
            await ErrarAsync(Ip(i), 5);
        _time.Advance(TimeSpan.FromMinutes(10)); // o prazo é da 50.ª falha, não das primeiras
        await ErrarAsync(Ip(9), 4);
        Assert.Equal(Suspensa, await EntrarAsync(Titular));
        await ErrarAsync(Ip(9));

        Assert.Equal("50:SUSPENDED", await ContaAsync());
        Assert.Equal("", await SqlAsync($"SELECT locked_until FROM user_account WHERE id = '{_userId}'"));
        Assert.Equal("0", await EventosAsync("event_type = 'USER_LOCKED'"));
        Assert.Equal("50", await EventosAsync("event_type = 'LOGIN_FAILED' AND NOT metadata ? 'reason'")); // fora a senha certa do titular

        _hasher.Take();
        Assert.Equal(Recusado, await EntrarAsync(Titular));
        Assert.Equal((0, 1), _hasher.Take());
        _time.Advance(Prazo - TimeSpan.FromSeconds(1));
        await ErrarAsync(Ip(20)); // não soma nem renova o prazo
        Assert.Equal(Recusado, await EntrarAsync(Titular));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(Suspensa, await EntrarAsync(Titular));
        await ErrarAsync(Ip(20));
        Assert.Equal("1:SUSPENDED", await ContaAsync()); // a contagem recomeçou, como na conta travada
    }

    [Fact(Timeout = 60000)]
    public async Task T014d_conta_suspensa_login_e_change_password_somam_na_mesma_origem()
    {
        await SuspenderAsync();
        await ErrarAsync(Atacante, 3);
        for (var i = 0; i < 2; i++)
            Assert.Equal(Recusado, await TrocarSenhaAsync(Atacante, WrongPassword));

        Assert.Equal("5:SUSPENDED", await ContaAsync());
        Assert.Equal(Recusado, await TrocarSenhaAsync(Atacante, Password));
        Assert.Equal(Recusado, await EntrarAsync(Atacante));
        Assert.Equal(Suspensa, await TrocarSenhaAsync(Titular, Password));
    }

    [Theory(Timeout = 60000)]
    [InlineData("destravar", "SUSPENDED")]
    [InlineData("reativar", "ACTIVE")]
    [InlineData("excluir e restaurar", "SUSPENDED")]
    public async Task T014d_gestao_da_conta_suspensa_no_teto_zera_a_contagem_e_so_reativar_a_devolve(string how, string status)
    {
        await SuspenderAsync();
        for (var i = 0; i < 10; i++)
            await ErrarAsync(Ip(i), 5);
        Assert.Equal(Recusado, await EntrarAsync(Titular));

        // Leitura: a suspensa no teto continua SUSPENDED, e as falhas aparecem na auditoria e na exportação.
        var user = $"/api/v1/users/{_userId:D}";
        using (var list = await SendAsync("GET /api/v1/users?q=pessoa", null, Titular, AdminToken()))
            Assert.Equal("SUSPENDED", (string)JsonNode.Parse(await list.Content.ReadAsStringAsync())!["items"]![0]!["status"]!);
        using (var export = await SendAsync($"GET {user}/data-export", null, Titular, AdminToken()))
        {
            var json = JsonNode.Parse(await export.Content.ReadAsStringAsync())!;
            Assert.Equal("SUSPENDED", (string)json["user"]!["status"]!);
            Assert.Equal(51, json["audit_events"]!.AsArray().Count(e => (string)e!["event_type"]! == "LOGIN_FAILED"));
        }

        switch (how)
        {
            case "destravar":
                using (var unlock = await SendAsync($"POST {user}/unlock", null, Titular, AdminToken()))
                {
                    var json = JsonNode.Parse(await unlock.Content.ReadAsStringAsync())!;
                    Assert.Equal((0, "SUSPENDED", null), ((int)json["failed_login_attempts"]!, (string)json["status"]!, json["locked_until"]));
                }

                Assert.Equal("1", await EventosAsync("event_type = 'USER_UNLOCKED'"));
                break;
            case "reativar":
                await ZerarAsync("reativar", Password);
                break;
            default:
                Assert.Equal("204", await ReadAsync(SendAsync($"DELETE {user}", null, Titular, AdminToken())));
                await AssertSemRastroAsync();
                Assert.Equal(Entrou, await ReadAsync(SendAsync($"POST {user}/restore", null, Titular, AdminToken())));
                break;
        }

        Assert.Equal($"0:{status}", await ContaAsync());
        await AssertSemRastroAsync();
        foreach (var ip in new[] { Ip(0), Titular })
            Assert.Equal(status == "ACTIVE" ? Entrou : Suspensa, await EntrarAsync(ip));
    }

    [Fact(Timeout = 120000)]
    public async Task T014d_falhas_simultaneas_em_conta_suspensa_param_nos_dois_limites()
    {
        await SuspenderAsync();
        await ErrarJuntosAsync(Enumerable.Repeat(Atacante, 12).ToArray());
        Assert.Equal("5:SUSPENDED", await ContaAsync());
        Assert.Equal("1", await BloqueiosAsync());
        Assert.Equal("12", await EventosAsync("event_type = 'LOGIN_FAILED'"));

        for (var i = 0; i < 8; i++)
            await ErrarAsync(Ip(i), 5);
        await ErrarJuntosAsync(Enumerable.Range(100, 12).Select(Ip).ToArray());
        Assert.Equal("50:SUSPENDED", await ContaAsync());
        Assert.Equal("0", await EventosAsync("event_type = 'USER_LOCKED'"));
        Assert.Equal(Recusado, await EntrarAsync(Titular));
    }

    [Theory(Timeout = 60000)]
    [InlineData(1, Atacante)]
    [InlineData(10, Titular)]
    public async Task T014d_limite_atingido_durante_a_conferencia_recusa_a_senha_certa_da_conta_suspensa(int origins, string ip)
    {
        await SuspenderAsync();
        _hasher.OnVerify = () =>
        {
            _hasher.OnVerify = null;
            for (var i = 0; i < origins; i++)
                ErrarAsync(origins == 1 ? ip : Ip(i), 5).GetAwaiter().GetResult();
        };
        Assert.Equal(Recusado, await EntrarAsync(ip));
        Assert.Equal($"{origins * 5}:SUSPENDED", await ContaAsync());
    }

    [Fact(Timeout = 60000)]
    public async Task T014d_conta_suspensa_durante_a_conferencia_da_senha_errada_conta_a_falha()
    {
        _hasher.OnVerify = () =>
        {
            _hasher.OnVerify = null;
            SuspenderAsync().GetAwaiter().GetResult();
        };
        await ErrarAsync(Atacante);
        Assert.Equal("1:SUSPENDED", await ContaAsync());
    }

    // ---- cortes sem senha não zeram (rodada 5 da T-014a) ----

    // Suspender, encerrar as sessões e editar não pedem senha: se zerassem, bastaria repetir a cada 4 erros.
    [Theory(Timeout = 60000)]
    [InlineData("suspender", false)]
    [InlineData("suspender", true)]
    [InlineData("encerrar sessoes", false)]
    [InlineData("encerrar sessoes", true)]
    [InlineData("editar", false)]
    [InlineData("editar", true)]
    public async Task T014a_corte_sem_senha_a_cada_4_erros_nao_livra_a_origem(string how, bool jaSuspensa)
    {
        if (jaSuspensa) await SuspenderAsync();
        for (var i = 1; i <= 8; i++)
        {
            await ErrarAsync(Atacante);
            if (i % 4 == 0) await CortarAsync(how);
        }

        var suspensa = jaSuspensa || how == "suspender";
        Assert.Equal($"5:{(suspensa ? "SUSPENDED" : "ACTIVE")}", await ContaAsync());
        Assert.Equal(Recusado, await EntrarAsync(Atacante)); // nem com a senha certa
        Assert.Equal(suspensa ? Suspensa : Entrou, await EntrarAsync(Titular));

        await ZerarAsync("reativar", Password);
        Assert.Equal(Entrou, await EntrarAsync(Atacante));
    }

    [Fact(Timeout = 60000)]
    public async Task T014a_suspender_a_conta_travada_mantem_o_teto_ate_o_prazo()
    {
        for (var i = 0; i < 10; i++)
            await ErrarAsync(Ip(i), 5);
        Assert.Equal("50:LOCKED", await ContaAsync());
        _time.Advance(TimeSpan.FromMinutes(10));

        await CortarAsync("suspender");

        Assert.Equal("50:SUSPENDED", await ContaAsync());
        Assert.Equal("", await SqlAsync($"SELECT locked_until FROM user_account WHERE id = '{_userId}'"));
        Assert.Equal(Recusado, await EntrarAsync(Titular));
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(Suspensa, await EntrarAsync(Titular));
    }

    private async Task CortarAsync(string how)
    {
        var user = $"/api/v1/users/{_userId:D}";
        Assert.Equal(Entrou, await ReadAsync(how switch
        {
            "suspender" => SendAsync($"PATCH {user}/status", new { status = "SUSPENDED", reason = "motivo do teste" }, Titular, AdminToken()),
            "editar" => SendAsync($"PATCH {user}", new { name = "Outro Nome" }, Titular, AdminToken()),
            _ => SendAsync($"DELETE {user}/sessions", null, Titular, AdminToken())
        }));
    }

    // ---- corridas ----

    /// <summary>
    /// Solta as conferências de quatro em quatro, as vagas do limite: as da mesma leva leram a conta antes de qualquer uma delas
    /// gravar. O teto cai no meio da segunda leva.
    /// </summary>
    private async Task ErrarJuntosAsync(params string[] ips)
    {
        using var barrier = new Barrier(HashLimit.Permits);
        _hasher.OnVerify = () => Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(60)));
        var results = await Task.WhenAll(ips.Select(ip => Task.Run(() => EntrarAsync(ip, WrongPassword))));
        _hasher.OnVerify = null;
        Assert.All(results, r => Assert.Equal(Recusado, r));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_8_falhas_simultaneas_da_mesma_origem_nao_passam_de_cinco()
    {
        await ErrarJuntosAsync(Enumerable.Repeat(Atacante, 12).ToArray());

        Assert.Equal("5:ACTIVE", await ContaAsync());
        Assert.Equal("1", await BloqueiosAsync());
        Assert.Equal("12", await EventosAsync("event_type = 'LOGIN_FAILED'"));
        Assert.Equal(Recusado, await EntrarAsync(Atacante));
        Assert.Equal(Entrou, await EntrarAsync(Titular));
        _time.Advance(Prazo);
        Assert.Equal(Entrou, await EntrarAsync(Atacante)); // o prazo foi definido
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_8_falhas_simultaneas_de_varias_origens_param_nas_50()
    {
        for (var i = 0; i < 9; i++)
            await ErrarAsync(Ip(i), 5);

        await ErrarJuntosAsync(Enumerable.Range(100, 12).Select(Ip).ToArray());

        Assert.Equal("50:LOCKED", await ContaAsync());
        Assert.Equal("1", await EventosAsync("event_type = 'USER_LOCKED'"));
        Assert.Equal(_time.GetUtcNow().AddMinutes(15), DateTimeOffset.Parse(await SqlAsync($"SELECT to_char(locked_until AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"') FROM user_account WHERE id = '{_userId}'")));
        _time.Advance(Prazo);
        Assert.Equal(Entrou, await EntrarAsync(Titular));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_bloqueio_nascido_durante_a_conferencia_recusa_a_senha_certa()
    {
        // As cinco falhas entram enquanto o Argon2 da senha certa roda.
        _hasher.OnVerify = () =>
        {
            _hasher.OnVerify = null;
            ErrarAsync(Atacante, 5).GetAwaiter().GetResult();
        };
        Assert.Equal(Recusado, await EntrarAsync(Atacante));
        Assert.Equal("0", await EventosAsync("event_type = 'LOGIN_SUCCESS'"));
    }

    // ---- conteúdo que não é do serviço ----

    [Theory(Timeout = 60000)]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"203.0.113.7\"")]
    [InlineData("{\"account\": null, \"origins\": {}}")]
    [InlineData("{\"account\": [\"203.0.113.7\"], \"origins\": {}}")]
    [InlineData("{\"account\": [], \"origins\": {\"203.0.113.7\": null}}")]
    [InlineData("{\"account\": [], \"origins\": {\"203.0.113.7\": {}}}")]
    public async Task AC_002_8_contagem_ilegivel_vale_como_vazia_com_aviso_no_log(string stored)
    {
        await SqlAsync($"UPDATE user_account SET login_failures = '{stored}' WHERE id = '{_userId}'");
        await ErrarAsync(Atacante, 5);
        Assert.Equal("5:ACTIVE", await ContaAsync());
        Assert.Equal(Recusado, await EntrarAsync(Atacante));

        await SqlAsync($"UPDATE user_account SET login_failures = '{stored}' WHERE id = '{_userId}'");
        Assert.Equal(Entrou, await EntrarAsync(Atacante));

        // Um aviso por leitura estragada: a primeira gravação já conserta a coluna.
        Assert.Equal(2, _avisos.Entries.Count);
        Assert.All(_avisos.Entries, aviso =>
        {
            Assert.StartsWith("Warning: ", aviso);
            Assert.Contains(_userId.ToString(), aviso);
            Assert.DoesNotContain(Atacante, aviso);
            Assert.DoesNotContain(stored, aviso);
        });
    }

    // ---- Redis fora ----

    [Fact(Timeout = 60000)]
    public async Task AC_002_8_redis_fora_nao_libera_sem_contar()
    {
        await using var factory = _factory.WithWebHostBuilder(b =>
            b.UseSetting("REDIS_CONNECTION_STRING", "127.0.0.1:1,connectTimeout=300,syncTimeout=300,asyncTimeout=300"));
        var client = factory.CreateClient();
        Task<string> Login(string email, string password, string ip) =>
            ReadAsync(SendAsync("POST /api/v1/auth/login", new { email, password }, ip, client: client));

        // A contagem está no banco: sem Redis, continua contando e bloqueando.
        for (var i = 0; i < 5; i++)
            Assert.Equal(Recusado, await Login(Email, WrongPassword, Atacante));
        Assert.Equal("5:ACTIVE", await ContaAsync());
        Assert.Equal(Recusado, await Login(Email, Password, Atacante));

        // Onde o login precisa do Redis, o 503 de antes.
        Assert.Equal("503 ERR-SYS-002", await Login("admin@example.test", Password, Titular));
    }
}
