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
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-10 (T-007): EP-20 <c>POST /api/v1/platform/users</c>, só para PLATFORM_ADMIN sem impersonation.</summary>
[Trait("Fase", "NEW10")]
[Collection("SharedContainers")]
public class M01ContasPlataformaTests
{
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";
    private const string NewPassword = "NovaSenha#Plataforma-2026";

    private static readonly Guid ActTenant = Guid.NewGuid();

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    public M01ContasPlataformaTests(TestcontainersFixture fixture)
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
        db.UserAccounts.Add(new UserAccount { Id = seed.PlatformAdminId, Email = "platform-p@example.test", PasswordHash = FakeHash, Name = "Platform Plataforma", PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now });
        db.UserAccounts.Add(new UserAccount { Id = seed.SupportAgentId, Email = "support-p@example.test", PasswordHash = FakeHash, Name = "Suporte Plataforma", PlatformRole = PlatformRole.SUPPORT_AGENT, CreatedAt = now, UpdatedAt = now });
        db.UserAccounts.Add(new UserAccount { Id = seed.RegularUserId, Email = "comum-p@example.test", PasswordHash = FakeHash, Name = "Comum Plataforma", PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return seed;
    }

    private string TokenFor(Guid sub, PlatformRole role, ActorClaim? act = null) =>
        new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(act == null
            ? new AccessTokenClaims(
                Sub: sub, FamilyId: Guid.NewGuid(), PlatformRole: role, ViewMode: ViewMode.NONE,
                GroupId: null, TenantId: null, AllowedTenants: [], ActiveScope: null, Roles: [], Permissions: [], Act: null)
            : new AccessTokenClaims(
                Sub: sub, FamilyId: null, PlatformRole: role, ViewMode: ViewMode.SINGLE,
                GroupId: Guid.NewGuid(), TenantId: ActTenant, AllowedTenants: [ActTenant],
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

    private static object Body(string email = "equipe.nova@example.test", string name = "Pessoa Da Equipe", string role = "SUPPORT_AGENT")
        => new { email, name, platform_role = role };

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private async Task<long> UserCountAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.UserAccounts.LongCountAsync();
    }

    private static Task<HttpResponseMessage> CreateAsync(HttpClient client, object body) =>
        client.PostAsync("/api/v1/platform/users", Json(body));

    [Fact(Timeout = 120000)]
    public async Task AC_012_1_PlatformAdmin_CriaContaDaPlataforma201ComSenhaTemporaria()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN));

        foreach (var (email, role, expected) in new[]
        {
            ("  Suporte.Um@Example.TEST ", "SUPPORT_AGENT", PlatformRole.SUPPORT_AGENT),
            ("segundo.admin@example.test", "PLATFORM_ADMIN", PlatformRole.PLATFORM_ADMIN)
        })
        {
            var response = await CreateAsync(client, Body(email, "  Pessoa Da Equipe  ", role));

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var userId = Guid.Parse(root.GetProperty("user_id").GetString()!);
            Assert.Equal(email.Trim().ToLowerInvariant(), root.GetProperty("email").GetString());
            Assert.Equal("Pessoa Da Equipe", root.GetProperty("name").GetString());
            Assert.Equal(role, root.GetProperty("platform_role").GetString());
            Assert.True(root.GetProperty("must_change_password").GetBoolean());
            var password = root.GetProperty("temporary_password").GetString()!;
            Assert.NotEmpty(password);
            var expiresAt = DateTimeOffset.Parse(root.GetProperty("temporary_password_expires_at").GetString()!);
            Assert.Equal(_timeProvider.GetUtcNow().AddHours(72), expiresAt, TimeSpan.FromSeconds(2));

            await using var db = _fixture.CreateDbContext();
            var stored = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
            Assert.Equal(expected, stored.PlatformRole);
            Assert.Equal(UserStatus.ACTIVE, stored.Status);
            Assert.True(stored.MustChangePassword);
            Assert.False(await db.TenantMembers.IgnoreQueryFilters().AnyAsync(m => m.UserId == userId)); // sem vínculo a tenant
            // A senha só existe na resposta: nada dela na linha gravada (só o hash).
            Assert.DoesNotContain(password, stored.PasswordHash);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_012_2_ContaCriada_Login403Err011_TrocaEp16_LoginSeguinte200()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var admin = ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN));

        var created = await CreateAsync(admin, Body("troca.senha@example.test"));
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var temp = doc.RootElement.GetProperty("temporary_password").GetString()!;

        var anonymous = app.GetTestClient();
        var firstLogin = await anonymous.PostAsync("/api/v1/auth/login", Json(new { email = "troca.senha@example.test", password = temp }));
        Assert.Equal(HttpStatusCode.Forbidden, firstLogin.StatusCode);
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(firstLogin));

        var change = await anonymous.PostAsync("/api/v1/auth/change-password",
            Json(new { email = "troca.senha@example.test", current_password = temp, new_password = NewPassword }));
        Assert.True(change.IsSuccessStatusCode, $"troca de senha: {(int)change.StatusCode}");

        var secondLogin = await anonymous.PostAsync("/api/v1/auth/login", Json(new { email = "troca.senha@example.test", password = NewPassword }));
        Assert.Equal(HttpStatusCode.OK, secondLogin.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_012_3_EmailExistente_409SemPromoverConta()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN));

        // E-mail de uma conta comum (também com caixa e espaços diferentes): 409 e a conta continua NONE.
        foreach (var email in new[] { "comum-p@example.test", "  COMUM-P@Example.test " })
        {
            var response = await CreateAsync(client, Body(email, "Tentativa De Promoção", "PLATFORM_ADMIN"));
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("ERR-CTX-005", await ErrorCodeAsync(response));
        }

        await using var db = _fixture.CreateDbContext();
        var existing = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == seed.RegularUserId);
        Assert.Equal(PlatformRole.NONE, existing.PlatformRole);
        Assert.Equal("Comum Plataforma", existing.Name);
        Assert.Equal(FakeHash, existing.PasswordHash);
        Assert.Equal(3, await UserCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_012_4_PlatformRoleNoneOuInvalidoOuChaveDesconhecida_400()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN));

        string[] invalidBodies =
        [
            "",
            "não é json",
            "[]",
            "{\"email\":\"a@example.test\",\"name\":\"Pessoa\"}",                                                    // platform_role ausente
            "{\"email\":\"a@example.test\",\"name\":\"Pessoa\",\"platform_role\":\"NONE\"}",                          // NONE
            "{\"email\":\"a@example.test\",\"name\":\"Pessoa\",\"platform_role\":\"ROOT\"}",                          // desconhecido
            "{\"email\":\"a@example.test\",\"name\":\"Pessoa\",\"platform_role\":\"support_agent\"}",                 // caixa diferente
            "{\"email\":\"a@example.test\",\"name\":\"Pessoa\",\"platform_role\":null}",
            "{\"email\":\"a@example.test\",\"name\":\"Pessoa\",\"platform_role\":1}",
            "{\"email\":\"a@example.test\",\"name\":\"P\",\"platform_role\":\"SUPPORT_AGENT\"}",                      // name curto
            "{\"email\":\"a@example.test\",\"name\":\"" + new string('x', 161) + "\",\"platform_role\":\"SUPPORT_AGENT\"}", // name longo
            "{\"email\":\"a@example.test\",\"name\":\"Pessoa\",\"platform_role\":\"SUPPORT_AGENT\",\"is_owner\":true}",    // chave desconhecida
            "{\"name\":\"Pessoa\",\"platform_role\":\"SUPPORT_AGENT\"}"                                              // email ausente
        ];

        foreach (var body in invalidBodies)
        {
            var response = await client.PostAsync("/api/v1/platform/users", Raw(body));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("ERR-VAL-001", await ErrorCodeAsync(response));
        }

        // E-mail com formato inválido: 422 ERR-VAL-003 (catálogo), e nada é criado.
        foreach (var email in new[] { "isto-nao-e-email", "a@b", "   ", "sem-arroba.example.test" })
        {
            var response = await CreateAsync(client, Body(email));
            Assert.Equal((HttpStatusCode)422, response.StatusCode);
            Assert.Equal("ERR-VAL-003", await ErrorCodeAsync(response));
        }

        Assert.Equal(3, await UserCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_012_5_SemPermissaoOuAct_403_SemToken_401()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var support = await CreateAsync(ClientWith(app, TokenFor(seed.SupportAgentId, PlatformRole.SUPPORT_AGENT)), Body());
        var regular = await CreateAsync(ClientWith(app, TokenFor(seed.RegularUserId, PlatformRole.NONE)), Body());
        var act = await CreateAsync(
            ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN, new ActorClaim(seed.PlatformAdminId, "TCK-123"))), Body());

        foreach (var response in new[] { support, regular, act })
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(response));
        }

        var anonymous = await CreateAsync(ClientWith(app, null), Body());
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("ERR-AUTH-002", await ErrorCodeAsync(anonymous));

        Assert.Equal(3, await UserCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_012_6_Criacao_AuditoriaSemDadosPessoaisESemEvento()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        const string email = "auditoria.sigilosa@example.test";
        const string name = "Nome Sigiloso Da Equipe";
        var response = await CreateAsync(ClientWith(app, TokenFor(seed.PlatformAdminId, PlatformRole.PLATFORM_ADMIN)), Body(email, name, "SUPPORT_AGENT"));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var userId = Guid.Parse(doc.RootElement.GetProperty("user_id").GetString()!);
        var password = doc.RootElement.GetProperty("temporary_password").GetString()!;

        await using var db = _fixture.CreateDbContext();
        var audit = await db.AuthAuditLogs.AsNoTracking().SingleAsync(a => a.EventType == AuditEventType.USER_CREATED);
        Assert.Equal(userId, audit.UserId);
        Assert.Equal(seed.PlatformAdminId, audit.ActorUserId);
        Assert.Null(audit.TenantId);
        Assert.Null(audit.GroupId);

        using var metadata = JsonDocument.Parse(audit.Metadata);
        Assert.Equal("SUPPORT_AGENT", metadata.RootElement.GetProperty("platform_role").GetString());
        Assert.Single(metadata.RootElement.EnumerateObject());

        var everything = audit.Metadata + audit.UserId + audit.IpAddress;
        Assert.DoesNotContain(email, everything);
        Assert.DoesNotContain("Sigiloso", everything);
        Assert.DoesNotContain(password, everything);

        // Nenhum evento (o EV-05 é de cadastro em tenant).
        Assert.False(await db.OutboxMessages.AnyAsync());
    }
}
