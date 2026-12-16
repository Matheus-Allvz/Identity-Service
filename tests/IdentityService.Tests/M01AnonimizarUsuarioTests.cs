using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>EP-47 (REQ-015, C11, T-041): anonimização executada pelo PLATFORM_ADMIN, ponta a ponta pelo HTTP.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01AnonimizarUsuarioTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M01AnonimizarUsuarioTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplicationFactory<Program> Criar(string? connectionString = null, Action<IServiceCollection>? services = null,
        bool eventoLigado = false) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            if (eventoLigado)
            {
                builder.UseSetting(UsuarioEventSettings.EnabledVariable, "true");
            }

            builder.UseSetting("DB_CONNECTION_STRING", connectionString ?? _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(_signingKey);
                services?.Invoke(s);
            });
        });

    // ---- dados ----

    private sealed record Conta(Guid Id, string Email, string Password);

    private async Task<Conta> SeedAsync(string status = "ACTIVE", string platformRole = "NONE", int failedAttempts = 0,
        bool locked = false, string? connectionString = null)
    {
        var id = Guid.NewGuid();
        var email = $"excluir.{Guid.NewGuid():N}@example.test";
        var password = "Senha#Teste-" + Guid.NewGuid().ToString("N")[..12];
        await using var c = new NpgsqlConnection(connectionString ?? _fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, locked_until, " +
            "must_change_password, created_at, updated_at) " +
            "VALUES (@id, @e, @h, 'Conta Teste', @s, @r, @f, @l, false, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(password));
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("r", platformRole);
        cmd.Parameters.AddWithValue("f", failedAttempts);
        cmd.Parameters.AddWithValue("l", locked ? DateTimeOffset.UtcNow.AddMinutes(10) : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return new Conta(id, email, password);
    }

    /// <summary>Ator da rota: precisa existir no banco (FK de <c>deleted_by</c>).</summary>
    private Task<Conta> SeedAdminAsync(string? connectionString = null) =>
        SeedAsync("ACTIVE", "PLATFORM_ADMIN", connectionString: connectionString);

    private async Task<Guid> SeedTenantComMembroAsync(Guid userId)
    {
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        await ExecAsync(_fixture.GetConnectionString(),
            $"INSERT INTO economic_group (id, name, status, created_at, updated_at) VALUES ('{groupId}', 'Grupo Teste', 'ACTIVE', now(), now());" +
            "INSERT INTO tenant (id, group_id, cnpj, legal_name, branch_type, geo_lat, geo_lng, status, created_at, updated_at) " +
            $"VALUES ('{tenantId}', '{groupId}', '{Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999)}', 'Empresa Teste', 'HQ', 0, 0, 'ACTIVE', now(), now());" +
            $"INSERT INTO tenant_scope (id, tenant_id, scope, is_active, created_at) VALUES ('{Guid.NewGuid()}', '{tenantId}', 'BUYER', true, now());" +
            "INSERT INTO tenant_member (id, tenant_id, user_id, is_owner, can_view_group, status, created_at, updated_at) " +
            $"VALUES ('{Guid.NewGuid()}', '{tenantId}', '{userId}', true, true, 'ACTIVE', now(), now());");
        return tenantId;
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> NewDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_test_anon_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        var cs = new NpgsqlConnectionStringBuilder(master) { Database = name, Pooling = false }.ConnectionString;
        await SchemaMigrator.MigrateAsync(cs);
        return cs;
    }

    private sealed record Estado(string Status, string? StatusBeforeDelete, DateTimeOffset? DeletedAt, Guid? DeletedBy,
        int FailedAttempts, bool HasLockedUntil);

    private async Task<Estado> EstadoAsync(Guid id, string? connectionString = null)
    {
        await using var c = new NpgsqlConnection(connectionString ?? _fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT status, status_before_delete, deleted_at, deleted_by, failed_login_attempts, locked_until IS NOT NULL " +
            "FROM user_account WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync(), "a linha da conta tem de continuar no banco");
        return new Estado(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1),
            r.IsDBNull(2) ? null : r.GetFieldValue<DateTimeOffset>(2), r.IsDBNull(3) ? null : r.GetGuid(3),
            r.GetInt32(4), r.GetBoolean(5));
    }

    private async Task<long> ScalarAsync(string sql, Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private Task<long> CountAuditAsync(Guid userId, string eventType) =>
        ScalarAsync($"SELECT count(*) FROM auth_audit_log WHERE user_id = @id AND event_type::text = '{eventType}'", userId);

    private Task<long> CountOutboxAsync(Guid userId) =>
        ScalarAsync("SELECT count(*) FROM outbox_message WHERE partition_key = @id::text OR payload::text LIKE '%' || @id::text || '%'", userId);

    private Task<long> CountActiveRefreshAsync(Guid userId) =>
        ScalarAsync("SELECT count(*) FROM refresh_token WHERE user_id = @id AND status::text = 'ACTIVE'", userId);

    // ---- utilitários HTTP ----

    private string Token(Guid userId, PlatformRole role = PlatformRole.PLATFORM_ADMIN, ActorClaim? act = null,
        OperationalScope? scope = null, IReadOnlyList<string>? permissions = null)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        // Invariantes do emissor (RN-95/RN-96): escopo só com contexto SINGLE; token com act não leva family_id.
        var tenantId = scope == null ? (Guid?)null : Guid.NewGuid();
        return issuer.Issue(new AccessTokenClaims(
            Sub: userId,
            FamilyId: act == null ? Guid.NewGuid() : null,
            PlatformRole: role,
            ViewMode: scope == null ? ViewMode.NONE : ViewMode.SINGLE,
            GroupId: scope == null ? null : Guid.NewGuid(),
            TenantId: tenantId,
            AllowedTenants: tenantId == null ? [] : [tenantId.Value],
            ActiveScope: scope,
            Roles: [],
            Permissions: permissions ?? [],
            Act: act)).AccessToken;
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Delete(HttpClient client, string bearer, Guid target, object? body = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/users/{target:D}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body != null)
        {
            req.Content = Json(body);
        }

        return client.SendAsync(req);
    }

    private static Task<HttpResponseMessage> DeleteRaw(HttpClient client, string bearer, Guid target, string rawJson)
    {
        var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/users/{target:D}")
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client.SendAsync(req);
    }

    private static async Task<(string Access, string Refresh)> LoginAsync(HttpClient client, Conta conta)
    {
        var response = await client.PostAsync("/api/v1/auth/login", Json(new { email = conta.Email, password = conta.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("access_token").GetString()!, doc.RootElement.GetProperty("refresh_token").GetString()!);
    }

    private static async Task<string> ErrorCode(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private static async Task Is(HttpResponseMessage response, HttpStatusCode status, string? code = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"esperado {(int)status}, veio {(int)response.StatusCode}: {body}");
        if (code != null)
        {
            Assert.Equal(code, await ErrorCode(response));
        }
    }


    private static Task<HttpResponseMessage> Anonymize(HttpClient client, string bearer, Guid target, string? rawBody = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/users/{target:D}/anonymize");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (rawBody != null)
            req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
        return client.SendAsync(req);
    }

    private static Task<HttpResponseMessage> DeleteUser(HttpClient client, string bearer, Guid target)
    {
        var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/users/{target:D}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client.SendAsync(req);
    }

    private static Task<HttpResponseMessage> Restore(HttpClient client, string bearer, Guid target)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/users/{target:D}/restore");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client.SendAsync(req);
    }

    private async Task<string> TextAsync(string sql, Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task InsertAuditAsync(Guid id, string type, Guid? user, Guid? actor, string ip, string metadata)
    {
        await ExecAsync(_fixture.GetConnectionString(),
            "INSERT INTO auth_audit_log (id, event_type, user_id, actor_user_id, ip_address, correlation_id, metadata, created_at) " +
            $"VALUES ('{id}', '{type}', {(user.HasValue ? $"'{user}'" : "NULL")}, {(actor.HasValue ? $"'{actor}'" : "NULL")}, '{ip}', '{Guid.NewGuid()}', '{metadata}'::jsonb, now())");
    }

    // ---- AC-015.5, AC-015.6, AC-015.7: conta mascarada, excluída, sessões revogadas, e-mail livre ----

    [Fact(Timeout = 120000)]
    public async Task AC_015_5_AC_015_6_AC_015_7_AnonimizaContaAtivaRevogaSessoesELiberaOEmail()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();
        var (_, refresh) = await LoginAsync(client, alvo);
        await ExecAsync(_fixture.GetConnectionString(),
            "UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = now() + interval '10 minutes', " +
            $"must_change_password = true, temporary_password_expires_at = now() WHERE id = '{alvo.Id}'");
        await ExecAsync(_fixture.GetConnectionString(), $"UPDATE refresh_token SET origin_ip = '198.51.100.7' WHERE user_id = '{alvo.Id}'");
        var hashAntes = await TextAsync("SELECT password_hash FROM user_account WHERE id = @id", alvo.Id);

        await Is(await Anonymize(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        Assert.Equal("Usuário anonimizado", await TextAsync("SELECT name FROM user_account WHERE id = @id", alvo.Id));
        Assert.Equal($"anon-{alvo.Id:D}@anonimizado.invalid", await TextAsync("SELECT email FROM user_account WHERE id = @id", alvo.Id));
        Assert.NotEqual(hashAntes, await TextAsync("SELECT password_hash FROM user_account WHERE id = @id", alvo.Id));
        var estado = await EstadoAsync(alvo.Id);
        Assert.Equal("DELETED", estado.Status);
        Assert.Equal("ACTIVE", estado.StatusBeforeDelete); // conta não excluída: ADR-26, LOCKED normalizado
        Assert.NotNull(estado.DeletedAt);
        Assert.Equal(admin.Id, estado.DeletedBy);
        Assert.Equal(0, estado.FailedAttempts);
        Assert.False(estado.HasLockedUntil);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM user_account WHERE id = @id AND anonymized_at IS NOT NULL AND must_change_password = false AND temporary_password_expires_at IS NULL", alvo.Id));

        Assert.Equal(0, await CountActiveRefreshAsync(alvo.Id));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM refresh_token WHERE user_id = @id AND origin_ip IS NOT NULL", alvo.Id));
        Assert.NotEqual(HttpStatusCode.OK, (await client.PostAsync("/api/v1/auth/refresh", Json(new { refresh_token = refresh }))).StatusCode);
        var login = await client.PostAsync("/api/v1/auth/login", Json(new { email = alvo.Email, password = alvo.Password }));
        await Is(login, HttpStatusCode.Unauthorized);

        // E-mail original livre para novo cadastro (AC-015.7).
        await ExecAsync(_fixture.GetConnectionString(),
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, created_at, updated_at) " +
            $"VALUES ('{Guid.NewGuid()}', '{alvo.Email}', '{new PasswordHasher().HashPassword("OutraSenha#123456")}', 'Novo', 'ACTIVE', 'NONE', 0, false, now(), now())");
    }

    // ---- AC-015.8 e a função: IP e chaves pessoais só nas linhas da pessoa; nada além disso muda; nenhuma linha some ----

    [Fact(Timeout = 120000)]
    public async Task AC_015_8_AuditoriaPreservadaSemDadoPessoal_FuncaoMudaSoIpEMetadata()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        var outro = await SeedAsync();
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await InsertAuditAsync(a, "LOGIN_SUCCESS", alvo.Id, null, "198.51.100.1", "{\"email\":\"x@y\",\"reason\":\"r\"}");
        await InsertAuditAsync(b, "MEMBER_UPDATED", alvo.Id, admin.Id, "203.0.113.5", "{\"old_name\":\"n\",\"new_email\":\"e\",\"note\":\"n\",\"status\":\"s\"}");
        await InsertAuditAsync(c, "MEMBER_UPDATED", outro.Id, alvo.Id, "198.51.100.2", "{\"name\":\"n\",\"status\":\"s\"}");
        await InsertAuditAsync(d, "LOGIN_SUCCESS", outro.Id, null, "198.51.100.3", "{\"email\":\"keep@y\"}");
        const string Resto = "SELECT md5(string_agg(concat_ws('|', id, event_type, user_id, actor_user_id, tenant_id, group_id, ticket_id, correlation_id, created_at), ',' ORDER BY id)) FROM auth_audit_log";
        var restoAntes = await TextAsync(Resto + " WHERE @id IS NOT NULL", alvo.Id);
        var totalAntes = await ScalarAsync("SELECT count(*) FROM auth_audit_log WHERE @id IS NOT NULL", alvo.Id);
        await using var factory = Criar();

        await Is(await Anonymize(factory.CreateClient(), Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        string Ip(Guid id) => TextAsync($"SELECT ip_address FROM auth_audit_log WHERE id = '{id}' AND @id IS NOT NULL", alvo.Id).Result;
        string Meta(Guid id) => TextAsync($"SELECT metadata::text FROM auth_audit_log WHERE id = '{id}' AND @id IS NOT NULL", alvo.Id).Result;
        Assert.Equal("0.0.0.0", Ip(a));        // linha da pessoa (sem ator)
        Assert.Equal("203.0.113.5", Ip(b));    // ação do admin sobre ela: IP do admin
        Assert.Equal("0.0.0.0", Ip(c));        // ela como ator
        Assert.Equal("198.51.100.3", Ip(d));   // de outra pessoa
        Assert.DoesNotContain("email", Meta(a));
        Assert.Contains("reason", Meta(a));
        var metaB = Meta(b);
        Assert.DoesNotContain("old_name", metaB);
        Assert.DoesNotContain("new_email", metaB);
        Assert.DoesNotContain("note", metaB);
        Assert.Contains("status", metaB);
        Assert.DoesNotContain("\"name\"", Meta(c));
        Assert.Contains("keep@y", Meta(d));
        // Nada além de ip_address e metadata muda; nenhuma linha some (a nova é a USER_ANONYMIZED).
        Assert.Equal(totalAntes + 1, await ScalarAsync("SELECT count(*) FROM auth_audit_log WHERE @id IS NOT NULL", alvo.Id));
        Assert.Equal(restoAntes, await TextAsync(Resto + " WHERE @id IS NOT NULL AND event_type::text <> 'USER_ANONYMIZED'", alvo.Id));
    }

    // ---- AC-015.9: restauração impossível ----

    [Fact(Timeout = 120000)]
    public async Task AC_015_9_RestaurarContaAnonimizada_Retorna409()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();
        await Is(await Anonymize(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        await Is(await Restore(client, Token(admin.Id), alvo.Id), HttpStatusCode.Conflict, "ERR-CTX-009");
        Assert.Equal("DELETED", (await EstadoAsync(alvo.Id)).Status);
    }

    // ---- AC-015.10: auditoria e evento; conta já excluída mantém os dados da exclusão ----

    [Fact(Timeout = 120000)]
    public async Task AC_015_10_ContaJaExcluida_GravaAuditoriaComTicketEEventoAnonymized()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync("SUSPENDED");
        await using var factory = Criar(eventoLigado: true);
        var client = factory.CreateClient();
        await Is(await DeleteUser(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);
        var antes = await EstadoAsync(alvo.Id);
        await InsertAuditAsync(Guid.NewGuid(), "ANONYMIZATION_REQUESTED", alvo.Id, alvo.Id, "198.51.100.9", "{}");

        await Is(await Anonymize(client, Token(admin.Id), alvo.Id, "{\"ticket_id\":\"TCK-77\"}"), HttpStatusCode.NoContent);

        var depois = await EstadoAsync(alvo.Id);
        Assert.Equal("SUSPENDED", depois.StatusBeforeDelete);
        Assert.Equal(antes.DeletedAt, depois.DeletedAt);
        Assert.Equal(1, await CountAuditAsync(alvo.Id, "USER_ANONYMIZED"));
        Assert.Equal("TCK-77", await TextAsync("SELECT ticket_id FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'USER_ANONYMIZED'", alvo.Id));
        var meta = await TextAsync("SELECT metadata::text FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'USER_ANONYMIZED'", alvo.Id);
        using (var doc = JsonDocument.Parse(meta))
        {
            Assert.True(doc.RootElement.GetProperty("request_found").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("previously_deleted").GetBoolean());
        }

        var payload = await TextAsync("SELECT payload::text FROM outbox_message WHERE topic = 'usuario_atualizado' AND partition_key = @id::text AND payload::text LIKE '%ANONYMIZED%'", alvo.Id);
        Assert.DoesNotContain("@", payload);
        Assert.Contains("\"change\":\"ANONYMIZED\"", payload.Replace(" ", ""));
        Assert.Contains("\"status\":\"ANONYMIZED\"", payload.Replace(" ", ""));
    }

    // ---- AC-015.11: só PLATFORM_ADMIN ----

    [Fact(Timeout = 120000)]
    public async Task AC_015_11_QuemNaoEPlatformAdmin_Recebe403E401SemToken()
    {
        var alvo = await SeedAsync();
        var comum = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();

        var tenantAdmin = Token(comum.Id, PlatformRole.NONE, scope: OperationalScope.TENANT_ADMIN, permissions: ["membro:editar", "auditoria:ler"]);
        await Is(await Anonymize(client, tenantAdmin, alvo.Id), HttpStatusCode.Forbidden, "ERR-CTX-007");
        await Is(await Anonymize(client, Token(alvo.Id, PlatformRole.NONE), alvo.Id), HttpStatusCode.Forbidden, "ERR-CTX-007");
        await Is(await client.PostAsync($"/api/v1/users/{alvo.Id:D}/anonymize", null), HttpStatusCode.Unauthorized);
        Assert.Equal("ACTIVE", (await EstadoAsync(alvo.Id)).Status);
    }

    // ---- AC-015.12: nada agenda a anonimização ----

    [Fact]
    public void AC_015_12_NenhumaRotinaAgendadaChamaAAnonimizacao()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "IdentityService", "Modules")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var allowed = new[] { "AnonymizeUserEndpoint.cs", "UserAccountLifecycleWriter.cs", "IUserAccountLifecycleWriter.cs" };
        var users = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "IdentityService"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains("Migrations"))
            .Where(f => !allowed.Contains(Path.GetFileName(f)))
            .Where(f => { var t = File.ReadAllText(f); return t.Contains("AnonymizeAsync(") || t.Contains("SELECT anonymize_user_audit"); })
            .Select(Path.GetFileName)
            .ToList();
        Assert.Empty(users);
    }

    // ---- AC-015.13: act → 403 ----

    [Fact(Timeout = 120000)]
    public async Task AC_015_13_TokenComAct_Recebe403SemAnonimizar()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();

        await Is(await Anonymize(factory.CreateClient(), Token(admin.Id, act: new ActorClaim(admin.Id, "TCK-015")), alvo.Id),
            HttpStatusCode.Forbidden, "ERR-CTX-007");
        Assert.Equal("ACTIVE", (await EstadoAsync(alvo.Id)).Status);
    }

    // ---- Regras do EP-47: corpo, inexistente, a si mesmo, repetição ----

    [Fact(Timeout = 120000)]
    public async Task AC_015_5_RegrasDoEP47_CorpoInvalidoInexistenteSiMesmoERepeticao()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();
        var bearer = Token(admin.Id);

        foreach (var bad in new[] { "{\"ticket_id\":\"tck-1\"}", "{\"ticket_id\":\"TCK-1\\n\"}", "{\"x\":1}", "[]", "nope" })
            await Is(await Anonymize(client, bearer, alvo.Id, bad), HttpStatusCode.BadRequest, "ERR-VAL-001");
        Assert.Equal("ACTIVE", (await EstadoAsync(alvo.Id)).Status);

        await Is(await Anonymize(client, bearer, Guid.NewGuid()), HttpStatusCode.NotFound, "ERR-CTX-008");
        await Is(await Anonymize(client, bearer, admin.Id), HttpStatusCode.Conflict, "ERR-CTX-009");

        await Is(await Anonymize(client, bearer, alvo.Id, "{}"), HttpStatusCode.NoContent);
        var audits = await CountAuditAsync(alvo.Id, "USER_ANONYMIZED");
        var outbox = await CountOutboxAsync(alvo.Id);
        await Is(await Anonymize(client, bearer, alvo.Id), HttpStatusCode.NoContent);
        Assert.Equal(audits, await CountAuditAsync(alvo.Id, "USER_ANONYMIZED"));
        Assert.Equal(outbox, await CountOutboxAsync(alvo.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_6_UltimoPlatformAdminAtivo_Recebe409_ERedisForaDoAr_Responde503SemMudarNada()
    {
        var cs = await NewDatabaseAsync();
        var ator = await SeedAsync("SUSPENDED", "PLATFORM_ADMIN", connectionString: cs);
        var ultimo = await SeedAsync("ACTIVE", "PLATFORM_ADMIN", connectionString: cs);
        await using (var factory = Criar(cs))
        {
            await Is(await Anonymize(factory.CreateClient(), Token(ator.Id), ultimo.Id), HttpStatusCode.Conflict, "ERR-CTX-009");
            Assert.Equal("ACTIVE", (await EstadoAsync(ultimo.Id, cs)).Status);
        }

        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var failing = Criar(services: s =>
        {
            s.RemoveAll<IUserPendingCodes>();
            s.AddSingleton<IUserPendingCodes, FailingPendingCodes>();
        });
        var client = failing.CreateClient();
        await LoginAsync(client, alvo);

        await Is(await Anonymize(client, Token(admin.Id), alvo.Id), HttpStatusCode.ServiceUnavailable, "ERR-SYS-002");

        Assert.Equal("ACTIVE", (await EstadoAsync(alvo.Id)).Status);
        Assert.Equal(alvo.Email, await TextAsync("SELECT email FROM user_account WHERE id = @id", alvo.Id));
        Assert.Equal(1, await CountActiveRefreshAsync(alvo.Id));
        Assert.Equal(0, await CountAuditAsync(alvo.Id, "USER_ANONYMIZED"));
    }

    private sealed class FailingPendingCodes : IUserPendingCodes
    {
        public Task DeleteAllAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new RedisTimeoutException("Redis command timed out after 15000ms", CommandStatus.Unknown);
    }
}
