using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Feature 007 (T-022, AC-005.2): o administrador cria contas (<c>POST /api/v1/users</c>), reenvia o convite e
/// gera senha temporária. Envio de e-mail sempre por dublê, nunca o Resend.
/// </summary>
[Collection("SharedContainers")]
public class M01ContasPessoalTests(TestcontainersFixture fixture)
{
    private const string SeedPassword = "SenhaDaConta#Pessoal-2026";
    private static readonly string SeedHash = new PasswordHasher().HashPassword(SeedPassword);
    private const string NewPassword = "NovaSenha#Pessoal-2026";
    private const string UsersPath = "/api/v1/users";

    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    private sealed record Seed(Guid PlatformAdminId, Guid RegularUserId);

    /// <summary>Sem o esqueci-senha registrado, o envio de e-mail está desligado.</summary>
    private WebApplication CreateTestApp(Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        builder.Configuration["DB_CONNECTION_STRING"] = fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = fixture.GetRedisConnectionString();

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

    private sealed class InviteMailer : IPasswordResetMailer
    {
        public System.Collections.Concurrent.ConcurrentQueue<(MailMessageKind Kind, string Email, PasswordResetEmailContent Content)> Messages { get; } = new();
        public int ResetCodes;

        public Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref ResetCodes);
            return Task.FromResult(true);
        }

        public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> SendMessageAsync(MailMessageKind kind, string email, PasswordResetEmailContent content, CancellationToken cancellationToken = default)
        {
            Messages.Enqueue((kind, email, content));
            return Task.FromResult(true);
        }
    }

    /// <summary>App de teste com o esqueci-senha real (fila, worker, rotas) e o envio por dublê.</summary>
    private WebApplication CreateInviteApp(InviteMailer mailer, bool sendingEnabled = true) => CreateTestApp(services =>
    {
        services.AddSingleton<IPasswordResetMailer>(mailer);
        services.AddM01PasswordReset(PasswordResetSettings.Resolve(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PasswordResetSettings.EnabledVariable] = sendingEnabled ? "true" : "false",
            [PasswordResetSettings.PortalUrlVariable] = "https://portal.example.test",
            [PasswordResetSettings.ApiKeyVariable] = "re_teste_" + Guid.NewGuid().ToString("N"),
            [PasswordResetSettings.EmailFromVariable] = "Remetente Teste <nao-responda@example.test>"
        }).Build()));
    });

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condição não atingida a tempo");
            await Task.Delay(50);
        }
    }

    private async Task<Seed> SeedAsync()
    {
        await fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid());

        await using var db = fixture.CreateDbContext();
        db.UserAccounts.Add(new UserAccount { Id = seed.PlatformAdminId, Email = "platform-p@example.test", PasswordHash = SeedHash, Name = "Platform Pessoal", PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now });
        db.UserAccounts.Add(new UserAccount { Id = seed.RegularUserId, Email = "comum-p@example.test", PasswordHash = SeedHash, Name = "Comum Pessoal", PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return seed;
    }

    private string Token(AccessTokenClaims claims) =>
        new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(claims).AccessToken;

    private string PlatformAdminToken(Seed seed) => Token(new AccessTokenClaims(Sub: seed.PlatformAdminId, FamilyId: fixture.OpenSession(seed.PlatformAdminId), PlatformRole: PlatformRole.PLATFORM_ADMIN));

    private string RegularToken(Seed seed) => Token(new AccessTokenClaims(Sub: seed.RegularUserId, FamilyId: fixture.OpenSession(seed.RegularUserId), PlatformRole: PlatformRole.NONE));

    private static HttpClient ClientWith(WebApplication app, string? token)
    {
        var client = app.GetTestClient();
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private HttpClient Admin(WebApplication app, Seed seed) => ClientWith(app, PlatformAdminToken(seed));

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static StringContent Raw(string json) => new(json, Encoding.UTF8, "application/json");

    private static StringContent EmptyObject() => Raw("{}");

    /// <summary>Criar administrador pede a senha de quem cria (T-014a); conta comum, não.</summary>
    private static object Body(string email = "nova.pessoa@example.test", string name = "Nova Pessoa", string role = "NONE", string password = SeedPassword)
        => role == "PLATFORM_ADMIN" ? new { email, name, platform_role = role, current_password = password } : new { email, name, platform_role = role };

    private static string InviteUrl(Guid userId) => $"{UsersPath}/{userId:D}/invite";

    private static string ReissueUrl(object userId) => $"{UsersPath}/{userId}/temporary-password";

    private static Task<HttpResponseMessage> CreateAsync(HttpClient client, object body) => client.PostAsync(UsersPath, Json(body));

    private static Task<HttpResponseMessage> ReissueAsync(HttpClient client, object userId, string body = "{}") =>
        client.PostAsync(ReissueUrl(userId), Raw(body));

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string password) =>
        client.PostAsync("/api/v1/auth/login", Json(new { email, password }));

    private static Task<HttpResponseMessage> ChangePasswordAsync(HttpClient client, string email, string current) =>
        client.PostAsync("/api/v1/auth/change-password", Json(new { email, current_password = current, new_password = NewPassword }));

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage r) => (await ReadAsync(r)).GetProperty("code").GetString()!;

    private static string[] Keys(JsonElement body) => body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Cria pela rota nova e devolve o id.</summary>
    private async Task<Guid> CreateAccountAsync(WebApplication app, Seed seed, string email, string role = "NONE")
    {
        var response = await CreateAsync(Admin(app, seed), Body(email, role: role));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Guid.Parse((await ReadAsync(response)).GetProperty("id").GetString()!);
    }

    /// <summary>Cria a conta e gera a senha temporária dela.</summary>
    private async Task<(Guid UserId, string Email, string Password)> RegisterAsync(WebApplication app, Seed seed, string email)
    {
        var userId = await CreateAccountAsync(app, seed, email);
        var response = await ReissueAsync(Admin(app, seed), userId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (userId, email, (await ReadAsync(response)).GetProperty("temporary_password").GetString()!);
    }

    /// <summary>Com envio ligado, a criação é o convite.</summary>
    private async Task<(JsonElement Body, Guid UserId)> CreateInviteAsync(WebApplication app, Seed seed, string email)
    {
        var response = await CreateAsync(Admin(app, seed), Body(email, "Pessoa Convidada"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.True(body.GetProperty("invite_sent").GetBoolean());
        return (body, Guid.Parse(body.GetProperty("id").GetString()!));
    }

    private static string CodeIn(PasswordResetEmailContent content) =>
        System.Text.RegularExpressions.Regex.Match(content.Text, "[0-9A-Z]{4}-[0-9A-Z]{4}").Value;

    private async Task<UserAccount> LoadUserAsync(Guid userId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private async Task<long> UserCountAsync()
    {
        await using var db = fixture.CreateDbContext();
        return await db.UserAccounts.LongCountAsync();
    }

    private async Task ExecSqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    // ---- Criação ----

    [Theory(Timeout = 120000)]
    [InlineData("NONE")]
    [InlineData("PLATFORM_ADMIN")]
    public async Task AC_005_2_convite_201ComIdEInviteSent_ContaEPrazoDeConvite(string role)
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "convidada@example.test";

        var response = await CreateAsync(Admin(app, seed), Body("  Convidada@Example.TEST ", "  Pessoa Convidada  ", role));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("no-cache", response.Headers.Pragma.ToString());
        var body = await ReadAsync(response);
        Assert.Equal(["id", "invite_sent"], Keys(body));
        Assert.True(body.GetProperty("invite_sent").GetBoolean());
        var userId = Guid.Parse(body.GetProperty("id").GetString()!);
        Assert.Equal($"{UsersPath}/{userId:D}", response.Headers.Location?.OriginalString);

        var expires = _timeProvider.GetUtcNow().AddHours(72).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var user = await LoadUserAsync(userId);
        Assert.Equal((email, "Pessoa Convidada", role), (user.Email, user.Name, user.PlatformRole.ToString()));
        Assert.Equal(UserStatus.ACTIVE, user.Status);
        Assert.True(user.MustChangePassword);
        Assert.Equal(expires, user.TemporaryPasswordExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));
        Assert.StartsWith("$argon2id$", user.PasswordHash);

        await using var db = fixture.CreateDbContext();

        // O e-mail de convite chega ao dublê, com o código guardado (hash) em invite:code:{user_id}.
        await WaitUntil(() => !mailer.Messages.IsEmpty);
        var mail = Assert.Single(mailer.Messages);
        Assert.Equal((MailMessageKind.InviteCode, email), (mail.Kind, mail.Email));
        Assert.Equal("Seu convite para o Portal Allvz", mail.Content.Subject);
        Assert.Contains("vale por 72 horas", mail.Content.Text);
        Assert.Contains("abra https://portal.example.test/convite, digite", mail.Content.Text); // T-014d
        var formatted = CodeIn(mail.Content);
        Assert.True(PasswordResetCode.TryNormalize(formatted, out var code));
        var stored = await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, userId);
        Assert.NotNull(stored);
        Assert.True(app.Services.GetRequiredService<UserCodes>().Matches(stored!, code));
        Assert.Equal(PasswordResetCode.Fingerprint(user.PasswordHash), stored!.Payload);

        // Auditoria com ator e alvo, sem e-mail, nome nem código.
        var logs = await db.AuthAuditLogs.AsNoTracking().Where(a => a.UserId == userId).ToListAsync();
        Assert.Equal(
            new[] { AuditEventType.INVITE_SENT, AuditEventType.USER_CREATED },
            logs.Select(l => l.EventType).OrderBy(t => t.ToString(), StringComparer.Ordinal).ToArray());
        Assert.All(logs, l =>
        {
            Assert.Equal(seed.PlatformAdminId, l.ActorUserId);
        });
        Assert.Equal("{\"resend\": false}", logs.Single(l => l.EventType == AuditEventType.INVITE_SENT).Metadata);
        using var metadata = JsonDocument.Parse(logs.Single(l => l.EventType == AuditEventType.USER_CREATED).Metadata);
        Assert.Equal(role, metadata.RootElement.GetProperty("platform_role").GetString());
        Assert.Single(metadata.RootElement.EnumerateObject());
        var all = string.Concat(logs.Select(l => l.Metadata + l.IpAddress));
        Assert.DoesNotContain(email, all);
        Assert.DoesNotContain("Convidada", all);
        Assert.DoesNotContain(formatted, all);
    }

    [Theory(Timeout = 120000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC_005_2_convite_EnvioDesligado_201InviteSentFalse_SemCodigoNemInviteSent(bool mailRegistered)
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = mailRegistered ? CreateInviteApp(mailer, sendingEnabled: false) : CreateTestApp();
        await app.StartAsync();

        var response = await CreateAsync(Admin(app, seed), Body());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("argon2", text);
        Assert.DoesNotContain("password", text);
        var body = await ReadAsync(response);
        Assert.Equal(["id", "invite_sent"], Keys(body));
        Assert.False(body.GetProperty("invite_sent").GetBoolean());
        var userId = Guid.Parse(body.GetProperty("id").GetString()!);

        var user = await LoadUserAsync(userId);
        Assert.True(user.MustChangePassword);
        Assert.NotNull(user.TemporaryPasswordExpiresAt);
        Assert.StartsWith("$argon2id$", user.PasswordHash);
        Assert.Null(await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, userId));
        await using var db = fixture.CreateDbContext();
        Assert.Equal([AuditEventType.USER_CREATED], await db.AuthAuditLogs.Select(a => a.EventType).ToListAsync());
        Assert.Empty(mailer.Messages);
    }

    [Theory(Timeout = 120000)]
    [InlineData("NONE")]
    [InlineData("PLATFORM_ADMIN")]
    public async Task AC_005_2_senha_temporaria_ContaCriada_Login403Err011_TrocaEp16_LoginSeguinte200(string role)
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        const string email = "troca.senha@example.test";
        var userId = await CreateAccountAsync(app, seed, email, role);
        var temp = (await ReadAsync(await ReissueAsync(Admin(app, seed), userId,
            role == "PLATFORM_ADMIN" ? JsonSerializer.Serialize(new { current_password = SeedPassword }) : "{}"))).GetProperty("temporary_password").GetString()!;
        var anonymous = app.GetTestClient();

        var firstLogin = await LoginAsync(anonymous, email, temp);
        Assert.Equal(HttpStatusCode.Forbidden, firstLogin.StatusCode);
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(firstLogin));

        var change = await ChangePasswordAsync(anonymous, email, temp);
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        var nextLogin = await LoginAsync(anonymous, email, NewPassword);
        Assert.Equal(HttpStatusCode.OK, nextLogin.StatusCode);
        Assert.Contains(role == "PLATFORM_ADMIN" ? "mfa_token" : "access_token", Keys(await ReadAsync(nextLogin)));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_EmailRepetido_409SemMudarAContaExistente()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = Admin(app, seed);

        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(client, Body(" Ana@X.test "))).StatusCode);

        // Mesmo e-mail com caixa e espaços diferentes, inclusive o de uma conta que já existia (nunca é promovida).
        foreach (var email in new[] { "ana@x.test", "  ANA@X.TEST ", "comum-p@example.test", "  COMUM-P@Example.test " })
        {
            var response = await CreateAsync(client, Body(email, "Tentativa De Promoção", "PLATFORM_ADMIN"));
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("ERR-CTX-005", await ErrorCodeAsync(response));
        }

        var existing = await LoadUserAsync(seed.RegularUserId);
        Assert.Equal((PlatformRole.NONE, "Comum Pessoal", SeedHash), (existing.PlatformRole, existing.Name, existing.PasswordHash));
        Assert.Equal(3, await UserCountAsync());
        await using var db = fixture.CreateDbContext();
        Assert.Equal(1, await db.AuthAuditLogs.CountAsync(a => a.EventType == AuditEventType.USER_CREATED));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_CorridaDeEmail_ApenasUmCadastra_OsOutrosRecebem409()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => CreateAsync(Admin(app, seed), Body("corrida@example.test"))));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(3, await UserCountAsync());
        await using var db = fixture.CreateDbContext();
        Assert.Equal(1, await db.AuthAuditLogs.CountAsync(a => a.EventType == AuditEventType.USER_CREATED));
    }

    [Theory(Timeout = 120000)]
    [InlineData("isto-nao-e-email")]
    [InlineData("a@b")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("sem-arroba.example.test")]
    [InlineData("Nome <pessoa@example.test>")]
    [InlineData("pessoa@@example.test")]
    [InlineData("pes\u200Bsoa@example.test")]          // espaço de largura zero
    [InlineData("pes\u200Dsoa@example.test")]          // junção, aceita só em emoji de nome
    [InlineData("pessoa@exam\u00ADple.test")]          // hífen opcional
    [InlineData("\u202Epessoa@example.test")]          // inverte a leitura
    [InlineData("pessoa@example.test\uFEFF")]
    [InlineData("pes\u3164soa@example.test")]          // letra em branco
    [InlineData("pes\uFE0Fsoa@example.test")]
    [InlineData("pes\u0007soa@example.test")]
    [InlineData("\"pes\u00A0soa\"@example.test")]
    [InlineData("\"pes\u2003soa\"@example.test")]
    [InlineData("\"pes soa\"@example.test")]
    public async Task AC_005_2_convite_EmailMalformado_422(string email)
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await CreateAsync(Admin(app, seed), Body(email));

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal("ERR-VAL-003", await ErrorCodeAsync(response));
        Assert.Equal(2, await UserCountAsync());
    }

    /// <summary>A regra do e-mail novo não vale para trás: quem já tem conta com um caractere invisível continua entrando.</summary>
    [Fact(Timeout = 120000)]
    public async Task T016b_ContaAntigaComCaractereInvisivelNoEmail_ContinuaEntrando()
    {
        var seed = await SeedAsync();
        const string old = "an\u200Btiga@example.test";
        await ExecSqlAsync($"UPDATE user_account SET email = '{old}' WHERE id = '{seed.RegularUserId}'");
        await using var app = CreateTestApp();
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app.GetTestClient(), old, SeedPassword)).StatusCode);
        // Acento e outros alfabetos seguem valendo em conta nova.
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(Admin(app, seed), Body("josé.ação@example.test"))).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_CorpoForaDoContrato_400()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = Admin(app, seed);

        static string Valid(string extra = "", string name = "\"Pessoa Nova\"", string role = "\"NONE\"") =>
            "{\"email\":\"e@example.test\",\"name\":" + name + ",\"platform_role\":" + role + extra + "}";

        var cases = new Dictionary<string, string>
        {
            ["corpo vazio"] = "",
            ["não é JSON"] = "não é json",
            ["JSON inválido"] = "{",
            ["não é objeto"] = "[]",
            ["platform_role ausente"] = "{\"email\":\"e@example.test\",\"name\":\"Pessoa\"}",
            ["email ausente"] = "{\"name\":\"Pessoa\",\"platform_role\":\"NONE\"}",
            ["papel desconhecido"] = Valid(role: "\"ROOT\""),
            ["papel em outra caixa"] = Valid(role: "\"platform_admin\""),
            ["papel que não existe"] = Valid(role: "\"SUPPORT_AGENT\""),
            ["papel numérico em texto"] = Valid(role: "\"1\""),
            ["papel nulo"] = Valid(role: "null"),
            ["papel numérico"] = Valid(role: "1"),
            ["nome com 1 caractere"] = Valid(name: "\"P\""),
            ["nome só espaços"] = Valid(name: "\"     \""),
            ["nome com 161"] = Valid(name: "\"" + new string('x', 161) + "\""),
            ["nome numérico"] = Valid(name: "123"),
            ["nome com NUL"] = Valid(name: "\"Pessoa\\u0000Nova\""),
            ["is_owner desconhecido"] = Valid(",\"is_owner\":true"),
            ["credential_mode desconhecido"] = Valid(",\"credential_mode\":\"INVITE\""),
            ["status proibido"] = Valid(",\"status\":\"ACTIVE\""),
            ["password proibido"] = Valid(",\"password\":\"SenhaEscolhida123!\""),
            ["chave duplicada"] = Valid(",\"name\":\"Outro Nome\""),
        };

        foreach (var (label, body) in cases)
        {
            var response = await client.PostAsync(UsersPath, Raw(body));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{label}: esperado 400, veio {(int)response.StatusCode}");
            var problem = await ReadAsync(response);
            Assert.Equal("ERR-VAL-001", problem.GetProperty("code").GetString());
            // T-015: o campo do corpo que falhou; sem um a apontar, a chave não aparece.
            var field = label.Split(' ')[0] switch
            {
                "platform_role" or "papel" => "platform_role",
                "email" => "email",
                "nome" or "chave" => "name",
                _ => null
            };
            Assert.Equal((label, field), (label, problem.TryGetProperty("field", out var f) ? f.GetString() : null));
        }

        Assert.Equal(2, await UserCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_ContaComum403_SemToken401_NasTresRotas_SemCriarNemEnviar()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var (_, targetId) = await CreateInviteAsync(app, seed, "alvo@example.test");
        await WaitUntil(() => mailer.Messages.Count == 1);
        var before = await LoadUserAsync(targetId);

        foreach (var (token, status, code) in new[]
                 {
                     (RegularToken(seed), HttpStatusCode.Forbidden, "ERR-CTX-007"),
                     ((string?)null, HttpStatusCode.Unauthorized, "ERR-AUTH-002"),
                 })
        {
            var client = ClientWith(app, token);
            foreach (var response in new[]
                     {
                         await CreateAsync(client, Body()),
                         await client.PostAsync(InviteUrl(targetId), EmptyObject()),
                         await client.PostAsync(ReissueUrl(targetId), EmptyObject()),
                     })
            {
                Assert.Equal(status, response.StatusCode);
                Assert.Equal(code, await ErrorCodeAsync(response));
            }
        }

        Assert.Equal(3, await UserCountAsync());
        Assert.Equal(before.PasswordHash, (await LoadUserAsync(targetId)).PasswordHash);
        Assert.Single(mailer.Messages);
        await using var db = fixture.CreateDbContext();
        Assert.Equal(1, await db.AuthAuditLogs.CountAsync(a => a.EventType == AuditEventType.INVITE_SENT));
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.TEMP_PASSWORD_REISSUED));
    }

    // ---- a senha de quem cria administrador (T-014a, ADR-27 §2.4) ----

    private static Task<HttpResponseMessage> CreateFromAsync(HttpClient client, string ip, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, UsersPath) { Content = Json(body) };
        request.Headers.Add("X-Forwarded-For", ip);
        return client.SendAsync(request);
    }

    private static async Task IsAsync(HttpResponseMessage response, HttpStatusCode status, string code, string? field = null)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"esperado {(int)status}, veio {(int)response.StatusCode}: {text}");
        Assert.Equal(code, await ErrorCodeAsync(response));
        Assert.True(field == null || text.Contains($"\"field\":\"{field}\""), text);
    }

    // Sem a senha, com ela em outro tipo ou fora da política, nada é criado nem conta falha. Na conta comum a senha não é
    // pedida, e mandá-la é chave a mais.
    [Fact(Timeout = 120000)]
    public async Task T014a_CriarAdministradorSemSenha_400_EContaComumComSenha_400()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var client = Admin(app, seed);
        const string email = "nova.pessoa@example.test", name = "Nova Pessoa";

        await IsAsync(await CreateAsync(client, new { email, name, platform_role = "PLATFORM_ADMIN" }), HttpStatusCode.BadRequest, "ERR-VAL-001", "current_password");
        await IsAsync(await CreateAsync(client, new { email, name, platform_role = "PLATFORM_ADMIN", current_password = 1 }), HttpStatusCode.BadRequest, "ERR-VAL-001", "current_password");
        await IsAsync(await CreateAsync(client, Body(role: "PLATFORM_ADMIN", password: "curta")), HttpStatusCode.UnprocessableEntity, "ERR-VAL-003");
        await IsAsync(await CreateAsync(client, new { email, name, platform_role = "NONE", current_password = SeedPassword }), HttpStatusCode.BadRequest, "ERR-VAL-001", "current_password");

        Assert.Equal(2, await UserCountAsync());
        Assert.Equal(0, (await LoadUserAsync(seed.PlatformAdminId)).FailedLoginAttempts);
        await using (var db = fixture.CreateDbContext())
        {
            Assert.False(await db.AuthAuditLogs.AnyAsync());
        }

        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(client, Body())).StatusCode);
        await WaitUntil(() => !mailer.Messages.IsEmpty);
        Assert.Single(mailer.Messages);
    }

    // Quem só tem a sessão não cria administrador: a mesma resposta com e-mail livre ou em uso, sem conta nem convite. Conta
    // como no login: a 5.ª bloqueia a origem, que então recusa a senha certa. A conta comum, dali, segue livre.
    [Fact(Timeout = 120000)]
    public async Task T014a_CriarAdministradorComSenhaErrada_401IgualParaQualquerEmail_ContaNaOrigem_SemConvite()
    {
        const string attacker = "203.0.113.7", home = "198.51.100.20", used = "comum-p@example.test";
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var client = Admin(app, seed);

        var details = new HashSet<string>();
        foreach (var (email, password) in new[]
                 {
                     ("a@example.test", NewPassword), (used, NewPassword), ("b@example.test", NewPassword), (used, NewPassword), ("c@example.test", NewPassword),
                     (used, SeedPassword), ("d@example.test", SeedPassword) // origem já bloqueada: nem com a senha certa
                 })
        {
            var refused = await CreateFromAsync(client, attacker, Body(email, role: "PLATFORM_ADMIN", password: password));
            await IsAsync(refused, HttpStatusCode.Unauthorized, "ERR-AUTH-001");
            details.Add((await ReadAsync(refused)).GetProperty("detail").GetString()!);
        }

        Assert.Single(details);
        Assert.Equal(2, await UserCountAsync());
        var admin = await LoadUserAsync(seed.PlatformAdminId);
        Assert.Equal((5, UserStatus.ACTIVE), (admin.FailedLoginAttempts, admin.Status));
        // As 7 recusas ficam na auditoria; só as 5 com a origem livre contam falha.
        Assert.Equal("7", await ScalarAsync("SELECT count(*) FROM auth_audit_log WHERE event_type = 'LOGIN_FAILED' AND metadata ->> 'origin' = 'user_creation' " +
            $"AND user_id = '{seed.PlatformAdminId}'"));
        Assert.Equal("1", await ScalarAsync("""SELECT count(*) FROM auth_audit_log WHERE metadata @> '{"origin_blocked": true}'"""));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM auth_audit_log WHERE event_type IN ('USER_CREATED', 'INVITE_SENT')"));
        Assert.Equal("1", await ScalarAsync($"SELECT count(*) FROM refresh_token WHERE user_id = '{seed.PlatformAdminId}' AND status = 'ACTIVE'"));

        Assert.Equal(HttpStatusCode.Created, (await CreateFromAsync(client, attacker, Body("comum.nova@example.test"))).StatusCode);

        // A mesma sessão, de outra origem, com a senha certa.
        await IsAsync(await CreateFromAsync(client, home, Body(used, role: "PLATFORM_ADMIN")), HttpStatusCode.Conflict, "ERR-CTX-005");
        Assert.Equal(HttpStatusCode.Created, (await CreateFromAsync(client, home, Body("d@example.test", role: "PLATFORM_ADMIN"))).StatusCode);
        await WaitUntil(() => mailer.Messages.Count >= 2);
        Assert.Equal(["comum.nova@example.test", "d@example.test"], mailer.Messages.Select(m => m.Email));
    }

    private sealed class FailOnAuditInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<AuthAuditLog>().Any() == true)
            {
                throw new InvalidOperationException("Simulated persistence failure in auth_audit_log");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_FalhaNaGravacao_500ENadaFica()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp(s => s.ConfigureDbContext<IdentityDbContext>(o => o.AddInterceptors(new FailOnAuditInterceptor())));
        await app.StartAsync();

        var response = await CreateAsync(Admin(app, seed), Body());

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(2, await UserCountAsync());
        await using var db = fixture.CreateDbContext();
        Assert.False(await db.AuthAuditLogs.AnyAsync());
    }

    private sealed class FullQueueMail : ITransactionalMail
    {
        public bool SendingEnabled => true;

        public void EnqueueCodeOrFail(MailMessageKind kind, string email, string formattedCode, TimeSpan validity) =>
            throw new ApiErrorException("ERR-SYS-002", "Dependência indisponível");

        public bool TryEnqueueEmailChangedNotice(string oldEmail, DateTimeOffset changedAt) => false;
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_FilaCheia_503ENadaFica_NaCriacaoENoReenvio()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp(s => s.AddSingleton<ITransactionalMail, FullQueueMail>());
        await app.StartAsync();

        var created = await CreateAsync(Admin(app, seed), Body());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, created.StatusCode);
        Assert.Equal("ERR-SYS-002", await ErrorCodeAsync(created));
        Assert.Equal(2, await UserCountAsync());
        await using var db = fixture.CreateDbContext();
        Assert.False(await db.AuthAuditLogs.AnyAsync());

        await ExecSqlAsync($"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = now() + interval '1 day' WHERE id = '{seed.RegularUserId}'");
        var before = await LoadUserAsync(seed.RegularUserId);
        var resent = await Admin(app, seed).PostAsync(InviteUrl(seed.RegularUserId), EmptyObject());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resent.StatusCode);
        var after = await LoadUserAsync(seed.RegularUserId);
        Assert.Equal((before.PasswordHash, before.TemporaryPasswordExpiresAt), (after.PasswordHash, after.TemporaryPasswordExpiresAt));
        Assert.False(await db.AuthAuditLogs.AnyAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_reenvio_FilaCheia_ConviteAnteriorContinuaSendoAceito()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "fila.cheia@example.test";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        var code = await InviteCodeAsync(mailer);

        await using var full = CreateTestApp(s => s.AddSingleton<ITransactionalMail, FullQueueMail>());
        await full.StartAsync();
        var resent = await Admin(full, seed).PostAsync(InviteUrl(userId), EmptyObject());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resent.StatusCode);

        var accepted = await AcceptAsync(app.GetTestClient(), email, code, NewPassword);
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
    }

    private sealed class DownCodeStore : IUserCodeStore
    {
        private static RedisConnectionException Down() => new(ConnectionFailureType.UnableToConnect, "Redis fora");

        public Task StoreAsync(UserCodeFamily family, Guid userId, StoredUserCode value, TimeSpan ttl) => throw Down();
        public Task<StoredUserCode?> ReadAsync(UserCodeFamily family, Guid userId) => throw Down();
        public Task<(PasswordResetAttempt Result, long Attempt)> RegisterAttemptAsync(UserCodeFamily family, Guid userId, int maxAttempts) => throw Down();
        public Task<bool> ConsumeAsync(UserCodeFamily family, Guid userId, StoredUserCode expected) => throw Down();
        public Task<long> RegisterRequestAsync(UserCodeFamily family, Guid userId, TimeSpan window) => throw Down();
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_senha_temporaria_RedisForaNaLimpezaDoConvite_ErroESenhaAnteriorContinuaValendo()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, email, original) = await RegisterAsync(app, seed, "redis.fora@example.test");
        var hashBefore = (await LoadUserAsync(userId)).PasswordHash;

        await using var down = CreateTestApp(s => s.AddSingleton<IUserCodeStore, DownCodeStore>());
        await down.StartAsync();
        var response = await ReissueAsync(Admin(down, seed), userId);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("ERR-SYS-002", await ErrorCodeAsync(response));
        Assert.Equal(hashBefore, (await LoadUserAsync(userId)).PasswordHash);
        var login = await LoginAsync(app.GetTestClient(), email, original);
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(login));
        await using var db = fixture.CreateDbContext();
        Assert.Equal(1, await db.AuthAuditLogs.CountAsync(a => a.EventType == AuditEventType.TEMP_PASSWORD_REISSUED));
    }

    // ---- Invalidação cruzada entre convite e senha temporária ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_reenvio_InvalidaASenhaTemporariaJaEntregue()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var (_, userId) = await CreateInviteAsync(app, seed, "cruzada.reenvio@example.test");
        var temp = (await ReadAsync(await ReissueAsync(Admin(app, seed), userId))).GetProperty("temporary_password").GetString()!;
        var anonymous = app.GetTestClient();
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(await LoginAsync(anonymous, "cruzada.reenvio@example.test", temp)));

        Assert.Equal(HttpStatusCode.Accepted, (await Admin(app, seed).PostAsync(InviteUrl(userId), EmptyObject())).StatusCode);

        var login = await LoginAsync(anonymous, "cruzada.reenvio@example.test", temp);
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(login));
    }

    [Theory(Timeout = 120000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC_005_2_senha_temporaria_ConviteAntigoFalhaNoAceite_MesmoComAChaveNoRedis(bool chaveContinuaNoRedis)
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "cruzada.aceite@example.test";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        var code = await InviteCodeAsync(mailer);
        var store = app.Services.GetRequiredService<IUserCodeStore>();
        var stored = (await store.ReadAsync(UserCodeFamily.Invite, userId))!;

        Assert.Equal(HttpStatusCode.OK, (await ReissueAsync(Admin(app, seed), userId)).StatusCode);
        if (chaveContinuaNoRedis)
        {
            // Só a impressão da senha na carga do código barra o aceite.
            await store.StoreAsync(UserCodeFamily.Invite, userId, stored, TimeSpan.FromHours(1));
        }

        var hash = (await LoadUserAsync(userId)).PasswordHash;
        var accepted = await AcceptAsync(app.GetTestClient(), email, code, NewPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, accepted.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(accepted));
        Assert.Equal(hash, (await LoadUserAsync(userId)).PasswordHash);
    }

    // ---- Reenvio do convite ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_reenvio_InexistenteOuSemTrocaPendente404_Suspensa403_PedidoMalformado400_SemEnviar()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var client = Admin(app, seed);

        // O seed comum não tem troca pendente.
        foreach (var target in new[] { seed.RegularUserId, Guid.NewGuid() })
        {
            var response = await client.PostAsync(InviteUrl(target), EmptyObject());
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("ERR-CTX-008", await ErrorCodeAsync(response));
        }

        await ExecSqlAsync($"UPDATE user_account SET status = 'SUSPENDED', must_change_password = true, temporary_password_expires_at = now() WHERE id = '{seed.RegularUserId}'");
        var suspended = await client.PostAsync(InviteUrl(seed.RegularUserId), EmptyObject());
        Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
        Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(suspended));

        var badId = await client.PostAsync($"{UsersPath}/nao-uuid/invite", EmptyObject());
        Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);
        var badBody = await client.PostAsync(InviteUrl(seed.RegularUserId), Raw("{\"x\":1}"));
        Assert.Equal(HttpStatusCode.BadRequest, badBody.StatusCode);

        await using var db = fixture.CreateDbContext();
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.INVITE_SENT));
        Assert.Null(await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, seed.RegularUserId));
        Assert.Equal(SeedHash, (await LoadUserAsync(seed.RegularUserId)).PasswordHash);
        Assert.Empty(mailer.Messages);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_reenvio_EnvioDesligado_503ErrSys002_NadaMuda()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer, sendingEnabled: false);
        await app.StartAsync();
        var userId = await CreateAccountAsync(app, seed, "desligado@example.test");
        var before = await LoadUserAsync(userId);

        var response = await Admin(app, seed).PostAsync(InviteUrl(userId), EmptyObject());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("ERR-SYS-002", await ErrorCodeAsync(response));
        var after = await LoadUserAsync(userId);
        Assert.Equal((before.PasswordHash, before.TemporaryPasswordExpiresAt), (after.PasswordHash, after.TemporaryPasswordExpiresAt));
        await using var db = fixture.CreateDbContext();
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.INVITE_SENT));
        Assert.Empty(mailer.Messages);
    }

    // ---- Senha temporária ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_senha_temporaria_200NovaSenha72hNoStore_InvalidaAAnterior_AuditoriaSemSenha()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, email, original) = await RegisterAsync(app, seed, "reemite@example.test");
        _timeProvider.Advance(TimeSpan.FromHours(10));

        var response = await ReissueAsync(Admin(app, seed), userId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("no-cache", response.Headers.Pragma.ToString());
        var body = await ReadAsync(response);
        Assert.Equal(["must_change_password", "temporary_password", "temporary_password_expires_at", "user_id"], Keys(body));
        Assert.Equal(userId.ToString("D"), body.GetProperty("user_id").GetString());
        Assert.True(body.GetProperty("must_change_password").GetBoolean());
        var fresh = body.GetProperty("temporary_password").GetString()!;
        Assert.NotEqual(original, fresh);
        Assert.Equal(20, fresh.Length);
        Assert.Equal(_timeProvider.GetUtcNow().AddHours(72).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            body.GetProperty("temporary_password_expires_at").GetString());
        // A senha só existe na resposta: nada dela na linha gravada (só o hash).
        Assert.DoesNotContain(fresh, (await LoadUserAsync(userId)).PasswordHash);

        // A anterior deixa de valer no login (401, não 403) e no EP-16; a nova pede a troca.
        var anonymous = app.GetTestClient();
        var oldLogin = await LoginAsync(anonymous, email, original);
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(oldLogin));
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChangePasswordAsync(anonymous, email, original)).StatusCode);
        var newLogin = await LoginAsync(anonymous, email, fresh);
        Assert.Equal(HttpStatusCode.Forbidden, newLogin.StatusCode);
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(newLogin));

        await using var db = fixture.CreateDbContext();
        var logs = await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.TEMP_PASSWORD_REISSUED).OrderBy(a => a.CreatedAt).ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, log =>
        {
            Assert.Equal((userId, seed.PlatformAdminId), (log.UserId!.Value, log.ActorUserId!.Value));
            Assert.Equal("{}", log.Metadata);
            Assert.DoesNotContain(fresh, log.Metadata);
            Assert.DoesNotContain(email, log.Metadata);
        });
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_senha_temporaria_InexistenteOuExcluida404_PedidoMalformado400()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = Admin(app, seed);
        var (userId, _, _) = await RegisterAsync(app, seed, "alvo.valido@example.test");

        var missing = await ReissueAsync(client, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCodeAsync(missing));

        Assert.Equal(HttpStatusCode.BadRequest, (await ReissueAsync(client, "nao-e-uuid")).StatusCode);
        foreach (var body in new[] { "", "[]", "{\"x\":1}", "não é json" })
        {
            var bad = await ReissueAsync(client, userId, body);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Equal("ERR-VAL-001", await ErrorCodeAsync(bad));
        }

        await ExecSqlAsync($"UPDATE user_account SET status = 'DELETED', status_before_delete = 'ACTIVE', deleted_at = now(), deleted_by = '{seed.PlatformAdminId}' WHERE id = '{userId}'");
        var deleted = await ReissueAsync(client, userId);
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCodeAsync(deleted));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_senha_temporaria_SemTrocaPendenteOuSuspensa_403NadaMuda()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = Admin(app, seed);

        // Sem troca pendente: a pessoa já trocou a senha pelo EP-16.
        var (doneId, doneEmail, doneTemp) = await RegisterAsync(app, seed, "ja-trocou@example.test");
        Assert.Equal(HttpStatusCode.NoContent, (await ChangePasswordAsync(app.GetTestClient(), doneEmail, doneTemp)).StatusCode);
        // Suspensa, com troca ainda pendente.
        var (suspendedId, _, _) = await RegisterAsync(app, seed, "suspensa@example.test");
        await ExecSqlAsync($"UPDATE user_account SET status = 'SUSPENDED' WHERE id = '{suspendedId}'");

        await using var db = fixture.CreateDbContext();
        var reissuedBefore = await db.AuthAuditLogs.CountAsync(a => a.EventType == AuditEventType.TEMP_PASSWORD_REISSUED);
        foreach (var target in new[] { doneId, suspendedId })
        {
            var before = await LoadUserAsync(target);
            var response = await ReissueAsync(client, target);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(response));
            var after = await LoadUserAsync(target);
            Assert.Equal((before.PasswordHash, before.UpdatedAt, before.Status), (after.PasswordHash, after.UpdatedAt, after.Status));
        }

        Assert.Equal(reissuedBefore, await db.AuthAuditLogs.CountAsync(a => a.EventType == AuditEventType.TEMP_PASSWORD_REISSUED));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_senha_temporaria_ContaLocked_VoltaActive()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, email, _) = await RegisterAsync(app, seed, "locked@example.test");
        await ExecSqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_timeProvider.GetUtcNow().AddMinutes(15):O}' WHERE id = '{userId}'");

        var response = await ReissueAsync(Admin(app, seed), userId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var user = await LoadUserAsync(userId);
        Assert.Equal(UserStatus.ACTIVE, user.Status);
        Assert.Equal(0, user.FailedLoginAttempts);
        Assert.Null(user.LockedUntil);

        // E a nova senha já funciona (login pede a troca, em vez de 401 por bloqueio).
        var login = await LoginAsync(app.GetTestClient(), email, (await ReadAsync(response)).GetProperty("temporary_password").GetString()!);
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(login));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_senha_temporaria_IF023_QuatroDesfechos_ContraOBanco()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (pendingId, _, _) = await RegisterAsync(app, seed, "if023@example.test");

        async Task<ReissueResult> CallAsync(Guid id)
        {
            using var scope = app.Services.CreateScope();
            var provisioner = scope.ServiceProvider.GetRequiredService<IUserAccountProvisioner>();
            return await provisioner.ReissueTemporaryPasswordAsync(id, provisioner.GenerateTemporaryPassword());
        }

        // Ok: LOCKED pendente volta a ACTIVE, com novo hash e nova validade.
        await ExecSqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_timeProvider.GetUtcNow().AddMinutes(15):O}' WHERE id = '{pendingId}'");
        var before = await LoadUserAsync(pendingId);
        _timeProvider.Advance(TimeSpan.FromHours(5));
        var ok = await CallAsync(pendingId);
        Assert.Equal(ReissueOutcome.Ok, ok.Outcome);
        Assert.Equal(20, ok.TemporaryPassword!.Length);
        var after = await LoadUserAsync(pendingId);
        Assert.NotEqual(before.PasswordHash, after.PasswordHash);
        Assert.Equal(_timeProvider.GetUtcNow().AddHours(72), after.TemporaryPasswordExpiresAt);
        Assert.Equal(ok.TemporaryPasswordExpiresAt, after.TemporaryPasswordExpiresAt);
        Assert.Equal((UserStatus.ACTIVE, 0, true), (after.Status, after.FailedLoginAttempts, after.MustChangePassword));
        Assert.Null(after.LockedUntil);

        // NotPending: conta sem troca pendente; nada muda.
        var (doneId, _, _) = await RegisterAsync(app, seed, "if023-done@example.test");
        await ExecSqlAsync($"UPDATE user_account SET must_change_password = false, temporary_password_expires_at = NULL WHERE id = '{doneId}'");
        var doneBefore = await LoadUserAsync(doneId);
        var notPending = await CallAsync(doneId);
        Assert.Equal(ReissueOutcome.NotPending, notPending.Outcome);
        Assert.Null(notPending.TemporaryPassword);
        var doneAfter = await LoadUserAsync(doneId);
        Assert.Equal(doneBefore.PasswordHash, doneAfter.PasswordHash);
        Assert.Equal(doneBefore.UpdatedAt, doneAfter.UpdatedAt);

        // Suspended: conta suspensa com troca pendente; nada muda.
        var (suspId, _, _) = await RegisterAsync(app, seed, "if023-susp@example.test");
        await ExecSqlAsync($"UPDATE user_account SET status = 'SUSPENDED' WHERE id = '{suspId}'");
        var suspBefore = await LoadUserAsync(suspId);
        var suspended = await CallAsync(suspId);
        Assert.Equal(ReissueOutcome.Suspended, suspended.Outcome);
        var suspAfter = await LoadUserAsync(suspId);
        Assert.Equal((suspBefore.PasswordHash, UserStatus.SUSPENDED), (suspAfter.PasswordHash, suspAfter.Status));

        // NotFound.
        var notFound = await CallAsync(Guid.NewGuid());
        Assert.Equal(ReissueOutcome.NotFound, notFound.Outcome);
        Assert.Null(notFound.TemporaryPassword);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_SemSenhaUtilizavel_EsqueciSenhaRecusaTrocaPendente()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "sem.senha@example.test";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        await WaitUntil(() => !mailer.Messages.IsEmpty);
        var inviteCode = System.Text.RegularExpressions.Regex.Match(Assert.Single(mailer.Messages).Content.Text, "[0-9A-Z]{4}-[0-9A-Z]{4}").Value;

        await using var db = fixture.CreateDbContext();
        var hashBefore = (await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId)).PasswordHash;

        // Ninguém recebeu senha: o login com qualquer senha válida no formato falha como credencial inválida.
        foreach (var password in new[] { "Qualquer-Senha-1!", "Outra-Senha-Forte-2#" })
        {
            var login = await app.GetTestClient().PostAsync("/api/v1/auth/login", new StringContent(
                JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }

        // Regressão (S-1, sem mudar o esqueci-senha): o pedido de reset da conta convidada não gera código nem envio...
        var worker = app.Services.GetServices<IHostedService>().OfType<PasswordResetWorker>().Single();
        await worker.ProcessAsync(new PasswordResetWorkItem(email, null, Guid.NewGuid()));
        Assert.Null(await app.Services.GetRequiredService<IPasswordResetCodeStore>().ReadAsync(userId));
        Assert.Equal(0, mailer.ResetCodes);

        // ...e a confirmação do reset não aceita o código do convite.
        var confirm = await app.GetTestClient().PostAsync("/api/v1/auth/password-reset/confirm", new StringContent(
            JsonSerializer.Serialize(new { email, code = inviteCode, new_password = "Nova-Senha-Forte-1!" }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, confirm.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(confirm));

        var after = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.Equal(hashBefore, after.PasswordHash);
        Assert.True(after.MustChangePassword);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_reenvio_202NovoCodigoENovoPrazo_CodigoAntigoNaoVale_InviteSentResendTrue()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "reenvio@example.test";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        await WaitUntil(() => mailer.Messages.Count == 1);
        var oldCode = CodeIn(mailer.Messages.Single().Content);

        _timeProvider.Advance(TimeSpan.FromHours(1));
        var response = await ClientWith(app, PlatformAdminToken(seed)).PostAsync(InviteUrl(userId), EmptyObject());
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{response.StatusCode}: {text}");
        var expires = _timeProvider.GetUtcNow().AddHours(72).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["invite_expires_at"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(expires, body.GetProperty("invite_expires_at").GetString());

        // Novo e-mail de convite com outro código; só o novo confere com o guardado, preso à nova impressão.
        await WaitUntil(() => mailer.Messages.Count == 2);
        var mail = mailer.Messages.Last();
        Assert.Equal((MailMessageKind.InviteCode, email), (mail.Kind, mail.Email));
        var newCode = CodeIn(mail.Content);
        Assert.NotEqual(oldCode, newCode);
        await using var db = fixture.CreateDbContext();
        var user = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.True(user.MustChangePassword);
        Assert.Equal(expires, user.TemporaryPasswordExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));
        var stored = await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, userId);
        var codes = app.Services.GetRequiredService<UserCodes>();
        Assert.True(PasswordResetCode.TryNormalize(newCode, out var normalizedNew));
        Assert.True(PasswordResetCode.TryNormalize(oldCode, out var normalizedOld));
        Assert.True(codes.Matches(stored!, normalizedNew));
        Assert.False(codes.Matches(stored!, normalizedOld));
        Assert.Equal(PasswordResetCode.Fingerprint(user.PasswordHash), stored!.Payload);

        // AC-014.7: duas linhas INVITE_SENT, a do reenvio com só {resend:true}.
        var invites = await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.UserId == userId && a.EventType == AuditEventType.INVITE_SENT)
            .OrderBy(a => a.CreatedAt).Select(a => a.Metadata).ToListAsync();
        Assert.Equal(["{\"resend\": false}", "{\"resend\": true}"], invites);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_senha_temporaria_NumaContaConvidada_ApagaOConviteEDevolveASenha()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var (_, userId) = await CreateInviteAsync(app, seed, "troca.modo@example.test");
        var store = app.Services.GetRequiredService<IUserCodeStore>();
        Assert.NotNull(await store.ReadAsync(UserCodeFamily.Invite, userId));

        var response = await ClientWith(app, PlatformAdminToken(seed)).PostAsync(
            ReissueUrl(userId), EmptyObject());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(string.IsNullOrEmpty(body.GetProperty("temporary_password").GetString()));
        Assert.Null(await store.ReadAsync(UserCodeFamily.Invite, userId));
    }

    // ---- T-038: EP-44 aceitar convite (REQ-014) ----

    private const string AcceptPath = "/api/v1/auth/invite/accept";

    private static Task<HttpResponseMessage> AcceptAsync(HttpClient client, string email, string code, string password) =>
        client.PostAsync(AcceptPath, new StringContent(
            JsonSerializer.Serialize(new { email, code, new_password = password }), Encoding.UTF8, "application/json"));

    private static async Task<string> InviteCodeAsync(InviteMailer mailer)
    {
        await WaitUntil(() => !mailer.Messages.IsEmpty);
        return System.Text.RegularExpressions.Regex.Match(mailer.Messages.Last().Content.Text, "[0-9A-Z]{4}-[0-9A-Z]{4}").Value;
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_AceitoDePontaAPonta_LoginFuncionaEAuditaSemSegredo()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "aceita@example.test";
        const string password = "Senha-Do-Convite-1!";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        var code = await InviteCodeAsync(mailer);
        var client = app.GetTestClient();

        var response = await AcceptAsync(client, email, code, password);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var user = await LoadUserAsync(userId);
        Assert.False(user.MustChangePassword);
        Assert.Null(user.TemporaryPasswordExpiresAt);
        Assert.Null(await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, userId));

        var login = await client.PostAsync("/api/v1/auth/login", new StringContent(
            JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        // Código de uso único: a repetição é o 401 genérico.
        var replay = await AcceptAsync(client, email, code, "Outra-Senha-Forte-2#");
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        await using var db = fixture.CreateDbContext();
        var accepted = Assert.Single(await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.UserId == userId && a.EventType == AuditEventType.INVITE_ACCEPTED).ToListAsync());
        Assert.Equal("{}", accepted.Metadata);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_ContaTravada_AceiteDestravaEOLoginFunciona()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "travada@example.test";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        var code = await InviteCodeAsync(mailer);
        var client = app.GetTestClient();
        await fixture.SeedLoginFailuresAsync(userId, 45, _timeProvider.GetUtcNow());
        for (var i = 0; i < 5; i++)
        {
            await LoginAsync(client, email, "Senha-Errada-1!");
        }

        Assert.Equal(UserStatus.LOCKED, (await LoadUserAsync(userId)).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await AcceptAsync(client, email, code, NewPassword)).StatusCode);

        var user = await LoadUserAsync(userId);
        Assert.Equal((UserStatus.ACTIVE, 0, (DateTimeOffset?)null), (user.Status, user.FailedLoginAttempts, user.LockedUntil));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, email, NewPassword)).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_ContaSuspensa_AceiteRecusadoESegueSuspensa()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "suspensa@example.test";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        var code = await InviteCodeAsync(mailer);
        await ExecSqlAsync($"UPDATE user_account SET status = 'SUSPENDED' WHERE id = '{userId}'");

        var response = await AcceptAsync(app.GetTestClient(), email, code, NewPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(response));
        var user = await LoadUserAsync(userId);
        Assert.Equal((UserStatus.SUSPENDED, true), (user.Status, user.MustChangePassword));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_convite_CodigoErradoVencidoEsgotadoOuContaExcluida_401Generico()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var client = app.GetTestClient();
        const string password = "Senha-Do-Convite-1!";

        var (_, wrongId) = await CreateInviteAsync(app, seed, "errado@example.test");
        var wrongCode = await InviteCodeAsync(mailer);
        var other = wrongCode.StartsWith('0') ? "1" + wrongCode[1..] : "0" + wrongCode[1..];
        var hashBefore = (await LoadUserAsync(wrongId)).PasswordHash;

        // Código errado; conta inexistente; senha fora da política (422 antes de consultar qualquer coisa).
        var wrong = await AcceptAsync(client, "errado@example.test", other, password);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(wrong));
        var unknown = await AcceptAsync(client, "ninguem@example.test", wrongCode, password);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(unknown));
        var weak = await AcceptAsync(client, "errado@example.test", wrongCode, "curta");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, weak.StatusCode);
        Assert.Equal("ERR-VAL-003", await ErrorCodeAsync(weak));

        // Esgotado: depois do máximo de tentativas o código certo também falha.
        for (var i = 0; i < 6; i++)
        {
            await AcceptAsync(client, "errado@example.test", other, password);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await AcceptAsync(client, "errado@example.test", wrongCode, password)).StatusCode);

        // Vencido: sem código no Redis.
        var (_, expiredId) = await CreateInviteAsync(app, seed, "vencido@example.test");
        var expiredCode = await InviteCodeAsync(mailer);
        var store = app.Services.GetRequiredService<IUserCodeStore>();
        await store.ConsumeAsync(UserCodeFamily.Invite, expiredId, (await store.ReadAsync(UserCodeFamily.Invite, expiredId))!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AcceptAsync(client, "vencido@example.test", expiredCode, password)).StatusCode);

        // Conta excluída com convite pendente.
        var (_, deletedId) = await CreateInviteAsync(app, seed, "excluida@example.test");
        var deletedCode = await InviteCodeAsync(mailer);
        await ExecSqlAsync($"UPDATE user_account SET status = 'DELETED', status_before_delete = 'ACTIVE', deleted_at = now(), deleted_by = '{seed.PlatformAdminId}' WHERE id = '{deletedId}'");
        var deleted = await AcceptAsync(client, "excluida@example.test", deletedCode, password);
        Assert.Equal(HttpStatusCode.Unauthorized, deleted.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(deleted));

        // Nada mudou nas contas recusadas.
        Assert.Equal(hashBefore, (await LoadUserAsync(wrongId)).PasswordHash);
        Assert.True((await LoadUserAsync(wrongId)).MustChangePassword);
        Assert.True((await LoadUserAsync(deletedId)).MustChangePassword);
        await using var db = fixture.CreateDbContext();
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.INVITE_ACCEPTED));
    }

    // ---- Lista (T-009) ----

    private WebApplicationFactory<Program> CreateFactory(Func<string, Task>? beforeRead = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(_signingKey);
                if (beforeRead is not null)
                    s.ConfigureDbContext<IdentityDbContext>(o => o.AddInterceptors(new BeforeRead(beforeRead)));
            });
        });

    private HttpClient ClientFor(WebApplicationFactory<Program> factory, Guid userId, PlatformRole role = PlatformRole.PLATFORM_ADMIN)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<ITokenIssuer>()
            .Issue(new AccessTokenClaims(userId, fixture.OpenSession(userId), role)).AccessToken);
        return client;
    }

    private async Task<Guid> InsertUserAsync(string name, string email, string status = "ACTIVE", string role = "NONE", Guid? id = null)
    {
        var userId = id ?? Guid.NewGuid();
        var deleted = status == "DELETED";
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, locked_until, deleted_at, status_before_delete, created_at, updated_at) " +
            $"VALUES (@id, @email, '{SeedHash}', @name, '{status}', '{role}', {(status == "LOCKED" ? "now() + interval '15 minutes'" : "NULL")}, " +
            $"{(deleted ? "now()" : "NULL")}, {(deleted ? "'ACTIVE'" : "NULL")}, now(), now())", conn);
        cmd.Parameters.AddWithValue("id", userId);
        cmd.Parameters.AddWithValue("email", email);
        cmd.Parameters.AddWithValue("name", name);
        await cmd.ExecuteNonQueryAsync();
        return userId;
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }

    private Task GiveAccessAsync(Guid userId, string slug, string name, int order, string role, string status = "ACTIVE") => ExecSqlAsync(
        "INSERT INTO project (id, slug, name, url, icon, status, sort_order, created_at, updated_at) " +
        $"VALUES (gen_random_uuid(), '{slug}', '{name}', 'https://{slug}.example.test', '', '{status}', {order}, now(), now()) ON CONFLICT (slug) DO NOTHING; " +
        "INSERT INTO project_access (user_id, project_id, role, created_at, created_by) " +
        $"SELECT '{userId}', id, '{role}', now(), '{userId}' FROM project WHERE slug = '{slug}'");

    private static async Task<JsonElement> ListAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync(UsersPath + query);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{query}: {response.StatusCode}");
        return await ReadAsync(response);
    }

    private static string[] Emails(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("email").GetString()!.Split('@')[0]).ToArray();

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_2_lista_traz_os_campos_do_contrato_e_todos_os_acessos()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Zilda", "zilda@example.test", role: "PLATFORM_ADMIN");
        var ana = await InsertUserAsync("Ana", "ana@example.test");
        await ExecSqlAsync($"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = now() WHERE id = '{ana}'; " +
            "INSERT INTO auth_audit_log (id, event_type, user_id, ip_address, correlation_id, created_at) " +
            "SELECT gen_random_uuid(), t, u::uuid, '0.0.0.0', gen_random_uuid(), c::timestamptz FROM (VALUES " +
            $"('LOGIN_SUCCESS', '{ana}', '2026-01-02T03:04:05Z'), ('LOGIN_SUCCESS', '{ana}', '2026-01-01T00:00:00Z'), " +
            $"('LOGIN_FAILED', '{ana}', '2026-01-03T00:00:00Z')) v(t, u, c)");
        // Fora de ordem: a lista sai por sort_order e nome, com o projeto suspenso junto.
        await GiveAccessAsync(ana, "zeta", "Zeta", 1, "USER");
        await GiveAccessAsync(ana, "suspenso", "Suspenso", 2, "USER", "SUSPENDED");
        await GiveAccessAsync(ana, "abc", "Beta", 1, "ADMIN");
        await GiveAccessAsync(ana, "primeiro", "Último nome", 0, "USER");
        await using var factory = CreateFactory();

        var response = await ClientFor(factory, admin).GetAsync(UsersPath);

        Assert.Equal((HttpStatusCode.OK, true), (response.StatusCode, response.Headers.CacheControl?.NoStore));
        Assert.Equal(
            $$"""{"items":[{"id":"{{ana}}","email":"ana@example.test","name":"Ana","platform_role":"NONE","status":"ACTIVE","pending_password_change":true,"mfa_enabled":false,"last_login_at":"2026-01-02T03:04:05Z","projects":[""" +
            """{"slug":"primeiro","role":"USER"},{"slug":"abc","role":"ADMIN"},{"slug":"zeta","role":"USER"},{"slug":"suspenso","role":"USER"}]},""" +
            $$"""{"id":"{{admin}}","email":"zilda@example.test","name":"Zilda","platform_role":"PLATFORM_ADMIN","status":"ACTIVE","pending_password_change":false,"mfa_enabled":false,"last_login_at":null,"projects":[]}],"page":1,"page_size":20,"total_items":2,"total_pages":1}""",
            await response.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_2_lista_pagina_em_ordem_estavel_com_desempate_por_id()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Zilda", "zilda@example.test", role: "PLATFORM_ADMIN");
        // Mesmo nome, gravadas fora da ordem do id.
        foreach (var n in new[] { 4, 1, 3, 2 })
            await InsertUserAsync("Ana", $"ana{n}@example.test", id: Guid.Parse($"01900000-0000-7000-8000-00000000000{n}"));
        await using var factory = CreateFactory();
        var client = ClientFor(factory, admin);

        string[] expected = ["ana1", "ana2", "ana3", "ana4", "zilda"];
        Assert.Equal(expected, Emails(await ListAsync(client)));
        var pages = new List<string>();
        foreach (var number in new[] { 1, 2, 3 })
        {
            var page = await ListAsync(client, $"?page={number}&page_size=2");
            Assert.Equal((number, 2, 5, 3), (page.GetProperty("page").GetInt32(), page.GetProperty("page_size").GetInt32(),
                page.GetProperty("total_items").GetInt32(), page.GetProperty("total_pages").GetInt32()));
            pages.AddRange(Emails(page));
        }

        Assert.Equal(expected, pages);
        Assert.Empty(Emails(await ListAsync(client, "?page=4&page_size=2")));
        Assert.Empty(Emails(await ListAsync(client, "?page=2147483647&page_size=100")));
        foreach (var query in new[] { "?page=0", "?page=x", "?page_size=101", "?page_size=" })
        {
            var refused = await client.GetAsync(UsersPath + query);
            Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001"), (refused.StatusCode, await ErrorCodeAsync(refused)));
        }
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_2_busca_por_nome_e_email_trata_curingas_como_texto()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Zilda", "zilda@example.test", role: "PLATFORM_ADMIN");
        await InsertUserAsync("Meta 100% cumprida", "porcento@example.test");
        await InsertUserAsync(@"Barra \ invertida", "barra@example.test");
        await InsertUserAsync("Bruno", "com_sublinhado@example.test");
        await using var factory = CreateFactory();
        var client = ClientFor(factory, admin);

        foreach (var (term, expected) in new[]
        {
            ("BRUNO", "com_sublinhado"), ("PORCENTO@", "porcento"), (" zilda ", "zilda"), ("nada", ""),
            ("%", "porcento"), ("_", "com_sublinhado"), (@"\", "barra"), ("0% c", "porcento")
        })
        {
            var page = await ListAsync(client, $"?q={Uri.EscapeDataString(term)}");
            Assert.True(expected == string.Join(',', Emails(page)), $"'{term}': {string.Join(',', Emails(page))}");
            Assert.Equal(expected.Length == 0 ? 0 : 1, page.GetProperty("total_items").GetInt32());
        }

        foreach (var query in new[] { "?q=", "?q=%20", "?q=a%00b", "?q=a&q=b", "?q=" + new string('a', 321) })
        {
            var refused = await client.GetAsync(UsersPath + query);
            Assert.Equal((HttpStatusCode.BadRequest, "ERR-VAL-001"), (refused.StatusCode, await ErrorCodeAsync(refused)));
        }
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_4_lista_so_para_administrador_e_sem_conta_excluida_ou_anonimizada()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        var common = await InsertUserAsync("Bruno", "bruno@example.test");
        await InsertUserAsync("Carla", "carla@example.test", "LOCKED");
        await InsertUserAsync("Davi", "davi@example.test", "SUSPENDED");
        await InsertUserAsync("Excluída", "excluida@example.test", "DELETED");
        var anonymized = await InsertUserAsync("Usuário anonimizado", "anon@example.test", "DELETED");
        await ExecSqlAsync($"UPDATE user_account SET anonymized_at = now() WHERE id = '{anonymized}'");
        await using var factory = CreateFactory();

        var page = await ListAsync(ClientFor(factory, admin));
        Assert.Equal(["admin", "bruno", "carla", "davi"], Emails(page));
        Assert.Equal(4, page.GetProperty("total_items").GetInt32());
        Assert.Equal(["ACTIVE", "ACTIVE", "LOCKED", "SUSPENDED"],
            page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("status").GetString()!));

        var refused = await ClientFor(factory, common, PlatformRole.NONE).GetAsync(UsersPath);
        Assert.Equal((HttpStatusCode.Forbidden, "ERR-CTX-007"), (refused.StatusCode, await ErrorCodeAsync(refused)));
        var anonymous = await factory.CreateClient().GetAsync(UsersPath);
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-002"), (anonymous.StatusCode, await ErrorCodeAsync(anonymous)));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_5_lista_de_excluidas_traz_so_as_que_da_para_restaurar_e_so_o_necessario()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        var common = await InsertUserAsync("Bruno", "bruno@example.test");
        var zoe = await InsertUserAsync("Zoé", "zoe@example.test", "DELETED", "PLATFORM_ADMIN");
        var ana = await InsertUserAsync("Ana", "ana@example.test", "DELETED");
        var anonymized = await InsertUserAsync("Usuário anonimizado", "anon@example.test", "DELETED");
        await ExecSqlAsync($"UPDATE user_account SET anonymized_at = now() WHERE id = '{anonymized}'; " +
            $"UPDATE user_account SET deleted_at = '2026-01-02T03:04:05Z' WHERE id IN ('{ana}', '{zoe}')");
        await using var factory = CreateFactory();
        var client = ClientFor(factory, admin);

        var response = await client.GetAsync(UsersPath + "?deleted=true");
        Assert.Equal((HttpStatusCode.OK, true), (response.StatusCode, response.Headers.CacheControl?.NoStore));
        Assert.Equal(
            $$"""{"items":[{"id":"{{ana}}","email":"ana@example.test","name":"Ana","platform_role":"NONE","deleted_at":"2026-01-02T03:04:05Z"},""" +
            $$"""{"id":"{{zoe}}","email":"zoe@example.test","name":"Zoé","platform_role":"PLATFORM_ADMIN","deleted_at":"2026-01-02T03:04:05Z"}],"page":1,"page_size":20,"total_items":2,"total_pages":1}""",
            await response.Content.ReadAsStringAsync());

        // Busca e página valem igual; deleted=false é o mesmo que não mandar.
        Assert.Equal(["zoe"], Emails(await ListAsync(client, "?deleted=true&page=2&page_size=1")));
        Assert.Equal(["ana"], Emails(await ListAsync(client, "?deleted=true&q=ana")));
        Assert.Equal(["admin", "bruno"], Emails(await ListAsync(client, "?deleted=false")));

        foreach (var query in new[] { "?deleted=", "?deleted=1", "?deleted=TRUE", "?deleted=true&deleted=false" })
        {
            var refused = await client.GetAsync(UsersPath + query);
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, $"{query}: {refused.StatusCode}");
            Assert.Equal("ERR-VAL-001", await ErrorCodeAsync(refused));
        }

        var forbidden = await ClientFor(factory, common, PlatformRole.NONE).GetAsync(UsersPath + "?deleted=true");
        Assert.Equal((HttpStatusCode.Forbidden, "ERR-CTX-007"), (forbidden.StatusCode, await ErrorCodeAsync(forbidden)));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_2_lista_nao_le_o_hash_da_senha_nem_consulta_por_conta()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        await GiveAccessAsync(admin, "planner", "Planner", 0, "USER");
        var reads = new List<string>();
        await using var factory = CreateFactory(sql => { reads.Add(sql); return Task.CompletedTask; });
        var client = ClientFor(factory, admin);

        reads.Clear();
        await ListAsync(client);
        var withOne = reads.Count;
        for (var i = 0; i < 5; i++)
            await GiveAccessAsync(await InsertUserAsync($"Conta {i}", $"conta{i}@example.test"), "planner", "Planner", 0, "USER");

        reads.Clear();
        var page = await ListAsync(client);

        Assert.All(page.GetProperty("items").EnumerateArray(), i => Assert.Equal(1, i.GetProperty("projects").GetArrayLength()));
        Assert.Equal(withOne, reads.Count);
        Assert.Contains(reads, sql => sql.Contains("project_access"));
        Assert.DoesNotContain(reads, sql => sql.Contains("password_hash"));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_2_mudancas_de_estado_da_conta_respondem_no_store()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        var ana = await InsertUserAsync("Ana", "ana@example.test");
        await using var factory = CreateFactory();
        var client = ClientFor(factory, admin);
        Task<HttpResponseMessage> Post(string action) => client.PostAsync($"{UsersPath}/{ana}/{action}", EmptyObject());
        Task<HttpResponseMessage> Delete() => client.DeleteAsync($"{UsersPath}/{ana}");

        // As repetidas saem por outro caminho do handler.
        var steps = new (string Name, HttpStatusCode Expected, Func<Task<HttpResponseMessage>> Send)[]
        {
            ("suspender", HttpStatusCode.OK, () => SetStatusAsync(client, ana, "SUSPENDED")),
            ("reativar", HttpStatusCode.OK, () => SetStatusAsync(client, ana, "ACTIVE")),
            ("destravar", HttpStatusCode.OK, () => Post("unlock")),
            ("excluir", HttpStatusCode.NoContent, Delete),
            ("excluir de novo", HttpStatusCode.NoContent, Delete),
            ("restaurar", HttpStatusCode.OK, () => Post("restore")),
            ("restaurar de novo", HttpStatusCode.OK, () => Post("restore")),
            ("anonimizar", HttpStatusCode.NoContent, () => Post("anonymize")),
            ("anonimizar de novo", HttpStatusCode.NoContent, () => Post("anonymize"))
        };
        var results = new List<string>();
        foreach (var (name, _, send) in steps)
        {
            var response = await send();
            results.Add($"{name} {(int)response.StatusCode} {response.Headers.CacheControl}");
        }

        Assert.Equal(steps.Select(s => $"{s.Name} {(int)s.Expected} no-store"), results);
    }

    // ---- Nome da conta: mesma regra do nome do projeto ----

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("\U0001F600", false)] // um caractere só, em duas unidades UTF-16
    [InlineData("Ana\nMaria", false)]
    [InlineData("Ana\r\nMaria", false)]
    [InlineData("Ana\u0007Maria", false)]
    [InlineData("Ana\u0085Maria", false)]
    [InlineData("\u202EairaM anA", false)]
    [InlineData("Ana\u2066Maria", false)]
    [InlineData("Ana\u200BMaria", false)]
    [InlineData("José D'Ávila-Conceição", true)]
    [InlineData("Zoë O’Brien", true)]
    [InlineData("Ana \U0001F600", true)]
    [InlineData("\U0001F469\u200D\U0001F469\u200D\U0001F467 Família", true)]
    public async Task AC_005_2_nome_da_conta_segue_a_regra_do_projeto_na_criacao_e_na_edicao(string name, bool accepted)
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        await using var factory = CreateFactory();
        var client = ClientFor(factory, admin);

        var created = await CreateAsync(client, Body(name: name));
        var renamed = await client.PatchAsync($"{UsersPath}/{admin}", Json(new { name }));

        if (accepted)
        {
            Assert.Equal((HttpStatusCode.Created, HttpStatusCode.OK), (created.StatusCode, renamed.StatusCode));
            Assert.Equal($"{name}|{name}", await ScalarAsync("SELECT string_agg(name, '|') FROM user_account"));
            return;
        }

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (created.StatusCode, renamed.StatusCode));
        Assert.Equal(("ERR-VAL-001", "ERR-VAL-001"), (await ErrorCodeAsync(created), await ErrorCodeAsync(renamed)));
        Assert.Equal("Admin", await ScalarAsync("SELECT string_agg(name, '|') FROM user_account"));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_2_nome_da_conta_conta_caracteres_e_nao_unidades_UTF16()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        await using var factory = CreateFactory();
        var client = ClientFor(factory, admin);
        var longest = string.Concat(Enumerable.Repeat("\U0001F600", 160));

        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(client, Body(name: longest))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"{UsersPath}/{admin}", Json(new { name = longest }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(client, Body("outra@example.test", longest + "a"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsync($"{UsersPath}/{admin}", Json(new { name = longest + "a" }))).StatusCode);
    }

    // ---- Último administrador (T-009) ----

    private static Task<HttpResponseMessage> SetStatusAsync(HttpClient client, Guid userId, string status, string? password = null) =>
        client.PatchAsync($"{UsersPath}/{userId}/status", password == null
            ? Json(new { status, reason = "Teste do último administrador" })
            : Json(new { status, reason = "Teste do último administrador", current_password = password }));

    private const string AccountsAndSessions =
        "SELECT concat_ws('|', (SELECT string_agg(t::text, ',' ORDER BY id) FROM user_account t), (SELECT string_agg(t::text, ',' ORDER BY id) FROM refresh_token t), " +
        "(SELECT count(*) FROM auth_audit_log))";

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_5_ultimo_admin_nao_e_suspenso()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        var other = await InsertUserAsync("Outro", "outro@example.test", "SUSPENDED", "PLATFORM_ADMIN"); // não conta
        var common = await InsertUserAsync("Bruno", "bruno@example.test");
        // Com troca de senha pendente também não conta. A própria conta ninguém muda: só ele chega a pedir a do último.
        var pending = await InsertUserAsync("Pendente", "pendente@example.test", role: "PLATFORM_ADMIN");
        await ExecSqlAsync($"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = now() + interval '1 day' WHERE id = '{pending}'");
        await using var factory = CreateFactory();
        var (client, pendingClient) = (ClientFor(factory, admin), ClientFor(factory, pending));
        var before = await ScalarAsync(AccountsAndSessions);

        foreach (var (actor, status) in new[] { (pendingClient, "SUSPENDED"), (client, "SUSPENDED"), (client, "ACTIVE") })
        {
            var refused = await SetStatusAsync(actor, admin, status);
            Assert.Equal((HttpStatusCode.Conflict, "ERR-CTX-009"), (refused.StatusCode, await ErrorCodeAsync(refused)));
            Assert.Equal(before, await ScalarAsync(AccountsAndSessions));
        }

        // Conta comum e reativação seguem livres; travado conta como ativo, e então dá para suspender.
        Assert.Equal(HttpStatusCode.OK, (await SetStatusAsync(client, common, "SUSPENDED")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetStatusAsync(pendingClient, admin, "ACTIVE", SeedPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetStatusAsync(client, other, "ACTIVE", SeedPassword)).StatusCode);
        await ExecSqlAsync($"UPDATE user_account SET status = 'LOCKED', locked_until = now() + interval '15 minutes' WHERE id = '{admin}'");
        Assert.Equal(HttpStatusCode.OK, (await SetStatusAsync(client, other, "SUSPENDED")).StatusCode);
    }

    /// <summary>Convidado que ainda não definiu a senha não entra, então não segura a plataforma no lugar de quem entra.</summary>
    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_5_convite_pendente_nao_conta_como_admin_ativo()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        await using var factory = CreateFactory();
        var client = ClientFor(factory, admin);
        async Task<Guid> InviteAdminAsync(string email)
        {
            var created = await CreateAsync(client, Body(email, role: "PLATFORM_ADMIN"));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            return Guid.Parse((await ReadAsync(created)).GetProperty("id").GetString()!);
        }
        var (first, second, third) = (await InviteAdminAsync("a@example.test"), await InviteAdminAsync("b@example.test"), await InviteAdminAsync("c@example.test"));
        // Convidado não entra; a sessão direta no banco existe só para alguém pedir a suspensão do último, que não é ele mesmo.
        var firstClient = ClientFor(factory, first);
        var before = await ScalarAsync(AccountsAndSessions);

        var refused = await SetStatusAsync(firstClient, admin, "SUSPENDED");

        Assert.Equal((HttpStatusCode.Conflict, "ERR-CTX-009"), (refused.StatusCode, await ErrorCodeAsync(refused)));
        Assert.Equal(before, await ScalarAsync(AccountsAndSessions));

        // Tirar quem só tem convite pendente segue livre, nas três operações.
        Assert.Equal(HttpStatusCode.OK, (await SetStatusAsync(client, first, "SUSPENDED")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{UsersPath}/{second}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"{UsersPath}/{third}/anonymize", Json(new { current_password = SeedPassword }))).StatusCode);

        // Com a senha definida, o convidado passa a contar.
        var fourth = await InviteAdminAsync("d@example.test");
        await ExecSqlAsync($"UPDATE user_account SET must_change_password = false, temporary_password_expires_at = NULL WHERE id = '{fourth}'");
        Assert.Equal(HttpStatusCode.OK, (await SetStatusAsync(ClientFor(factory, fourth), admin, "SUSPENDED")).StatusCode);
    }

    /// <summary>
    /// Ordem forçada: o teste segura as duas contas até os dois pedidos pararem em uma trava. Sem a trava da plataforma, os
    /// dois já teriam contado dois administradores, e a plataforma ficaria sem nenhum.
    /// </summary>
    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_5_suspensoes_simultaneas_deixam_um_admin()
    {
        await fixture.CleanDatabaseAsync();
        var a = await InsertUserAsync("Admin A", "a-admin@example.test", role: "PLATFORM_ADMIN");
        var b = await InsertUserAsync("Admin B", "b-admin@example.test", role: "PLATFORM_ADMIN");
        await using var factory = CreateFactory();
        var (clientA, clientB) = (ClientFor(factory, a), ClientFor(factory, b));

        var responses = await RunQueuedAsync($"SELECT id FROM user_account WHERE id IN ('{a}', '{b}') FOR UPDATE",
            () => SetStatusAsync(clientA, b, "SUSPENDED"), () => SetStatusAsync(clientB, a, "SUSPENDED"));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode));
        Assert.Equal("ERR-CTX-009", await ErrorCodeAsync(responses[1]));
        Assert.Equal("a-admin@example.test", await ScalarAsync("SELECT string_agg(email, ',') FROM user_account WHERE status = 'ACTIVE'"));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_6_suspensao_audita_quem_fez_e_sobre_quem_e_a_recusada_nao()
    {
        await fixture.CleanDatabaseAsync();
        var admin = await InsertUserAsync("Admin", "admin@example.test", role: "PLATFORM_ADMIN");
        var common = await InsertUserAsync("Bruno", "bruno@example.test");
        await using var factory = CreateFactory();
        var client = ClientFor(factory, admin);

        Assert.Equal(HttpStatusCode.Conflict, (await SetStatusAsync(client, admin, "SUSPENDED")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetStatusAsync(client, common, "SUSPENDED")).StatusCode);

        Assert.Equal($"USER_STATUS_CHANGED {admin} {common} SUSPENDED", await ScalarAsync(
            "SELECT string_agg(event_type || ' ' || actor_user_id || ' ' || user_id || ' ' || (metadata->>'status'), ',') FROM auth_audit_log"));
    }

    /// <summary>
    /// Ordem forçada: com a tabela de auditoria segura, os dois param depois de travar a conta alvo e antes de gravar o
    /// evento, cuja chave estrangeira aponta para a conta de quem pede, travada pelo outro.
    /// </summary>
    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_2_dois_administradores_renomeiam_um_ao_outro_sem_deadlock()
    {
        await fixture.CleanDatabaseAsync();
        var a = await InsertUserAsync("Admin A", "a-admin@example.test", role: "PLATFORM_ADMIN");
        var b = await InsertUserAsync("Admin B", "b-admin@example.test", role: "PLATFORM_ADMIN");
        await using var factory = CreateFactory();
        var (clientA, clientB) = (ClientFor(factory, a), ClientFor(factory, b));

        var responses = await RunQueuedAsync("LOCK TABLE auth_audit_log IN SHARE MODE",
            () => clientA.PatchAsync($"{UsersPath}/{b}", Json(new { name = "Novo B" })),
            () => clientB.PatchAsync($"{UsersPath}/{a}", Json(new { name = "Novo A" })));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], responses.Select(r => r.StatusCode));
        Assert.Equal("Novo A,Novo B", await ScalarAsync("SELECT string_agg(name, ',' ORDER BY name) FROM user_account"));
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM auth_audit_log WHERE event_type = 'USER_UPDATED'"));
    }

    /// <summary>
    /// Segura a trava, espera cada pedido ficar bloqueado (<c>pg_blocking_pids</c>) antes de mandar o seguinte e só então solta.
    /// </summary>
    private async Task<HttpResponseMessage[]> RunQueuedAsync(string holdSql, params Func<Task<HttpResponseMessage>>[] requests)
    {
        await using var holder = new NpgsqlConnection(fixture.GetConnectionString());
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand(holdSql, holder, tx))
            await cmd.ExecuteNonQueryAsync();

        var pending = new List<Task<HttpResponseMessage>>();
        foreach (var request in requests)
        {
            pending.Add(Task.Run(request));
            for (var i = 0; await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0") != $"{pending.Count}"; i++)
            {
                Assert.True(i < 500 && !pending.Any(p => p.IsCompleted), $"o pedido {pending.Count} não esperou a trava");
                await Task.Delay(20);
            }
        }

        await tx.CommitAsync();
        return await Task.WhenAll(pending);
    }
}
