using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;
using M11Module = IdentityService.Modules.M11Esquema.ModuleRegistration;

namespace IdentityService.Tests;

/// <summary>
/// NEW-12 (T-003): a migração <c>AddEmpresaAtualizadaTopic</c> troca <c>ck_outbox_message_topic</c> de 5 para 6 tópicos
/// (acrescenta <c>empresa_atualizada</c>) e o script idempotente para os DBAs faz o mesmo resultado.
/// </summary>
[Trait("Fase", "NEW12")]
[Collection("SharedContainers")]
public class M11EmpresaEstadoTopicoTests
{
    private const string PreviousMigration = "20261204004614_AddUserProvisioning";
    // Fixa o alvo nesta migração: as seguintes (ex.: AddUserManagement, gestão de usuários) mudam o esquema e os tópicos.
    private const string ThisMigration = "20261208101733_AddEmpresaAtualizadaTopic";
    private const string NewTopic = "empresa_atualizada";
    private static readonly string[] OldTopics =
        ["empresa_cadastrada", "tenant_bloqueado", "usuario_bloqueado", "sessao_comprometida", "usuario_cadastrado"];

    private readonly TestcontainersFixture _fixture;

    public M11EmpresaEstadoTopicoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_1_Migracao_AceitaOTopicoNovoEOsCincoAntigos()
    {
        var connStr = await CreateDatabaseAsync();
        await MigrateToAsync(connStr, ThisMigration);

        // A restrição tem exatamente 6 tópicos, o novo incluído.
        Assert.Equal("6", await ScalarAsync(connStr, TopicCountSql));
        Assert.Contains($"'{NewTopic}'", await ScalarAsync(connStr, TopicConstraintSql));

        // O banco aceita o tópico novo e cada um dos 5 antigos.
        foreach (var topic in OldTopics.Append(NewTopic))
        {
            await InsertOutboxAsync(connStr, topic);
        }

        Assert.Equal("6", await ScalarAsync(connStr, "SELECT count(*)::text FROM outbox_message"));

        // Um tópico fora da lista continua recusado.
        await Assert.ThrowsAsync<PostgresException>(() => InsertOutboxAsync(connStr, "topico_inexistente"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_2_Migracao_AplicaEmBaseExistenteSemAlterarAsAnteriores()
    {
        var connStr = await CreateDatabaseAsync();
        await MigrateToAsync(connStr, PreviousMigration);

        // Base que já tem as migrações anteriores e dados na outbox, e a restrição ainda com 5 tópicos.
        Assert.Equal("5", await ScalarAsync(connStr, TopicCountSql));
        var ids = new List<Guid>();
        foreach (var topic in OldTopics)
        {
            ids.Add(await InsertOutboxAsync(connStr, topic));
        }

        var before = await ScalarAsync(connStr,
            "SELECT string_agg(id::text || '|' || topic || '|' || partition_key || '|' || headers::text || '|' || payload::text || '|' || status || '|' || retry_count::text, ';' ORDER BY id) FROM outbox_message");

        await MigrateToAsync(connStr, ThisMigration);

        // As linhas anteriores ficam exatamente como estavam.
        var after = await ScalarAsync(connStr,
            "SELECT string_agg(id::text || '|' || topic || '|' || partition_key || '|' || headers::text || '|' || payload::text || '|' || status || '|' || retry_count::text, ';' ORDER BY id) FROM outbox_message");
        Assert.Equal(before, after);
        Assert.Equal("5", await ScalarAsync(connStr, "SELECT count(*)::text FROM outbox_message"));

        // E a base migrada passa a aceitar o tópico novo; só a restrição de tópicos mudou.
        Assert.Equal("6", await ScalarAsync(connStr, TopicCountSql));
        await InsertOutboxAsync(connStr, NewTopic);
        Assert.Equal("1", await ScalarAsync(connStr,
            "SELECT count(*)::text FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddEmpresaAtualizadaTopic'"));

        // Nenhuma tabela, coluna ou outra restrição nova em relação à base anterior (só o CHECK de tópicos).
        var viaPrevious = await CreateDatabaseAsync();
        await MigrateToAsync(viaPrevious, PreviousMigration);
        Assert.Equal(
            await SchemaFingerprintAsync(viaPrevious, excludeTopicConstraint: true),
            await SchemaFingerprintAsync(connStr, excludeTopicConstraint: true));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_3_TopicosAntigos_ContinuamAceitosAposAMigracao()
    {
        var connStr = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(connStr);

        // Cada um dos 5 tópicos antigos continua aceito, com o mesmo formato de linha de antes.
        foreach (var topic in OldTopics)
        {
            var id = await InsertOutboxAsync(connStr, topic);
            Assert.Equal(topic, await ScalarAsync(connStr, $"SELECT topic FROM outbox_message WHERE id = '{id}'"));
        }

        // A definição da restrição ainda cita os 5 antigos, em ordem, antes do novo.
        var definition = await ScalarAsync(connStr, TopicConstraintSql);
        var positions = OldTopics.Append(NewTopic).Select(t => definition.IndexOf($"'{t}'", StringComparison.Ordinal)).ToArray();
        Assert.All(positions, p => Assert.True(p >= 0));
        Assert.Equal(positions.OrderBy(p => p), positions);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_4_ScriptDba_EhIdempotente()
    {
        var script = await File.ReadAllTextAsync(FindRepoFile("Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql"));

        // O script não cria papel nem concede privilégio, nem tabela, coluna ou índice; roda numa transação.
        var upper = script.ToUpperInvariant();
        foreach (var forbidden in new[] { "GRANT ", "CREATE ROLE", "CREATE USER", "CREATE TABLE", "ADD COLUMN", "CREATE INDEX", "CREATE UNIQUE" })
        {
            Assert.DoesNotContain(forbidden, upper);
        }

        Assert.Contains("BEGIN;", script);
        Assert.Contains("COMMIT;", script);

        var viaScript = await CreateDatabaseAsync();
        await MigrateToAsync(viaScript, PreviousMigration);

        await ExecAsync(viaScript, script);
        var afterFirst = await SchemaFingerprintAsync(viaScript);
        await ExecAsync(viaScript, script); // segunda vez: sem erro e sem diferença
        var afterSecond = await SchemaFingerprintAsync(viaScript);
        Assert.Equal(afterFirst, afterSecond);

        // O resultado do script é igual ao da migração EF.
        var viaEf = await CreateDatabaseAsync();
        await MigrateToAsync(viaEf, ThisMigration);
        Assert.Equal(await SchemaFingerprintAsync(viaEf), afterFirst);

        // O histórico tem a migração uma única vez, com o ID real que a migração EF usa, e o script o cita.
        Assert.Equal("1", await ScalarAsync(viaScript,
            "SELECT count(*)::text FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddEmpresaAtualizadaTopic'"));
        var realId = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
                .UseNpgsql(viaScript).UseSnakeCaseNamingConvention().Options)
            .GetService<IMigrationsAssembly>().Migrations.Keys.Single(k => k.EndsWith("_AddEmpresaAtualizadaTopic"));
        Assert.Equal(realId, await ScalarAsync(viaScript,
            "SELECT migration_id FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddEmpresaAtualizadaTopic'"));
        Assert.Contains(realId, script);

        // Depois do script, a migração EF não tem nada pendente e o banco aceita o tópico novo.
        await MigrateToAsync(viaScript, ThisMigration);
        await InsertOutboxAsync(viaScript, NewTopic);
        Assert.Equal("6", await ScalarAsync(viaScript, TopicCountSql));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_1b_Down_VoltaAosCincoEFalhaComLinhaNova()
    {
        var connStr = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(connStr);

        // Sem linha do tópico novo, o Down volta a restrição aos 5 e as linhas antigas ficam.
        var oldId = await InsertOutboxAsync(connStr, "usuario_cadastrado");
        await MigrateToAsync(connStr, PreviousMigration);
        Assert.Equal("5", await ScalarAsync(connStr, TopicCountSql));
        Assert.Equal("usuario_cadastrado", await ScalarAsync(connStr, $"SELECT topic FROM outbox_message WHERE id = '{oldId}'"));
        await Assert.ThrowsAsync<PostgresException>(() => InsertOutboxAsync(connStr, NewTopic));

        // Com uma linha do tópico novo, o Down falha (a restrição antiga não a aceita) e nada é perdido.
        await M11Module.MigrateDatabaseAsync(connStr);
        var newId = await InsertOutboxAsync(connStr, NewTopic);
        await Assert.ThrowsAnyAsync<Exception>(() => MigrateToAsync(connStr, PreviousMigration));
        Assert.Equal(NewTopic, await ScalarAsync(connStr, $"SELECT topic FROM outbox_message WHERE id = '{newId}'"));
    }

    private const string TopicConstraintSql =
        "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_outbox_message_topic'";

    private const string TopicCountSql =
        "SELECT count(*)::text FROM regexp_matches((SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_outbox_message_topic'), '''[a-z_]+''', 'g')";

    private static async Task<Guid> InsertOutboxAsync(string connStr, string topic)
    {
        var id = Guid.NewGuid();
        await ExecAsync(connStr,
            "INSERT INTO outbox_message (id, topic, partition_key, headers, payload, status, retry_count, created_at) " +
            $"VALUES ('{id}', '{topic}', '{Guid.NewGuid()}', '{{}}'::jsonb, '{{\"teste\":true}}'::jsonb, 'PENDING', 0, now())");
        return id;
    }

    private async Task<string> CreateDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_test_new12_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        return new NpgsqlConnectionStringBuilder(master) { Database = name, Pooling = false }.ConnectionString;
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

    // Colunas, restrições CHECK e o histórico de tabelas: o que a migração não pode alterar além do CHECK de tópicos.
    private static Task<string> SchemaFingerprintAsync(string connStr, bool excludeTopicConstraint = false) => ScalarAsync(connStr,
        "SELECT (SELECT string_agg(table_name||'.'||column_name||':'||data_type||':'||is_nullable||':'||coalesce(column_default,''), ';' ORDER BY table_name, column_name) " +
        "FROM information_schema.columns WHERE table_schema=current_schema()) " +
        "|| '#' || (SELECT string_agg(conname||'='||pg_get_constraintdef(oid), ';' ORDER BY conname) FROM pg_constraint WHERE contype='c'" +
        (excludeTopicConstraint ? " AND conname <> 'ck_outbox_message_topic'" : "") + ") " +
        "|| '#' || (SELECT string_agg(indexname||'='||indexdef, ';' ORDER BY indexname) FROM pg_indexes WHERE schemaname=current_schema())");

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IdentityService.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, relative);
    }
}
