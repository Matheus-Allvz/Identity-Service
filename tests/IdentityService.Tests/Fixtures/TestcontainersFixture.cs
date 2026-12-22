using IdentityService.Modules.M11Esquema.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using Xunit;

namespace IdentityService.Tests.Fixtures;

public class TestcontainersFixture : IAsyncLifetime
{
    public PostgreSqlContainer PostgreSql { get; } = new PostgreSqlBuilder("postgres:17.6")
        .WithDatabase("identity")
        .WithUsername("identity")
        .WithPassword("identity-test")
        .Build();

    public RedisContainer Redis { get; } = new RedisBuilder("redis:7.4.6")
        .Build();

    public string GetConnectionString() => PostgreSql.GetConnectionString();

    public string GetRedisConnectionString() => Redis.GetConnectionString();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(
            PostgreSql.StartAsync(),
            Redis.StartAsync()
        );

        // Executar migrações iniciais (M-11)
        await IdentityService.Modules.M11Esquema.ModuleRegistration.MigrateDatabaseAsync(GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        await Task.WhenAll(
            PostgreSql.DisposeAsync().AsTask(),
            Redis.DisposeAsync().AsTask()
        );
    }

    public async Task CleanDatabaseAsync()
    {
        await using var conn = new NpgsqlConnection(GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "TRUNCATE economic_group, tenant, tenant_scope, user_account, tenant_member, member_role, refresh_token, auth_audit_log CASCADE;";
        await cmd.ExecuteNonQueryAsync();
    }

    public IdentityDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(GetConnectionString())
            .UseSnakeCaseNamingConvention()
            .Options);
}

[CollectionDefinition("SharedContainers")]
public class SharedContainersCollection : ICollectionFixture<TestcontainersFixture>
{
}
