using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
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
public class M05StatusMembroTests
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

    public M05StatusMembroTests(TestcontainersFixture fixture)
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

    private HttpClient AdminClient(WebApplication app, Scenario s, IReadOnlyList<string>? permissions = null, ActorClaim? act = null)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(
            s.AdminUserId, scope: OperationalScope.TENANT_ADMIN, groupId: s.GroupId, tenantId: s.TenantA,
            allowedTenants: [s.TenantA], roles: ["GROUP_MANAGER"], permissions: permissions ?? ["usuario:suspender"], act: act));
        return client;
    }

    private static string Url(Guid tenantId, Guid memberId) => $"/api/v1/tenants/{tenantId:D}/members/{memberId:D}";

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {text}");
        Assert.Contains(code, text);
    }

    private async Task<RefreshTokenStatus> FamilyStatusAsync(Guid familyId)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.RefreshTokens.AsNoTracking().SingleAsync(r => r.FamilyId == familyId)).Status;
    }


    private async Task<int> CountAsync<T>(Func<IdentityDbContext, IQueryable<T>> q)
    {
        await using var db = _fixture.CreateDbContext();
        return await q(db).CountAsync();
    }

    private Task<int> AuditsAsync() => CountAsync(db => db.AuthAuditLogs.Where(a => a.EventType == AuditEventType.MEMBER_STATUS_CHANGED));

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, Guid tenantId, Guid memberId, string rawBody) =>
        client.PatchAsync(Url(tenantId, memberId) + "/status", new StringContent(rawBody, Encoding.UTF8, "application/json"));

    private async Task<EntityStatus> MemberStatusAsync(Guid memberId)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.TenantMembers.AsNoTracking().SingleAsync(x => x.Id == memberId)).Status;
    }

    private static async Task<HttpResponseMessage> LoginAsync(WebApplication app, Guid tenantId)
        => await app.GetTestClient().PostAsync("/api/v1/auth/login", Json(new
        {
            email = "alvo@example.test",
            password = Password,
            target_tenant_id = tenantId.ToString("D"),
            target_scope = "BUYER"
        }));

    [Fact(Timeout = 120000)]
    public async Task AC_010_1_AC_010_2_AC_010_3_AC_010_6_Suspender_MarcaVinculoMantemOutroTenantRevogaSessoesEAudita()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var admin = AdminClient(app, s);

        var response = await PatchAsync(admin, s.TenantA, s.TargetMemberA, "{\"status\":\"SUSPENDED\",\"reason\":\"Férias\"}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.Equal("SUSPENDED", JsonDocument.Parse(text).RootElement.GetProperty("member_status").GetString());
        Assert.Equal(EntityStatus.SUSPENDED, await MemberStatusAsync(s.TargetMemberA));
        Assert.Equal(EntityStatus.ACTIVE, await MemberStatusAsync(s.TargetMemberB));

        Assert.Equal(RefreshTokenStatus.REVOKED, await FamilyStatusAsync(s.FamilyA));
        Assert.Equal(RefreshTokenStatus.ACTIVE, await FamilyStatusAsync(s.FamilyB));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app, s.TenantB)).StatusCode);

        await using (var db = _fixture.CreateDbContext())
        {
            var audit = await db.AuthAuditLogs.AsNoTracking().SingleAsync(a => a.EventType == AuditEventType.MEMBER_STATUS_CHANGED);
            Assert.Equal(s.TargetUserId, audit.UserId);
            Assert.Equal(s.AdminUserId, audit.ActorUserId);
            Assert.Equal(s.TenantA, audit.TenantId);
            var meta = JsonDocument.Parse(audit.Metadata).RootElement;
            Assert.Equal("SUSPENDED", meta.GetProperty("status").GetString());
            Assert.Equal("Férias", meta.GetProperty("reason").GetString());
        }

        // Mesmo status: 200 sem nova auditoria.
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(admin, s.TenantA, s.TargetMemberA, "{\"status\":\"SUSPENDED\"}")).StatusCode);
        Assert.Equal(1, await AuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_010_4_AC_010_5_VinculoSuspenso_LoginNegadoEReativarLibera()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var admin = AdminClient(app, s);

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(admin, s.TenantA, s.TargetMemberA, "{\"status\":\"SUSPENDED\"}")).StatusCode);
        await AssertErrorAsync(await LoginAsync(app, s.TenantA), HttpStatusCode.Forbidden, "ERR-CTX-001");

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(admin, s.TenantA, s.TargetMemberA, "{\"status\":\"ACTIVE\"}")).StatusCode);
        Assert.Equal(EntityStatus.ACTIVE, await MemberStatusAsync(s.TargetMemberA));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app, s.TenantA)).StatusCode);
        Assert.Equal(2, await AuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_010_7_StatusInvalido_400SemGravarNada()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var admin = AdminClient(app, s);

        foreach (var raw in new[] { "{}", "{\"status\":\"LOCKED\"}", "{\"status\":\"suspended\"}", "{\"status\":1}", "{\"status\":\"1\"}", "{\"status\":\"ACTIVE,SUSPENDED\"}", "{\"status\":\" SUSPENDED\"}", "{\"status\":null}",
                     "{\"status\":\"SUSPENDED\",\"reason\":\"\"}", "{\"status\":\"SUSPENDED\",\"x\":1}", "{\"reason\":\"a\"}", "[]" })
            await AssertErrorAsync(await PatchAsync(admin, s.TenantA, s.TargetMemberA, raw), HttpStatusCode.BadRequest, "ERR-VAL-001");

        Assert.Equal(EntityStatus.ACTIVE, await MemberStatusAsync(s.TargetMemberA));
        Assert.Equal(0, await AuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_010_8_VinculoDeOutroTenantInexistenteOuExcluido_404()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var admin = AdminClient(app, s);
        const string raw = "{\"status\":\"SUSPENDED\"}";

        await AssertErrorAsync(await PatchAsync(admin, s.TenantA, Guid.NewGuid(), raw), HttpStatusCode.NotFound, "ERR-CTX-008");
        await AssertErrorAsync(await PatchAsync(admin, s.TenantA, s.TargetMemberB, raw), HttpStatusCode.NotFound, "ERR-CTX-008");
        await AssertErrorAsync(await PatchAsync(admin, s.TenantA, s.DeletedMemberA, raw), HttpStatusCode.NotFound, "ERR-CTX-008");
        Assert.Equal(EntityStatus.ACTIVE, await MemberStatusAsync(s.TargetMemberB));
        Assert.Equal(0, await AuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_010_9_SuspensaoGlobalManda_ReativarVinculoNaoLiberaLogin()
    {
        var s = await SeedAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            await db.UserAccounts.Where(u => u.Id == s.TargetUserId).ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, UserStatus.SUSPENDED));
        }

        await using var app = CreateTestApp();
        await app.StartAsync();
        var admin = AdminClient(app, s);

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(admin, s.TenantA, s.TargetMemberA, "{\"status\":\"ACTIVE\"}")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await LoginAsync(app, s.TenantA)).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_010_10_AC_010_11_SemPermissaoOuComAct_403SemGravarNada()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        const string raw = "{\"status\":\"SUSPENDED\"}";

        await AssertErrorAsync(await PatchAsync(AdminClient(app, s, permissions: ["membro:editar"]), s.TenantA, s.TargetMemberA, raw), HttpStatusCode.Forbidden, "ERR-CTX-007");
        var act = new ActorClaim(s.PlatformAdminId, "TKT-1");
        await AssertErrorAsync(await PatchAsync(AdminClient(app, s, act: act), s.TenantA, s.TargetMemberA, raw), HttpStatusCode.Forbidden, "ERR-CTX-007");

        Assert.Equal(EntityStatus.ACTIVE, await MemberStatusAsync(s.TargetMemberA));
        Assert.Equal(RefreshTokenStatus.ACTIVE, await FamilyStatusAsync(s.FamilyA));
        Assert.Equal(0, await AuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task UltimoAdministrador_Suspender_409SemGravarNada()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        await AssertErrorAsync(await PatchAsync(AdminClient(app, s), s.TenantA, s.AdminMemberId, "{\"status\":\"SUSPENDED\"}"), HttpStatusCode.Conflict, "ERR-CTX-009");
        Assert.Equal(EntityStatus.ACTIVE, await MemberStatusAsync(s.AdminMemberId));
        Assert.Equal(0, await AuditsAsync());
    }
}
