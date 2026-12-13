using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M03Contexto;
using IdentityService.Modules.M06Impersonation;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace IdentityService.Tests;

/// <summary>C-135 (ADR-20): revogação por tenant não derruba o refresh dos outros tenants; a total continua derrubando.</summary>
[Trait("Fase", "F01")]
[Collection("SharedContainers")]
public class M02RefreshEscopoTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    public M02RefreshEscopoTests(TestcontainersFixture fixture) => _fixture = fixture;

    private sealed record Seed(Guid UserId, Guid TenantA, Guid TenantB, string RawA, string RawB);

    private WebApplication CreateApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        builder.Services.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01"));
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM01Login();
        builder.Services.AddM02Refresh();
        builder.Services.AddM03Contexto();
        builder.Services.AddM06Impersonation();
        builder.Services.AddM07Chaves();
        builder.Services.AddM08Acessos();
        builder.Services.AddM09Logout();
        builder.Services.AddM11Esquema(builder.Configuration);
        builder.Services.AddM13Isolamento();
        builder.Services.AddM14Eventos(builder.Configuration);
        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM02Refresh();
        app.MapM03Contexto();
        app.MapM06Impersonation();
        app.MapM07Chaves();
        app.MapM09Logout();
        return app;
    }

    private static (string Raw, string Hash) NewToken()
    {
        var raw = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        return (raw, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw))));
    }

    // Um usuário com uma família SINGLE em cada um de dois tenants do mesmo grupo.
    private async Task<Seed> SeedAsync(UserStatus status = UserStatus.ACTIVE)
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (rawA, hashA) = NewToken();
        var (rawB, hashB) = NewToken();
        var tenants = new[] { Guid.NewGuid(), Guid.NewGuid() };

        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "Grupo C135", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.UserAccounts.Add(new UserAccount { Id = userId, Email = "c135@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Usuario C135", Status = status, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now, DeletedAt = status == UserStatus.DELETED ? now : null, StatusBeforeDelete = status == UserStatus.DELETED ? UserStatus.ACTIVE : null });
        for (var i = 0; i < 2; i++)
        {
            db.Tenants.Add(new Tenant { Id = tenants[i], GroupId = groupId, Cnpj = $"9900000100010{i}", LegalName = $"Tenant C135 {i}", BranchType = i == 0 ? BranchType.HQ : BranchType.BRANCH, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
            db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = tenants[i], Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });
            db.TenantMembers.Add(new TenantMember { Id = Guid.NewGuid(), TenantId = tenants[i], UserId = userId, IsOwner = true, CanViewGroup = true, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        }

        foreach (var (hash, tenant) in new[] { (hashA, tenants[0]), (hashB, tenants[1]) })
        {
            db.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(), FamilyId = Guid.NewGuid(), UserId = userId, TokenHash = hash, Status = RefreshTokenStatus.ACTIVE,
                ViewMode = ViewMode.SINGLE, GroupId = groupId, ActiveTenantId = tenant, AllowedTenants = [tenant],
                ActiveScope = OperationalScope.BUYER, CreatedAt = now, ExpiresAt = now.AddSeconds(604800)
            });
        }

        await db.SaveChangesAsync();
        return new Seed(userId, tenants[0], tenants[1], rawA, rawB);
    }

    private static async Task<(HttpStatusCode Status, string? Code)> RefreshAsync(HttpClient client, string raw)
    {
        var content = new StringContent(JsonSerializer.Serialize(new { refresh_token = raw }), Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/v1/auth/refresh", content);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null);
    }

    private static async Task RevokeAsync(WebApplication app, RevocationOperation op, Seed s, IReadOnlyList<Guid>? tenants = null)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAccessRevoker>().RevokeAsync(op, s.UserId, tenants);
    }

    [Fact(Timeout = 60000)]
    public async Task RevogacaoPorTenant_RefreshFuncionaNosOutrosTenantsEFalhaNoDoEscopo()
    {
        var s = await SeedAsync();
        await using var app = CreateApp();
        await app.StartAsync();
        var client = app.GetTestClient();

        // troca de papéis, EP-38 e suspensão por grupo usam esta mesma operação (C4)
        await RevokeAsync(app, RevocationOperation.UserInTenants, s, [s.TenantA]);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IdentityService.Modules.M11Esquema.Persistence.IdentityDbContext>().SaveChangesAsync();
        }

        Assert.Equal((HttpStatusCode.OK, (string?)null), await RefreshAsync(client, s.RawB));
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-005"), await RefreshAsync(client, s.RawA));

        // o access token antigo continua caindo: a denylist limitada ainda vale para ele
        await using var sc = app.Services.CreateAsyncScope();
        var revokedAt = await sc.ServiceProvider.GetRequiredService<IDenylist>().GetUserRevokedAtAsync(s.UserId);
        Assert.NotNull(revokedAt);
    }

    [Theory(Timeout = 60000)]
    [InlineData(RevocationOperation.UserEverywhere, HttpStatusCode.Unauthorized, "ERR-AUTH-005")]
    [InlineData(RevocationOperation.FamilyByAdmin, HttpStatusCode.Forbidden, "ERR-AUTH-004")]
    public async Task RevogacaoTotal_TodasAsFamiliasContinuamCaindo(RevocationOperation op, HttpStatusCode statusB, string codeB)
    {
        var s = await SeedAsync();
        await using var app = CreateApp();
        await app.StartAsync();
        var client = app.GetTestClient();

        // troca/redefinição de senha, suspensão global e exclusão: revogam no banco e gravam a denylist total
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var family = (await scope.ServiceProvider.GetRequiredService<IdentityService.Modules.M11Esquema.Persistence.IdentityDbContext>()
                .RefreshTokens.AsNoTracking().FirstAsync(r => r.ActiveTenantId == s.TenantA)).FamilyId;
            await scope.ServiceProvider.GetRequiredService<IAccessRevoker>().RevokeAsync(op, s.UserId, familyId: family);
            await scope.ServiceProvider.GetRequiredService<IdentityService.Modules.M11Esquema.Persistence.IdentityDbContext>().SaveChangesAsync();
        }

        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-005"), await RefreshAsync(client, s.RawA));
        // UserEverywhere revoga B no banco; FamilyByAdmin deixa B ACTIVE, mas a denylist total a recusa
        Assert.Equal((statusB, codeB), await RefreshAsync(client, s.RawB));
    }

    [Theory(Timeout = 60000)]
    [InlineData(UserStatus.SUSPENDED)]
    [InlineData(UserStatus.DELETED)]
    public async Task ContaSuspensaOuExcluida_RefreshContinuaRecusado(UserStatus status)
    {
        var s = await SeedAsync(status);
        await using var app = CreateApp();
        await app.StartAsync();

        Assert.Equal((HttpStatusCode.Forbidden, "ERR-AUTH-004"), await RefreshAsync(app.GetTestClient(), s.RawB));
    }
}
