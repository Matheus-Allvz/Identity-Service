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
public class M05CatalogoPapeisTests
{
    private const string GroupManager = "01900000-0000-7000-8000-000000000004";
    private const string BuyerOperator = "01900000-0000-7000-8000-000000000001";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M05CatalogoPapeisTests(TestcontainersFixture fixture)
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



    private sealed record Scenario(Guid GroupId, Guid TenantId, Guid OtherTenantId);

    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        // Outras classes semeiam papéis extras e a limpeza não os apaga; o catálogo global só tem os 4 semeados.
        await using (var cleanup = _fixture.CreateDbContext())
            await cleanup.Roles.Where(r => !SeededNames.Contains(r.Name)).ExecuteDeleteAsync();
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "Grupo", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantId, GroupId = groupId, Cnpj = "99000001000101", LegalName = "Tenant A", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = otherTenantId, GroupId = groupId, Cnpj = "99000001000202", LegalName = "Tenant B", BranchType = BranchType.BRANCH, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return new Scenario(groupId, tenantId, otherTenantId);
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
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static readonly string[] SeededNames = ["BUYER_OPERATOR", "CARRIER_DISPATCHER", "GROUP_MANAGER", "SUPPLIER_SALES"];

    private static async Task AssertGlobalCatalogAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var body = await ReadAsync(response);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(4, items.Count);
        foreach (var item in items)
        {
            Assert.Equal(JsonValueKind.Null, item.GetProperty("tenant_id").ValueKind);
            Assert.True(item.GetProperty("permissions").GetArrayLength() >= 1);
            Assert.True(Guid.TryParseExact(item.GetProperty("role_id").GetString(), "D", out _));
        }

        var keys = items.Select(i => (i.GetProperty("scope").GetString()!, i.GetProperty("name").GetString()!)).ToList();
        Assert.Equal(keys.OrderBy(k => k.Item1, StringComparer.Ordinal).ThenBy(k => k.Item2, StringComparer.Ordinal), keys);
        Assert.Equal(SeededNames, items.Select(i => i.GetProperty("name").GetString()!).OrderBy(n => n, StringComparer.Ordinal));
        var manager = items.Single(i => i.GetProperty("name").GetString() == "GROUP_MANAGER");
        Assert.Equal("TENANT_ADMIN", manager.GetProperty("scope").GetString());
        Assert.Contains("membro:listar", manager.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_1_Catalogo_RetornaOsPapeisGlobaisSemeados_OrdenadosPorEscopoENome()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        await AssertGlobalCatalogAsync(await ClientFor(app, s).GetAsync("/api/v1/roles"));
        await AssertGlobalCatalogAsync(await ClientFor(app, s, platformAdmin: true).GetAsync("/api/v1/roles"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_2_Catalogo_ComTenantAtivo_AceitaOTenantDoToken_ESoTrazGlobaisAntesDaFase4()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        await AssertGlobalCatalogAsync(await ClientFor(app, s).GetAsync($"/api/v1/roles?tenant_id={s.TenantId:D}"));
        await AssertGlobalCatalogAsync(await ClientFor(app, s, platformAdmin: true).GetAsync($"/api/v1/roles?tenant_id={s.TenantId:D}"));
        var invalid = await ClientFor(app, s).GetAsync("/api/v1/roles?tenant_id=abc");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_3_Catalogo_TenantForaDoAlcance_Retorna404_EInexistenteTambem()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var other = await ClientFor(app, s).GetAsync($"/api/v1/roles?tenant_id={s.OtherTenantId:D}");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Contains("ERR-CTX-008", await other.Content.ReadAsStringAsync());

        var missing = await ClientFor(app, s, platformAdmin: true).GetAsync($"/api/v1/roles?tenant_id={Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_4_Catalogo_SemToken_Retorna401()
    {
        await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await app.GetTestClient().GetAsync("/api/v1/roles");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_5_Catalogo_SemPermissaoDeLeitura_Retorna403()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await ClientFor(app, s, permissions: ["membro:vincular"]).GetAsync("/api/v1/roles");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("ERR-CTX-007", await response.Content.ReadAsStringAsync());
    }
}
