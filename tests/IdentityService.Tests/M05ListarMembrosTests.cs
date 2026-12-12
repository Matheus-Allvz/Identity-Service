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
public class M05ListarMembrosTests
{
    private const string GroupManager = "01900000-0000-7000-8000-000000000004";
    private const string BuyerOperator = "01900000-0000-7000-8000-000000000001";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M05ListarMembrosTests(TestcontainersFixture fixture)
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

    private async Task<Scenario> SeedAsync(int members, int suspendedLinks = 2, bool withDeleted = true)
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();

        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "Grupo", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantId, GroupId = groupId, Cnpj = "99000001000101", LegalName = "Tenant A", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = otherTenantId, GroupId = groupId, Cnpj = "99000001000202", LegalName = "Tenant B", BranchType = BranchType.BRANCH, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        for (var i = 0; i < members; i++)
        {
            var userId = Guid.NewGuid();
            var deleted = withDeleted && i == 0;
            var name = i == 1 ? "Ana Souza" : i == 2 ? "Bruno 100% Real" : $"Pessoa {i:D4}";
            var email = i == 3 ? "contato@anaflora.test" : $"user{i:D4}@example.test";
            db.UserAccounts.Add(new UserAccount
            {
                Id = userId, Email = email, PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g",
                Name = name, Status = deleted ? UserStatus.DELETED : UserStatus.ACTIVE, PlatformRole = PlatformRole.NONE,
                CreatedAt = now, UpdatedAt = now,
                DeletedAt = deleted ? now : null,
                StatusBeforeDelete = deleted ? UserStatus.ACTIVE : null
            });
            var memberId = Guid.CreateVersion7(now);
            db.TenantMembers.Add(new TenantMember
            {
                Id = memberId, TenantId = tenantId, UserId = userId, IsOwner = i == 4, CanViewGroup = false,
                Status = i is 5 or 6 && suspendedLinks == 2 ? EntityStatus.SUSPENDED : EntityStatus.ACTIVE,
                CreatedAt = now, UpdatedAt = now
            });
            db.MemberRoles.Add(new MemberRole { Id = Guid.CreateVersion7(now), TenantId = tenantId, TenantMemberId = memberId, RoleId = Guid.Parse(BuyerOperator), CreatedAt = now });
            if (i == 1)
            {
                db.MemberRoles.Add(new MemberRole { Id = Guid.CreateVersion7(now), TenantId = tenantId, TenantMemberId = memberId, RoleId = Guid.Parse(GroupManager), CreatedAt = now });
            }

            if (i % 200 == 199) { await db.SaveChangesAsync(); }
        }

        await db.SaveChangesAsync();
        return new Scenario(groupId, tenantId, otherTenantId);
    }

    private HttpClient ClientFor(WebApplication app, Scenario s, string[]? permissions = null, bool platformAdmin = false, Guid? tenantId = null)
    {
        var client = app.GetTestClient();
        var token = CreateToken(
            Guid.NewGuid(),
            platformRole: platformAdmin ? PlatformRole.PLATFORM_ADMIN : PlatformRole.NONE,
            scope: platformAdmin ? null : OperationalScope.TENANT_ADMIN,
            groupId: platformAdmin ? null : s.GroupId,
            tenantId: platformAdmin ? null : (tenantId ?? s.TenantId),
            allowedTenants: platformAdmin ? [] : [tenantId ?? s.TenantId],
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

    private string Url(Scenario s, string query = "") => $"/api/v1/tenants/{s.TenantId:D}/members{query}";

    [Fact(Timeout = 120000)]
    public async Task AC_001_1_Lista_Item_ComCamposDoTdd_PapeisOrdenados_Ordenada()
    {
        var s = await SeedAsync(25);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        var page1 = await client.GetAsync(Url(s));
        Assert.Equal(HttpStatusCode.OK, page1.StatusCode);
        Assert.True(page1.Headers.CacheControl!.NoStore);
        var body1 = await ReadAsync(page1);
        var page2 = await ReadAsync(await client.GetAsync(Url(s, "?page=2")));

        var names = body1.GetProperty("items").EnumerateArray().Concat(page2.GetProperty("items").EnumerateArray())
            .Select(i => i.GetProperty("name").GetString()!).ToList();
        Assert.Equal(names.OrderBy(n => n.ToLowerInvariant(), StringComparer.Ordinal).ToList(), names);

        var ana = body1.GetProperty("items").EnumerateArray().First(i => i.GetProperty("name").GetString() == "Ana Souza");
        foreach (var field in new[] { "member_id", "user_id", "name", "email", "user_status", "member_status", "is_owner", "can_view_group", "roles", "created_at" })
        {
            Assert.True(ana.TryGetProperty(field, out _), field);
        }

        Assert.Equal(["BUYER_OPERATOR", "GROUP_MANAGER"], ana.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("name").GetString()!));
        Assert.Equal("ACTIVE", ana.GetProperty("user_status").GetString());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_2_Paginacao_Pagina2ETotais()
    {
        var s = await SeedAsync(25); // 1 excluído → 24 visíveis
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        var body1 = await ReadAsync(await client.GetAsync(Url(s)));
        Assert.Equal(1, body1.GetProperty("page").GetInt32());
        Assert.Equal(24, body1.GetProperty("total_items").GetInt32());
        Assert.Equal(2, body1.GetProperty("total_pages").GetInt32());
        Assert.Equal(20, body1.GetProperty("items").GetArrayLength());

        var page2 = await ReadAsync(await client.GetAsync(Url(s, "?page=2")));
        Assert.Equal(2, page2.GetProperty("page").GetInt32());
        Assert.Equal(4, page2.GetProperty("items").GetArrayLength());

        var beyond = await ReadAsync(await client.GetAsync(Url(s, "?page=9")));
        Assert.Equal(0, beyond.GetProperty("items").GetArrayLength());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_3_FiltroDeStatusDoVinculo_E_ValoresInvalidos()
    {
        var s = await SeedAsync(25);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        var suspended = await ReadAsync(await client.GetAsync(Url(s, "?status=SUSPENDED")));
        Assert.Equal(2, suspended.GetProperty("total_items").GetInt32());
        Assert.All(suspended.GetProperty("items").EnumerateArray(), i => Assert.Equal("SUSPENDED", i.GetProperty("member_status").GetString()));

        var active = await ReadAsync(await client.GetAsync(Url(s, "?status=ACTIVE&page_size=100")));
        Assert.Equal(22, active.GetProperty("total_items").GetInt32());

        foreach (var bad in new[] { "status=LOCKED", "status=active", "status=", "status=ACTIVE&status=SUSPENDED" })
        {
            var r = await client.GetAsync(Url(s, "?" + bad));
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("ERR-VAL-001", await r.Content.ReadAsStringAsync());
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_4_BuscaPorNomeOuEmail_SemDiferenciarMaiusculas_Trim_E_Literais()
    {
        var s = await SeedAsync(25);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        var ana = await ReadAsync(await client.GetAsync(Url(s, "?q=ANA")));
        Assert.Equal(2, ana.GetProperty("total_items").GetInt32()); // "Ana Souza" (nome) e anaflora (e-mail)

        var trimmed = await ReadAsync(await client.GetAsync(Url(s, "?q=%20ana%20")));
        Assert.Equal(2, trimmed.GetProperty("total_items").GetInt32());

        var percent = await ReadAsync(await client.GetAsync(Url(s, "?q=%25")));
        Assert.Equal(1, percent.GetProperty("total_items").GetInt32()); // só "Bruno 100% Real"

        foreach (var bad in new[] { "q=", "q=%20%20", $"q={new string('a', 101)}" })
        {
            var r = await client.GetAsync(Url(s, "?" + bad));
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("ERR-VAL-001", await r.Content.ReadAsStringAsync());
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_5_NenhumMembroCasa_Retorna200ComListaVazia()
    {
        var s = await SeedAsync(25);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        foreach (var q in new[] { "_", "%5C", "zzzinexistente" })
        {
            var r = await client.GetAsync(Url(s, "?q=" + q));
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var body = await ReadAsync(r);
            Assert.Equal(0, body.GetProperty("total_items").GetInt32());
            Assert.Equal(0, body.GetProperty("items").GetArrayLength());
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_6_TenantAlheioOuInexistente_Retorna404()
    {
        var s = await SeedAsync(25);
        await using var app = CreateTestApp();
        await app.StartAsync();

        var client = ClientFor(app, s);
        var alheio = await client.GetAsync(Url(new Scenario(s.GroupId, s.OtherTenantId, s.TenantId)));
        Assert.Equal(HttpStatusCode.NotFound, alheio.StatusCode);
        Assert.Contains("ERR-CTX-008", await alheio.Content.ReadAsStringAsync());

        var platform = ClientFor(app, s, platformAdmin: true);
        Assert.Equal(HttpStatusCode.OK, (await platform.GetAsync(Url(new Scenario(s.GroupId, s.OtherTenantId, s.TenantId)))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync($"/api/v1/tenants/{Guid.NewGuid():D}/members")).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_7_SemPermissaoOuSemToken_Retorna403Ou401()
    {
        var s = await SeedAsync(25);
        await using var app = CreateTestApp();
        await app.StartAsync();

        var anon = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(Url(s))).StatusCode);

        var noPerm = ClientFor(app, s, permissions: ["membro:vincular"]);
        var forbidden = await noPerm.GetAsync(Url(s));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Contains("ERR-CTX-007", await forbidden.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_8_UsuarioExcluido_NaoApareceNaLista_NemPelaBusca()
    {
        var s = await SeedAsync(25);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        var all = await ReadAsync(await client.GetAsync(Url(s, "?page_size=100")));
        Assert.Equal(24, all.GetProperty("total_items").GetInt32());
        Assert.DoesNotContain(all.GetProperty("items").EnumerateArray(), i => i.GetProperty("email").GetString() == "user0000@example.test");

        var deleted = await ReadAsync(await client.GetAsync(Url(s, "?q=user0000")));
        Assert.Equal(0, deleted.GetProperty("total_items").GetInt32());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_9_RespostaSemSegredo()
    {
        var s = await SeedAsync(25);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        var raw = await (await client.GetAsync(Url(s, "?page_size=100"))).Content.ReadAsStringAsync();
        foreach (var forbiddenText in new[] { "password", "argon2", "hash", "token", "secret", "code" })
        {
            Assert.DoesNotContain(forbiddenText, raw, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_10_TamanhoPadrao20_LimiteMaximo100()
    {
        var s = await SeedAsync(125);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        var def = await ReadAsync(await client.GetAsync(Url(s)));
        Assert.Equal(20, def.GetProperty("page_size").GetInt32());
        Assert.Equal(20, def.GetProperty("items").GetArrayLength());

        var max = await ReadAsync(await client.GetAsync(Url(s, "?page_size=100")));
        Assert.Equal(100, max.GetProperty("items").GetArrayLength());

        foreach (var bad in new[] { "page_size=101", "page_size=0", "page=0", "page=abc" })
        {
            var r = await client.GetAsync(Url(s, "?" + bad));
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("ERR-VAL-001", await r.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/tenants/nao-e-uuid/members")).StatusCode);
    }

    [Fact(Timeout = 300000)]
    public async Task Desempenho_EP26_P95Abaixo500msCom1000Membros()
    {
        var s = await SeedAsync(1000);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientFor(app, s);

        await client.GetAsync(Url(s)); // aquecimento
        var samples = new List<double>();
        for (var i = 0; i < 40; i++)
        {
            var url = i % 2 == 0
                ? Url(s, $"?page={1 + i % 5}&page_size=20")
                : Url(s, "?q=pessoa%2005&status=ACTIVE");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await client.GetAsync(url);
            sw.Stop();
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        var p95 = samples[(int)Math.Ceiling(samples.Count * 0.95) - 1];
        Console.WriteLine($"EP-26 p95 = {p95:F1} ms (n={samples.Count}, 1000 membros, max {samples[^1]:F1} ms)");
        Assert.True(p95 < 500, $"p95 = {p95:F1} ms");
    }
}
