using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-08 (cadastro de usuário): testes de esquema e migração.</summary>
[Trait("Fase", "NEW08")]
[Collection("SharedContainers")]
public class M05CadastroUsuarioTests
{
    private const string ServiceAccountMigration = "20261117001520_AddServiceAccount";
    // Estes testes verificam a AddUserProvisioning: migram até ela, sem aplicar as migrações que vieram depois (NEW-12 em diante).
    private const string UserProvisioningMigration = "20261204004614_AddUserProvisioning";
    private const string Hash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA";

    private readonly TestcontainersFixture _fixture;

    public M05CadastroUsuarioTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_15_Migracao_AplicaEmBaseExistente()
    {
        var connStr = await CreateDatabaseAsync();
        await MigrateToAsync(connStr, ServiceAccountMigration);

        // Base que já tem as migrações anteriores e dados.
        await ExecAsync(connStr,
            $"INSERT INTO user_account (id, email, password_hash, name, created_at, updated_at) " +
            $"VALUES ('01900000-0000-7000-8000-0000000000a1','pessoa@example.test','{Hash}','Pessoa Teste', now(), now())");

        await MigrateToAsync(connStr, UserProvisioningMigration);

        // Dados existentes preservados, com os defaults novos.
        Assert.Equal("false|", await ScalarAsync(connStr,
            "SELECT must_change_password::text || '|' || coalesce(temporary_password_expires_at::text,'') FROM user_account WHERE email='pessoa@example.test'"));

        // Colunas novas existem com o tipo e a nulidade esperados.
        Assert.Equal("boolean|NO|timestamp with time zone|YES", await ScalarAsync(connStr,
            "SELECT (SELECT data_type||'|'||is_nullable FROM information_schema.columns WHERE table_name='user_account' AND column_name='must_change_password' AND table_schema=current_schema()) " +
            "|| '|' || (SELECT data_type||'|'||is_nullable FROM information_schema.columns WHERE table_name='user_account' AND column_name='temporary_password_expires_at' AND table_schema=current_schema())"));

        // CHECK de senha temporária: rejeita estado incoerente.
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connStr,
            "UPDATE user_account SET must_change_password = true WHERE email='pessoa@example.test'"));
        await ExecAsync(connStr,
            "UPDATE user_account SET must_change_password = true, temporary_password_expires_at = now() + interval '1 day' WHERE email='pessoa@example.test'");

        // CHECK de auditoria (16 valores).
        foreach (var type in new[] { "USER_CREATED", "PASSWORD_CHANGED", "TEMP_PASSWORD_REISSUED" })
        {
            Assert.Contains($"'{type}'", await ScalarAsync(connStr,
                "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_auth_audit_log_event_type'"));
        }
        Assert.Equal("16", await ScalarAsync(connStr,
            "SELECT count(*)::text FROM regexp_matches((SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_auth_audit_log_event_type'), '''[A-Z_]+''', 'g')"));
    }

    private async Task<string> CreateDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_test_new08_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        return new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
    }

    private static async Task MigrateToAsync(string connStr, string migrationId)
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(connStr).UseSnakeCaseNamingConvention().Options;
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
