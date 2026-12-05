using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Migração no arranque: sem migração pendente nenhum DDL roda (o usuário só com DML sobe) e
/// AUTO_MIGRATE=false nunca aplica migração (falha clara se houver pendente).
/// </summary>
[Trait("Fase", "F00")]
[Collection("SharedContainers")]
public class M11MigracaoSomenteLeituraTests
{
    private const string LastBeforeUserProvisioning = "20261117001520_AddServiceAccount";

    private readonly TestcontainersFixture _fixture;

    public M11MigracaoSomenteLeituraTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 120000)]
    public async Task Migracao_EsquemaJaMigrado_NaoExecutaDdl_UsuarioSoComDmlSobe()
    {
        var connStr = await CreateDatabaseAsync();
        await SchemaMigrator.MigrateAsync(connStr);

        var role = $"app_dml_{Guid.NewGuid():N}";
        await ExecAsync(connStr, $"CREATE ROLE {role} LOGIN PASSWORD 'dml-only-test';");
        await ExecAsync(connStr,
            $"GRANT USAGE ON SCHEMA public TO {role}; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {role};");
        var dmlConn = new NpgsqlConnectionStringBuilder(connStr) { Username = role, Password = "dml-only-test", Pooling = false }.ConnectionString;

        try
        {
            // Controle: o MigrateAsync do EF, mesmo com tudo migrado, tenta DDL e o usuário sem CREATE leva 42501.
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                var options = new DbContextOptionsBuilder<IdentityDbContext>().UseNpgsql(dmlConn).UseSnakeCaseNamingConvention().Options;
                await using var db = new IdentityDbContext(options);
                await db.Database.MigrateAsync();
            });
            Assert.Contains("42501", (ex as PostgresException ?? ex.InnerException as PostgresException)?.SqlState ?? ex.ToString());

            // O caminho novo não executa DDL: sobe sem erro, com e sem AUTO_MIGRATE.
            await SchemaMigrator.MigrateAsync(dmlConn);
            await SchemaMigrator.MigrateAsync(dmlConn, autoMigrate: false);
            await M11Module_MigrateDatabase(dmlConn);
        }
        finally
        {
            await ExecAsync(connStr, $"REVOKE ALL ON ALL TABLES IN SCHEMA public FROM {role}; REVOKE ALL ON SCHEMA public FROM {role}; DROP ROLE {role};");
        }
    }

    [Fact(Timeout = 120000)]
    public async Task Migracao_AutoMigrateFalse_ComPendente_FalhaClaraSemAplicar()
    {
        var connStr = await CreateDatabaseAsync();
        await MigrateToAsync(connStr, LastBeforeUserProvisioning);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigrator.MigrateAsync(connStr, autoMigrate: false));
        Assert.Contains("AUTO_MIGRATE=false", ex.Message);
        Assert.Contains("AddUserProvisioning", ex.Message);
        Assert.DoesNotContain("AddServiceAccount", ex.Message); // só as pendentes são listadas
        Assert.DoesNotContain("Password", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Nada foi aplicado.
        Assert.Equal("0", await ScalarAsync(connStr,
            "SELECT count(*)::text FROM information_schema.columns WHERE table_name = 'user_account' AND column_name = 'must_change_password'"));
        Assert.Equal(LastBeforeUserProvisioning, await ScalarAsync(connStr,
            "SELECT migration_id FROM \"__EFMigrationsHistory\" ORDER BY migration_id DESC LIMIT 1"));

        // Banco vazio (sem histórico): falha listando tudo e sem criar o histórico.
        var empty = await CreateDatabaseAsync();
        var exEmpty = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigrator.MigrateAsync(empty, autoMigrate: false));
        Assert.Contains("InitialCreate", exEmpty.Message);
        Assert.Contains("AddUserProvisioning", exEmpty.Message);
        Assert.Equal("", await ScalarAsync(empty, "SELECT coalesce(to_regclass('\"__EFMigrationsHistory\"')::text, '')"));
        Assert.Equal("0", await ScalarAsync(empty, "SELECT count(*)::text FROM information_schema.tables WHERE table_schema = 'public'"));
    }

    [Fact(Timeout = 120000)]
    public async Task Migracao_Padrao_MigraComoAntes_EPulaQuandoJaMigrado()
    {
        var connStr = await CreateDatabaseAsync();

        // Padrão (AUTO_MIGRATE ausente → true): banco vazio é migrado por completo.
        Assert.True(SchemaMigrator.ResolveAutoMigrate(new ConfigurationBuilder().Build()));
        await M11Module_MigrateDatabase(connStr);
        var known = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>().UseNpgsql(connStr).Options)
            .Database.GetMigrations().Count();
        Assert.Equal(known.ToString(), await ScalarAsync(connStr, "SELECT count(*)::text FROM \"__EFMigrationsHistory\""));

        // Base com a migração mais recente pendente: migra só ela.
        var partial = await CreateDatabaseAsync();
        await MigrateToAsync(partial, LastBeforeUserProvisioning);
        await M11Module_MigrateDatabase(partial);
        Assert.Equal(known.ToString(), await ScalarAsync(partial, "SELECT count(*)::text FROM \"__EFMigrationsHistory\""));
        Assert.Equal("1", await ScalarAsync(partial,
            "SELECT count(*)::text FROM information_schema.columns WHERE table_name = 'user_account' AND column_name = 'must_change_password'"));

        // Segunda subida: nada a fazer.
        await M11Module_MigrateDatabase(partial);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData(" False ", false)]
    [InlineData("0", false)]
    public void Migracao_ResolveAutoMigrate_Valores(string? raw, bool expected)
    {
        var values = new Dictionary<string, string?>();
        if (raw != null)
        {
            values[SchemaMigrator.AutoMigrateVariable] = raw;
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.Equal(expected, SchemaMigrator.ResolveAutoMigrate(config));
    }

    [Theory]
    [InlineData("talvez")]
    [InlineData("yes")]
    [InlineData("2")]
    public void Migracao_ResolveAutoMigrate_ValorInvalido_Falha(string raw)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SchemaMigrator.AutoMigrateVariable] = raw }).Build();
        Assert.Throws<InvalidOperationException>(() => SchemaMigrator.ResolveAutoMigrate(config));
    }

    private static Task M11Module_MigrateDatabase(string connStr) => ModuleRegistration.MigrateDatabaseAsync(connStr);

    private async Task<string> CreateDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_test_ro_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        return new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
    }

    private static async Task MigrateToAsync(string connStr, string migrationId)
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>().UseNpgsql(connStr).UseSnakeCaseNamingConvention().Options;
        await using var db = new IdentityDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync(migrationId);
    }

    private static async Task ExecAsync(string connStr, string sql)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarAsync(string connStr, string sql)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }
}
