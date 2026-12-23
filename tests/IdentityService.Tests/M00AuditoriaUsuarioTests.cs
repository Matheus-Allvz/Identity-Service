using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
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
using Xunit;

namespace IdentityService.Tests;

[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M00AuditoriaUsuarioTests
{
    private const string Password = "PasswordSegura123!";
    private static readonly Guid Project = Guid.Parse("01900000-0000-7000-8000-0000000000f1");
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M00AuditoriaUsuarioTests(TestcontainersFixture fixture) => _fixture = fixture;

    private WebApplication CreateTestApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM11Esquema(builder.Configuration);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM00Auditoria();
        return app;
    }

    private string CreateToken(Guid userId, PlatformRole platformRole = PlatformRole.NONE)
    {
        var issuer = new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(Sub: userId, FamilyId: _fixture.OpenSession(userId), PlatformRole: platformRole)).AccessToken;
    }

    private sealed record Scenario(Guid PlatformAdmin, Guid Target, Guid Other);

    // Cinco linhas de auditoria do alvo (a mais nova primeiro na leitura) e uma só do outro.
    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var hash = new PasswordHasher().HashPassword(Password);
        var (pa, target, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = _fixture.CreateDbContext();
        foreach (var (id, email, role) in new[] { (pa, "pa@example.test", PlatformRole.PLATFORM_ADMIN), (target, "alvo@example.test", PlatformRole.NONE), (other, "outro@example.test", PlatformRole.NONE) })
            db.UserAccounts.Add(new UserAccount { Id = id, Email = email, PasswordHash = hash, Name = email, Status = UserStatus.ACTIVE, PlatformRole = role, CreatedAt = now, UpdatedAt = now });

        // t-5 (sem ator), t-4 (alvo é o ator), t-3, t-2 e t-1 (com chaves proibidas)
        Audit(db, AuditEventType.LOGIN_SUCCESS, target, null, now.AddMinutes(-5), "{\"code\":\"123\"}");
        Audit(db, AuditEventType.SESSIONS_LISTED, other, target, now.AddMinutes(-4), "{\"sessions_count\":2}");
        Audit(db, AuditEventType.USER_UNLOCKED, target, pa, now.AddMinutes(-3), "{}");
        Audit(db, AuditEventType.USER_UPDATED, target, pa, now.AddMinutes(-2),
            "{\"field\":\"name\",\"old_name\":\"A\",\"new_name\":\"B\",\"password\":\"p\",\"password_hash\":\"h\",\"token\":\"t\",\"email\":\"e@x\"}");
        Audit(db, AuditEventType.SESSION_REVOKED, target, pa, now.AddMinutes(-1), "{\"scope\":\"ALL\",\"sessions_revoked\":2,\"code\":\"9\"}", Project);
        Audit(db, AuditEventType.LOGIN_SUCCESS, other, null, now.AddMinutes(-1), "{}");
        await db.SaveChangesAsync();
        return new Scenario(pa, target, other);
    }

    private static void Audit(IdentityDbContext db, AuditEventType type, Guid? user, Guid? actor, DateTimeOffset at, string metadata, Guid? project = null) =>
        db.AuthAuditLogs.Add(new AuthAuditLog
        {
            Id = Guid.CreateVersion7(at), EventType = type, UserId = user, ActorUserId = actor, ProjectId = project,
            IpAddress = "203.0.113.9", CorrelationId = Guid.NewGuid(), Metadata = metadata, CreatedAt = at
        });

    private HttpClient Client(WebApplication app, string? token)
    {
        var client = app.GetTestClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private HttpClient PlatformClient(WebApplication app, Scenario s) => Client(app, CreateToken(s.PlatformAdmin, PlatformRole.PLATFORM_ADMIN));

    private static string Url(Guid userId, string query = "") => $"/api/v1/users/{userId:D}/audit-events{query}";

    private static async Task<JsonElement> OkAsync(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static string[] Types(JsonElement body) =>
        body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("event_type").GetString()!).ToArray();

    [Fact(Timeout = 120000)]
    public async Task AC_011_1_OrdemDoMaisRecenteComoAtorOuAlvoEPaginacao()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = PlatformClient(app, s);

        var body = await OkAsync(await client.GetAsync(Url(s.Target)));
        Assert.Equal(["SESSION_REVOKED", "USER_UPDATED", "USER_UNLOCKED", "SESSIONS_LISTED", "LOGIN_SUCCESS"], Types(body));
        Assert.Equal(5, body.GetProperty("total_items").GetInt64());

        var page2 = await OkAsync(await client.GetAsync(Url(s.Target, "?page=2&page_size=2")));
        Assert.Equal(["USER_UNLOCKED", "SESSIONS_LISTED"], Types(page2));
        Assert.Equal(3, page2.GetProperty("total_pages").GetInt64());
    }

    /// <summary>Deslocamento acima de int: truncado, ficava negativo (500) ou voltava à página 1.</summary>
    [Theory(Timeout = 120000)]
    [InlineData("?page=2147483647&page_size=100")]
    [InlineData("?page=1073741825&page_size=4")]
    public async Task AC_011_1_PaginaAlemDoFim_VemVazia(string query)
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var body = await OkAsync(await PlatformClient(app, s).GetAsync(Url(s.Target, query)));

        Assert.Empty(Types(body));
        Assert.Equal(5, body.GetProperty("total_items").GetInt64());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_2_FiltroPorTipoEPeriodoEParametroInvalido400()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = PlatformClient(app, s);

        var byType = await OkAsync(await client.GetAsync(Url(s.Target, "?event_type=USER_UPDATED,LOGIN_SUCCESS")));
        Assert.Equal(["USER_UPDATED", "LOGIN_SUCCESS"], Types(byType));

        var from = Uri.EscapeDataString("2026-04-19T11:56:30Z"); // entre t-4 e t-3
        var to = Uri.EscapeDataString("2026-04-19T11:57:30Z");   // entre t-3 e t-2
        var byWindow = await OkAsync(await client.GetAsync(Url(s.Target, $"?from={from}&to={to}")));
        Assert.Equal(["USER_UNLOCKED"], Types(byWindow));

        foreach (var bad in new[] { "?event_type=NAO_EXISTE", "?event_type=", $"?from={to}&to={from}", "?from=2024-01-01T00:00:00Z&to=2026-01-01T00:00:00Z", "?from=ontem" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Url(s.Target, bad))).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_3_PlatformAdminVeTudoComIp()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var body = await OkAsync(await PlatformClient(app, s).GetAsync(Url(s.Target)));
        Assert.Equal(5, body.GetProperty("total_items").GetInt64());
        Assert.All(body.GetProperty("items").EnumerateArray(), i => Assert.Equal("203.0.113.9", i.GetProperty("ip_address").GetString()));
        Assert.Equal([Project.ToString("D"), null, null, null, null],
            body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("project_id").GetString()));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_4_MetadataSoComChavesPermitidasPorTipo()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var body = await OkAsync(await PlatformClient(app, s).GetAsync(Url(s.Target)));
        var text = body.GetRawText();
        foreach (var forbidden in new[] { "password", "password_hash", "\"token\"", "\"code\"", "\"email\"", "e@x" })
            Assert.DoesNotContain(forbidden, text);

        var items = body.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("event_type").GetString()!);
        var updated = items["USER_UPDATED"].GetProperty("metadata");
        Assert.Equal(["field", "new_name", "old_name"], updated.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("B", updated.GetProperty("new_name").GetString());
        Assert.Equal(["scope", "sessions_revoked"], items["SESSION_REVOKED"].GetProperty("metadata").EnumerateObject().Select(p => p.Name).Order());
        Assert.Empty(items["LOGIN_SUCCESS"].GetProperty("metadata").EnumerateObject());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_5_ContaComumMesmoTitular403ESemTokenEm401()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        foreach (var caller in new[] { s.Other, s.Target })
        {
            var response = await Client(app, CreateToken(caller)).GetAsync(Url(s.Target));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("ERR-CTX-007", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(app, null).GetAsync(Url(s.Target))).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_6_UsuarioInexistente404()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await PlatformClient(app, s).GetAsync(Url(Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PlatformClient(app, s).GetAsync(Url(s.Other))).StatusCode);
    }
}
