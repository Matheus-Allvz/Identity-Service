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

/// <summary>EP-45 — exportar meus dados (REQ-015, T-039).</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M00ExportarDadosTests
{
    private const string Password = "PasswordSegura123!";
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M00ExportarDadosTests(TestcontainersFixture fixture) => _fixture = fixture;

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
        Guid? tenantId = null, IReadOnlyList<string>? permissions = null)
    {
        var issuer = new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(
            Sub: userId, FamilyId: Guid.NewGuid(), PlatformRole: platformRole,
            ViewMode: tenantId.HasValue ? ViewMode.SINGLE : ViewMode.NONE, GroupId: tenantId.HasValue ? Guid.NewGuid() : null, TenantId: tenantId,
            AllowedTenants: tenantId.HasValue ? [tenantId.Value] : [],
            ActiveScope: scope, Roles: [], Permissions: permissions ?? [], Act: null)).AccessToken;
    }

    private sealed record Scenario(Guid TenantA, Guid TenantB, Guid PlatformAdmin, Guid Admin, Guid Target, Guid Other, string TargetHash);

    // Alvo com vínculo em A (dono, com papel) e em B; admin de A; "outro" só em A. Três linhas de auditoria do alvo e uma do outro.
    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var hash = new PasswordHasher().HashPassword(Password);
        var (tenantA, tenantB) = (Guid.NewGuid(), Guid.NewGuid());
        var (pa, admin, target, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "Grupo", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantA, GroupId = groupId, Cnpj = "99000001000101", LegalName = "Tenant A", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantB, GroupId = groupId, Cnpj = "99000001000202", LegalName = "Tenant B", BranchType = BranchType.BRANCH, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        foreach (var (id, email, role) in new[] { (pa, "pa@example.test", PlatformRole.PLATFORM_ADMIN), (admin, "admin@example.test", PlatformRole.NONE), (target, "alvo@example.test", PlatformRole.NONE), (other, "outro@example.test", PlatformRole.NONE) })
            db.UserAccounts.Add(new UserAccount { Id = id, Email = email, PasswordHash = hash, Name = "Nome " + email, Status = UserStatus.ACTIVE, PlatformRole = role, CreatedAt = now, UpdatedAt = now });
        var memberA = Guid.NewGuid();
        db.TenantMembers.Add(new TenantMember { Id = memberA, TenantId = tenantA, UserId = target, IsOwner = true, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.TenantMembers.Add(new TenantMember { Id = Guid.NewGuid(), TenantId = tenantB, UserId = target, Status = EntityStatus.SUSPENDED, CreatedAt = now.AddSeconds(1), UpdatedAt = now });
        db.TenantMembers.Add(new TenantMember { Id = Guid.NewGuid(), TenantId = tenantA, UserId = admin, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.TenantMembers.Add(new TenantMember { Id = Guid.NewGuid(), TenantId = tenantA, UserId = other, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        var seededRole = await db.Roles.OrderBy(r => r.Name).FirstAsync();
        db.MemberRoles.Add(new MemberRole { Id = Guid.NewGuid(), TenantId = tenantA, TenantMemberId = memberA, RoleId = seededRole.Id, CreatedAt = now });

        Audit(db, AuditEventType.LOGIN_SUCCESS, target, null, null, now.AddMinutes(-3), "{\"code\":\"123\"}");
        Audit(db, AuditEventType.MEMBER_UPDATED, target, admin, tenantB, now.AddMinutes(-2),
            "{\"before\":{\"is_owner\":false},\"after\":{\"is_owner\":true},\"password_hash\":\"h\",\"token\":\"t\"}");
        Audit(db, AuditEventType.MEMBER_REMOVED, other, target, tenantA, now.AddMinutes(-1), "{\"is_owner\":false}");
        Audit(db, AuditEventType.LOGIN_SUCCESS, other, null, null, now.AddMinutes(-1), "{}");
        await db.SaveChangesAsync();
        return new Scenario(tenantA, tenantB, pa, admin, target, other, hash);
    }

    private static void Audit(IdentityDbContext db, AuditEventType type, Guid? user, Guid? actor, Guid? tenant, DateTimeOffset at, string metadata) =>
        db.AuthAuditLogs.Add(new AuthAuditLog
        {
            Id = Guid.CreateVersion7(at), EventType = type, UserId = user, ActorUserId = actor, TenantId = tenant,
            IpAddress = "203.0.113.9", CorrelationId = Guid.NewGuid(), Metadata = metadata, CreatedAt = at
        });

    private HttpClient Client(WebApplication app, string token)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string Url(Guid userId) => $"/api/v1/users/{userId:D}/data-export";

    private async Task<string[]> ExportAuditAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        var metadata = await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.DATA_EXPORTED && a.UserId == userId)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => a.Metadata!).ToListAsync();
        return metadata.Select(m => JsonDocument.Parse(m).RootElement.GetProperty("requested_by").GetString()!).ToArray();
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_1_TitularExporta_ContaVinculosEAuditoriaComIp_DownloadEAuditoriaSelf()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        // Token só com o tenant A: a exportação traz também o vínculo em B.
        var response = await Client(app, CreateToken(s.Target, scope: OperationalScope.BUYER, tenantId: s.TenantA)).GetAsync(Url(s.Target));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains("application/json", response.Content.Headers.ContentType?.ToString());

        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal("2026-04-19T12:00:00Z", body.GetProperty("generated_at").GetString());
        var user = body.GetProperty("user");
        Assert.Equal(["created_at", "email", "name", "platform_role", "status", "updated_at", "user_id"], user.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("alvo@example.test", user.GetProperty("email").GetString());

        var memberships = body.GetProperty("memberships").EnumerateArray().ToArray();
        Assert.Equal([s.TenantA.ToString("D"), s.TenantB.ToString("D")], memberships.Select(m => m.GetProperty("tenant_id").GetString()));
        Assert.Equal("Tenant B", memberships[1].GetProperty("legal_name").GetString());
        Assert.Equal("SUSPENDED", memberships[1].GetProperty("member_status").GetString());
        Assert.True(memberships[0].GetProperty("is_owner").GetBoolean());
        Assert.Single(memberships[0].GetProperty("roles").EnumerateArray());

        var events = body.GetProperty("audit_events").EnumerateArray().ToArray();
        Assert.Equal(["MEMBER_REMOVED", "MEMBER_UPDATED", "LOGIN_SUCCESS"], events.Select(e => e.GetProperty("event_type").GetString()));
        Assert.All(events, e => Assert.Equal("203.0.113.9", e.GetProperty("ip_address").GetString()));
        Assert.False(body.GetProperty("audit_events_truncated").GetBoolean());

        Assert.Equal(["SELF"], await ExportAuditAsync(s.Target));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_2_Exportacao_SemHashTokenCodigoNemSegredo()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var text = await (await Client(app, CreateToken(s.Target)).GetAsync(Url(s.Target))).Content.ReadAsStringAsync();
        foreach (var forbidden in new[] { s.TargetHash, "password", "\"token\"", "\"code\"", "secret", "outro@example.test" })
            Assert.DoesNotContain(forbidden, text);
        var updated = JsonDocument.Parse(text).RootElement.GetProperty("audit_events").EnumerateArray()
            .Single(e => e.GetProperty("event_type").GetString() == "MEMBER_UPDATED").GetProperty("metadata");
        Assert.Equal(["after", "before"], updated.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_3_TerceiroOuTenantAdmin403_PlatformAdminExportaComRequestedBy()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(app, CreateToken(s.Other, scope: OperationalScope.BUYER, tenantId: s.TenantA)).GetAsync(Url(s.Target))).StatusCode);
        var tenantAdmin = Client(app, CreateToken(s.Admin, scope: OperationalScope.TENANT_ADMIN, tenantId: s.TenantA, permissions: ["auditoria:ler", "membro:listar"]));
        Assert.Equal(HttpStatusCode.Forbidden, (await tenantAdmin.GetAsync(Url(s.Target))).StatusCode);
        Assert.Empty(await ExportAuditAsync(s.Target));

        var platform = Client(app, CreateToken(s.PlatformAdmin, PlatformRole.PLATFORM_ADMIN));
        Assert.Equal(HttpStatusCode.OK, (await platform.GetAsync(Url(s.Target))).StatusCode);
        Assert.Equal(["PLATFORM_ADMIN"], await ExportAuditAsync(s.Target));
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync(Url(Guid.NewGuid()))).StatusCode);
    }
}
