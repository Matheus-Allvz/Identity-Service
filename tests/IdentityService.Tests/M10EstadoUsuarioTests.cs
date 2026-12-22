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
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

[Trait("Fase", "F03")]
[Collection("SharedContainers")]
public class M10EstadoUsuarioTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M10EstadoUsuarioTests(TestcontainersFixture fixture)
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

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);

        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM01Login();
        builder.Services.AddM02Refresh();
        builder.Services.AddM07Chaves();
        builder.Services.AddM08Acessos();
        builder.Services.AddM09Logout();
        builder.Services.AddM11Esquema(builder.Configuration);

        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM02Refresh();
        app.MapM07Chaves();
        app.MapM09Logout();
        app.MapM10EstadoUsuario();

        return app;
    }

    private TokenIssuer CreateIssuer()
    {
        return new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build());
    }

    private string CreateToken(Guid userId, PlatformRole platformRole = PlatformRole.NONE)
    {
        var issuer = CreateIssuer();
        var claims = new AccessTokenClaims(Sub: userId, FamilyId: _fixture.OpenSession(userId), PlatformRole: platformRole);
        return issuer.Issue(claims).AccessToken;
    }

    [Fact(Timeout = 60000)]
    public async Task CA_10_1_SuspensaoGlobalPorPlatformAdmin()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();

        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var familyId = Guid.NewGuid();

        await using (var db = _fixture.CreateDbContext())
        {
            var adminUser = new UserAccount { Id = adminId, Email = "admin@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 01", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now };
            var targetUser = new UserAccount { Id = targetUserId, Email = "target@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 02", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now };

            var rt = new RefreshToken
            {
                Id = Guid.NewGuid(),
                FamilyId = familyId,
                UserId = targetUserId,
                TokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("refresh-user-fam-01"))),
                Status = RefreshTokenStatus.ACTIVE,
                CreatedAt = now,
                ExpiresAt = now.AddDays(7)
            };

            db.UserAccounts.AddRange(adminUser, targetUser);
            db.RefreshTokens.Add(rt);
            await db.SaveChangesAsync();
        }

        var token = CreateToken(adminId, platformRole: PlatformRole.PLATFORM_ADMIN);

        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "SUSPENDED",
            reason = "12345"
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PatchAsync($"/api/v1/users/{targetUserId:D}/status", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(targetUserId.ToString("D"), root.GetProperty("user_id").GetString());
        Assert.Equal("SUSPENDED", root.GetProperty("status").GetString());
        Assert.Equal(["user_id", "status", "updated_at"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("2026-04-19T12:00:00Z", root.GetProperty("updated_at").GetString());

        // Assert DB state: target user SUSPENDED, family REVOKED, audit log
        await using (var db = _fixture.CreateDbContext())
        {
            var userInDb = await db.UserAccounts.FirstOrDefaultAsync(u => u.Id == targetUserId);
            Assert.NotNull(userInDb);
            Assert.Equal(UserStatus.SUSPENDED, userInDb.Status);

            var rtInDb = await db.RefreshTokens.FirstOrDefaultAsync(r => r.FamilyId == familyId);
            Assert.NotNull(rtInDb);
            Assert.Equal(RefreshTokenStatus.REVOKED, rtInDb.Status);

            var audit = await db.AuthAuditLogs.FirstOrDefaultAsync(a => a.EventType == AuditEventType.USER_STATUS_CHANGED && a.UserId == targetUserId);
            Assert.NotNull(audit);
            Assert.Equal(adminId, audit.ActorUserId);
            using var meta = JsonDocument.Parse(audit.Metadata!);
            Assert.Equal("SUSPENDED", meta.RootElement.GetProperty("status").GetString());
            Assert.Equal("12345", meta.RootElement.GetProperty("reason").GetString());
        }

        // Assert Redis denylist:user
        var redisMux = ConnectionMultiplexer.Connect(_fixture.GetRedisConnectionString());
        var redisDb = redisMux.GetDatabase();
        var isBlocked = await redisDb.KeyExistsAsync($"denylist:user:{targetUserId:D}");
        Assert.True(isBlocked);
    }

    private async Task<(Guid AdminId, Guid TargetId, Guid FamilyId)> SeedSuspensionScenarioAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var adminId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var familyId = Guid.NewGuid();

        await using var db = _fixture.CreateDbContext();
        db.UserAccounts.AddRange(
            new UserAccount { Id = adminId, Email = "admin@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 01", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now },
            new UserAccount { Id = targetId, Email = "target@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 02", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now });
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            FamilyId = familyId,
            UserId = targetId,
            TokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("refresh-" + familyId))),
            Status = RefreshTokenStatus.ACTIVE,
            CreatedAt = now,
            ExpiresAt = now.AddDays(7)
        });
        await db.SaveChangesAsync();
        return (adminId, targetId, familyId);
    }

    private HttpClient CreateAdminClient(WebApplication app, Guid adminId)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateToken(adminId, PlatformRole.PLATFORM_ADMIN));
        return client;
    }

    private static StringContent SuspendBody() =>
        new(JsonSerializer.Serialize(new { status = "SUSPENDED", reason = "Suspenso" }), Encoding.UTF8, "application/json");

    [Fact(Timeout = 60000)]
    public async Task T009_SuspensaoDerrubaOAccessTokenAntigoNoMe()
    {
        var (adminId, targetId, familyId) = await SeedSuspensionScenarioAsync();
        var targetToken = CreateToken(targetId);

        await using var app = CreateTestApp();
        await app.StartAsync();
        var adminClient = CreateAdminClient(app, adminId);

        var targetClient = app.GetTestClient();
        targetClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", targetToken);
        var before = await targetClient.GetAsync("/api/v1/auth/me");
        Assert.True(before.StatusCode == HttpStatusCode.OK, await before.Content.ReadAsStringAsync());

        var response = await adminClient.PatchAsync($"/api/v1/users/{targetId:D}/status", SuspendBody());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // O catálogo existente mapeia denylist:user para ERR-AUTH-004 (403); o contrato não muda nesta tarefa.
        var after = await targetClient.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Forbidden, after.StatusCode);
        Assert.Contains("ERR-AUTH-004", await after.Content.ReadAsStringAsync());

        await using var db = _fixture.CreateDbContext();
        var rt = await db.RefreshTokens.AsNoTracking().FirstAsync(r => r.FamilyId == familyId);
        Assert.Equal(RefreshTokenStatus.REVOKED, rt.Status);
    }

    [Fact(Timeout = 60000)]
    public async Task T009_RedisForaDoArDesfazASuspensaoCom503()
    {
        var (adminId, targetId, familyId) = await SeedSuspensionScenarioAsync();

        await using var app = CreateTestApp(services =>
        {
            var existing = services.First(d => d.ServiceType == typeof(IDenylist));
            services.Remove(existing);
            services.AddScoped<IDenylist>(sp => new BlockUserFailingDenylist(
                new DenylistService(sp.GetRequiredService<IConnectionMultiplexer>(), sp.GetRequiredService<TimeProvider>())));
        });
        await app.StartAsync();
        var adminClient = CreateAdminClient(app, adminId);

        var response = await adminClient.PatchAsync($"/api/v1/users/{targetId:D}/status", SuspendBody());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("ERR-SYS-002", await response.Content.ReadAsStringAsync());

        await using var db = _fixture.CreateDbContext();
        var rt = await db.RefreshTokens.AsNoTracking().FirstAsync(r => r.FamilyId == familyId);
        Assert.Equal(RefreshTokenStatus.ACTIVE, rt.Status);
        Assert.Equal(UserStatus.ACTIVE, (await db.UserAccounts.AsNoTracking().FirstAsync(u => u.Id == targetId)).Status);
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.USER_STATUS_CHANGED && a.UserId == targetId));
    }

    [Theory(Timeout = 60000)]
    [InlineData(RevocationOperation.UserEverywhere)]
    [InlineData(RevocationOperation.FamilyByAdmin)]
    public async Task T009_RevogadorContaFamiliasEmVezDeLinhas(RevocationOperation operation)
    {
        var (_, targetId, familyId) = await SeedSuspensionScenarioAsync();
        var now = _timeProvider.GetUtcNow();

        // A família gira: a linha original vira CONSUMED e nasce uma ACTIVE (2 linhas, 1 família).
        await using (var db = _fixture.CreateDbContext())
        {
            var original = await db.RefreshTokens.FirstAsync(r => r.FamilyId == familyId);
            original.Status = RefreshTokenStatus.CONSUMED;
            original.ConsumedAt = now;
            db.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(),
                FamilyId = familyId,
                UserId = targetId,
                TokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("rotated-" + familyId))),
                Status = RefreshTokenStatus.ACTIVE,
                CreatedAt = now,
                ExpiresAt = now.AddDays(7)
            });
            await db.SaveChangesAsync();
        }

        await using var app = CreateTestApp();
        await app.StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        await using var tx = await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.BeginTransactionAsync();
        var revoker = scope.ServiceProvider.GetRequiredService<IAccessRevoker>();

        var count = await revoker.RevokeAsync(
            operation,
            targetId,
            operation == RevocationOperation.FamilyByAdmin ? familyId : null);
        Assert.Equal(1, count);

        // Nada mais a revogar: segunda chamada devolve 0.
        Assert.Equal(0, await revoker.RevokeAsync(
            operation,
            targetId,
            operation == RevocationOperation.FamilyByAdmin ? familyId : null));
        await tx.CommitAsync();

        await using var check = _fixture.CreateDbContext();
        Assert.All(await check.RefreshTokens.AsNoTracking().Where(r => r.FamilyId == familyId).ToListAsync(),
            r => Assert.Equal(RefreshTokenStatus.REVOKED, r.Status));
    }

    private sealed class BlockUserFailingDenylist : IDenylist
    {
        private readonly IDenylist _inner;
        public BlockUserFailingDenylist(IDenylist inner) => _inner = inner;

        public Task<long> BlockUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new RedisTimeoutException("Redis command timed out after 15000ms", CommandStatus.Unknown);

        public Task RevokeJtiAsync(string jti, long exp, CancellationToken cancellationToken = default) => _inner.RevokeJtiAsync(jti, exp, cancellationToken);
        public Task<bool> IsJtiRevokedAsync(string jti, CancellationToken cancellationToken = default) => _inner.IsJtiRevokedAsync(jti, cancellationToken);
        public Task<long?> GetUserRevokedAtAsync(Guid userId, CancellationToken cancellationToken = default) => _inner.GetUserRevokedAtAsync(userId, cancellationToken);
    }

    [Theory(Timeout = 60000)]
    [InlineData("proprio_usuario")]
    [InlineData("outro_usuario")]
    public async Task CA_10_3_ContaComumNaoSuspendeNinguem(string tipo)
    {
        var (adminId, comumId, familyId) = await SeedSuspensionScenarioAsync();
        var targetId = tipo == "proprio_usuario" ? comumId : adminId;

        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(comumId));

        var response = await client.PatchAsync($"/api/v1/users/{targetId:D}/status", SuspendBody());
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ERR-CTX-007", doc.RootElement.GetProperty("code").GetString());

        await using var db = _fixture.CreateDbContext();
        Assert.Equal(UserStatus.ACTIVE, (await db.UserAccounts.AsNoTracking().FirstAsync(u => u.Id == targetId)).Status);
        Assert.Equal(RefreshTokenStatus.ACTIVE, (await db.RefreshTokens.AsNoTracking().FirstAsync(r => r.FamilyId == familyId)).Status);
    }

    [Theory(Timeout = 60000)]
    [InlineData(PlatformRole.PLATFORM_ADMIN, 404, "ERR-CTX-008")]
    [InlineData(PlatformRole.NONE, 403, "ERR-CTX-007")]
    public async Task CA_10_4_AlvoInexistenteDevolve404Ou403(PlatformRole ator, int statusEsperado, string erroEsperado)
    {
        var (adminId, comumId, _) = await SeedSuspensionScenarioAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(ator == PlatformRole.PLATFORM_ADMIN ? adminId : comumId, ator));

        var response = await client.PatchAsync($"/api/v1/users/{Guid.NewGuid():D}/status", SuspendBody());

        Assert.Equal(statusEsperado, (int)response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(erroEsperado, doc.RootElement.GetProperty("code").GetString());
    }

    [Fact(Timeout = 60000)]
    public async Task CA_10_5_RepeticaoSuspendedEmGlobalReexecutaEfeitos()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();

        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        await using (var db = _fixture.CreateDbContext())
        {
            var adminUser = new UserAccount { Id = adminId, Email = "admin@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 01", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now };
            var targetUser = new UserAccount { Id = targetUserId, Email = "target@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 02", Status = UserStatus.SUSPENDED, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now };

            db.UserAccounts.AddRange(adminUser, targetUser);
            await db.SaveChangesAsync();
        }

        var redisMux = ConnectionMultiplexer.Connect(_fixture.GetRedisConnectionString());
        var redisDb = redisMux.GetDatabase();
        await redisDb.StringSetAsync($"denylist:user:{targetUserId:D}", now.ToUnixTimeSeconds().ToString(), TimeSpan.FromSeconds(900));

        var token = CreateToken(adminId, platformRole: PlatformRole.PLATFORM_ADMIN);

        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "SUSPENDED",
            reason = "Repetir"
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PatchAsync($"/api/v1/users/{targetUserId:D}/status", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var isBlocked = await redisDb.KeyExistsAsync($"denylist:user:{targetUserId:D}");
        Assert.True(isBlocked);

        await using (var db = _fixture.CreateDbContext())
        {
            var audits = await db.AuthAuditLogs.Where(a => a.EventType == AuditEventType.USER_STATUS_CHANGED && a.UserId == targetUserId).ToListAsync();
            Assert.Single(audits);
        }
    }

    [Fact(Timeout = 60000)]
    public async Task CA_13_1_ReativacaoGlobalPorPlatformAdminDesbloqueiaLocked()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();

        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var lockedUntil = DateTimeOffset.FromUnixTimeSeconds(1776600900);

        await using (var db = _fixture.CreateDbContext())
        {
            var adminUser = new UserAccount { Id = adminId, Email = "admin@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 01", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now };
            var targetUser = new UserAccount
            {
                Id = targetUserId,
                Email = "target@example.test",
                PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g",
                Name = "Utilizador Teste 02",
                Status = UserStatus.LOCKED,
                PlatformRole = PlatformRole.NONE,
                FailedLoginAttempts = 5,
                LockedUntil = lockedUntil,
                CreatedAt = now,
                UpdatedAt = now
            };

            db.UserAccounts.AddRange(adminUser, targetUser);
            await db.SaveChangesAsync();
        }

        var token = CreateToken(adminId, platformRole: PlatformRole.PLATFORM_ADMIN);

        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "ACTIVE",
            reason = "Reativa"
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PatchAsync($"/api/v1/users/{targetUserId:D}/status", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(targetUserId.ToString("D"), root.GetProperty("user_id").GetString());
        Assert.Equal("ACTIVE", root.GetProperty("status").GetString());

        // Assert DB state: status ACTIVE, failed_login_attempts 0, locked_until null
        await using (var db = _fixture.CreateDbContext())
        {
            var userInDb = await db.UserAccounts.FirstOrDefaultAsync(u => u.Id == targetUserId);
            Assert.NotNull(userInDb);
            Assert.Equal(UserStatus.ACTIVE, userInDb.Status);
            Assert.Equal(0, userInDb.FailedLoginAttempts);
            Assert.Null(userInDb.LockedUntil);

            var audit = await db.AuthAuditLogs.FirstOrDefaultAsync(a => a.EventType == AuditEventType.USER_STATUS_CHANGED && a.UserId == targetUserId);
            Assert.NotNull(audit);
            Assert.Equal(adminId, audit.ActorUserId);
        }
    }

    [Theory(Timeout = 60000)]
    [InlineData("{\"status\":\"ACTIVE\",\"reason\":\"Reativa\"}", 200, "Nenhum")]
    [InlineData("{\"status\":\"LOCKED\",\"reason\":\"Bloqueio\"}", 400, "ERR-VAL-001")]
    [InlineData("{\"status\":\"ACTIVE\",\"reason\":\"1234\"}", 400, "ERR-VAL-001")]
    public async Task CA_13_3_ValidacaoCorpoMalformadoERepeticao(string corpo, int statusEsperado, string erroEsperado)
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();

        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        await using (var db = _fixture.CreateDbContext())
        {
            var adminUser = new UserAccount { Id = adminId, Email = "admin@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 01", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now };
            var targetUser = new UserAccount { Id = targetUserId, Email = "target@example.test", PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g", Name = "Utilizador Teste 02", Status = UserStatus.ACTIVE, PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now };

            db.UserAccounts.AddRange(adminUser, targetUser);
            await db.SaveChangesAsync();
        }

        var token = CreateToken(adminId, platformRole: PlatformRole.PLATFORM_ADMIN);

        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var content = new StringContent(corpo, Encoding.UTF8, "application/json");

        var response = await client.PatchAsync($"/api/v1/users/{targetUserId:D}/status", content);
        Assert.Equal(statusEsperado, (int)response.StatusCode);

        if (erroEsperado != "Nenhum")
        {
            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(erroEsperado, doc.RootElement.GetProperty("code").GetString());
        }
    }
}
