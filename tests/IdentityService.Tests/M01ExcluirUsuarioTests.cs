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

/// <summary>
/// Gestão de usuários, T-017: C2 e EP-30 (<c>DELETE /api/v1/users/{user_id}</c>), REQ-005. A exclusão passa pela rota
/// (não pelo banco), e cada efeito é conferido no banco, no Redis e nas rotas que a conta usava.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01ExcluirUsuarioTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M01ExcluirUsuarioTests(TestcontainersFixture fixture)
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
        var name = $"identity_test_del_{Guid.NewGuid():N}";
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

    // ---- AC-005.1: marca como excluída sem apagar a linha; status_before_delete normalizado (ADR-26) ----

    [Theory(Timeout = 120000)]
    [InlineData("ACTIVE", false, 0, "ACTIVE")]
    [InlineData("LOCKED", true, 5, "ACTIVE")]
    [InlineData("SUSPENDED", false, 0, "SUSPENDED")]
    public async Task AC_005_1_Exclusao_MarcaDeletedSemApagarLinha_EGuardaStatusAnteriorNormalizado(
        string status, bool locked, int failed, string expectedBefore)
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync(status, failedAttempts: failed, locked: locked);
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        var estado = await EstadoAsync(alvo.Id);
        Assert.Equal("DELETED", estado.Status);
        Assert.Equal(expectedBefore, estado.StatusBeforeDelete); // nunca LOCKED
        Assert.NotNull(estado.DeletedAt);
        Assert.Equal(admin.Id, estado.DeletedBy);
        Assert.Equal(0, estado.FailedAttempts);
        Assert.False(estado.HasLockedUntil);
    }

    // ---- AC-005.2 / AC-005.3: autorização ----

    [Theory(Timeout = 120000)]
    [InlineData("NONE")]
    [InlineData("SUPPORT_AGENT")]
    [InlineData("TENANT_ADMIN")]
    public async Task AC_005_2_AtorQueNaoEPlatformAdmin_Recebe403(string ator)
    {
        var caller = await SeedAsync();
        var alvo = await SeedAsync();
        var token = ator switch
        {
            "SUPPORT_AGENT" => Token(caller.Id, PlatformRole.SUPPORT_AGENT),
            "TENANT_ADMIN" => Token(caller.Id, PlatformRole.NONE, scope: OperationalScope.TENANT_ADMIN,
                permissions: ["membro:listar", "membro:editar", "membro:remover", "usuario:suspender"]),
            _ => Token(caller.Id, PlatformRole.NONE)
        };
        await using var factory = Criar();

        await Is(await Delete(factory.CreateClient(), token, alvo.Id), HttpStatusCode.Forbidden, "ERR-CTX-007");
        Assert.Equal("ACTIVE", (await EstadoAsync(alvo.Id)).Status);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_3_TokenComAct_Recebe403()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();

        var token = Token(admin.Id, act: new ActorClaim(admin.Id, "TCK-017"));
        await Is(await Delete(factory.CreateClient(), token, alvo.Id), HttpStatusCode.Forbidden, "ERR-CTX-007");
        Assert.Equal("ACTIVE", (await EstadoAsync(alvo.Id)).Status);
        Assert.Equal(0, await CountAuditAsync(alvo.Id, "USER_DELETED"));
    }

    // ---- AC-005.4: login depois da exclusão = credencial inválida ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_4_LoginDepoisDaExclusao_RespondeComoCredencialInvalida()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        var login = await client.PostAsync("/api/v1/auth/login", Json(new { email = alvo.Email, password = alvo.Password }));
        await Is(login, HttpStatusCode.Unauthorized, "ERR-AUTH-001");
        Assert.Equal(0, (await EstadoAsync(alvo.Id)).FailedAttempts);
    }

    // ---- AC-005.5: refresh revogado em todos os tenants ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_5_Exclusao_RevogaTodasAsFamiliasDeRefresh()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();
        var (_, refresh1) = await LoginAsync(client, alvo);
        var (_, refresh2) = await LoginAsync(client, alvo);
        Assert.Equal(2, await CountActiveRefreshAsync(alvo.Id));

        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        Assert.Equal(0, await CountActiveRefreshAsync(alvo.Id));
        foreach (var refresh in new[] { refresh1, refresh2 })
        {
            var response = await client.PostAsync("/api/v1/auth/refresh", Json(new { refresh_token = refresh }));
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        }
    }

    // ---- AC-005.6: token de acesso ainda válido deixa de valer na hora ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_6_TokenDeAcessoAindaValido_DeixaDeValerNaHora()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();
        var (access, _) = await LoginAsync(client, alvo);

        var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        await Is(await client.SendAsync(me), HttpStatusCode.OK);

        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        // denylist:user gravado pela C4. O contrato atual do middleware para denylist:user é 403 ERR-AUTH-004
        // (o mesmo da suspensão global); esta tarefa não muda esse contrato.
        var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        Assert.True(await redis.GetDatabase().KeyExistsAsync($"denylist:user:{alvo.Id:D}"));
        var after = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        after.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        await Is(await client.SendAsync(after), HttpStatusCode.Forbidden, "ERR-AUTH-004");
    }

    // ---- AC-005.7: some da listagem e do detalhe ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_7_ContaExcluida_SomeDaListagemEDoDetalhe()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        var tenantId = await SeedTenantComMembroAsync(alvo.Id);
        var memberId = await ScalarGuidAsync("SELECT id FROM tenant_member WHERE user_id = @id", alvo.Id);
        await using var factory = Criar();
        var client = factory.CreateClient();
        var token = Token(admin.Id);

        async Task<HttpResponseMessage> Get(string url)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(req);
        }

        var before = await Get($"/api/v1/tenants/{tenantId:D}/members");
        await Is(before, HttpStatusCode.OK);
        Assert.Contains(alvo.Id.ToString("D"), await before.Content.ReadAsStringAsync());
        await Is(await Get($"/api/v1/tenants/{tenantId:D}/members/{memberId:D}"), HttpStatusCode.OK);

        await Is(await Delete(client, token, alvo.Id), HttpStatusCode.NoContent);

        var list = await Get($"/api/v1/tenants/{tenantId:D}/members");
        await Is(list, HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("total_items").GetInt32());
        await Is(await Get($"/api/v1/tenants/{tenantId:D}/members/{memberId:D}"), HttpStatusCode.NotFound, "ERR-CTX-008");

        // O vínculo continua no banco (só a conta é excluída; a restauração devolve os vínculos).
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM tenant_member WHERE user_id = @id", alvo.Id));
    }

    private async Task<Guid> ScalarGuidAsync(string sql, Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    // ---- AC-005.8: evento ----

    /// <summary>
    /// O evento EV-07 (<c>usuario_atualizado</c>) é da T-019, atrás de <c>USUARIO_EVENT_ENABLED</c>, desligado por padrão.
    /// Aqui só se garante que, desligado, a exclusão não grava nada no outbox; o caso ligado entra com a T-019.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task AC_005_8_ComOEventoDesligado_ExclusaoNaoGravaNoOutbox()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();

        await Is(await Delete(factory.CreateClient(), Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);
        Assert.Equal(0, await CountOutboxAsync(alvo.Id));
    }

    // ---- AC-005.9: auditoria com o ator ----

    [Theory(Timeout = 120000)]
    [InlineData("ACTIVE", "Pedido do titular")]
    [InlineData("LOCKED", null)]
    public async Task AC_005_9_Auditoria_UserDeletedComAtorMotivoEStatusReal(string status, string? reason)
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync(status, locked: status == "LOCKED", failedAttempts: status == "LOCKED" ? 5 : 0);
        await using var factory = Criar();

        var response = reason == null
            ? await Delete(factory.CreateClient(), Token(admin.Id), alvo.Id)
            : await Delete(factory.CreateClient(), Token(admin.Id), alvo.Id, new { reason = "  " + reason + "  " });
        await Is(response, HttpStatusCode.NoContent);

        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT actor_user_id, tenant_id, metadata::text FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'USER_DELETED'", c);
        cmd.Parameters.AddWithValue("id", alvo.Id);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Equal(admin.Id, r.GetGuid(0));
        Assert.True(r.IsDBNull(1));
        using var metadata = JsonDocument.Parse(r.GetString(2));
        Assert.Equal(status, metadata.RootElement.GetProperty("previous_status").GetString()); // o real, inclusive LOCKED
        if (reason == null)
        {
            Assert.True(!metadata.RootElement.TryGetProperty("reason", out var v) || v.ValueKind == JsonValueKind.Null);
        }
        else
        {
            Assert.Equal(reason, metadata.RootElement.GetProperty("reason").GetString());
        }

        Assert.False(await r.ReadAsync(), "uma só linha USER_DELETED");
    }

    [Theory(Timeout = 120000)]
    [InlineData("{\"reason\":\"\"}")]
    [InlineData("{\"reason\":\"   \"}")]
    [InlineData("{\"reason\":null}")]
    [InlineData("{\"reason\":5}")]
    [InlineData("{\"motivo\":\"x\"}")]
    [InlineData("{\"reason\":\"a\",\"reason\":\"b\"}")]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task AC_005_9_CorpoInvalido_Recebe400ENadaMuda(string json)
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();

        await Is(await DeleteRaw(factory.CreateClient(), Token(admin.Id), alvo.Id, json), HttpStatusCode.BadRequest, "ERR-VAL-001");
        Assert.Equal("ACTIVE", (await EstadoAsync(alvo.Id)).Status);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_9_MotivoComMaisDe500_Recebe400_E500Passa()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Delete(client, Token(admin.Id), alvo.Id, new { reason = new string('x', 501) }), HttpStatusCode.BadRequest, "ERR-VAL-001");
        await Is(await Delete(client, Token(admin.Id), alvo.Id, new { reason = new string('x', 500) }), HttpStatusCode.NoContent);
        await Is(await DeleteRaw(client, Token(admin.Id), (await SeedAsync()).Id, "{}"), HttpStatusCode.NoContent);
    }

    // ---- AC-005.10: e-mail continua reservado ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_10_CadastroComEmailDeContaExcluida_Recebe409()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/platform/users")
        {
            Content = Json(new { email = alvo.Email.ToUpperInvariant(), name = "Outra Pessoa", platform_role = "SUPPORT_AGENT" })
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(admin.Id));
        await Is(await client.SendAsync(req), HttpStatusCode.Conflict, "ERR-CTX-005");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM user_account WHERE lower(email) = (SELECT lower(email) FROM user_account WHERE id = @id)", alvo.Id));
    }

    // ---- códigos pendentes no Redis (apoio do AC-005.11) e Redis fora do ar ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_11_Exclusao_ApagaCodigosPendentesDoRedis()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        var db = redis.GetDatabase();
        var keys = RedisUserPendingCodes.Keys(alvo.Id);
        foreach (var key in keys)
        {
            await db.StringSetAsync(key, "x", TimeSpan.FromMinutes(10));
        }

        var outro = Guid.NewGuid();
        await db.StringSetAsync($"pwreset:code:{outro:D}", "x", TimeSpan.FromMinutes(10));

        await using var factory = Criar();
        await Is(await Delete(factory.CreateClient(), Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        foreach (var key in keys)
        {
            Assert.False(await db.KeyExistsAsync(key), $"{key} deveria ter sido apagada");
        }

        Assert.True(await db.KeyExistsAsync($"pwreset:code:{outro:D}"), "códigos de outra conta ficam");
        Assert.Contains((RedisKey)$"invite:code:{alvo.Id:D}", keys);
        Assert.Contains((RedisKey)$"email-change:code:{alvo.Id:D}", keys);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_1_RedisForaDoAr_Responde503EAContaSegueComoEstava()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar(services: s =>
        {
            s.RemoveAll<IUserPendingCodes>();
            s.AddSingleton<IUserPendingCodes, FailingPendingCodes>();
        });
        var client = factory.CreateClient();
        await LoginAsync(client, alvo);

        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.ServiceUnavailable, "ERR-SYS-002");

        var estado = await EstadoAsync(alvo.Id);
        Assert.Equal("ACTIVE", estado.Status);
        Assert.Null(estado.StatusBeforeDelete);
        Assert.Null(estado.DeletedAt);
        Assert.Equal(1, await CountActiveRefreshAsync(alvo.Id));
        Assert.Equal(0, await CountAuditAsync(alvo.Id, "USER_DELETED"));
        var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        Assert.False(await redis.GetDatabase().KeyExistsAsync($"denylist:user:{alvo.Id:D}"), "nada de denylist sem a exclusão");
    }

    private sealed class FailingPendingCodes : IUserPendingCodes
    {
        public Task DeleteAllAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new RedisTimeoutException("Redis command timed out after 15000ms", CommandStatus.Unknown);
    }

    // ---- AC-005.15 / AC-005.16 / AC-005.17 ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_15_PlatformAdminExcluindoASiMesmo_Recebe409()
    {
        var admin = await SeedAdminAsync();
        await SeedAdminAsync(); // não é o último: a recusa é por ser ele mesmo
        await using var factory = Criar();

        await Is(await Delete(factory.CreateClient(), Token(admin.Id), admin.Id), HttpStatusCode.Conflict, "ERR-CTX-009");
        Assert.Equal("ACTIVE", (await EstadoAsync(admin.Id)).Status);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_16_UsuarioInexistente_Recebe404()
    {
        var admin = await SeedAdminAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Delete(client, Token(admin.Id), Guid.NewGuid()), HttpStatusCode.NotFound, "ERR-CTX-008");

        var invalido = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/users/nao-e-uuid");
        invalido.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(admin.Id));
        await Is(await client.SendAsync(invalido), HttpStatusCode.BadRequest, "ERR-VAL-001");
    }

    /// <summary>
    /// Banco próprio: no banco compartilhado sempre há outros PLATFORM_ADMIN. O ator existe no banco (FK de
    /// <c>deleted_by</c>) mas não conta como PLATFORM_ADMIN ativo, para o alvo ser o último.
    /// </summary>
    [Fact(Timeout = 180000)]
    public async Task AC_005_17_UltimoPlatformAdminAtivo_Recebe409_ComOutroAtivoPassa()
    {
        var cs = await NewDatabaseAsync();
        var ator = await SeedAsync("SUSPENDED", "PLATFORM_ADMIN", connectionString: cs);
        var ultimo = await SeedAsync("ACTIVE", "PLATFORM_ADMIN", connectionString: cs);
        await SeedAsync("SUSPENDED", "PLATFORM_ADMIN", connectionString: cs); // não conta

        await using var factory = Criar(cs);
        var client = factory.CreateClient();

        await Is(await Delete(client, Token(ator.Id), ultimo.Id), HttpStatusCode.Conflict, "ERR-CTX-009");
        Assert.Equal("ACTIVE", (await EstadoAsync(ultimo.Id, cs)).Status);

        await SeedAsync("LOCKED", "PLATFORM_ADMIN", locked: true, connectionString: cs); // LOCKED conta como ativo
        await Is(await Delete(client, Token(ator.Id), ultimo.Id), HttpStatusCode.NoContent);
        Assert.Equal("DELETED", (await EstadoAsync(ultimo.Id, cs)).Status);
    }

    // ---- AC-005.18: repetição idempotente ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_18_DeleteRepetido_Responde204SemNovaAuditoriaNemOutbox()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync("SUSPENDED");
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Delete(client, Token(admin.Id), alvo.Id, new { reason = "primeira" }), HttpStatusCode.NoContent);
        var primeira = await EstadoAsync(alvo.Id);
        var outbox = await CountOutboxAsync(alvo.Id);

        var outroAdmin = await SeedAdminAsync();
        await Is(await Delete(client, Token(outroAdmin.Id), alvo.Id, new { reason = "segunda" }), HttpStatusCode.NoContent);

        Assert.Equal(primeira, await EstadoAsync(alvo.Id)); // deleted_at, deleted_by e status_before_delete intactos
        Assert.Equal(1, await CountAuditAsync(alvo.Id, "USER_DELETED"));
        Assert.Equal(outbox, await CountOutboxAsync(alvo.Id));
    }

    // ---- AC-005.19: histórico de auditoria preservado ----

    /// <summary>
    /// As linhas anteriores continuam iguais no banco. A leitura pelo EP-39 entra quando a rota existir (T-033), que
    /// estende este teste.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task AC_005_19_Exclusao_PreservaAsLinhasDeAuditoriaAnteriores()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();
        await LoginAsync(client, alvo);
        var wrong = await client.PostAsync("/api/v1/auth/login", Json(new { email = alvo.Email, password = "Errada-1!" + Guid.NewGuid() }));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        const string snapshot =
            "SELECT count(*) || ':' || coalesce(string_agg(id::text || event_type::text || coalesce(metadata::text, ''), ',' ORDER BY id), '') " +
            "FROM auth_audit_log WHERE (user_id = @id OR actor_user_id = @id) AND event_type::text <> 'USER_DELETED'";
        var before = await SnapshotAsync(snapshot, alvo.Id);
        Assert.StartsWith("2:", before);

        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        Assert.Equal(before, await SnapshotAsync(snapshot, alvo.Id));
        Assert.Equal(1, await CountAuditAsync(alvo.Id, "USER_DELETED"));
    }

    private async Task<string> SnapshotAsync(string sql, Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    // ==== T-018: EP-31 restaurar (AC-005.12 a AC-005.14) ====

    private static Task<HttpResponseMessage> Restore(HttpClient client, string bearer, Guid target)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/users/{target:D}/restore");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client.SendAsync(req);
    }

    private async Task<string?> RestoredStatusAuditAsync(Guid userId)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT metadata->>'restored_status' FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'USER_RESTORED'", c);
        cmd.Parameters.AddWithValue("id", userId);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    /// <summary>
    /// Volta ao status de antes da exclusão (ADR-26): ACTIVE entra com a senha de antes, SUSPENDED continua recusado
    /// como suspenso, LOCKED de antes volta ACTIVE. Mesmo id, e-mail e vínculo; as três colunas de exclusão ficam nulas;
    /// auditoria USER_RESTORED com restored_status. Uma segunda chamada responde 200 sem nova auditoria.
    /// </summary>
    [Theory(Timeout = 120000)]
    [InlineData("ACTIVE", false, 0, "ACTIVE")]
    [InlineData("LOCKED", true, 5, "ACTIVE")]
    [InlineData("SUSPENDED", false, 0, "SUSPENDED")]
    public async Task AC_005_12_AC_005_14_Restauracao_VoltaAoStatusDeAntesComVinculoEAuditoria(
        string status, bool locked, int failed, string esperado)
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync(status, failedAttempts: failed, locked: locked);
        await SeedTenantComMembroAsync(alvo.Id);
        await using var factory = Criar();
        var client = factory.CreateClient();
        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        var response = await Restore(client, Token(admin.Id), alvo.Id);

        await Is(response, HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(alvo.Id.ToString("D"), root.GetProperty("user_id").GetString());
            Assert.Equal(alvo.Email, root.GetProperty("email").GetString());
            Assert.Equal("Conta Teste", root.GetProperty("name").GetString());
            Assert.Equal(esperado, root.GetProperty("status").GetString());
            Assert.Equal("NONE", root.GetProperty("platform_role").GetString());
            Assert.NotNull(root.GetProperty("restored_at").GetString());
        }

        var estado = await EstadoAsync(alvo.Id);
        Assert.Equal(esperado, estado.Status);
        Assert.Null(estado.StatusBeforeDelete);
        Assert.Null(estado.DeletedAt);
        Assert.Null(estado.DeletedBy);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM tenant_member WHERE user_id = @id", alvo.Id));
        Assert.Equal(esperado, await RestoredStatusAuditAsync(alvo.Id));
        Assert.Equal(0, await CountOutboxAsync(alvo.Id));

        var login = await client.PostAsync("/api/v1/auth/login", Json(new { email = alvo.Email, password = alvo.Password }));
        if (esperado == "ACTIVE")
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }
        else
        {
            await Is(login, HttpStatusCode.Forbidden, "ERR-AUTH-004");
        }

        // Repetida (inclusive logo depois de voltar SUSPENDED): 200 com o estado atual, sem efeito.
        var repetida = await Restore(client, Token(admin.Id), alvo.Id);
        await Is(repetida, HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await repetida.Content.ReadAsStringAsync()))
        {
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("restored_at").ValueKind);
        }

        Assert.Equal(1, await CountAuditAsync(alvo.Id, "USER_RESTORED"));
    }

    [Theory(Timeout = 120000)]
    [InlineData("SUPPORT_AGENT")]
    [InlineData("ACT")]
    public async Task AC_005_13_SoPlatformAdminSemAct_SenaoRecebe403(string ator)
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();
        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        var token = ator == "ACT"
            ? Token(admin.Id, act: new ActorClaim(admin.Id, "TCK-018"))
            : Token(admin.Id, PlatformRole.SUPPORT_AGENT);
        await Is(await Restore(client, token, alvo.Id), HttpStatusCode.Forbidden, "ERR-CTX-007");
        Assert.Equal("DELETED", (await EstadoAsync(alvo.Id)).Status);
        Assert.Equal(0, await CountAuditAsync(alvo.Id, "USER_RESTORED"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_12_Restauracao_Inexistente404_EAnonimizada409SemMudar()
    {
        var admin = await SeedAdminAsync();
        var anonimizada = await SeedAsync();
        await ExecAsync(_fixture.GetConnectionString(),
            "UPDATE user_account SET status = 'DELETED', status_before_delete = 'ACTIVE', deleted_at = now(), anonymized_at = now() " +
            $"WHERE id = '{anonimizada.Id}'");
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Restore(client, Token(admin.Id), Guid.NewGuid()), HttpStatusCode.NotFound, "ERR-CTX-008");
        await Is(await Restore(client, Token(admin.Id), anonimizada.Id), HttpStatusCode.Conflict, "ERR-CTX-009");

        var estado = await EstadoAsync(anonimizada.Id);
        Assert.Equal("DELETED", estado.Status);
        Assert.Equal("ACTIVE", estado.StatusBeforeDelete);
        Assert.Equal(0, await CountAuditAsync(anonimizada.Id, "USER_RESTORED"));
    }

    /// <summary>Com o interruptor ligado, o EV-07 leva change RESTORED e o status restaurado (não DELETED).</summary>
    [Fact(Timeout = 120000)]
    public async Task AC_005_14_ComEventoLigado_RestauracaoGravaRestoredComOStatusRestaurado()
    {
        var admin = await SeedAdminAsync();
        var alvo = await SeedAsync("SUSPENDED");
        await using var factory = Criar(eventoLigado: true);
        var client = factory.CreateClient();
        await Is(await Delete(client, Token(admin.Id), alvo.Id), HttpStatusCode.NoContent);

        await Is(await Restore(client, Token(admin.Id), alvo.Id), HttpStatusCode.OK);

        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT payload::text FROM outbox_message WHERE topic = 'usuario_atualizado' AND partition_key = @k", c);
        cmd.Parameters.AddWithValue("k", alvo.Id.ToString("D"));
        var payloads = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                payloads.Add(reader.GetString(0));
            }
        }

        Assert.Equal(2, payloads.Count);
        var mudancas = payloads.Select(p =>
        {
            using var doc = JsonDocument.Parse(p);
            var payload = doc.RootElement.GetProperty("payload");
            return (Change: payload.GetProperty("change").GetString(), Status: payload.GetProperty("status").GetString());
        }).ToList();
        Assert.Contains(("DELETED", "DELETED"), mudancas);
        Assert.Contains(("RESTORED", "SUSPENDED"), mudancas);
    }
}
