using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace IdentityService.Tests;

/// <summary>C-135 (ADR-27 §2.5): a revogação total derruba todas as sessões do usuário; a de uma sessão, só ela.</summary>
[Trait("Fase", "F01")]
[Collection("SharedContainers")]
public class M02RefreshEscopoTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    public M02RefreshEscopoTests(TestcontainersFixture fixture) => _fixture = fixture;

    private sealed record Seed(Guid UserId, Guid FamilyA, string RawA, string RawB);

    private WebApplication CreateApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Services.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01"));
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM01Login();
        builder.Services.AddM02Refresh();
        builder.Services.AddM07Chaves();
        builder.Services.AddM08Acessos();
        builder.Services.AddM09Logout();
        builder.Services.AddM11Esquema(builder.Configuration);
        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM02Refresh();
        app.MapM07Chaves();
        app.MapM09Logout();
        return app;
    }

    private static (string Raw, string Hash) NewToken()
    {
        var raw = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        return (raw, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw))));
    }

    // Um usuário com duas sessões (famílias de refresh).
    private async Task<Seed> SeedAsync(UserStatus status = UserStatus.ACTIVE)
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var userId = Guid.NewGuid();
        var familyA = Guid.NewGuid();
        var (rawA, hashA) = NewToken();
        var (rawB, hashB) = NewToken();

        await using var db = _fixture.CreateDbContext();
        db.UserAccounts.Add(new UserAccount { Id = userId, Email = "c135@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Usuario C135", Status = status, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now, DeletedAt = status == UserStatus.DELETED ? now : null, StatusBeforeDelete = status == UserStatus.DELETED ? UserStatus.ACTIVE : null });
        foreach (var (hash, family) in new[] { (hashA, familyA), (hashB, Guid.NewGuid()) })
        {
            db.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(), FamilyId = family, UserId = userId, TokenHash = hash, Status = RefreshTokenStatus.ACTIVE,
                CreatedAt = now, ExpiresAt = now.AddSeconds(604800)
            });
        }

        await db.SaveChangesAsync();
        return new Seed(userId, familyA, rawA, rawB);
    }

    private static async Task<(HttpStatusCode Status, string? Code)> RefreshAsync(HttpClient client, string raw)
    {
        var content = new StringContent(JsonSerializer.Serialize(new { refresh_token = raw }), Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/v1/auth/refresh", content);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null);
    }

    [Theory(Timeout = 60000)]
    [InlineData(RevocationOperation.UserEverywhere, HttpStatusCode.Unauthorized, "ERR-AUTH-005")]
    [InlineData(RevocationOperation.FamilyByAdmin, HttpStatusCode.OK, null)]
    public async Task Revogacao_TotalDerrubaTodasAsFamilias_DeUmaSoPreservaAOutra(RevocationOperation op, HttpStatusCode statusB, string? codeB)
    {
        var s = await SeedAsync();
        await using var app = CreateApp();
        await app.StartAsync();
        var client = app.GetTestClient();

        // troca/redefinição de senha, suspensão global e exclusão: revogam no banco e gravam a denylist total
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await using var tx = await scope.ServiceProvider.GetRequiredService<IdentityService.Modules.M11Esquema.Persistence.IdentityDbContext>().Database.BeginTransactionAsync();
            await scope.ServiceProvider.GetRequiredService<IAccessRevoker>().RevokeAsync(op, s.UserId, familyId: s.FamilyA);
            await tx.CommitAsync();
        }

        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-005"), await RefreshAsync(client, s.RawA));
        // UserEverywhere revoga B no banco; FamilyByAdmin não toca em B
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
