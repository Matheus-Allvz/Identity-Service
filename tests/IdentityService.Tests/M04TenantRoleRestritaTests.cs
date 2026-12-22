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
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M12EstadoTenant;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Cadastro e mudança de status de tenant com o usuário restrito do banco.</summary>
[Collection("SharedContainers")]
public class M04TenantRoleRestritaTests : IAsyncLifetime
{
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero));

    public M04TenantRoleRestritaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => _fixture.CleanDatabaseAsync();

    public Task DisposeAsync() => _fixture.CleanDatabaseAsync();

    // ---- infraestrutura do teste ----

    private WebApplication CreateApp(string cs)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Configuration["DB_CONNECTION_STRING"] = cs;
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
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
            options.UseNpgsql(cs)
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));
            foreach (var interceptor in sp.GetServices<IInterceptor>())
            {
                options.AddInterceptors(interceptor);
            }
        });
        builder.Services.AddM11Esquema(builder.Configuration);
        builder.Services.AddM12EstadoTenant();
        builder.Services.AddM13Isolamento();

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM04Tenants();
        app.MapM12EstadoTenant();
        return app;
    }

    private sealed record Seeded(Guid TenantId, Guid GroupId, string Cnpj, string LegalName);

    private async Task<List<Seeded>> SeedTenantsAsync(int count, EntityStatus status = EntityStatus.ACTIVE)
    {
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var seeded = new List<Seeded>();
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = $"Grupo {groupId:N}", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        for (var i = 0; i < count; i++)
        {
            var tenantId = Guid.NewGuid();
            var cnpj = Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999).ToString();
            var legalName = $"Razao Sentinela {tenantId:N}";
            db.Tenants.Add(new Tenant
            {
                Id = tenantId, GroupId = groupId, Cnpj = cnpj, LegalName = legalName, BranchType = BranchType.HQ,
                GeoLat = -15.793889m, GeoLng = -47.882778m, Status = status, CreatedAt = now, UpdatedAt = now
            });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.SUPPLIER, IsActive = false, CreatedAt = now });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.TENANT_ADMIN, IsActive = true, CreatedAt = now });
            seeded.Add(new Seeded(tenantId, groupId, cnpj, legalName));
        }

        await db.SaveChangesAsync();
        return seeded;
    }

    private async Task<string> SeedPlatformAdminTokenAsync()
    {
        var now = _timeProvider.GetUtcNow();
        var adminId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.UserAccounts.Add(new UserAccount
            {
                Id = adminId, Email = $"platform-{adminId:N}@example.test", PasswordHash = FakeHash, Name = "Platform Teste",
                PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        return new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: adminId, FamilyId: Guid.NewGuid(), PlatformRole: PlatformRole.PLATFORM_ADMIN, ViewMode: ViewMode.NONE,
            GroupId: null, TenantId: null, AllowedTenants: [], ActiveScope: null, Roles: [], Permissions: [], Act: null)).AccessToken;
    }

    private static async Task<HttpResponseMessage> PatchStatusAsync(WebApplication app, string token, Guid tenantId, string status)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var body = JsonSerializer.Serialize(new { status, reason = "Motivo de teste do estado" });
        return await client.PatchAsync($"/api/v1/tenants/{tenantId:D}/status", new StringContent(body, Encoding.UTF8, "application/json"));
    }

    private async Task ExecAsync(string sql, string? connectionString = null)
    {
        await using var conn = new NpgsqlConnection(connectionString ?? _fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    [Fact(Timeout = 180000)]
    public async Task AC_009_1_CadastroEStatus_ComRoleSemPermissaoForaDoSchema()
    {
        // Usuário de aplicação como o svc_usuarios da AWS: só membro de identity_app (sem herdar), sem BYPASSRLS, sem CREATE,
        // e nenhum privilégio fora do schema do Identity.
        var role = $"probe_{Guid.NewGuid():N}";
        await ExecAsync(
            $"CREATE ROLE {role} LOGIN PASSWORD 'probe-test-pwd' NOSUPERUSER NOCREATEDB NOBYPASSRLS NOINHERIT; " +
            $"GRANT identity_app TO {role}; GRANT USAGE ON SCHEMA public TO {role}; " +
            $"GRANT SELECT ON \"__EFMigrationsHistory\" TO {role};");
        var probeCs = new NpgsqlConnectionStringBuilder(_fixture.GetConnectionString())
        {
            Username = role, Password = "probe-test-pwd", Pooling = false
        }.ConnectionString;

        try
        {
            Assert.Equal("false", await ScalarAsync("SELECT rolbypassrls::text FROM pg_roles WHERE rolname = 'identity_app'"));
            Assert.Equal("0", await ScalarAsync(
                "SELECT count(*) FROM information_schema.role_table_grants WHERE grantee = 'identity_app' AND table_schema <> 'public'"));
            await Assert.ThrowsAsync<PostgresException>(() => ExecAsync("SELECT 1 FROM tenant LIMIT 1", probeCs));

            var existing = (await SeedTenantsAsync(1)).Single();
            var token = await SeedPlatformAdminTokenAsync();

            await using (var app = CreateApp(probeCs))
            {
                await app.StartAsync();

                // Cadastro (EP-06).
                var client = app.GetTestClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var body = JsonSerializer.Serialize(new
                {
                    group_id = existing.GroupId.ToString("D"), cnpj = NewCnpj(), legal_name = "Empresa Gerada de Teste", branch_type = "BRANCH",
                    geo_lat = -23.55052m, geo_lng = -46.633308m, scopes = new[] { "BUYER" }
                });
                var created = await client.PostAsync("/api/v1/tenants", new StringContent(body, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);

                // Mudança de status (EP-08).
                _timeProvider.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(HttpStatusCode.OK, (await PatchStatusAsync(app, token, existing.TenantId, "SUSPENDED")).StatusCode);
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecAsync($"DROP OWNED BY {role}; DROP ROLE {role};");
        }
    }

    // CNPJ com os dois dígitos verificadores corretos, gerado na hora.
    private static string NewCnpj()
    {
        int[] w1 = [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        int[] w2 = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        var digits = new List<int>();
        for (var i = 0; i < 8; i++)
        {
            digits.Add(Random.Shared.Next(1, 10));
        }

        digits.AddRange([0, 0, 0, 1]);
        foreach (var w in new[] { w1, w2 })
        {
            var sum = digits.Select((d, i) => d * w[i]).Sum();
            var r = sum % 11;
            digits.Add(r < 2 ? 0 : 11 - r);
        }

        return string.Concat(digits);
    }
}
