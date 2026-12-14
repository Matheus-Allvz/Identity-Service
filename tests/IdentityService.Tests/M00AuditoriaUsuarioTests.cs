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
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M00AuditoriaUsuarioTests
{
    private const string Password = "PasswordSegura123!";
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
        builder.Services.AddDbContext<IdentityDbContext>((sp, options) =>
        {
            var isolation = sp.GetRequiredService<ITenantIsolation>();
            options.UseNpgsql(builder.Configuration["DB_CONNECTION_STRING"])
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));
            foreach (var interceptor in sp.GetServices<IInterceptor>())
                options.AddInterceptors(interceptor);
        });
        builder.Services.AddM11Esquema(builder.Configuration);
        builder.Services.AddM13Isolamento();

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM00Auditoria();
        return app;
    }

    private string CreateToken(Guid userId, PlatformRole platformRole = PlatformRole.NONE, OperationalScope? scope = null,
        Guid? tenantId = null, IReadOnlyList<Guid>? allowedTenants = null, IReadOnlyList<string>? permissions = null)
    {
        var issuer = new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(
            Sub: userId, FamilyId: Guid.NewGuid(), PlatformRole: platformRole,
            ViewMode: tenantId.HasValue ? ViewMode.SINGLE : ViewMode.NONE, GroupId: tenantId.HasValue ? Guid.NewGuid() : null, TenantId: tenantId,
            AllowedTenants: allowedTenants ?? (tenantId.HasValue ? [tenantId.Value] : []),
            ActiveScope: scope, Roles: [], Permissions: permissions ?? [], Act: null)).AccessToken;
    }

    private sealed record Scenario(Guid TenantA, Guid TenantB, Guid PlatformAdmin, Guid Admin, Guid Target, Guid Outsider);

    // Tenant A e B; admin e alvo em A, alvo também em B; "fora" só em B. Cinco linhas de auditoria do alvo (a mais nova primeiro).
    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var hash = new PasswordHasher().HashPassword(Password);
        var (tenantA, tenantB) = (Guid.NewGuid(), Guid.NewGuid());
        var (pa, admin, target, outsider) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "Grupo", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantA, GroupId = groupId, Cnpj = "99000001000101", LegalName = "Tenant A", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantB, GroupId = groupId, Cnpj = "99000001000202", LegalName = "Tenant B", BranchType = BranchType.BRANCH, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        foreach (var (id, email, role) in new[] { (pa, "pa@example.test", PlatformRole.PLATFORM_ADMIN), (admin, "admin@example.test", PlatformRole.NONE), (target, "alvo@example.test", PlatformRole.NONE), (outsider, "fora@example.test", PlatformRole.NONE) })
            db.UserAccounts.Add(new UserAccount { Id = id, Email = email, PasswordHash = hash, Name = email, Status = UserStatus.ACTIVE, PlatformRole = role, CreatedAt = now, UpdatedAt = now });
        foreach (var (t, u) in new[] { (tenantA, admin), (tenantA, target), (tenantB, target), (tenantB, outsider) })
            db.TenantMembers.Add(new TenantMember { Id = Guid.NewGuid(), TenantId = t, UserId = u, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });

        // t-5 (sem tenant), t-4 (A, alvo é o ator), t-3 (B), t-2 (A, com chaves proibidas), t-1 (A)
        Audit(db, AuditEventType.LOGIN_SUCCESS, target, null, null, now.AddMinutes(-5), "{\"code\":\"123\"}");
        Audit(db, AuditEventType.MEMBER_STATUS_CHANGED, outsider, target, tenantA, now.AddMinutes(-4), "{\"status\":\"SUSPENDED\",\"reason\":\"r\"}");
        Audit(db, AuditEventType.MEMBER_REMOVED, target, admin, tenantB, now.AddMinutes(-3), "{\"is_owner\":false}");
        Audit(db, AuditEventType.MEMBER_UPDATED, target, admin, tenantA, now.AddMinutes(-2),
            "{\"before\":{\"is_owner\":false},\"after\":{\"is_owner\":true},\"password\":\"p\",\"password_hash\":\"h\",\"token\":\"t\",\"email\":\"e@x\"}");
        Audit(db, AuditEventType.MEMBER_ROLES_CHANGED, target, admin, tenantA, now.AddMinutes(-1), "{\"roles_before\":[\"A\"],\"roles_after\":[\"B\"],\"code\":\"9\"}");
        await db.SaveChangesAsync();
        return new Scenario(tenantA, tenantB, pa, admin, target, outsider);
    }

    private static void Audit(IdentityDbContext db, AuditEventType type, Guid? user, Guid? actor, Guid? tenant, DateTimeOffset at, string metadata) =>
        db.AuthAuditLogs.Add(new AuthAuditLog
        {
            Id = Guid.CreateVersion7(at), EventType = type, UserId = user, ActorUserId = actor, TenantId = tenant,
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

    private HttpClient TenantAdminClient(WebApplication app, Scenario s, string[]? permissions = null) =>
        Client(app, CreateToken(s.Admin, scope: OperationalScope.TENANT_ADMIN, tenantId: s.TenantA, allowedTenants: [s.TenantA],
            permissions: permissions ?? ["auditoria:ler"]));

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
        Assert.Equal(["MEMBER_ROLES_CHANGED", "MEMBER_UPDATED", "MEMBER_REMOVED", "MEMBER_STATUS_CHANGED", "LOGIN_SUCCESS"], Types(body));
        Assert.Equal(5, body.GetProperty("total_items").GetInt64());

        var page2 = await OkAsync(await client.GetAsync(Url(s.Target, "?page=2&page_size=2")));
        Assert.Equal(["MEMBER_REMOVED", "MEMBER_STATUS_CHANGED"], Types(page2));
        Assert.Equal(3, page2.GetProperty("total_pages").GetInt64());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_2_FiltroPorTipoEPeriodoEParametroInvalido400()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = PlatformClient(app, s);

        var byType = await OkAsync(await client.GetAsync(Url(s.Target, "?event_type=MEMBER_UPDATED,LOGIN_SUCCESS")));
        Assert.Equal(["MEMBER_UPDATED", "LOGIN_SUCCESS"], Types(byType));

        var from = Uri.EscapeDataString("2026-04-19T11:56:30Z"); // entre t-4 e t-3
        var to = Uri.EscapeDataString("2026-04-19T11:57:30Z");   // entre t-3 e t-2
        var byWindow = await OkAsync(await client.GetAsync(Url(s.Target, $"?from={from}&to={to}")));
        Assert.Equal(["MEMBER_REMOVED"], Types(byWindow));

        foreach (var bad in new[] { "?event_type=NAO_EXISTE", "?event_type=", $"?from={to}&to={from}", "?from=2024-01-01T00:00:00Z&to=2026-01-01T00:00:00Z", "?from=ontem" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Url(s.Target, bad))).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_3_TenantAdminVeSoOTenantDelePlatformAdminVeTudoEIp()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var tenantBody = await OkAsync(await TenantAdminClient(app, s).GetAsync(Url(s.Target)));
        Assert.Equal(["MEMBER_ROLES_CHANGED", "MEMBER_UPDATED", "MEMBER_STATUS_CHANGED"], Types(tenantBody));
        Assert.All(tenantBody.GetProperty("items").EnumerateArray(), i =>
        {
            Assert.Equal(s.TenantA.ToString("D"), i.GetProperty("tenant_id").GetString());
            Assert.False(i.TryGetProperty("ip_address", out _));
        });

        var platformBody = await OkAsync(await PlatformClient(app, s).GetAsync(Url(s.Target)));
        Assert.Equal(5, platformBody.GetProperty("total_items").GetInt64());
        Assert.All(platformBody.GetProperty("items").EnumerateArray(), i => Assert.Equal("203.0.113.9", i.GetProperty("ip_address").GetString()));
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
        var updated = items["MEMBER_UPDATED"].GetProperty("metadata");
        Assert.Equal(["after", "before"], updated.EnumerateObject().Select(p => p.Name).Order());
        Assert.True(updated.GetProperty("after").GetProperty("is_owner").GetBoolean());
        Assert.Equal(["roles_after", "roles_before"], items["MEMBER_ROLES_CHANGED"].GetProperty("metadata").EnumerateObject().Select(p => p.Name).Order());
        Assert.Empty(items["LOGIN_SUCCESS"].GetProperty("metadata").EnumerateObject());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_5_SemPermissaoOuSemEscopoDeAdmin403ESemTokenEm401()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await TenantAdminClient(app, s, permissions: ["membro:listar"]).GetAsync(Url(s.Target))).StatusCode);
        var buyer = Client(app, CreateToken(s.Admin, scope: OperationalScope.BUYER, tenantId: s.TenantA, permissions: ["auditoria:ler"]));
        Assert.Equal(HttpStatusCode.Forbidden, (await buyer.GetAsync(Url(s.Target))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(app, null).GetAsync(Url(s.Target))).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_6_UsuarioForaDoAlcanceOuInexistente404()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        // "fora" só tem vínculo em B; o admin só alcança A.
        Assert.Equal(HttpStatusCode.NotFound, (await TenantAdminClient(app, s).GetAsync(Url(s.Outsider))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PlatformClient(app, s).GetAsync(Url(Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PlatformClient(app, s).GetAsync(Url(s.Outsider))).StatusCode);
    }
}
