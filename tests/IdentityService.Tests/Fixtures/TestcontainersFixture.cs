using System.Data.Common;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
        cmd.CommandText = "TRUNCATE user_account, refresh_token, auth_audit_log, project, project_access, recovery_code;";
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Família para um token emitido direto pelo teste, com a sessão ativa que o login teria gravado: a administração a
    /// confere no banco. Conta inexistente fica sem sessão. A validade serve a qualquer relógio de teste.
    /// </summary>
    public Guid OpenSession(Guid userId, string? connectionString = null)
    {
        var family = Guid.NewGuid();
        using var conn = new NpgsqlConnection(connectionString ?? GetConnectionString());
        conn.Open();
        using var cmd = new NpgsqlCommand(
            "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, expires_at, created_at) " +
            "SELECT gen_random_uuid(), @f, id, @h, 'ACTIVE', '2100-01-01Z', '2026-01-01Z' FROM user_account WHERE id = @u", conn);
        cmd.Parameters.AddWithValue("f", family);
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("h", family.ToString("N") + family.ToString("N"));
        cmd.ExecuteNonQuery();
        return family;
    }

    /// <summary>Falhas de login já contadas, cinco por origem, sem o custo do Argon2. Nenhuma vem de quem o teste usa.</summary>
    public async Task SeedLoginFailuresAsync(Guid userId, int count, DateTimeOffset now)
    {
        await using var db = CreateDbContext();
        var user = await db.UserAccounts.SingleAsync(u => u.Id == userId);
        for (var i = 0; i < count; i++)
        {
            LoginThrottle.AddFailure(user, $"198.51.100.{100 + i / 5}", now);
        }

        await db.SaveChangesAsync();
    }

    public IdentityDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(GetConnectionString())
            .UseSnakeCaseNamingConvention()
            .Options);
}

/// <summary>Roda a ação do teste antes de cada leitura do EF, para forçar a ordem de uma corrida.</summary>
public sealed class BeforeRead(Func<string, Task> action) : DbCommandInterceptor
{
    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await action(command.CommandText);
        return result;
    }
}

[CollectionDefinition("SharedContainers")]
public class SharedContainersCollection : ICollectionFixture<TestcontainersFixture>
{
}
