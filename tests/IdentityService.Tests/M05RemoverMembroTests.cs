using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M03Contexto;
using IdentityService.Modules.M04Tenants;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M06Impersonation;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M12EstadoTenant;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;


[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M05RemoverMembroTests
{
    private static readonly Guid GroupManager = Guid.Parse("01900000-0000-7000-8000-000000000004");
    private static readonly Guid BuyerOperator = Guid.Parse("01900000-0000-7000-8000-000000000001");
    private static readonly Guid SupplierSales = Guid.Parse("01900000-0000-7000-8000-000000000002");
    private static readonly Guid CarrierDispatcher = Guid.Parse("01900000-0000-7000-8000-000000000003");
    private const string Password = "PasswordSegura123!";
    private readonly PasswordHasher _passwordHasher = new();

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M05RemoverMembroTests(TestcontainersFixture fixture)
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
        builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);

        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM01Login();
        builder.Services.AddM02Refresh();
        builder.Services.AddM03Contexto();
        builder.Services.AddM04Tenants();
        builder.Services.AddM05Membros();
        builder.Services.AddM06Impersonation();
        builder.Services.AddM07Chaves();
        builder.Services.AddM08Acessos();
        builder.Services.AddM09Logout();
        builder.Services.AddM10EstadoUsuario();
        builder.Services.AddDbContext<IdentityDbContext>((sp, options) =>
        {
            var isolation = sp.GetRequiredService<ITenantIsolation>();
            var connStr = builder.Configuration["DB_CONNECTION_STRING"];
            options.UseNpgsql(connStr)
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));

            var interceptors = sp.GetServices<IInterceptor>();
            foreach (var interceptor in interceptors)
            {
                options.AddInterceptors(interceptor);
            }
        });
        builder.Services.AddM11Esquema(builder.Configuration);
        builder.Services.AddM12EstadoTenant();
        builder.Services.AddM13Isolamento();
        builder.Services.AddM14Eventos(builder.Configuration);

        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM02Refresh();
        app.MapM03Contexto();
        app.MapM04Tenants();
        app.MapM05Membros();
        app.MapM06Impersonation();
        app.MapM07Chaves();
        app.MapM09Logout();
        app.MapM10EstadoUsuario();
        app.MapM12EstadoTenant();

        return app;
    }

    private TokenIssuer CreateIssuer()
    {
        return new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build());
    }

    private string CreateToken(
        Guid userId,
        PlatformRole platformRole = PlatformRole.NONE,
        OperationalScope? scope = null,
        Guid? groupId = null,
        Guid? tenantId = null,
        IReadOnlyList<Guid>? allowedTenants = null,
        IReadOnlyList<string>? roles = null,
        IReadOnlyList<string>? permissions = null,
        ActorClaim? act = null)
    {
        var issuer = CreateIssuer();
        var claims = new AccessTokenClaims(
            Sub: userId,
            FamilyId: act is null ? Guid.NewGuid() : null,
            PlatformRole: platformRole,
            ViewMode: tenantId.HasValue ? ViewMode.SINGLE : ViewMode.NONE,
            GroupId: groupId,
            TenantId: tenantId,
            AllowedTenants: allowedTenants ?? (tenantId.HasValue ? [tenantId.Value] : []),
            ActiveScope: scope,
            Roles: roles ?? [],
            Permissions: permissions ?? [],
            Act: act
        );
        return issuer.Issue(claims).AccessToken;
    }


    // Cenário: tenant A (escopos TENANT_ADMIN, BUYER e SUPPLIER ativos; CARRIER inativo) e tenant B (BUYER), mesmo grupo.
    // Admin = membro de A com GROUP_MANAGER. Alvo = membro de A e de B com BUYER_OPERATOR, uma família de refresh em cada.
    private sealed record Scenario(
        Guid GroupId, Guid TenantA, Guid TenantB, Guid AdminUserId, Guid AdminMemberId,
        Guid TargetUserId, Guid TargetMemberA, Guid TargetMemberB, Guid FamilyA, Guid FamilyB,
        string RefreshA, string RefreshB, Guid DeletedMemberA, Guid PlatformAdminId);

    private static string RawRefresh(char c) => new(c, 43);

    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var hash = _passwordHasher.HashPassword(Password);

        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "Grupo", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantA, GroupId = groupId, Cnpj = "99000001000101", LegalName = "Tenant A", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantB, GroupId = groupId, Cnpj = "99000001000202", LegalName = "Tenant B", BranchType = BranchType.BRANCH, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        foreach (var (scope, active) in new[] { (OperationalScope.TENANT_ADMIN, true), (OperationalScope.BUYER, true), (OperationalScope.SUPPLIER, true), (OperationalScope.CARRIER, false) })
            db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = tenantA, Scope = scope, IsActive = active, CreatedAt = now });
        db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = tenantB, Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });

        var adminUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var deletedUserId = Guid.NewGuid();
        var platformAdminId = Guid.NewGuid();
        db.UserAccounts.AddRange(
            new UserAccount { Id = platformAdminId, Email = "plataforma@example.test", PasswordHash = hash, Name = "Plataforma", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now },
            new UserAccount { Id = adminUserId, Email = "admin@example.test", PasswordHash = hash, Name = "Admin", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now },
            new UserAccount { Id = targetUserId, Email = "alvo@example.test", PasswordHash = hash, Name = "Alvo", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now },
            new UserAccount { Id = deletedUserId, Email = "excluido@example.test", PasswordHash = hash, Name = "Excluído", Status = UserStatus.DELETED, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now, DeletedAt = now, StatusBeforeDelete = UserStatus.ACTIVE });

        var adminMemberId = Guid.NewGuid();
        var targetMemberA = Guid.NewGuid();
        var targetMemberB = Guid.NewGuid();
        var deletedMemberA = Guid.NewGuid();
        db.TenantMembers.AddRange(
            new TenantMember { Id = adminMemberId, TenantId = tenantA, UserId = adminUserId, IsOwner = true, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now },
            new TenantMember { Id = targetMemberA, TenantId = tenantA, UserId = targetUserId, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now },
            new TenantMember { Id = targetMemberB, TenantId = tenantB, UserId = targetUserId, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now },
            new TenantMember { Id = deletedMemberA, TenantId = tenantA, UserId = deletedUserId, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.MemberRoles.AddRange(
            new MemberRole { Id = Guid.NewGuid(), TenantId = tenantA, TenantMemberId = adminMemberId, RoleId = GroupManager, CreatedAt = now },
            new MemberRole { Id = Guid.NewGuid(), TenantId = tenantA, TenantMemberId = targetMemberA, RoleId = BuyerOperator, CreatedAt = now },
            new MemberRole { Id = Guid.NewGuid(), TenantId = tenantB, TenantMemberId = targetMemberB, RoleId = BuyerOperator, CreatedAt = now },
            new MemberRole { Id = Guid.NewGuid(), TenantId = tenantA, TenantMemberId = deletedMemberA, RoleId = BuyerOperator, CreatedAt = now });

        var familyA = Guid.NewGuid();
        var familyB = Guid.NewGuid();
        db.RefreshTokens.Add(Refresh(familyA, targetUserId, groupId, tenantA, RawRefresh('a'), now));
        db.RefreshTokens.Add(Refresh(familyB, targetUserId, groupId, tenantB, RawRefresh('b'), now));
        await db.SaveChangesAsync();

        return new Scenario(groupId, tenantA, tenantB, adminUserId, adminMemberId, targetUserId, targetMemberA, targetMemberB,
            familyA, familyB, RawRefresh('a'), RawRefresh('b'), deletedMemberA, platformAdminId);
    }

    private static RefreshToken Refresh(Guid familyId, Guid userId, Guid groupId, Guid tenantId, string raw, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        FamilyId = familyId,
        UserId = userId,
        TokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw))),
        Status = RefreshTokenStatus.ACTIVE,
        ViewMode = ViewMode.SINGLE,
        GroupId = groupId,
        ActiveTenantId = tenantId,
        AllowedTenants = [tenantId],
        ActiveScope = OperationalScope.BUYER,
        CreatedAt = now,
        ExpiresAt = now.AddDays(7)
    };

    private async Task<string[]> GroupManagerPermissionsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Roles.AsNoTracking().SingleAsync(r => r.Id == GroupManager)).Permissions;
    }

    private HttpClient AdminClient(WebApplication app, Scenario s, IReadOnlyList<string>? permissions = null, ActorClaim? act = null)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(
            s.AdminUserId, scope: OperationalScope.TENANT_ADMIN, groupId: s.GroupId, tenantId: s.TenantA,
            allowedTenants: [s.TenantA], roles: ["GROUP_MANAGER"], permissions: permissions ?? ["membro:remover"], act: act));
        return client;
    }

    private HttpClient PlatformClient(WebApplication app, Scenario s)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            CreateToken(s.PlatformAdminId, platformRole: PlatformRole.PLATFORM_ADMIN));
        return client;
    }

    private static string Url(Guid tenantId, Guid memberId) => $"/api/v1/tenants/{tenantId:D}/members/{memberId:D}";

    private static StringContent Body(params Guid[] roleIds) => Json(new { role_ids = roleIds.Select(r => r.ToString("D")).ToArray() });

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {text}");
        Assert.Contains(code, text);
    }

    private async Task<Guid[]> RolesOfAsync(Guid memberId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.MemberRoles.AsNoTracking().Where(r => r.TenantMemberId == memberId).Select(r => r.RoleId).OrderBy(r => r).ToArrayAsync();
    }

    private async Task<RefreshTokenStatus> FamilyStatusAsync(Guid familyId)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.RefreshTokens.AsNoTracking().SingleAsync(r => r.FamilyId == familyId)).Status;
    }

    private async Task<int> RolesChangedAuditsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.AuthAuditLogs.AsNoTracking().CountAsync(a => a.EventType == AuditEventType.MEMBER_ROLES_CHANGED);
    }
    private async Task<int> CountAsync<T>(Func<IdentityDbContext, IQueryable<T>> q)
    {
        await using var db = _fixture.CreateDbContext();
        return await q(db).CountAsync();
    }

    private Task<int> AuditsAsync() => CountAsync(db => db.AuthAuditLogs.Where(a => a.EventType == AuditEventType.MEMBER_REMOVED));

    private async Task<HttpResponseMessage> LoginAsync(WebApplication app, Scenario s)
        => await app.GetTestClient().PostAsync("/api/v1/auth/login", Json(new
        {
            email = "alvo@example.test",
            password = Password,
            target_tenant_id = s.TenantA.ToString("D"),
            target_scope = "BUYER"
        }));

    [Fact(Timeout = 120000)]
    public async Task AC_004_1_a_004_4_RemoveVinculoEPapeis_MantemContaEOutrosTenants_EncerraSessoesNoTenant()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await AdminClient(app, s).DeleteAsync(Url(s.TenantA, s.TargetMemberA));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // AC-004.1 e AC-004.2: vínculo e papéis do tenant A somem; conta e vínculo em B ficam.
        Assert.Equal(0, await CountAsync(db => db.TenantMembers.Where(m => m.Id == s.TargetMemberA)));
        Assert.Equal(0, await CountAsync(db => db.MemberRoles.Where(r => r.TenantMemberId == s.TargetMemberA)));
        Assert.Equal(1, await CountAsync(db => db.TenantMembers.Where(m => m.Id == s.TargetMemberB)));
        Assert.Equal(1, await CountAsync(db => db.MemberRoles.Where(r => r.TenantMemberId == s.TargetMemberB)));
        Assert.Equal(1, await CountAsync(db => db.UserAccounts.Where(u => u.Id == s.TargetUserId && u.Status == UserStatus.ACTIVE)));

        // AC-004.3: família de A revogada, a de B ativa.
        Assert.Equal(RefreshTokenStatus.REVOKED, await FamilyStatusAsync(s.FamilyA));
        Assert.Equal(RefreshTokenStatus.ACTIVE, await FamilyStatusAsync(s.FamilyB));

        // AC-004.4: login no tenant removido → ERR-CTX-001.
        await AssertErrorAsync(await LoginAsync(app, s), HttpStatusCode.Forbidden, "ERR-CTX-001");
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_5_UltimoAdministrador_409SemGravarNada()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        await AssertErrorAsync(await PlatformClient(app, s).DeleteAsync(Url(s.TenantA, s.AdminMemberId)), HttpStatusCode.Conflict, "ERR-CTX-009");
        Assert.Equal(1, await CountAsync(db => db.TenantMembers.Where(m => m.Id == s.AdminMemberId)));
        Assert.Equal(0, await AuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_6_Auditoria_GravaAtorUsuarioTenantEMetadados()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await AdminClient(app, s).DeleteAsync(Url(s.TenantA, s.TargetMemberA))).StatusCode);

        await using var db = _fixture.CreateDbContext();
        var audit = await db.AuthAuditLogs.AsNoTracking().SingleAsync(a => a.EventType == AuditEventType.MEMBER_REMOVED);
        Assert.Equal(s.TargetUserId, audit.UserId);
        Assert.Equal(s.AdminUserId, audit.ActorUserId);
        Assert.Equal(s.TenantA, audit.TenantId);
        var meta = JsonDocument.Parse(audit.Metadata).RootElement;
        Assert.Equal([BuyerOperator.ToString("D")], meta.GetProperty("roles_before").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.False(meta.GetProperty("is_owner").GetBoolean());
        Assert.Equal(1, meta.GetProperty("sessions_revoked").GetInt32());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_7_VinculoInexistenteOuDeOutroTenant_404_ESegundoDelete404()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var admin = AdminClient(app, s);

        await AssertErrorAsync(await admin.DeleteAsync(Url(s.TenantA, Guid.NewGuid())), HttpStatusCode.NotFound, "ERR-CTX-008");
        await AssertErrorAsync(await admin.DeleteAsync(Url(s.TenantA, s.TargetMemberB)), HttpStatusCode.NotFound, "ERR-CTX-008");
        await AssertErrorAsync(await admin.DeleteAsync(Url(s.TenantA, s.DeletedMemberA)), HttpStatusCode.NotFound, "ERR-CTX-008");

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(Url(s.TenantA, s.TargetMemberA))).StatusCode);
        await AssertErrorAsync(await admin.DeleteAsync(Url(s.TenantA, s.TargetMemberA)), HttpStatusCode.NotFound, "ERR-CTX-008");
        Assert.Equal(1, await AuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_8_AC_004_10_SemPermissaoOuComAct_403SemGravarNada()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        await AssertErrorAsync(await AdminClient(app, s, permissions: ["membro:editar"]).DeleteAsync(Url(s.TenantA, s.TargetMemberA)), HttpStatusCode.Forbidden, "ERR-CTX-007");
        var act = new ActorClaim(s.PlatformAdminId, "TKT-1");
        await AssertErrorAsync(await AdminClient(app, s, act: act).DeleteAsync(Url(s.TenantA, s.TargetMemberA)), HttpStatusCode.Forbidden, "ERR-CTX-007");

        Assert.Equal(1, await CountAsync(db => db.TenantMembers.Where(m => m.Id == s.TargetMemberA)));
        Assert.Equal(RefreshTokenStatus.ACTIVE, await FamilyStatusAsync(s.FamilyA));
        Assert.Equal(0, await AuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_9_MesmoUsuarioVinculadoDeNovo_201()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await AdminClient(app, s).DeleteAsync(Url(s.TenantA, s.TargetMemberA))).StatusCode);

        var response = await PlatformClient(app, s).PostAsync($"/api/v1/tenants/{s.TenantA:D}/members",
            Json(new { user_id = s.TargetUserId.ToString("D"), is_owner = false, can_view_group = false, role_ids = new[] { BuyerOperator.ToString("D") } }));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        Assert.Equal(1, await CountAsync(db => db.TenantMembers.Where(m => m.TenantId == s.TenantA && m.UserId == s.TargetUserId)));
    }
}
