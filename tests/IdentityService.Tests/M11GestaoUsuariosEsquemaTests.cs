using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;
using M11Module = IdentityService.Modules.M11Esquema.ModuleRegistration;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-002: a migração local <c>AddUserManagement</c> (conteúdo do Pedido 1, TDD §4.5) — checks da
/// exclusão lógica (REQ-005, ADR-19, ADR-26), <c>refresh_token.origin_ip</c> (REQ-012), 36 tipos de auditoria, tópico
/// <c>usuario_atualizado</c>, <c>GRANT DELETE</c> em <c>tenant_member</c>/<c>member_role</c>, função
/// <c>anonymize_user_audit</c> (REQ-015, ADR-25) e permissões novas do <c>GROUP_MANAGER</c>. Testes diretos no banco.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M11GestaoUsuariosEsquemaTests
{
    private const string PreviousMigration = "20261208101733_AddEmpresaAtualizadaTopic";
    private const string GroupManagerId = "01900000-0000-7000-8000-000000000004";
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdGVzdGU$aGFzaHRlc3Rl";
    private static readonly string[] NewPermissions = ["auditoria:ler", "membro:editar", "membro:remover", "papel:gerenciar"];

    private static readonly string[] NewAuditTypes =
    [
        "MEMBER_ROLES_CHANGED", "MEMBER_REMOVED", "MEMBER_UPDATED", "MEMBER_STATUS_CHANGED", "USER_DELETED", "USER_RESTORED",
        "USER_UPDATED", "EMAIL_CHANGE_REQUESTED", "USER_UNLOCKED", "SESSION_REVOKED", "SESSIONS_LISTED", "ROLE_CREATED",
        "ROLE_UPDATED", "ROLE_DELETED", "INVITE_SENT", "INVITE_ACCEPTED", "ANONYMIZATION_REQUESTED", "USER_ANONYMIZED",
        "DATA_EXPORTED", "MEMBER_SESSIONS_REVOKED",
    ];

    private readonly TestcontainersFixture _fixture;

    public M11GestaoUsuariosEsquemaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 120000)]
    public async Task RT_5_Migracao_AplicaEDesfazNoBancoDeTeste()
    {
        var cs = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(cs);

        Assert.Equal("1", await ScalarAsync(cs,
            "SELECT count(*)::text FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddUserManagement'"));
        Assert.Equal("5", await ScalarAsync(cs,
            "SELECT count(*)::text FROM information_schema.columns WHERE table_schema = current_schema() AND " +
            "((table_name = 'user_account' AND column_name IN ('deleted_at','deleted_by','anonymized_at','status_before_delete')) " +
            " OR (table_name = 'refresh_token' AND column_name = 'origin_ip'))"));
        Assert.Equal("character varying:45:YES", await ScalarAsync(cs,
            "SELECT data_type || ':' || character_maximum_length || ':' || is_nullable FROM information_schema.columns " +
            "WHERE table_name = 'refresh_token' AND column_name = 'origin_ip'"));
        Assert.Equal("character varying:16:YES", await ScalarAsync(cs,
            "SELECT data_type || ':' || character_maximum_length || ':' || is_nullable FROM information_schema.columns " +
            "WHERE table_name = 'user_account' AND column_name = 'status_before_delete'"));
        Assert.Equal("FOREIGN KEY (deleted_by) REFERENCES user_account(id) ON DELETE RESTRICT", await ScalarAsync(cs,
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'fk_user_account_deleted_by'"));
        Assert.Contains("char_length((origin_ip)::text) >= 2", await ScalarAsync(cs,
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'ck_refresh_token_origin_ip'"));

        // Desfaz: o esquema volta a ser exatamente o da migração anterior.
        await MigrateToAsync(cs, PreviousMigration);
        var viaPrevious = await CreateDatabaseAsync();
        await MigrateToAsync(viaPrevious, PreviousMigration);
        Assert.Equal(await SchemaFingerprintAsync(viaPrevious), await SchemaFingerprintAsync(cs));
        Assert.Equal("", await ScalarAsync(cs, "SELECT coalesce(to_regprocedure('anonymize_user_audit(uuid)')::text, '')"));
        Assert.Equal("false", await ScalarAsync(cs, "SELECT has_table_privilege('identity_app', 'member_role', 'DELETE')::text"));
        Assert.Equal("false", await ScalarAsync(cs, "SELECT has_table_privilege('identity_app', 'tenant_member', 'DELETE')::text"));
        Assert.Equal(
            "mapa:visualizar,membro:listar,membro:vincular,tenant:criar,tenant:listar,usuario:criar,usuario:suspender",
            await ScalarAsync(cs, $"SELECT array_to_string(permissions, ',') FROM role WHERE id = '{GroupManagerId}'"));

        // E aplica de novo sem erro.
        await M11Module.MigrateDatabaseAsync(cs);
        Assert.Equal("1", await ScalarAsync(cs,
            "SELECT count(*)::text FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddUserManagement'"));
    }

    [Fact(Timeout = 120000)]
    public async Task REQ_005_ChecksDaExclusao_RecusamEstadosIncoerentes()
    {
        var cs = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(cs);

        // DELETED sem deleted_at.
        await AssertCheckViolationAsync(cs, "ck_user_account_deleted",
            () => InsertUserAsync(cs, "DELETED", deletedAt: null, statusBeforeDelete: "'ACTIVE'"));
        // deleted_at com status diferente de DELETED.
        await AssertCheckViolationAsync(cs, "ck_user_account_deleted",
            () => InsertUserAsync(cs, "ACTIVE", deletedAt: "now()"));
        // anonymized_at com status diferente de DELETED.
        await AssertCheckViolationAsync(cs, "ck_user_account_anonymized",
            () => InsertUserAsync(cs, "ACTIVE", anonymizedAt: "now()"));
        // DELETED sem status_before_delete.
        await AssertCheckViolationAsync(cs, "ck_user_account_deleted_state",
            () => InsertUserAsync(cs, "DELETED", deletedAt: "now()"));
        // status_before_delete preenchido com status diferente de DELETED.
        await AssertCheckViolationAsync(cs, "ck_user_account_deleted_state",
            () => InsertUserAsync(cs, "ACTIVE", statusBeforeDelete: "'ACTIVE'"));
        await AssertCheckViolationAsync(cs, "ck_user_account_deleted_state",
            () => InsertUserAsync(cs, "SUSPENDED", statusBeforeDelete: "'SUSPENDED'"));
        // status_before_delete só aceita ACTIVE ou SUSPENDED (LOCKED já vem normalizado para ACTIVE).
        await AssertCheckViolationAsync(cs, "ck_user_account_status_before_delete",
            () => InsertUserAsync(cs, "DELETED", deletedAt: "now()", statusBeforeDelete: "'LOCKED'"));
        await AssertCheckViolationAsync(cs, "ck_user_account_status_before_delete",
            () => InsertUserAsync(cs, "DELETED", deletedAt: "now()", statusBeforeDelete: "'DELETED'"));

        // Estados coerentes são aceitos: excluída (voltando a ACTIVE ou SUSPENDED), anonimizada, e as contas comuns.
        var admin = await InsertUserAsync(cs, "ACTIVE");
        var deleted = await InsertUserAsync(cs, "DELETED", deletedAt: "now()", statusBeforeDelete: "'ACTIVE'", deletedBy: admin);
        await InsertUserAsync(cs, "DELETED", deletedAt: "now()", statusBeforeDelete: "'SUSPENDED'");
        await InsertUserAsync(cs, "DELETED", deletedAt: "now()", statusBeforeDelete: "'ACTIVE'", anonymizedAt: "now()");
        await InsertUserAsync(cs, "SUSPENDED");
        Assert.Equal(admin.ToString(), await ScalarAsync(cs, $"SELECT deleted_by::text FROM user_account WHERE id = '{deleted}'"));

        // deleted_by referencia uma conta existente.
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertUserAsync(cs, "DELETED", deletedAt: "now()", statusBeforeDelete: "'ACTIVE'", deletedBy: Guid.NewGuid()));
        Assert.Equal("fk_user_account_deleted_by", ex.ConstraintName);

        // Sair de DELETED mantendo anonymized_at é recusado (a trava "anonimizado não restaura" no banco).
        var anon = await InsertUserAsync(cs, "DELETED", deletedAt: "now()", statusBeforeDelete: "'ACTIVE'", anonymizedAt: "now()");
        await AssertCheckViolationAsync(cs, "ck_user_account_anonymized", () => ExecAsync(cs,
            $"UPDATE user_account SET status = 'ACTIVE', deleted_at = NULL, status_before_delete = NULL WHERE id = '{anon}'"));
    }

    [Fact(Timeout = 120000)]
    public async Task RT_5_IdentityApp_ApagaMembroEPapelMasNaoAuditoriaNemConta()
    {
        var cs = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(cs);

        // Dados reais para apagar: grupo, empresa, conta, vínculo e papel do vínculo.
        var user = await InsertUserAsync(cs, "ACTIVE");
        var group = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var member = Guid.NewGuid();
        await ExecAsync(cs,
            $"INSERT INTO economic_group (id, name, status, created_at, updated_at) VALUES ('{group}', 'Grupo Teste', 'ACTIVE', now(), now());" +
            "INSERT INTO tenant (id, group_id, cnpj, legal_name, branch_type, geo_lat, geo_lng, status, created_at, updated_at) " +
            $"VALUES ('{tenant}', '{group}', '{Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999)}', 'Empresa Teste', 'HQ', 0, 0, 'ACTIVE', now(), now());" +
            "INSERT INTO tenant_member (id, tenant_id, user_id, is_owner, can_view_group, status, created_at, updated_at) " +
            $"VALUES ('{member}', '{tenant}', '{user}', false, false, 'ACTIVE', now(), now());" +
            $"INSERT INTO member_role (id, tenant_member_id, tenant_id, role_id, created_at) VALUES ('{Guid.NewGuid()}', '{member}', '{tenant}', '{GroupManagerId}', now());");
        await InsertAuditAsync(cs, "LOGIN_SUCCESS", user, null, "{}");

        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await ExecOnAsync(conn, "SET ROLE identity_app; SELECT set_config('app.auth_flow', 'true', false);");

        Assert.Equal(1, await ExecOnAsync(conn, $"DELETE FROM member_role WHERE tenant_member_id = '{member}'"));
        Assert.Equal(1, await ExecOnAsync(conn, $"DELETE FROM tenant_member WHERE id = '{member}'"));

        var exAudit = await Assert.ThrowsAsync<PostgresException>(() => ExecOnAsync(conn, $"DELETE FROM auth_audit_log WHERE user_id = '{user}'"));
        Assert.Equal("42501", exAudit.SqlState);
        var exUser = await Assert.ThrowsAsync<PostgresException>(() => ExecOnAsync(conn, $"DELETE FROM user_account WHERE id = '{user}'"));
        Assert.Equal("42501", exUser.SqlState);
        // A auditoria continua sem UPDATE para a aplicação.
        var exUpdate = await Assert.ThrowsAsync<PostgresException>(() => ExecOnAsync(conn, "UPDATE auth_audit_log SET metadata = '{}'::jsonb"));
        Assert.Equal("42501", exUpdate.SqlState);

        await ExecOnAsync(conn, "RESET ROLE;");
        Assert.Equal("1", await ScalarAsync(cs, $"SELECT count(*)::text FROM auth_audit_log WHERE user_id = '{user}'"));
        Assert.Equal("1", await ScalarAsync(cs, $"SELECT count(*)::text FROM user_account WHERE id = '{user}'"));
    }

    [Fact(Timeout = 120000)]
    public async Task RT_5_Auditoria_Aceita36TiposERecusaO37o()
    {
        var cs = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(cs);

        Assert.Equal("36", await ScalarAsync(cs,
            "SELECT count(*)::text FROM regexp_matches((SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'ck_auth_audit_log_event_type'), '''[A-Z_]+''', 'g')"));

        // O enum da aplicação tem os 36, e os 20 novos estão nele (inclusive SESSIONS_LISTED).
        var all = Enum.GetNames<AuditEventType>();
        Assert.Equal(36, all.Length);
        Assert.All(NewAuditTypes, t => Assert.Contains(t, all));

        foreach (var type in all)
        {
            await InsertAuditAsync(cs, type, null, null, "{}");
        }

        Assert.Equal("36", await ScalarAsync(cs, "SELECT count(DISTINCT event_type)::text FROM auth_audit_log"));
        await AssertCheckViolationAsync(cs, "ck_auth_audit_log_event_type",
            () => InsertAuditAsync(cs, "TIPO_INEXISTENTE", null, null, "{}"));
    }

    [Fact(Timeout = 120000)]
    public async Task RT_5_Outbox_AceitaUsuarioAtualizadoEMantemOsAnteriores()
    {
        var cs = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(cs);

        string[] topics = ["empresa_cadastrada", "tenant_bloqueado", "usuario_bloqueado", "sessao_comprometida",
            "usuario_cadastrado", "empresa_atualizada", "usuario_atualizado"];
        foreach (var topic in topics)
        {
            await ExecAsync(cs,
                "INSERT INTO outbox_message (id, topic, partition_key, headers, payload, status, retry_count, created_at) " +
                $"VALUES ('{Guid.NewGuid()}', '{topic}', '{Guid.NewGuid()}', '{{}}'::jsonb, '{{\"teste\":true}}'::jsonb, 'PENDING', 0, now())");
        }

        Assert.Equal("7", await ScalarAsync(cs, "SELECT count(*)::text FROM outbox_message"));
        await AssertCheckViolationAsync(cs, "ck_outbox_message_topic", () => ExecAsync(cs,
            "INSERT INTO outbox_message (id, topic, partition_key, headers, payload, status, retry_count, created_at) " +
            $"VALUES ('{Guid.NewGuid()}', 'topico_inexistente', '{Guid.NewGuid()}', '{{}}'::jsonb, '{{}}'::jsonb, 'PENDING', 0, now())"));
    }

    [Fact(Timeout = 120000)]
    public async Task RT_5_GroupManager_Ganha4PermissoesEMantemAsAtuais()
    {
        var cs = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(cs);

        var permissions = (await ScalarAsync(cs,
            $"SELECT array_to_string(permissions, ',') FROM role WHERE id = '{GroupManagerId}'")).Split(',');
        Assert.All(NewPermissions, p => Assert.Contains(p, permissions));
        Assert.Contains("membro:listar", permissions);
        Assert.Contains("usuario:suspender", permissions);
        Assert.Contains("usuario:criar", permissions);
        Assert.Equal(11, permissions.Length);
        Assert.Equal(permissions.Order(StringComparer.Ordinal), permissions); // em ordem e sem duplicata
        Assert.Equal(permissions.Length, permissions.Distinct().Count());

        // Os outros papéis não mudam.
        Assert.Equal("0", await ScalarAsync(cs,
            $"SELECT count(*)::text FROM role WHERE id <> '{GroupManagerId}' AND permissions && '{{membro:editar,membro:remover,auditoria:ler,papel:gerenciar}}'::text[]"));
    }

    [Fact(Timeout = 120000)]
    public async Task REQ_015_FuncaoDeAnonimizacao_SoAlteraIpEChavesPessoais()
    {
        var cs = await CreateDatabaseAsync();
        await M11Module.MigrateDatabaseAsync(cs);

        // Definição: SECURITY DEFINER, search_path fixo, EXECUTE só para a aplicação (nada para PUBLIC).
        Assert.Equal("true", await ScalarAsync(cs, "SELECT prosecdef::text FROM pg_proc WHERE proname = 'anonymize_user_audit'"));
        Assert.Equal("search_path=public, pg_temp", await ScalarAsync(cs,
            "SELECT array_to_string(proconfig, ';') FROM pg_proc WHERE proname = 'anonymize_user_audit'"));
        Assert.Equal("true", await ScalarAsync(cs,
            "SELECT has_function_privilege('identity_app', 'anonymize_user_audit(uuid)', 'EXECUTE')::text"));
        Assert.Equal("0", await ScalarAsync(cs,
            "SELECT count(*)::text FROM pg_proc p, aclexplode(coalesce(p.proacl, acldefault('f', p.proowner))) a " +
            "WHERE p.proname = 'anonymize_user_audit' AND a.grantee = 0"));
        Assert.DoesNotContain("EXECUTE ", (await ScalarAsync(cs,
            "SELECT prosrc FROM pg_proc WHERE proname = 'anonymize_user_audit'")).ToUpperInvariant().Replace("SECURITY", ""));

        var person = await InsertUserAsync(cs, "ACTIVE");
        var admin = await InsertUserAsync(cs, "ACTIVE");
        var other = await InsertUserAsync(cs, "ACTIVE");
        const string personal = "{\"email\":\"x@exemplo.test\",\"name\":\"N\",\"old_email\":\"a\",\"new_email\":\"b\",\"old_name\":\"c\",\"new_name\":\"d\",\"note\":\"e\",\"scope\":\"TENANT\"}";
        var own = await InsertAuditAsync(cs, "LOGIN_SUCCESS", person, null, personal, "10.1.1.1");      // ação dela, sem ator
        var acted = await InsertAuditAsync(cs, "MEMBER_REMOVED", other, person, personal, "10.1.1.2");  // ela agiu sobre outro
        var byAdmin = await InsertAuditAsync(cs, "USER_DELETED", person, admin, personal, "10.1.1.3");  // admin agiu sobre ela
        var unrelated = await InsertAuditAsync(cs, "LOGIN_SUCCESS", other, null, personal, "10.1.1.4"); // não é dela
        var before = await ScalarAsync(cs, AuditSnapshotSql(unrelated));
        var otherColumns = await ScalarAsync(cs, OtherColumnsSql);

        await using (var conn = new NpgsqlConnection(cs))
        {
            await conn.OpenAsync();
            await ExecOnAsync(conn, "SET ROLE identity_app;");
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT anonymize_user_audit('{person}')";
            Assert.Equal(3, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }

        Assert.Equal("0.0.0.0", await ScalarAsync(cs, $"SELECT ip_address FROM auth_audit_log WHERE id = '{own}'"));
        Assert.Equal("0.0.0.0", await ScalarAsync(cs, $"SELECT ip_address FROM auth_audit_log WHERE id = '{acted}'"));
        Assert.Equal("10.1.1.3", await ScalarAsync(cs, $"SELECT ip_address FROM auth_audit_log WHERE id = '{byAdmin}'"));
        foreach (var id in new[] { own, acted, byAdmin })
        {
            Assert.Equal("{\"scope\": \"TENANT\"}", await ScalarAsync(cs, $"SELECT metadata::text FROM auth_audit_log WHERE id = '{id}'"));
        }

        // A linha que não é dela fica intacta; nenhuma linha é apagada e as outras colunas não mudam.
        Assert.Equal(before, await ScalarAsync(cs, AuditSnapshotSql(unrelated)));
        Assert.Equal("4", await ScalarAsync(cs, "SELECT count(*)::text FROM auth_audit_log"));
        Assert.Equal(otherColumns, await ScalarAsync(cs, OtherColumnsSql));
    }

    private const string OtherColumnsSql =
        "SELECT string_agg(id::text||'|'||event_type||'|'||coalesce(user_id::text,'')||'|'||coalesce(actor_user_id::text,'')||'|'||correlation_id::text||'|'||created_at::text, ';' ORDER BY id) FROM auth_audit_log";

    private static string AuditSnapshotSql(Guid id) =>
        $"SELECT ip_address || '|' || metadata::text FROM auth_audit_log WHERE id = '{id}'";

    private static async Task<Guid> InsertUserAsync(string cs, string status, string? deletedAt = null,
        string? statusBeforeDelete = null, string? anonymizedAt = null, Guid? deletedBy = null)
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs,
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, " +
            "locked_until, deleted_at, deleted_by, anonymized_at, status_before_delete, created_at, updated_at) " +
            $"VALUES ('{id}', 'u{id:N}@exemplo.test', '{FakeHash}', 'Usuario Teste', '{status}', 'NONE', 0, false, " +
            $"{(status == "LOCKED" ? "now() + interval '15 minutes'" : "NULL")}, {deletedAt ?? "NULL"}, " +
            $"{(deletedBy is null ? "NULL" : $"'{deletedBy}'")}, {anonymizedAt ?? "NULL"}, {statusBeforeDelete ?? "NULL"}, now(), now())");
        return id;
    }

    private static async Task<Guid> InsertAuditAsync(string cs, string type, Guid? userId, Guid? actorId, string metadata, string ip = "127.0.0.1")
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs,
            "INSERT INTO auth_audit_log (id, event_type, user_id, actor_user_id, ip_address, correlation_id, metadata, created_at) " +
            $"VALUES ('{id}', '{type}', {(userId is null ? "NULL" : $"'{userId}'")}, {(actorId is null ? "NULL" : $"'{actorId}'")}, " +
            $"'{ip}', '{Guid.NewGuid()}', '{metadata}'::jsonb, now())");
        return id;
    }

    private static async Task AssertCheckViolationAsync(string cs, string constraint, Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(action);
        Assert.Equal("23514", ex.SqlState);
        Assert.Equal(constraint, ex.ConstraintName);
    }

    private async Task<string> CreateDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_test_gu_{Guid.NewGuid():N}";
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
        await ExecOnAsync(conn, sql);
    }

    private static async Task<int> ExecOnAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }

    // Colunas, CHECKs, índices, chaves estrangeiras, privilégios da aplicação, funções e permissões dos papéis.
    private static Task<string> SchemaFingerprintAsync(string cs) => ScalarAsync(cs,
        "SELECT (SELECT string_agg(table_name||'.'||column_name||':'||data_type||':'||is_nullable||':'||coalesce(column_default,''), ';' ORDER BY table_name, column_name) " +
        "FROM information_schema.columns WHERE table_schema=current_schema()) " +
        "|| '#' || (SELECT string_agg(conname||'='||pg_get_constraintdef(oid), ';' ORDER BY conname) FROM pg_constraint WHERE contype IN ('c','f')) " +
        "|| '#' || (SELECT string_agg(indexname||'='||indexdef, ';' ORDER BY indexname) FROM pg_indexes WHERE schemaname=current_schema()) " +
        "|| '#' || (SELECT string_agg(table_name||':'||privilege_type, ';' ORDER BY table_name, privilege_type) FROM information_schema.role_table_grants WHERE grantee='identity_app') " +
        "|| '#' || coalesce((SELECT string_agg(proname, ';' ORDER BY proname) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace), '') " +
        "|| '#' || (SELECT string_agg(name||'='||array_to_string(permissions, ','), ';' ORDER BY name) FROM role)");
}
