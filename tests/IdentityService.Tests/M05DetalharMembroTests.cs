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
public class M05DetalharMembroTests
{
    private const string GroupManager = "01900000-0000-7000-8000-000000000004";
    private const string BuyerOperator = "01900000-0000-7000-8000-000000000001";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M05DetalharMembroTests(TestcontainersFixture fixture)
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
        IReadOnlyList<string>? permissions = null)
    {
        var issuer = CreateIssuer();
        var claims = new AccessTokenClaims(
            Sub: userId,
            FamilyId: Guid.NewGuid(),
            PlatformRole: platformRole,
            ViewMode: tenantId.HasValue ? ViewMode.SINGLE : ViewMode.NONE,
            GroupId: groupId,
            TenantId: tenantId,
            AllowedTenants: allowedTenants ?? (tenantId.HasValue ? [tenantId.Value] : []),
            ActiveScope: scope,
            Roles: roles ?? [],
            Permissions: permissions ?? [],
            Act: null
        );
        return issuer.Issue(claims).AccessToken;
    }



    private sealed record Scenario(Guid GroupId, Guid TenantId, Guid OtherTenantId, Guid MemberId, Guid UserId, Guid DeletedMemberId, Guid OtherTenantMemberId);

    private static readonly DateTimeOffset LockedUntil = new(2026, 4, 19, 12, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MemberUpdatedAt = new(2026, 4, 19, 11, 0, 0, TimeSpan.Zero);

    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var created = now.AddDays(-3);
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();

        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "Grupo", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantId, GroupId = groupId, Cnpj = "99000001000101", LegalName = "Tenant A", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = otherTenantId, GroupId = groupId, Cnpj = "99000001000202", LegalName = "Tenant B", BranchType = BranchType.BRANCH, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        const string hash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";

        // Membro principal: conta bloqueada por tempo, com troca de senha pendente, dois papéis, vínculo suspenso.
        var userId = Guid.NewGuid();
        db.UserAccounts.Add(new UserAccount
        {
            Id = userId, Email = "ana@example.test", PasswordHash = hash, Name = "Ana Souza",
            Status = UserStatus.LOCKED, PlatformRole = PlatformRole.NONE, LockedUntil = LockedUntil,
            MustChangePassword = true, TemporaryPasswordExpiresAt = now.AddDays(1), CreatedAt = created, UpdatedAt = now
        });
        var memberId = Guid.CreateVersion7(now);
        db.TenantMembers.Add(new TenantMember
        {
            Id = memberId, TenantId = tenantId, UserId = userId, IsOwner = true, CanViewGroup = true,
            Status = EntityStatus.SUSPENDED, CreatedAt = created, UpdatedAt = MemberUpdatedAt
        });
        db.MemberRoles.Add(new MemberRole { Id = Guid.CreateVersion7(now), TenantId = tenantId, TenantMemberId = memberId, RoleId = Guid.Parse(GroupManager), CreatedAt = now });
        db.MemberRoles.Add(new MemberRole { Id = Guid.CreateVersion7(now), TenantId = tenantId, TenantMemberId = memberId, RoleId = Guid.Parse(BuyerOperator), CreatedAt = now });

        // Vínculo de conta excluída (soft delete) no mesmo tenant.
        var deletedUserId = Guid.NewGuid();
        db.UserAccounts.Add(new UserAccount
        {
            Id = deletedUserId, Email = "excluido@example.test", PasswordHash = hash, Name = "Excluído",
            Status = UserStatus.DELETED, PlatformRole = PlatformRole.NONE, CreatedAt = created, UpdatedAt = now,
            DeletedAt = now, StatusBeforeDelete = UserStatus.ACTIVE
        });
        var deletedMemberId = Guid.CreateVersion7(now);
        db.TenantMembers.Add(new TenantMember { Id = deletedMemberId, TenantId = tenantId, UserId = deletedUserId, Status = EntityStatus.ACTIVE, CreatedAt = created, UpdatedAt = now });

        // Vínculo de outro tenant.
        var otherUserId = Guid.NewGuid();
        db.UserAccounts.Add(new UserAccount
        {
            Id = otherUserId, Email = "outro@example.test", PasswordHash = hash, Name = "Outro",
            Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.NONE, CreatedAt = created, UpdatedAt = now
        });
        var otherMemberId = Guid.CreateVersion7(now);
        db.TenantMembers.Add(new TenantMember { Id = otherMemberId, TenantId = otherTenantId, UserId = otherUserId, Status = EntityStatus.ACTIVE, CreatedAt = created, UpdatedAt = now });

        await db.SaveChangesAsync();
        return new Scenario(groupId, tenantId, otherTenantId, memberId, userId, deletedMemberId, otherMemberId);
    }

    private HttpClient ClientFor(WebApplication app, Scenario s, string[]? permissions = null, bool platformAdmin = false)
    {
        var client = app.GetTestClient();
        var token = CreateToken(
            Guid.NewGuid(),
            platformRole: platformAdmin ? PlatformRole.PLATFORM_ADMIN : PlatformRole.NONE,
            scope: platformAdmin ? null : OperationalScope.TENANT_ADMIN,
            groupId: platformAdmin ? null : s.GroupId,
            tenantId: platformAdmin ? null : s.TenantId,
            allowedTenants: platformAdmin ? [] : [s.TenantId],
            roles: platformAdmin ? [] : ["GROUP_MANAGER"],
            permissions: platformAdmin ? [] : (permissions ?? ["membro:listar"]));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string Url(Guid tenantId, Guid memberId) => $"/api/v1/tenants/{tenantId:D}/members/{memberId:D}";

    private static async Task AssertNotFoundAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("ERR-CTX-008", await response.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_1_Detalhe_Retorna200_ComCamposDoItem_MaisTrocaDeSenha_Bloqueio_E_Atualizacao()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        foreach (var client in new[] { ClientFor(app, s), ClientFor(app, s, platformAdmin: true) })
        {
            var response = await client.GetAsync(Url(s.TenantId, s.MemberId));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            var body = await ReadAsync(response);

            Assert.Equal(s.MemberId.ToString("D"), body.GetProperty("member_id").GetString());
            Assert.Equal(s.UserId.ToString("D"), body.GetProperty("user_id").GetString());
            Assert.Equal("Ana Souza", body.GetProperty("name").GetString());
            Assert.Equal("ana@example.test", body.GetProperty("email").GetString());
            Assert.Equal("LOCKED", body.GetProperty("user_status").GetString());
            Assert.Equal("SUSPENDED", body.GetProperty("member_status").GetString());
            Assert.True(body.GetProperty("is_owner").GetBoolean());
            Assert.True(body.GetProperty("can_view_group").GetBoolean());
            Assert.Equal(["BUYER_OPERATOR", "GROUP_MANAGER"], body.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("name").GetString()!));
            Assert.All(body.GetProperty("roles").EnumerateArray(), r =>
            {
                Assert.True(Guid.TryParse(r.GetProperty("role_id").GetString(), out _));
                Assert.False(string.IsNullOrEmpty(r.GetProperty("scope").GetString()));
            });
            Assert.Equal("2026-04-16T12:00:00Z", body.GetProperty("created_at").GetString());
            Assert.True(body.GetProperty("must_change_password").GetBoolean());
            Assert.Equal("2026-04-19T12:30:00Z", body.GetProperty("locked_until").GetString());
            Assert.Equal("2026-04-19T11:00:00Z", body.GetProperty("updated_at").GetString());
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_2_MemberIdInexistenteNoTenant_Retorna404()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        await AssertNotFoundAsync(await ClientFor(app, s).GetAsync(Url(s.TenantId, Guid.NewGuid())));
        await AssertNotFoundAsync(await ClientFor(app, s, platformAdmin: true).GetAsync(Url(s.TenantId, Guid.NewGuid())));
        // Tenant inexistente (PLATFORM_ADMIN) também é 404; id malformado é 400.
        await AssertNotFoundAsync(await ClientFor(app, s, platformAdmin: true).GetAsync(Url(Guid.NewGuid(), s.MemberId)));
        var malformed = await ClientFor(app, s).GetAsync($"/api/v1/tenants/{s.TenantId:D}/members/nao-e-uuid");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Contains("ERR-VAL-001", await malformed.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_3_MemberIdDeOutroTenant_Retorna404()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        // Vínculo do tenant B pedido pelo caminho do tenant A (inclusive pelo PLATFORM_ADMIN).
        await AssertNotFoundAsync(await ClientFor(app, s).GetAsync(Url(s.TenantId, s.OtherTenantMemberId)));
        await AssertNotFoundAsync(await ClientFor(app, s, platformAdmin: true).GetAsync(Url(s.TenantId, s.OtherTenantMemberId)));
        // Tenant B fora do alcance do admin do tenant A.
        await AssertNotFoundAsync(await ClientFor(app, s).GetAsync(Url(s.OtherTenantId, s.OtherTenantMemberId)));
        // O mesmo vínculo pelo caminho certo existe (PLATFORM_ADMIN).
        Assert.Equal(HttpStatusCode.OK, (await ClientFor(app, s, platformAdmin: true).GetAsync(Url(s.OtherTenantId, s.OtherTenantMemberId))).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_4_UsuarioComSoftDelete_Retorna404()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        await AssertNotFoundAsync(await ClientFor(app, s).GetAsync(Url(s.TenantId, s.DeletedMemberId)));
        await AssertNotFoundAsync(await ClientFor(app, s, platformAdmin: true).GetAsync(Url(s.TenantId, s.DeletedMemberId)));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_5_DetalheSemHashNemSegredo()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await ClientFor(app, s).GetAsync(Url(s.TenantId, s.MemberId));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        var allowed = new HashSet<string>
        {
            "member_id", "user_id", "name", "email", "user_status", "member_status", "is_owner", "can_view_group",
            "roles", "created_at", "must_change_password", "locked_until", "updated_at"
        };
        Assert.All(body.EnumerateObject(), p => Assert.Contains(p.Name, allowed));

        // must_change_password é o único campo com "password" permitido; nenhum valor sensível sai.
        var raw = (await response.Content.ReadAsStringAsync()).Replace("must_change_password", string.Empty);
        foreach (var forbiddenText in new[] { "password", "argon2", "hash", "token", "secret", "code" })
        {
            Assert.DoesNotContain(forbiddenText, raw, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_6_SemMembroListarESemSerPlatformAdmin_Retorna403()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var noPerm = await ClientFor(app, s, permissions: ["membro:vincular"]).GetAsync(Url(s.TenantId, s.MemberId));
        Assert.Equal(HttpStatusCode.Forbidden, noPerm.StatusCode);
        Assert.Contains("ERR-CTX-007", await noPerm.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetTestClient().GetAsync(Url(s.TenantId, s.MemberId))).StatusCode);
    }
}
