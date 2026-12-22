using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

[Trait("Fase", "F00")]
[Collection("SharedContainers")]
public class M08AcessosTests
{
    private const string ValidPasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";
    private readonly TestcontainersFixture _fixture;
    private readonly TimeProvider _timeProvider = TimeProvider.System;

    public M08AcessosTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private AccessQueries CreateQueries(IdentityDbContext dbContext)
    {
        var redisMux = ConnectionMultiplexer.Connect(_fixture.GetRedisConnectionString());
        return new AccessQueries(dbContext, new DenylistService(redisMux, _timeProvider));
    }

    [Theory(Timeout = 60000)]
    [InlineData(UserStatus.ACTIVE, null)]
    [InlineData(UserStatus.LOCKED, null)]
    [InlineData(UserStatus.SUSPENDED, "ERR-AUTH-004")]
    [InlineData(UserStatus.DELETED, "ERR-AUTH-004")]
    public async Task CA_18_4_Borda_VerificacaoUtilizadorSuspensoOuExcluido_CheckUserAsync(UserStatus status, string? errorCode)
    {
        await _fixture.CleanDatabaseAsync();

        var userId = Guid.NewGuid();
        await using var db = _fixture.CreateDbContext();
        db.UserAccounts.Add(new UserAccount
        {
            Id = userId,
            Email = "conta@example.test",
            PasswordHash = ValidPasswordHash,
            Name = "Utilizador Teste 03",
            Status = status,
            PlatformRole = PlatformRole.NONE,
            LockedUntil = status == UserStatus.LOCKED ? _timeProvider.GetUtcNow().AddMinutes(15) : null,
            DeletedAt = status == UserStatus.DELETED ? _timeProvider.GetUtcNow() : null,
            StatusBeforeDelete = status == UserStatus.DELETED ? UserStatus.ACTIVE : null
        });
        await db.SaveChangesAsync();

        var result = await CreateQueries(db).CheckUserAsync(userId, tRef: null);

        Assert.Equal(errorCode is null, result.Ok);
        Assert.Equal(errorCode, result.ErrorCode);
    }
}
