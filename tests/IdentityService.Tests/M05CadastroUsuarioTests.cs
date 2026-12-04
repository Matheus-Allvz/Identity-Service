using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;
using M11Module = IdentityService.Modules.M11Esquema.ModuleRegistration;

namespace IdentityService.Tests;

/// <summary>NEW-08 (cadastro de usuário): testes de esquema e migração; os de endpoint entram nas tarefas seguintes.</summary>
[Trait("Fase", "NEW08")]
[Collection("SharedContainers")]
public class M05CadastroUsuarioTests
{
    private const string ServiceAccountMigration = "20261117001520_AddServiceAccount";
    private const string GroupManagerId = "01900000-0000-7000-8000-000000000004";
    private const string Hash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA";

    private readonly TestcontainersFixture _fixture;

    public M05CadastroUsuarioTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_15_Migracao_AplicaEmBaseExistenteEConcedePermissao()
    {
        var connStr = await CreateDatabaseAsync();
        await MigrateToAsync(connStr, ServiceAccountMigration);

        // Base que já tem as migrações anteriores e dados.
        await ExecAsync(connStr,
            $"INSERT INTO user_account (id, email, password_hash, name, created_at, updated_at) " +
            $"VALUES ('01900000-0000-7000-8000-0000000000a1','pessoa@example.test','{Hash}','Pessoa Teste', now(), now())");

        await M11Module.MigrateDatabaseAsync(connStr);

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

        // CHECKs de auditoria (16 valores) e de tópico (5 valores).
        foreach (var type in new[] { "USER_CREATED", "PASSWORD_CHANGED", "TEMP_PASSWORD_REISSUED" })
        {
            Assert.Contains($"'{type}'", await ScalarAsync(connStr,
                "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_auth_audit_log_event_type'"));
        }
        Assert.Equal("16", await ScalarAsync(connStr,
            "SELECT count(*)::text FROM regexp_matches((SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_auth_audit_log_event_type'), '''[A-Z_]+''', 'g')"));
        Assert.Equal("5", await ScalarAsync(connStr,
            "SELECT count(*)::text FROM regexp_matches((SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_outbox_message_topic'), '''[a-z_]+''', 'g')"));

        // GROUP_MANAGER com usuario:criar, em ordem alfabética.
        Assert.Equal("{mapa:visualizar,membro:listar,membro:vincular,tenant:criar,tenant:listar,usuario:criar,usuario:suspender}",
            await ScalarAsync(connStr, $"SELECT permissions::text FROM role WHERE id='{GroupManagerId}'"));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_15b_ScriptDba_EhIdempotente()
    {
        var script = await File.ReadAllTextAsync(FindRepoFile("Docs/DDL-AWS-AddUserProvisioning.sql"));

        // O script não cria papel nem concede privilégio.
        var upper = script.ToUpperInvariant();
        Assert.DoesNotContain("GRANT ", upper);
        Assert.DoesNotContain("CREATE ROLE", upper);
        Assert.DoesNotContain("CREATE USER", upper);
        Assert.Contains("BEGIN;", script);
        Assert.Contains("COMMIT;", script);

        var viaScript = await CreateDatabaseAsync();
        await MigrateToAsync(viaScript, ServiceAccountMigration);

        await ExecAsync(viaScript, script);
        var afterFirst = await SchemaFingerprintAsync(viaScript);
        await ExecAsync(viaScript, script); // segunda vez: sem erro
        var afterSecond = await SchemaFingerprintAsync(viaScript);
        Assert.Equal(afterFirst, afterSecond);

        // O resultado do script é igual ao da migração EF.
        var viaEf = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(viaEf);
        Assert.Equal(await SchemaFingerprintAsync(viaEf), afterFirst);

        // O histórico tem a migração uma única vez, com o ID real.
        Assert.Equal("1", await ScalarAsync(viaScript,
            "SELECT count(*)::text FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddUserProvisioning'"));
        var realId = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
                .UseNpgsql(viaScript).UseSnakeCaseNamingConvention().Options)
            .GetService<IMigrationsAssembly>().Migrations.Keys.Single(k => k.EndsWith("_AddUserProvisioning"));
        Assert.Equal(realId, await ScalarAsync(viaScript,
            "SELECT migration_id FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddUserProvisioning'"));
        Assert.Contains(realId, script);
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

    private static Task<string> SchemaFingerprintAsync(string connStr) => ScalarAsync(connStr,
        "SELECT (SELECT string_agg(table_name||'.'||column_name||':'||data_type||':'||is_nullable||':'||coalesce(column_default,''), ';' ORDER BY table_name, column_name) " +
        "FROM information_schema.columns WHERE table_schema=current_schema()) " +
        "|| '#' || (SELECT string_agg(conname||'='||pg_get_constraintdef(oid), ';' ORDER BY conname) FROM pg_constraint WHERE contype='c') " +
        $"|| '#' || (SELECT permissions::text FROM role WHERE id='{GroupManagerId}')");

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IdentityService.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, relative);
    }
}
