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
/// Gestão de usuários, T-004: o script do Pedido 1 aos DBAs (<c>Docs/DDL-AWS-GestaoUsuarios-Pedido1.sql</c>) produz o
/// mesmo esquema da migração EF <c>AddUserManagement</c> (colunas, checks, FK, índices, grants, função e permissões),
/// é idempotente e registra a migração em <c>__EFMigrationsHistory</c>; a volta só roda sem dado novo e devolve o
/// esquema anterior, removendo a linha do histórico.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M11GestaoUsuariosPedido1ScriptTests
{
    private const string PreviousMigration = "20261208101733_AddEmpresaAtualizadaTopic";
    private const string ScriptPath = "Docs/DDL-AWS-GestaoUsuarios-Pedido1.sql";
    private const string RollbackPath = "Docs/DDL-AWS-GestaoUsuarios-Pedido1-Volta.sql";
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdGVzdGU$aGFzaHRlc3Rl";
    private const string HistorySql =
        "SELECT count(*)::text FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddUserManagement'";

    private readonly TestcontainersFixture _fixture;

    public M11GestaoUsuariosPedido1ScriptTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 120000)]
    public async Task RT_5_ScriptPedido1_IgualAMigracaoEF_EIdempotente()
    {
        var script = await File.ReadAllTextAsync(FindRepoFile(ScriptPath));
        Assert.Contains("BEGIN;", script);
        Assert.Contains("COMMIT;", script);
        var upper = script.ToUpperInvariant();
        Assert.DoesNotContain("CREATE ROLE", upper);
        Assert.DoesNotContain("CREATE USER", upper);
        // SQL dinâmico só no ALTER que fixa o search_path da função no schema corrente; o corpo é conferido no banco.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(upper, "EXECUTE FORMAT"));
        Assert.Contains("EXECUTE format('ALTER FUNCTION anonymize_user_audit(uuid) SET search_path = %I, pg_temp', current_schema())", script);
        // O cabeçalho diz a ordem dos pedidos (Pedido 1 antes da fase 0, Pedido 2 antes da fase 4, antes do merge).
        Assert.Contains("ANTES da fase 0", script);
        Assert.Contains("ANTES da fase 4", script);
        Assert.Contains("ANTES do merge", script);

        var viaScript = await CreateDatabaseAsync();
        await MigrateToAsync(viaScript, PreviousMigration);
        await ExecAsync(viaScript, script);
        var afterFirst = await SchemaFingerprintAsync(viaScript);
        await ExecAsync(viaScript, script); // segunda vez: sem erro e sem diferença
        Assert.Equal(afterFirst, await SchemaFingerprintAsync(viaScript));

        // Mesmo resultado da migração EF: colunas (inclusive status_before_delete), checks, FK, índices, grants,
        // função (definição, dono-definer, search_path e ACL) e permissões dos papéis.
        var viaEf = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(viaEf);
        Assert.Equal(await SchemaFingerprintAsync(viaEf), afterFirst);
        Assert.Contains("user_account.status_before_delete:character varying:16:YES", afterFirst);

        // Corpo da função estático (LANGUAGE sql, sem EXECUTE/format) e search_path = schema em que o script rodou.
        var body = (await ScalarAsync(viaScript, "SELECT prosrc FROM pg_proc WHERE proname = 'anonymize_user_audit'")).ToUpperInvariant();
        Assert.DoesNotContain("EXECUTE", body);
        Assert.DoesNotContain("FORMAT", body);
        Assert.Equal("sql", await ScalarAsync(viaScript,
            "SELECT l.lanname FROM pg_proc p JOIN pg_language l ON l.oid = p.prolang WHERE p.proname = 'anonymize_user_audit'"));
        Assert.Equal("search_path=public, pg_temp", await ScalarAsync(viaScript,
            "SELECT array_to_string(proconfig, ';') FROM pg_proc WHERE proname = 'anonymize_user_audit'"));

        // 36 tipos no check de auditoria, inclusive SESSIONS_LISTED.
        Assert.Equal("36", await ScalarAsync(viaScript,
            "SELECT count(*)::text FROM regexp_matches((SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'ck_auth_audit_log_event_type'), '''[A-Z_]+''', 'g')"));
        Assert.Contains("'SESSIONS_LISTED'", await ScalarAsync(viaScript,
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'ck_auth_audit_log_event_type'"));

        // Histórico: uma linha, com o ID real da migração EF, citado no script; depois dele nada fica pendente.
        Assert.Equal("1", await ScalarAsync(viaScript, HistorySql));
        var realId = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
                .UseNpgsql(viaScript).UseSnakeCaseNamingConvention().Options)
            .GetService<IMigrationsAssembly>().Migrations.Keys.Single(k => k.EndsWith("_AddUserManagement"));
        Assert.Equal(realId, await ScalarAsync(viaScript,
            "SELECT migration_id FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddUserManagement'"));
        Assert.Contains(realId, script);
        await using (var db = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
                         .UseNpgsql(viaScript).UseSnakeCaseNamingConvention().Options))
        {
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }
    }

    [Fact(Timeout = 120000)]
    public async Task RT_5_VoltaPedido1_SemDadoNovo_DevolveOEsquemaAnteriorERemoveOHistorico()
    {
        var script = await File.ReadAllTextAsync(FindRepoFile(ScriptPath));
        var rollback = await File.ReadAllTextAsync(FindRepoFile(RollbackPath));

        var previous = await CreateDatabaseAsync();
        await MigrateToAsync(previous, PreviousMigration);

        var cs = await CreateDatabaseAsync();
        await MigrateToAsync(cs, PreviousMigration);
        await ExecAsync(cs, script);
        await InsertUserAsync(cs, "ACTIVE"); // dado comum não impede a volta
        await ExecAsync(cs, rollback);

        Assert.Equal(await SchemaFingerprintAsync(previous), await SchemaFingerprintAsync(cs));
        Assert.Equal("0", await ScalarAsync(cs, HistorySql));

        await ExecAsync(cs, rollback); // segunda vez: sem erro e sem diferença
        Assert.Equal(await SchemaFingerprintAsync(previous), await SchemaFingerprintAsync(cs));

        // E o banco pode receber o Pedido 1 de novo (ou a migração EF), sem erro.
        await M11Module.MigrateDatabaseAsync(cs);
        Assert.Equal("1", await ScalarAsync(cs, HistorySql));
    }

    [Theory(Timeout = 120000)]
    [InlineData("deleted")]
    [InlineData("audit")]
    [InlineData("outbox")]
    public async Task RT_5_VoltaPedido1_ComDadoNovo_EhRecusadaSemAlterarNada(string kind)
    {
        var script = await File.ReadAllTextAsync(FindRepoFile(ScriptPath));
        var rollback = await File.ReadAllTextAsync(FindRepoFile(RollbackPath));

        var cs = await CreateDatabaseAsync();
        await MigrateToAsync(cs, PreviousMigration);
        await ExecAsync(cs, script);

        switch (kind)
        {
            case "deleted":
                await InsertUserAsync(cs, "DELETED");
                break;
            case "audit":
                await ExecAsync(cs,
                    "INSERT INTO auth_audit_log (id, event_type, ip_address, correlation_id, metadata, created_at) " +
                    $"VALUES ('{Guid.NewGuid()}', 'SESSIONS_LISTED', '127.0.0.1', '{Guid.NewGuid()}', '{{}}'::jsonb, now())");
                break;
            default:
                await ExecAsync(cs,
                    "INSERT INTO outbox_message (id, topic, partition_key, headers, payload, status, retry_count, created_at) " +
                    $"VALUES ('{Guid.NewGuid()}', 'usuario_atualizado', '{Guid.NewGuid()}', '{{}}'::jsonb, '{{\"teste\":true}}'::jsonb, 'PENDING', 0, now())");
                break;
        }

        var before = await SchemaFingerprintAsync(cs);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(cs, rollback));
        Assert.Contains("Volta recusada", ex.MessageText);

        Assert.Equal(before, await SchemaFingerprintAsync(cs));
        Assert.Equal("1", await ScalarAsync(cs, HistorySql));
    }

    [Fact(Timeout = 120000)]
    public async Task REQ_015_FuncaoDoScript_SoAlteraIpEMetadata()
    {
        var script = await File.ReadAllTextAsync(FindRepoFile(ScriptPath));
        var cs = await CreateDatabaseAsync();
        await MigrateToAsync(cs, PreviousMigration);
        await ExecAsync(cs, script);

        var person = await InsertUserAsync(cs, "ACTIVE");
        var admin = await InsertUserAsync(cs, "ACTIVE");
        const string metadata = "{\"email\":\"x@exemplo.test\",\"note\":\"n\",\"reason\":\"r\"}";
        await InsertAuditAsync(cs, person, null, metadata);
        await InsertAuditAsync(cs, person, admin, metadata);
        await InsertAuditAsync(cs, admin, null, metadata);

        const string otherColumns =
            "SELECT string_agg(id::text||'|'||event_type||'|'||coalesce(user_id::text,'')||'|'||coalesce(actor_user_id::text,'')||'|'||" +
            "coalesce(tenant_id::text,'')||'|'||coalesce(group_id::text,'')||'|'||coalesce(ticket_id,'')||'|'||correlation_id::text||'|'||created_at::text, ';' ORDER BY id) FROM auth_audit_log";
        var beforeOther = await ScalarAsync(cs, otherColumns);
        var adminRowBefore = await ScalarAsync(cs, $"SELECT ip_address||'|'||metadata::text FROM auth_audit_log WHERE user_id = '{admin}'");

        await using (var conn = new NpgsqlConnection(cs))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET ROLE identity_app; SELECT anonymize_user_audit('{person}');";
            Assert.Equal(2, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }

        Assert.Equal(beforeOther, await ScalarAsync(cs, otherColumns));
        Assert.Equal("3", await ScalarAsync(cs, "SELECT count(*)::text FROM auth_audit_log"));
        Assert.Equal("0.0.0.0|{\"reason\": \"r\"}", await ScalarAsync(cs,
            $"SELECT ip_address||'|'||metadata::text FROM auth_audit_log WHERE user_id = '{person}' AND actor_user_id IS NULL"));
        Assert.Equal("10.2.2.2|{\"reason\": \"r\"}", await ScalarAsync(cs,
            $"SELECT ip_address||'|'||metadata::text FROM auth_audit_log WHERE user_id = '{person}' AND actor_user_id = '{admin}'"));
        Assert.Equal(adminRowBefore, await ScalarAsync(cs, $"SELECT ip_address||'|'||metadata::text FROM auth_audit_log WHERE user_id = '{admin}'"));
    }

    [Fact(Timeout = 120000)]
    public async Task REQ_015_ScriptNoSchemaUsuarios_FuncaoUsaOSchemaDoServico()
    {
        // Como na AWS (DB_SCHEMA=usuarios, C-027): tabelas só em usuarios, nada do Identity no public, e o DBA roda o
        // script numa sessão com search_path "usuarios, public".
        var script = await File.ReadAllTextAsync(FindRepoFile(ScriptPath));
        var plain = await CreateDatabaseAsync();
        await ExecAsync(plain, "CREATE SCHEMA usuarios; GRANT USAGE ON SCHEMA usuarios TO identity_app;");
        var cs = new NpgsqlConnectionStringBuilder(plain) { SearchPath = "usuarios,public" }.ConnectionString;
        await MigrateToAsync(cs, PreviousMigration);
        Assert.Equal("0", await ScalarAsync(plain,
            "SELECT count(*)::text FROM pg_tables WHERE schemaname = 'public'"));
        Assert.Equal("usuarios", await ScalarAsync(cs, "SELECT current_schema()"));

        // Tabela isca com o mesmo nome no public (schema compartilhado): a função não pode tocá-la.
        await ExecAsync(plain,
            "CREATE TABLE public.auth_audit_log (user_id uuid, actor_user_id uuid, ip_address text, metadata jsonb); " +
            "GRANT SELECT, INSERT, UPDATE ON public.auth_audit_log TO PUBLIC;");

        await ExecAsync(cs, script);

        Assert.Equal("usuarios|search_path=usuarios, pg_temp", await ScalarAsync(cs,
            "SELECT pronamespace::regnamespace::text||'|'||array_to_string(proconfig, ';') FROM pg_proc WHERE proname = 'anonymize_user_audit'"));
        Assert.Equal("1", await ScalarAsync(cs, HistorySql));

        var person = await InsertUserAsync(cs, "ACTIVE");
        await InsertAuditAsync(cs, person, null, "{\"email\":\"x@exemplo.test\",\"reason\":\"r\"}");
        await ExecAsync(plain,
            $"INSERT INTO public.auth_audit_log VALUES ('{person}', NULL, '10.9.9.9', '{{\"email\":\"isca@exemplo.test\"}}'::jsonb)");

        // identity_app chama a função com o search_path da sessão sem usuarios: ela acha auth_audit_log mesmo assim.
        await using (var conn = new NpgsqlConnection(plain))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET ROLE identity_app; SET search_path TO public; SELECT usuarios.anonymize_user_audit('{person}');";
            Assert.Equal(1, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }
        Assert.Equal("0.0.0.0|{\"reason\": \"r\"}", await ScalarAsync(cs,
            $"SELECT ip_address||'|'||metadata::text FROM auth_audit_log WHERE user_id = '{person}'"));
        Assert.Equal("10.9.9.9|{\"email\": \"isca@exemplo.test\"}", await ScalarAsync(plain,
            $"SELECT ip_address||'|'||metadata::text FROM public.auth_audit_log WHERE user_id = '{person}'"));
    }

    private static async Task<Guid> InsertUserAsync(string cs, string status)
    {
        var id = Guid.NewGuid();
        var deleted = status == "DELETED";
        await ExecAsync(cs,
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, " +
            "deleted_at, status_before_delete, created_at, updated_at) " +
            $"VALUES ('{id}', 'u{id:N}@exemplo.test', '{FakeHash}', 'Usuario Teste', '{status}', 'NONE', 0, false, " +
            $"{(deleted ? "now()" : "NULL")}, {(deleted ? "'ACTIVE'" : "NULL")}, now(), now())");
        return id;
    }

    private static async Task InsertAuditAsync(string cs, Guid userId, Guid? actorId, string metadata)
    {
        await ExecAsync(cs,
            "INSERT INTO auth_audit_log (id, event_type, user_id, actor_user_id, ip_address, correlation_id, metadata, created_at) " +
            $"VALUES ('{Guid.NewGuid()}', 'LOGIN_SUCCESS', '{userId}', {(actorId is null ? "NULL" : $"'{actorId}'")}, '10.2.2.2', " +
            $"'{Guid.NewGuid()}', '{metadata}'::jsonb, now())");
    }

    private async Task<string> CreateDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_test_p1_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        return new NpgsqlConnectionStringBuilder(master) { Database = name, Pooling = false }.ConnectionString;
    }

    private static async Task MigrateToAsync(string cs, string migrationId)
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(cs).UseSnakeCaseNamingConvention().Options;
        await using var db = new IdentityDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync(migrationId);
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }

    // Colunas (com tamanho), CHECKs e FKs, índices, privilégios de identity_app, funções do schema (definição sem \r,
    // SECURITY DEFINER, configuração e ACL) e permissões dos papéis.
    private static Task<string> SchemaFingerprintAsync(string cs) => ScalarAsync(cs,
        "SELECT (SELECT string_agg(table_name||'.'||column_name||':'||data_type||':'||coalesce(character_maximum_length::text,'')||':'||is_nullable||':'||coalesce(column_default,''), ';' ORDER BY table_name, column_name) " +
        "FROM information_schema.columns WHERE table_schema = current_schema()) " +
        "|| '#' || (SELECT string_agg(conname||'='||pg_get_constraintdef(oid), ';' ORDER BY conname) FROM pg_constraint WHERE contype IN ('c','f','p','u')) " +
        "|| '#' || (SELECT string_agg(indexname||'='||indexdef, ';' ORDER BY indexname) FROM pg_indexes WHERE schemaname = current_schema()) " +
        "|| '#' || (SELECT string_agg(table_name||':'||privilege_type, ';' ORDER BY table_name, privilege_type) FROM information_schema.role_table_grants WHERE grantee = 'identity_app') " +
        "|| '#' || coalesce((SELECT string_agg(proname||'='||replace(pg_get_functiondef(oid), chr(13), '')||'|'||prosecdef::text||'|'||coalesce(array_to_string(proconfig, ','),'')||'|'||coalesce(proacl::text,''), ';' ORDER BY proname) " +
        "FROM pg_proc WHERE pronamespace = current_schema()::regnamespace), '') " +
        "|| '#' || (SELECT string_agg(name||'='||array_to_string(permissions, ','), ';' ORDER BY name) FROM role)");

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IdentityService.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, relative);
    }
}
