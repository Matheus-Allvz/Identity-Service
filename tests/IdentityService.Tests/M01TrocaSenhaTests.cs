using System.Net;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-08: gerador de senha temporária e TTL (T-004). Os testes de troca de senha entram nas tarefas seguintes.</summary>
[Trait("Fase", "NEW08")]
[Collection("SharedContainers")]
public class M01TrocaSenhaTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    public M01TrocaSenhaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplication CreateTestApp(Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);

        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM01Login();
        builder.Services.AddM02Refresh();
        builder.Services.AddM07Chaves();
        builder.Services.AddM08Acessos();
        builder.Services.AddM09Logout();
        builder.Services.AddM11Esquema(builder.Configuration);

        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM02Refresh();
        app.MapM07Chaves();
        app.MapM09Logout();
        return app;
    }

    /// <summary>Cria a conta com troca pendente pela IF-02.2, em transação própria do teste (sem o EP-15).</summary>
    private static async Task<(Guid UserId, string Email, string Password)> CreatePendingAccountAsync(WebApplication app, string email)
    {
        using var scope = app.Services.CreateScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<IUserAccountProvisioner>();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var created = provisioner.CreateUserAccount(email, "Pessoa Cadastrada", "TEMPORARY_PASSWORD");
        await db.SaveChangesAsync();
        return (created.UserId, email, created.TemporaryPassword);
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string password) =>
        client.PostAsync("/api/v1/auth/login",
            new StringContent(JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"));

    private static async Task<string> CodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private const string NewPassword = "NovaSenhaForte456#";

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient client, string email, string current, string next,
        string? authorization = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { email, current_password = current, new_password = next }),
                Encoding.UTF8, "application/json")
        };
        if (authorization != null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return client.SendAsync(request);
    }

    private async Task<(Guid UserId, string Email, string Password)> CreateNormalAccountAsync(string email, string password)
    {
        var now = _timeProvider.GetUtcNow();
        var userId = Guid.NewGuid();
        await using var db = _fixture.CreateDbContext();
        db.UserAccounts.Add(new UserAccount
        {
            Id = userId, Email = email, PasswordHash = new PasswordHasher().HashPassword(password),
            Name = "Conta Normal", CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        return (userId, email, password);
    }

    private sealed class HookedPasswordHasher : IPasswordHasher
    {
        private readonly PasswordHasher _inner = new();
        public Action? OnHash { get; set; }
        public string HashPassword(string password) { OnHash?.Invoke(); return _inner.HashPassword(password); }
        public bool VerifyPassword(string password, string passwordHash) => _inner.VerifyPassword(password, passwordHash);
        public void VerifyPasswordDummy(string password) => _inner.VerifyPasswordDummy(password);
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(int Attempts, string Status)> StateAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        var u = await db.UserAccounts.AsNoTracking().SingleAsync(x => x.Id == userId);
        return (u.FailedLoginAttempts, u.Status.ToString());
    }

    private async Task AssertNoSessionAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        Assert.False(await db.RefreshTokens.AnyAsync(t => t.UserId == userId), "nenhuma família/token deve ser criada");
        Assert.False(await db.AuthAuditLogs.AnyAsync(l => l.UserId == userId && l.EventType == AuditEventType.LOGIN_SUCCESS));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_11_Ep16_Troca204_LoginSeguinteAutentica_TemporariaDeixaDeValer()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, temp) = await CreatePendingAccountAsync(app, "troca@example.test");

        // Uma família ativa existente deve ser revogada pela troca.
        Guid familyBefore;
        using (var scope = app.Services.CreateScope())
        {
            var session = await scope.ServiceProvider.GetRequiredService<IdentityService.Modules.M02Refresh.Interface.ISessionStore>()
                .CreateFamilyAsync(userId, null);
            familyBefore = session.FamilyId;
            await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().SaveChangesAsync();
        }

        var response = await ChangeAsync(client, email, temp, NewPassword);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());

        // O login seguinte com a nova senha autentica (200); a temporária deixa de valer (401).
        var ok = await LoginAsync(client, email, NewPassword);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var old = await LoginAsync(client, email, temp);
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        Assert.Equal("ERR-AUTH-001", await CodeAsync(old));

        await using var db = _fixture.CreateDbContext();
        var user = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.False(user.MustChangePassword);
        Assert.Null(user.TemporaryPasswordExpiresAt);
        // A família anterior à troca foi revogada; a do login novo segue ativa.
        var before = await db.RefreshTokens.AsNoTracking().Where(t => t.FamilyId == familyBefore).ToListAsync();
        Assert.NotEmpty(before);
        Assert.All(before, t => Assert.Equal(RefreshTokenStatus.REVOKED, t.Status));
        Assert.True(await db.RefreshTokens.AsNoTracking().AnyAsync(t => t.UserId == userId && t.FamilyId != familyBefore && t.Status == RefreshTokenStatus.ACTIVE));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_12_Ep16_SenhaAtualErrada401ContaNoBloqueio_ContaSemTroca401()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, temp) = await CreatePendingAccountAsync(app, "bloqueio@example.test");

        for (var i = 1; i <= 4; i++)
        {
            var wrong = await ChangeAsync(client, email, "SenhaErrada123!xyz", NewPassword);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.Equal("ERR-AUTH-001", await CodeAsync(wrong));
            Assert.Equal((i, "ACTIVE"), await StateAsync(userId));
        }

        // 5.ª falha desta origem: ela fica bloqueada, e a conta, não; daqui nem a senha temporária certa troca.
        var fifth = await ChangeAsync(client, email, "SenhaErrada123!xyz", NewPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, fifth.StatusCode);
        Assert.Equal((5, "ACTIVE"), await StateAsync(userId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChangeAsync(client, email, temp, NewPassword)).StatusCode);
        Assert.Equal((5, "ACTIVE"), await StateAsync(userId));

        // 50.ª falha somada: bloqueio (LOCKED) com USER_LOCKED; a senha temporária certa não troca mais enquanto bloqueada.
        _timeProvider.Advance(TimeSpan.FromMinutes(15));
        await _fixture.SeedLoginFailuresAsync(userId, 49, _timeProvider.GetUtcNow());
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChangeAsync(client, email, "SenhaErrada123!xyz", NewPassword)).StatusCode);
        Assert.Equal((50, "LOCKED"), await StateAsync(userId));
        var whileLocked = await ChangeAsync(client, email, temp, NewPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, whileLocked.StatusCode);
        await using (var db = _fixture.CreateDbContext())
        {
            Assert.True(await db.AuthAuditLogs.AnyAsync(l => l.UserId == userId && l.EventType == AuditEventType.USER_LOCKED));
        }

        // Conta sem troca pendente: 401 mesmo com a senha certa.
        var (normalId, normalEmail, normalPassword) = await CreateNormalAccountAsync("normal-ep16@example.test", "PasswordSegura123!");
        var noPending = await ChangeAsync(client, normalEmail, normalPassword, NewPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, noPending.StatusCode);
        Assert.Equal("ERR-AUTH-001", await CodeAsync(noPending));
        Assert.Equal((0, "ACTIVE"), await StateAsync(normalId));
        // E a senha da conta normal não mudou.
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, normalEmail, normalPassword)).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_14b_Ep16_GravaPasswordChangedSemDadosPessoais()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, email, temp) = await CreatePendingAccountAsync(app, "audit-ep16@example.test");

        Assert.Equal(HttpStatusCode.NoContent, (await ChangeAsync(app.GetTestClient(), email, temp, NewPassword)).StatusCode);

        await using var db = _fixture.CreateDbContext();
        var audit = await db.AuthAuditLogs.AsNoTracking().SingleAsync(l => l.EventType == AuditEventType.PASSWORD_CHANGED);
        Assert.Equal(userId, audit.UserId);
        Assert.Null(audit.ActorUserId);
        Assert.Equal("{}", audit.Metadata);
        var all = $"{audit.Metadata}";
        Assert.DoesNotContain(email, all);
        Assert.DoesNotContain(temp, all);
        Assert.DoesNotContain(NewPassword, all);
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Ep16_NovaSenhaIgualAtualOuForaDaPolitica_422()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, temp) = await CreatePendingAccountAsync(app, "politica@example.test");

        foreach (var next in new[] { temp, "curta1A!", "semdigitosAAAA!!!!", "TUDOMAIUSCULA123!!" })
        {
            var r = await ChangeAsync(client, email, temp, next);
            Assert.Equal((HttpStatusCode)422, r.StatusCode);
            Assert.Equal("ERR-VAL-003", await CodeAsync(r));
        }

        // E-mail malformado também é 422, sem tocar na conta.
        Assert.Equal((HttpStatusCode)422, (await ChangeAsync(client, "nao-e-email", temp, NewPassword)).StatusCode);

        // Chaves: ausente ou extra → 400.
        var extra = await client.PostAsync("/api/v1/auth/change-password", new StringContent(
            JsonSerializer.Serialize(new { email, current_password = temp, new_password = NewPassword, extra = "x" }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, extra.StatusCode);
        var missing = await client.PostAsync("/api/v1/auth/change-password", new StringContent(
            JsonSerializer.Serialize(new { email, current_password = temp }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("ERR-VAL-001", await CodeAsync(missing));

        Assert.Equal((0, "ACTIVE"), await StateAsync(userId));
        await using var db = _fixture.CreateDbContext();
        Assert.True((await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId)).MustChangePassword);
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Ep16_EmailInexistente_401Indistinguivel()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (_, email, _) = await CreatePendingAccountAsync(app, "existe@example.test");

        var unknown = await ChangeAsync(client, "ninguem@example.test", "SenhaQualquer123!x", NewPassword);
        var wrong = await ChangeAsync(client, email, "SenhaErrada123!xyz", NewPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(wrong.StatusCode, unknown.StatusCode);
        Assert.Equal("ERR-AUTH-001", await CodeAsync(unknown));
        using var a = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync());
        using var b = JsonDocument.Parse(await wrong.Content.ReadAsStringAsync());
        Assert.Equal(a.RootElement.GetProperty("title").GetString(), b.RootElement.GetProperty("title").GetString());
        Assert.Equal(a.RootElement.GetProperty("status").GetInt32(), b.RootElement.GetProperty("status").GetInt32());

        await using var db = _fixture.CreateDbContext();
        var failed = await db.AuthAuditLogs.AsNoTracking().Where(l => l.EventType == AuditEventType.LOGIN_FAILED && l.UserId == null).ToListAsync();
        Assert.Single(failed);
        Assert.Equal("{}", failed[0].Metadata);
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Ep16_IgnoraAuthorizationInvalido()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (_, email, temp) = await CreatePendingAccountAsync(app, "semtoken@example.test");

        var response = await ChangeAsync(app.GetTestClient(), email, temp, NewPassword, authorization: "Bearer isto.nao.e-um-jwt");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Ep16_ReemissaoConcorrente_401SemTrocar()
    {
        await _fixture.CleanDatabaseAsync();
        var hasher = new HookedPasswordHasher();
        await using var app = CreateTestApp(s =>
        {
            s.RemoveAll<IPasswordHasher>();
            s.AddSingleton<IPasswordHasher>(hasher);
        });
        await app.StartAsync();
        var (userId, email, temp) = await CreatePendingAccountAsync(app, "corrida@example.test");

        // Entre a leitura do hash e a atualização condicional, uma reemissão troca o hash.
        const string reissued = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$cmVlbWl0aWRh";
        hasher.OnHash = () =>
        {
            using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE user_account SET password_hash = '{reissued}' WHERE id = '{userId}'";
            cmd.ExecuteNonQuery();
            hasher.OnHash = null;
        };

        var response = await ChangeAsync(app.GetTestClient(), email, temp, NewPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ERR-AUTH-001", await CodeAsync(response));

        await using var db = _fixture.CreateDbContext();
        var user = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.Equal(reissued, user.PasswordHash);
        Assert.True(user.MustChangePassword);
        Assert.False(await db.AuthAuditLogs.AnyAsync(l => l.EventType == AuditEventType.PASSWORD_CHANGED));
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Ep16_SenhaCertaSemTrocaPendente_401NaoIncrementaContador()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();

        // Sem troca pendente.
        var (normalId, normalEmail, normalPassword) = await CreateNormalAccountAsync("certa-ep16@example.test", "PasswordSegura123!");
        await ExecAsync($"UPDATE user_account SET failed_login_attempts = 3 WHERE id = '{normalId}'");
        var noPending = await ChangeAsync(client, normalEmail, normalPassword, NewPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, noPending.StatusCode);
        Assert.Equal((3, "ACTIVE"), await StateAsync(normalId));

        // Senha temporária vencida.
        var (userId, email, temp) = await CreatePendingAccountAsync(app, "vencida-ep16@example.test");
        await ExecAsync($"UPDATE user_account SET failed_login_attempts = 3 WHERE id = '{userId}'");
        _timeProvider.Advance(TimeSpan.FromHours(73));
        var expired = await ChangeAsync(client, email, temp, NewPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal((3, "ACTIVE"), await StateAsync(userId));

        // Conta suspensa: senha errada → 401 e conta a falha (T-014d); senha certa → 403 ERR-AUTH-004.
        await ExecAsync($"UPDATE user_account SET status = 'SUSPENDED', failed_login_attempts = 0 WHERE id = '{normalId}'");
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChangeAsync(client, normalEmail, "SenhaErrada123!xyz", NewPassword)).StatusCode);
        Assert.Equal((1, "SUSPENDED"), await StateAsync(normalId));
        var suspended = await ChangeAsync(client, normalEmail, normalPassword, NewPassword);
        Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
        Assert.Equal("ERR-AUTH-004", await CodeAsync(suspended));

        await using var db = _fixture.CreateDbContext();
        // Só a senha certa tem motivo: na conta suspensa e na senha temporária vencida.
        var failures = await db.AuthAuditLogs.AsNoTracking().Where(l => l.EventType == AuditEventType.LOGIN_FAILED).Select(l => l.Metadata).ToListAsync();
        Assert.Single(failures, m => m == "{\"reason\": \"account_suspended\"}");
        Assert.Single(failures, m => m == "{\"reason\": \"temporary_password_expired\"}");
        Assert.Equal(2, failures.Count(m => m != "{}"));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_10_Login_SenhaTemporariaValida403Err011_Vencida401()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, password) = await CreatePendingAccountAsync(app, "pendente@example.test");

        // Dentro da validade: 403 ERR-AUTH-011, contador zerado, sem token.
        await _fixture.SeedLoginFailuresAsync(userId, 2, _timeProvider.GetUtcNow());
        var valid = await LoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.Forbidden, valid.StatusCode);
        Assert.Equal("ERR-AUTH-011", await CodeAsync(valid));
        Assert.Equal("application/problem+json", valid.Content.Headers.ContentType?.MediaType);
        Assert.Equal((0, "ACTIVE"), await StateAsync(userId));
        await AssertNoSessionAsync(userId);

        // Vencida: 401 ERR-AUTH-001, contador NÃO incrementado.
        _timeProvider.Advance(TimeSpan.FromHours(72) + TimeSpan.FromSeconds(1));
        await _fixture.SeedLoginFailuresAsync(userId, 2, _timeProvider.GetUtcNow());
        var expired = await LoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal("ERR-AUTH-001", await CodeAsync(expired));
        Assert.Equal((2, "ACTIVE"), await StateAsync(userId));
        await AssertNoSessionAsync(userId);

        // Senha errada em conta pendente segue a rotina normal (contador incrementa).
        var wrong = await LoginAsync(client, email, "SenhaErrada123!xyz");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal((3, "ACTIVE"), await StateAsync(userId));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_10b_Login_ContaLockedOuSuspensaComTrocaPendente_ErroDoEstado()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, password) = await CreatePendingAccountAsync(app, "estado@example.test");

        // LOCKED dentro do prazo: 401 ERR-AUTH-001, mesmo com a senha certa.
        await ExecAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_timeProvider.GetUtcNow().AddMinutes(10):O}' WHERE id = '{userId}'");
        var locked = await LoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal("ERR-AUTH-001", await CodeAsync(locked));

        // SUSPENDED com senha certa: 403 ERR-AUTH-004 (vem antes da troca pendente).
        await ExecAsync($"UPDATE user_account SET status = 'SUSPENDED', failed_login_attempts = 0, locked_until = NULL WHERE id = '{userId}'");
        var suspended = await LoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
        Assert.Equal("ERR-AUTH-004", await CodeAsync(suspended));
        await AssertNoSessionAsync(userId);
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Login_ContaSemTrocaPendente_ComportamentoInalterado()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var userId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.UserAccounts.Add(new UserAccount
            {
                Id = userId,
                Email = "normal@example.test",
                PasswordHash = new PasswordHasher().HashPassword("PasswordSegura123!"),
                Name = "Conta Normal",
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        await using var app = CreateTestApp();
        await app.StartAsync();
        var response = await LoginAsync(app.GetTestClient(), "normal@example.test", "PasswordSegura123!");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("access_token").GetString()));
        await using var check = _fixture.CreateDbContext();
        Assert.True(await check.RefreshTokens.AnyAsync(t => t.UserId == userId));
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_LoginFailed_SoASenhaCertaTemMotivo()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, password) = await CreatePendingAccountAsync(app, "meta@example.test");

        await LoginAsync(client, email, "SenhaErrada123!xyz"); // senha errada
        await LoginAsync(client, email, password);              // temporária válida (403)
        _timeProvider.Advance(TimeSpan.FromHours(73));
        await LoginAsync(client, email, password);              // temporária vencida (401)

        await using var db = _fixture.CreateDbContext();
        var failed = await db.AuthAuditLogs.AsNoTracking()
            .Where(l => l.UserId == userId && l.EventType == AuditEventType.LOGIN_FAILED).ToListAsync();
        Assert.Equal(["{\"reason\": \"temporary_password\"}", "{\"reason\": \"temporary_password_expired\"}", "{}"],
            failed.Select(l => l.Metadata).Order(StringComparer.Ordinal));
    }

    private static IConfiguration Config(string? ttl)
    {
        var values = new Dictionary<string, string?>();
        if (ttl != null)
        {
            values[TemporaryPasswordTtl.VariableName] = ttl;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void NEW08_GeradorSenhaTemporaria_CumprePoliticaEVaria()
    {
        var generator = new TemporaryPasswordGenerator([new RandomTemporaryPasswordStrategy()]);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < 1000; i++)
        {
            var p = generator.Generate("TEMPORARY_PASSWORD");

            Assert.Equal(20, p.Length);
            Assert.InRange(p.Length, 12, 128);
            Assert.Contains(p, char.IsUpper);
            Assert.Contains(p, char.IsLower);
            Assert.Contains(p, char.IsDigit);
            Assert.Contains(p, c => !char.IsLetterOrDigit(c));
            Assert.DoesNotContain(p, c => "\"'\\ 0O1lI".Contains(c));
            Assert.True(seen.Add(p), "senha repetida");
        }

        Assert.Throws<ArgumentException>(() => generator.Generate("EMAIL_INVITE"));
        Assert.Throws<ArgumentException>(() => generator.Generate(null!));
    }

    [Fact]
    public void NEW08_TtlSenhaTemporaria_PadraoOverrideEValorInvalido()
    {
        Assert.Equal(TimeSpan.FromHours(72), TemporaryPasswordTtl.Resolve(Config(null)).Value);
        Assert.Equal(TimeSpan.FromHours(24), TemporaryPasswordTtl.Resolve(Config("24")).Value);
        Assert.Equal(TimeSpan.FromHours(1), TemporaryPasswordTtl.Resolve(Config("1")).Value);
        Assert.Equal(TimeSpan.FromHours(168), TemporaryPasswordTtl.Resolve(Config("168")).Value);

        // Inválido: a aplicação não sobe (o registro do módulo falha já na configuração).
        foreach (var bad in new[] { "0", "169", "abc", "", " ", "-5", "2.5", "24h" })
        {
            Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddM01Login(Config(bad)));
        }

        // O valor configurado chega ao serviço registrado.
        var services = new ServiceCollection();
        services.AddSingleton(Config("24"));
        services.AddM01Login();
        using var provider = services.BuildServiceProvider();
        Assert.Equal(TimeSpan.FromHours(24), provider.GetRequiredService<TemporaryPasswordTtl>().Value);
    }
}
