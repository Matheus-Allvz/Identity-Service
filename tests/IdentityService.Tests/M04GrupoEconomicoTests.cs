using System.Net;
using System.Net.Http.Headers;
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
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-10 (T-006): EP-19 <c>POST /api/v1/economic-groups</c>, só para PLATFORM_ADMIN sem impersonation.</summary>
[Trait("Fase", "NEW10")]
[Collection("SharedContainers")]
public class M04GrupoEconomicoTests
{
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    public M04GrupoEconomicoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed record Seed(Guid PlatformAdminId, Guid SupportAgentId, Guid RegularUserId);

    private WebApplication CreateTestApp()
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
        builder.Services.AddDbContext<IdentityDbContext>((sp, options) =>
        {
            var isolation = sp.GetRequiredService<ITenantIsolation>();
            options.UseNpgsql(builder.Configuration["DB_CONNECTION_STRING"])
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));
            foreach (var interceptor in sp.GetServices<IInterceptor>())
            {
                options.AddInterceptors(interceptor);
            }
        });
        builder.Services.AddM13Isolamento();
        builder.Services.AddM14Eventos(builder.Configuration);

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
        return app;
    }

    private async Task<Seed> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await using var db = _fixture.CreateDbContext();
        db.UserAccounts.Add(new UserAccount { Id = seed.PlatformAdminId, Email = "platform-g@example.test", PasswordHash = FakeHash, Name = "Platform Grupo", PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now });
        db.UserAccounts.Add(new UserAccount { Id = seed.SupportAgentId, Email = "support-g@example.test", PasswordHash = FakeHash, Name = "Suporte Grupo", PlatformRole = PlatformRole.SUPPORT_AGENT, CreatedAt = now, UpdatedAt = now });
        db.UserAccounts.Add(new UserAccount { Id = seed.RegularUserId, Email = "comum-g@example.test", PasswordHash = FakeHash, Name = "Comum Grupo", PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return seed;
    }

    private static readonly Guid actTenant = Guid.NewGuid();

    private string TokenFor(Guid sub, PlatformRole role, ActorClaim? act = null) =>
        new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(act == null
            ? new AccessTokenClaims(
                Sub: sub, FamilyId: Guid.NewGuid(), PlatformRole: role, ViewMode: ViewMode.NONE,
                GroupId: null, TenantId: null, AllowedTenants: [], ActiveScope: null, Roles: [], Permissions: [], Act: null)
            : new AccessTokenClaims(
                Sub: sub, FamilyId: null, PlatformRole: role, ViewMode: ViewMode.SINGLE,
                GroupId: Guid.NewGuid(), TenantId: actTenant, AllowedTenants: [actTenant],
                ActiveScope: OperationalScope.TENANT_ADMIN, Roles: ["GROUP_MANAGER"], Permissions: [], Act: act)).AccessToken;

    private static HttpClient ClientWith(WebApplication app, string? token)
    {
        var client = app.GetTestClient();
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static StringContent Raw(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private async Task<long> GroupCountAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.EconomicGroups.LongCountAsync();
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_1_PlatformAdmin_CriaGrupo201()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN))
            .PostAsync("/api/v1/economic-groups", Json(new { name = "  Grupo Novo Ltda  " }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var groupId = Guid.Parse(doc.RootElement.GetProperty("group_id").GetString()!);
        Assert.Equal("Grupo Novo Ltda", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("ACTIVE", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.TryGetProperty("created_at", out _));
        Assert.EndsWith(groupId.ToString("D"), response.Headers.Location!.ToString());

        await using var db = _fixture.CreateDbContext();
        var stored = await db.EconomicGroups.AsNoTracking().SingleAsync(g => g.Id == groupId);
        Assert.Equal("Grupo Novo Ltda", stored.Name);
        Assert.Equal(EntityStatus.ACTIVE, stored.Status);
        Assert.Equal(stored.CreatedAt, stored.UpdatedAt);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_2_NomeRepetido_409ENadaCriado()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN));

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/v1/economic-groups", Json(new { name = "Grupo Único" }))).StatusCode);

        foreach (var repeated in new[] { "Grupo Único", "grupo único", "  GRUPO ÚNICO  ", "\tGrupo Único\n" })
        {
            var response = await client.PostAsync("/api/v1/economic-groups", Json(new { name = repeated }));
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("ERR-CTX-005", await ErrorCodeAsync(response));
        }

        Assert.Equal(1, await GroupCountAsync());

        // Um nome diferente continua sendo aceito.
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/v1/economic-groups", Json(new { name = "Grupo Único 2" }))).StatusCode);
        Assert.Equal(2, await GroupCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_2b_DuasCriacoesSimultaneas_UmaCriaOutraRecebe409()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var token = TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN);

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            ClientWith(app, token).PostAsync("/api/v1/economic-groups", Json(new { name = "Grupo Corrida" }))));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, await GroupCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_3_SemPermissaoOuAct_403_SemToken_401()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var body = () => Json(new { name = "Grupo Negado" });

        var support = await ClientWith(app, TokenFor(seed.SupportAgentId, PlatformRole.SUPPORT_AGENT)).PostAsync("/api/v1/economic-groups", body());
        var regular = await ClientWith(app, TokenFor(seed.RegularUserId, PlatformRole.NONE)).PostAsync("/api/v1/economic-groups", body());
        var act = await ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN, new ActorClaim(seed.PlatformAdminId, "TCK-123")))
            .PostAsync("/api/v1/economic-groups", body());

        foreach (var response in new[] { support, regular, act })
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(response));
        }

        var anonymous = await ClientWith(app, null).PostAsync("/api/v1/economic-groups", body());
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("ERR-AUTH-002", await ErrorCodeAsync(anonymous));

        Assert.Equal(0, await GroupCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_4_CorpoInvalido_400ENadaCriado()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN));

        string[] invalidBodies =
        [
            "",                                                    // vazio
            "não é json",
            "[]",                                                  // não é objeto
            "{}",                                                  // sem name
            "{\"name\":null}",
            "{\"name\":123}",                                      // tipo errado
            "{\"name\":\"a\"}",                                    // 1 caractere
            "{\"name\":\"   \"}",                                  // só espaços
            "{\"name\":\"" + new string('x', 161) + "\"}",         // 161 caracteres
            "{\"name\":\"Grupo Válido\",\"status\":\"ACTIVE\"}",   // propriedade desconhecida
            "{\"name\":\"Grupo A\",\"name\":\"Grupo B\"}"          // chave duplicada
        ];

        foreach (var body in invalidBodies)
        {
            var response = await client.PostAsync("/api/v1/economic-groups", Raw(body));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("ERR-VAL-001", await ErrorCodeAsync(response));
        }

        Assert.Equal(0, await GroupCountAsync());

        // Os limites (2 e 160 depois do trim) são aceitos.
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/v1/economic-groups", Json(new { name = " ab " }))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/v1/economic-groups", Json(new { name = new string('y', 160) }))).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_5_Criacao_GravaAuditoriaSemDadosPessoais()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN))
            .PostAsync("/api/v1/economic-groups", Json(new { name = "Grupo Auditado Sigiloso" }));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var groupId = Guid.Parse(doc.RootElement.GetProperty("group_id").GetString()!);

        await using var db = _fixture.CreateDbContext();
        var audit = await db.AuthAuditLogs.AsNoTracking().SingleAsync(a => a.EventType == AuditEventType.TENANT_CREATED);
        Assert.Equal(seed.PlatformAdminId, audit.UserId); // o chamador vai em user_id
        Assert.Null(audit.ActorUserId);
        Assert.Null(audit.TenantId);
        Assert.Equal(groupId, audit.GroupId);

        using var metadata = JsonDocument.Parse(audit.Metadata);
        Assert.Equal("economic_group", metadata.RootElement.GetProperty("entity").GetString());
        Assert.Single(metadata.RootElement.EnumerateObject());
        Assert.DoesNotContain("Sigiloso", audit.Metadata);
        Assert.DoesNotContain("platform-g@example.test", audit.Metadata);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_6_Criacao_NaoGravaEvento()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN))
            .PostAsync("/api/v1/economic-groups", Json(new { name = "Grupo Sem Evento" }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        await using var db = _fixture.CreateDbContext();
        Assert.False(await db.OutboxMessages.AnyAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_1_GrupoCriado_EhAceitoPeloEp06()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN));

        var created = await client.PostAsync("/api/v1/economic-groups", Json(new { name = "Grupo Para O EP-06" }));
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var groupId = doc.RootElement.GetProperty("group_id").GetString()!;

        var tenant = await client.PostAsync("/api/v1/tenants", Json(NewTenantBody(groupId, "11222333000181")));
        Assert.Equal(HttpStatusCode.Created, tenant.StatusCode);
        using var tenantDoc = JsonDocument.Parse(await tenant.Content.ReadAsStringAsync());
        Assert.Equal(groupId, tenantDoc.RootElement.GetProperty("group_id").GetString());
    }

    [Fact(Timeout = 180000)]
    public async Task AC_001_6_AdminDaSubida_CriaTenantPeloEp06()
    {
        // Banco novo e migrado: o admin vem da subida (variáveis do primeiro admin), não de um seed do teste.
        var master = _fixture.GetConnectionString();
        var name = $"identity_grp_{Guid.NewGuid():N}";
        await using (var c = new NpgsqlConnection(master))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", c);
            await cmd.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(master) { Database = name, Pooling = false }.ConnectionString;
        await SchemaMigrator.MigrateAsync(cs);

        var password = "Senha#Admin-" + Guid.NewGuid().ToString("N");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", cs);
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.UseSetting(PlatformAdminBootstrapSettings.EmailVariable, "admin.subida@example.test");
            builder.UseSetting(PlatformAdminBootstrapSettings.PasswordHashVariable, new PasswordHasher().HashPassword(password));
            builder.ConfigureTestServices(services => services.AddSingleton<ISigningKey>(_signingKey));
        });
        var client = factory.CreateClient();

        var login = await client.PostAsync("/api/v1/auth/login", Json(new { email = "admin.subida@example.test", password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var accessToken = loginDoc.RootElement.GetProperty("access_token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var group = await client.PostAsync("/api/v1/economic-groups", Json(new { name = "Grupo Do Primeiro Admin" }));
        Assert.Equal(HttpStatusCode.Created, group.StatusCode);
        using var groupDoc = JsonDocument.Parse(await group.Content.ReadAsStringAsync());

        var tenant = await client.PostAsync("/api/v1/tenants",
            Json(NewTenantBody(groupDoc.RootElement.GetProperty("group_id").GetString()!, "11444777000161")));
        Assert.Equal(HttpStatusCode.Created, tenant.StatusCode);
    }

    private static object NewTenantBody(string groupId, string cnpj) => new
    {
        group_id = groupId,
        cnpj,
        legal_name = "Empresa Do Grupo Novo S.A.",
        branch_type = "HQ",
        geo_lat = -15.79,
        geo_lng = -47.88,
        scopes = new[] { "BUYER" }
    };
}
