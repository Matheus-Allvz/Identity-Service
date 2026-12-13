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
public class M05PapeisMembroTests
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

    public M05PapeisMembroTests(TestcontainersFixture fixture)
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
            allowedTenants: [s.TenantA], roles: ["GROUP_MANAGER"], permissions: permissions ?? ["membro:editar"], act: act));
        return client;
    }

    private HttpClient PlatformClient(WebApplication app, Scenario s)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            CreateToken(s.PlatformAdminId, platformRole: PlatformRole.PLATFORM_ADMIN));
        return client;
    }

    private static string Url(Guid tenantId, Guid memberId) => $"/api/v1/tenants/{tenantId:D}/members/{memberId:D}/roles";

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

    /// <summary>Nada gravado: papéis do alvo, famílias e auditoria iguais ao cenário.</summary>
    private async Task AssertNothingChangedAsync(Scenario s)
    {
        Assert.Equal([BuyerOperator], await RolesOfAsync(s.TargetMemberA));
        Assert.Equal(RefreshTokenStatus.ACTIVE, await FamilyStatusAsync(s.FamilyA));
        Assert.Equal(0, await RolesChangedAuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_1_TrocaDePapeis_SubstituiAListaEDevolveODetalhe()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        // Admin do tenant (operacionais liberados) e PLATFORM_ADMIN.
        var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales, BuyerOperator));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl!.NoStore);
        var body = await ReadAsync(response);
        Assert.Equal(s.TargetMemberA.ToString("D"), body.GetProperty("member_id").GetString());
        Assert.Equal(["BUYER_OPERATOR", "SUPPLIER_SALES"], body.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("name").GetString()!).ToArray());
        Assert.True(body.TryGetProperty("must_change_password", out _));
        Assert.Equal(new[] { BuyerOperator, SupplierSales }.OrderBy(r => r), await RolesOfAsync(s.TargetMemberA));

        response = await PlatformClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        Assert.Equal([SupplierSales], await RolesOfAsync(s.TargetMemberA));

        // Mesma lista: 200 sem revogar nem auditar (§4.6.4).
        await using (var db = _fixture.CreateDbContext())
        {
            db.RefreshTokens.Add(Refresh(Guid.NewGuid(), s.TargetUserId, s.GroupId, s.TenantA, RawRefresh('c'), _timeProvider.GetUtcNow()));
            await db.SaveChangesAsync();
        }
        var audits = await RolesChangedAuditsAsync();
        response = await PlatformClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(audits, await RolesChangedAuditsAsync());
        await using (var db = _fixture.CreateDbContext())
        {
            Assert.True(await db.RefreshTokens.AnyAsync(r => r.UserId == s.TargetUserId && r.ActiveTenantId == s.TenantA && r.Status == RefreshTokenStatus.ACTIVE));
        }
    }

    [Theory(Timeout = 120000)]
    [InlineData("inexistente")]
    [InlineData("escopo-inativo")]
    public async Task AC_003_2_PapelInexistente400_EscopoInativo422_SemGravarNada(string caso)
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        if (caso == "inexistente")
        {
            var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales, Guid.NewGuid()));
            await AssertErrorAsync(response, HttpStatusCode.BadRequest, "ERR-VAL-001");
        }
        else
        {
            var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales, CarrierDispatcher));
            await AssertErrorAsync(response, HttpStatusCode.UnprocessableEntity, "ERR-CTX-006");
        }

        await AssertNothingChangedAsync(s);
    }

    [Theory(Timeout = 120000)]
    [InlineData("""{"role_ids":[]}""")]
    [InlineData("""{"role_ids":["01900000-0000-7000-8000-000000000001","01900000-0000-7000-8000-000000000001"]}""")]
    [InlineData("""{"role_ids":["nao-e-uuid"]}""")]
    [InlineData("""{"role_ids":["01900000-0000-7000-8000-000000000001"],"extra":true}""")]
    [InlineData("""{}""")]
    public async Task AC_003_3_ListaVaziaRepetidaOuCorpoInvalido_400(string json)
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), new StringContent(json, Encoding.UTF8, "application/json"));
        await AssertErrorAsync(response, HttpStatusCode.BadRequest, "ERR-VAL-001");
        await AssertNothingChangedAsync(s);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_4_TrocaEncerraAsSessoesDoUsuarioNoTenant_EDerrubaOAccessTokenAntigo()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var targetClient = app.GetTestClient();
        targetClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(
            s.TargetUserId, scope: OperationalScope.BUYER, groupId: s.GroupId, tenantId: s.TenantA, allowedTenants: [s.TenantA]));
        Assert.Equal(HttpStatusCode.OK, (await targetClient.GetAsync("/api/v1/auth/me")).StatusCode);

        var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Equal(RefreshTokenStatus.REVOKED, await FamilyStatusAsync(s.FamilyA));
        // Access token antigo recusado na hora pela denylist:user (o catálogo atual responde ERR-AUTH-004, como na T-009).
        await AssertErrorAsync(await targetClient.GetAsync("/api/v1/auth/me"), HttpStatusCode.Forbidden, "ERR-AUTH-004");
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_5_TrocaMantemAsSessoesDoUsuarioNosOutrosTenants()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Equal(RefreshTokenStatus.REVOKED, await FamilyStatusAsync(s.FamilyA));
        Assert.Equal(RefreshTokenStatus.ACTIVE, await FamilyStatusAsync(s.FamilyB));
        Assert.Equal([BuyerOperator], await RolesOfAsync(s.TargetMemberB));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_6_RefreshAnteriorATroca_Recusado401()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var refresh = await app.GetTestClient().PostAsync("/api/v1/auth/refresh", Json(new { refresh_token = s.RefreshA }));
        await AssertErrorAsync(refresh, HttpStatusCode.Unauthorized, "ERR-AUTH-005");
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_7_NovoLoginAposATroca_TrazAsPermissoesNovas()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // O token novo precisa nascer depois do instante gravado na denylist:user.
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        var login = await app.GetTestClient().PostAsync("/api/v1/auth/login", Json(new
        {
            email = "alvo@example.test", password = Password, target_tenant_id = s.TenantA.ToString("D"), target_scope = "SUPPLIER"
        }));
        var body = await ReadAsync(login);
        Assert.True(login.StatusCode == HttpStatusCode.OK, body.ToString());
        var accessToken = body.GetProperty("access_token").GetString()!;
        var claims = JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(accessToken.Split('.')[1])).RootElement;
        var permissions = claims.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).ToArray();
        Assert.Contains("fornecimento:publicar", permissions);
        Assert.DoesNotContain("demanda:criar", permissions);

        var me = app.GetTestClient();
        me.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        Assert.Equal(HttpStatusCode.OK, (await me.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_8_TrocaGravaAuditoriaComPapeisAnterioresENovos()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales, BuyerOperator));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var db = _fixture.CreateDbContext();
        var audit = await db.AuthAuditLogs.AsNoTracking().SingleAsync(a => a.EventType == AuditEventType.MEMBER_ROLES_CHANGED);
        Assert.Equal(s.TargetUserId, audit.UserId);
        Assert.Equal(s.AdminUserId, audit.ActorUserId);
        Assert.Equal(s.TenantA, audit.TenantId);
        Assert.Equal(s.GroupId, audit.GroupId);
        using var metadata = JsonDocument.Parse(audit.Metadata);
        var root = metadata.RootElement;
        Assert.Equal(["roles_after", "roles_before", "sessions_revoked"], root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal([BuyerOperator.ToString("D")], root.GetProperty("roles_before").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(new[] { BuyerOperator, SupplierSales }.Select(r => r.ToString("D")).OrderBy(r => r, StringComparer.Ordinal),
            root.GetProperty("roles_after").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal(1, root.GetProperty("sessions_revoked").GetInt32());
    }

    [Theory(Timeout = 120000)]
    [InlineData("sem-permissao")]
    [InlineData("escopo-operacional")]
    public async Task AC_003_9_SemMembroEditarESemSerPlatformAdmin_403(string caso)
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var client = app.GetTestClient();
        var token = caso == "sem-permissao"
            ? CreateToken(s.AdminUserId, scope: OperationalScope.TENANT_ADMIN, groupId: s.GroupId, tenantId: s.TenantA,
                allowedTenants: [s.TenantA], permissions: ["membro:listar", "membro:vincular"])
            : CreateToken(s.AdminUserId, scope: OperationalScope.BUYER, groupId: s.GroupId, tenantId: s.TenantA,
                allowedTenants: [s.TenantA], permissions: ["membro:editar"]);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await AssertErrorAsync(await client.PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales)), HttpStatusCode.Forbidden, "ERR-CTX-007");
        await AssertNothingChangedAsync(s);

        // Sem token → 401.
        var anonymous = await app.GetTestClient().PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_10_AntiEscalada_AdministrativoComPermissaoAMais403_OperacionalLiberado()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var groupManagerPermissions = await GroupManagerPermissionsAsync();

        // Papel administrativo com permissão que o ator não tem → 403, nada gravado.
        var partial = groupManagerPermissions.Where(p => p != "papel:gerenciar").Append("membro:editar").Distinct().ToArray();
        var denied = await AdminClient(app, s, partial).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(GroupManager));
        await AssertErrorAsync(denied, HttpStatusCode.Forbidden, "ERR-CTX-007");
        await AssertNothingChangedAsync(s);

        // Papel operacional com ator que só tem membro:editar → 200.
        var operational = await AdminClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales));
        Assert.Equal(HttpStatusCode.OK, operational.StatusCode);

        // Papel administrativo com todas as permissões dele no token do ator → 200.
        var allowed = await AdminClient(app, s, groupManagerPermissions).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(GroupManager));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal([GroupManager], await RolesOfAsync(s.TargetMemberA));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_11_UltimoAdministrador_409_EDuasTrocasConcorrentes_SoUmaPassa()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        // O admin é o único administrador do tenant A: rebaixá-lo → 409, nada gravado.
        var response = await PlatformClient(app, s).PutAsync(Url(s.TenantA, s.AdminMemberId), Body(BuyerOperator));
        await AssertErrorAsync(response, HttpStatusCode.Conflict, "ERR-CTX-009");
        Assert.Equal([GroupManager], await RolesOfAsync(s.AdminMemberId));
        Assert.Equal(0, await RolesChangedAuditsAsync());

        // Dois administradores, duas trocas simultâneas rebaixando cada um: só uma passa.
        Assert.Equal(HttpStatusCode.OK, (await PlatformClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(GroupManager))).StatusCode);
        var results = await Task.WhenAll(
            PlatformClient(app, s).PutAsync(Url(s.TenantA, s.AdminMemberId), Body(BuyerOperator)),
            PlatformClient(app, s).PutAsync(Url(s.TenantA, s.TargetMemberA), Body(BuyerOperator)));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        await using var db = _fixture.CreateDbContext();
        Assert.Equal(1, await MemberProtection.CountTenantAdminsAsync(db, s.TenantA, CancellationToken.None));
    }

    [Theory(Timeout = 120000)]
    [InlineData("outro-tenant")]
    [InlineData("tenant-alheio")]
    [InlineData("excluido")]
    [InlineData("inexistente")]
    public async Task AC_003_12_MembroDeOutroTenant_TenantAlheio_OuContaExcluida_404(string caso)
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var url = caso switch
        {
            "outro-tenant" => Url(s.TenantA, s.TargetMemberB),
            "tenant-alheio" => Url(s.TenantB, s.TargetMemberB),
            "excluido" => Url(s.TenantA, s.DeletedMemberA),
            _ => Url(s.TenantA, Guid.NewGuid())
        };
        await AssertErrorAsync(await AdminClient(app, s).PutAsync(url, Body(SupplierSales)), HttpStatusCode.NotFound, "ERR-CTX-008");
        Assert.Equal([BuyerOperator], await RolesOfAsync(s.TargetMemberB));
        Assert.Equal(0, await RolesChangedAuditsAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_13_TokenComAct_403()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var client = AdminClient(app, s, act: new ActorClaim(Guid.NewGuid(), "TICKET-123"));
        await AssertErrorAsync(await client.PutAsync(Url(s.TenantA, s.TargetMemberA), Body(SupplierSales)), HttpStatusCode.Forbidden, "ERR-CTX-007");
        await AssertNothingChangedAsync(s);
    }
}
