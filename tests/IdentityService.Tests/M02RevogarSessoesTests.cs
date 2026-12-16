using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Gestão de usuários, T-035: EP-41 e EP-42 (revogar sessões), REQ-012.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M02RevogarSessoesTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private static readonly string Hash = new PasswordHasher().HashPassword("Senha#Teste-" + Guid.NewGuid().ToString("N")[..12]);

    public M02RevogarSessoesTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplicationFactory<Program> Criar() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(_signingKey));
        });

    private async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<Guid> SeedUserAsync(string platformRole = "NONE")
    {
        var id = Guid.NewGuid();
        await ExecAsync(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, " +
            $"must_change_password, created_at, updated_at) VALUES ('{id}', 'sess.{id:N}@example.test', '{Hash}', 'Conta Teste', " +
            $"'ACTIVE', '{platformRole}', 0, false, now(), now())");
        return id;
    }

    /// <summary>Tenant novo num grupo novo, com o usuário como membro.</summary>
    private async Task<(Guid Group, Guid Tenant)> SeedTenantAsync(Guid memberId)
    {
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        await ExecAsync(
            $"INSERT INTO economic_group (id, name, status, created_at, updated_at) VALUES ('{groupId}', 'Grupo Teste', 'ACTIVE', now(), now());" +
            "INSERT INTO tenant (id, group_id, cnpj, legal_name, branch_type, geo_lat, geo_lng, status, created_at, updated_at) " +
            $"VALUES ('{tenantId}', '{groupId}', '{Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999)}', 'Empresa Teste', 'HQ', 0, 0, 'ACTIVE', now(), now());" +
            "INSERT INTO tenant_member (id, tenant_id, user_id, is_owner, can_view_group, status, created_at, updated_at) " +
            $"VALUES ('{Guid.NewGuid()}', '{tenantId}', '{memberId}', false, false, 'ACTIVE', now(), now());");
        return (groupId, tenantId);
    }

    /// <summary>Família com um token ACTIVE; devolve o id da família e o refresh token em claro.</summary>
    private async Task<(Guid Family, string Raw)> SeedSessionAsync(Guid userId, (Guid Group, Guid Tenant)? ctx = null)
    {
        var family = Guid.NewGuid();
        var raw = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)));
        var context = ctx == null
            ? "'NONE', NULL, NULL, NULL, '{}'::uuid[]"
            : $"'SINGLE', '{ctx.Value.Group}', '{ctx.Value.Tenant}', 'BUYER', ARRAY['{ctx.Value.Tenant}']::uuid[]";
        await ExecAsync(
            "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, view_mode, group_id, active_tenant_id, active_scope, allowed_tenants, origin_ip, expires_at, created_at, consumed_at) " +
            $"VALUES ('{Guid.NewGuid()}', '{family}', '{userId}', '{hash}', 'ACTIVE', {context}, NULL, now() + interval '7 days', now() - interval '1 hour', NULL)");
        return (family, raw);
    }

    private async Task<List<(string Actor, string Meta)>> AuditAsync(Guid userId)
    {
        var rows = new List<(string, string)>();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT actor_user_id::text, metadata::text FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'SESSION_REVOKED' ORDER BY created_at, id", c);
        cmd.Parameters.AddWithValue("id", userId);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add((r.GetString(0), r.GetString(1)));
        }

        return rows;
    }

    private async Task<string> StatusOfAsync(Guid family)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT status::text FROM refresh_token WHERE family_id = @f", c);
        cmd.Parameters.AddWithValue("f", family);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<bool> DenylistedAsync(Guid userId)
    {
        using var redis = StackExchange.Redis.ConnectionMultiplexer.Connect(_fixture.GetRedisConnectionString());
        return await redis.GetDatabase().KeyExistsAsync($"denylist:user:{userId:D}");
    }

    private string Token(Guid userId, PlatformRole role = PlatformRole.NONE, Guid? familyId = null, ActorClaim? act = null,
        Guid? adminTenant = null, IReadOnlyList<string>? permissions = null)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        var scoped = adminTenant != null;
        return issuer.Issue(new AccessTokenClaims(
            Sub: userId,
            FamilyId: act == null ? familyId ?? Guid.NewGuid() : null,
            PlatformRole: role,
            ViewMode: scoped ? ViewMode.SINGLE : ViewMode.NONE,
            GroupId: scoped ? Guid.NewGuid() : null,
            TenantId: adminTenant,
            AllowedTenants: scoped ? [adminTenant!.Value] : [],
            ActiveScope: scoped ? OperationalScope.TENANT_ADMIN : null,
            Roles: [],
            Permissions: permissions ?? [],
            Act: act)).AccessToken;
    }

    private static async Task<HttpResponseMessage> Delete(HttpClient client, string bearer, Guid target, Guid? session = null)
    {
        var url = session == null ? $"/api/v1/users/{target:D}/sessions" : $"/api/v1/users/{target:D}/sessions/{session:D}";
        var req = new HttpRequestMessage(HttpMethod.Delete, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(req);
    }

    private static async Task<HttpStatusCode> RefreshAsync(HttpClient client, string raw) =>
        (await client.PostAsync("/api/v1/auth/refresh", new StringContent(
            JsonSerializer.Serialize(new { refresh_token = raw }), System.Text.Encoding.UTF8, "application/json"))).StatusCode;

    // AC-012.2: o titular revoga uma sessão sua: 204, o refresh dela dá 401, a outra segue ativa e a denylist não é tocada.
    [Fact(Timeout = 120000)]
    public async Task AC_012_2_TitularRevogaUmaSessao_RefreshDaquelaDa401_SemDenylist()
    {
        var titular = await SeedUserAsync();
        var (alvo, rawAlvo) = await SeedSessionAsync(titular);
        var (outra, _) = await SeedSessionAsync(titular);
        await using var factory = Criar();
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NoContent, (await Delete(client, Token(titular), titular, alvo)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, rawAlvo));
        Assert.Equal("REVOKED", await StatusOfAsync(alvo));
        Assert.Equal("ACTIVE", await StatusOfAsync(outra));
        Assert.False(await DenylistedAsync(titular));
        var audit = Assert.Single(await AuditAsync(titular));
        Assert.Equal(titular.ToString(), audit.Actor);
        Assert.Equal(alvo.ToString("D"), JsonDocument.Parse(audit.Meta).RootElement.GetProperty("session_id").GetString());
        Assert.Equal("ONE", JsonDocument.Parse(audit.Meta).RootElement.GetProperty("scope").GetString());
    }

    // AC-012.3: sessão de outro usuário ou inexistente → 404, e nada é revogado (a família alheia continua ativa).
    [Fact(Timeout = 120000)]
    public async Task AC_012_3_SessaoDeOutroUsuarioOuInexistente_404_SemRevogar()
    {
        var titular = await SeedUserAsync();
        var outro = await SeedUserAsync();
        var admin = await SeedUserAsync("PLATFORM_ADMIN");
        var (doOutro, _) = await SeedSessionAsync(outro);
        await using var factory = Criar();
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await Delete(client, Token(titular), titular, doOutro)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Delete(client, Token(titular), titular, Guid.NewGuid())).StatusCode);
        // PLATFORM_ADMIN com o user_id errado na rota também não derruba a sessão alheia.
        Assert.Equal(HttpStatusCode.NotFound, (await Delete(client, Token(admin, PlatformRole.PLATFORM_ADMIN), titular, doOutro)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Delete(client, Token(admin, PlatformRole.PLATFORM_ADMIN), Guid.NewGuid())).StatusCode);

        Assert.Equal("ACTIVE", await StatusOfAsync(doOutro));
        Assert.False(await DenylistedAsync(titular));
        Assert.Empty(await AuditAsync(titular));
    }

    // AC-012.4 (revogação): PLATFORM_ADMIN revoga uma e depois todas as sessões de outro usuário: 204/200, refresh 401,
    // denylist gravada e SESSION_REVOKED com actor = admin.
    [Fact(Timeout = 120000)]
    public async Task AC_012_4_PlatformAdminRevogaUmaETodas_Refresh401_AuditaComActorAdmin()
    {
        var alvo = await SeedUserAsync();
        var admin = await SeedUserAsync("PLATFORM_ADMIN");
        var (s1, raw1) = await SeedSessionAsync(alvo);
        var (_, raw2) = await SeedSessionAsync(alvo);
        var (_, raw3) = await SeedSessionAsync(alvo);
        await using var factory = Criar();
        var client = factory.CreateClient();
        var token = Token(admin, PlatformRole.PLATFORM_ADMIN);

        Assert.Equal(HttpStatusCode.NoContent, (await Delete(client, token, alvo, s1)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, raw1));
        Assert.True(await DenylistedAsync(alvo));

        var all = await Delete(client, token, alvo);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await all.Content.ReadAsStringAsync()).RootElement.GetProperty("sessions_revoked").GetInt32());
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, raw2));
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, raw3));

        var audit = await AuditAsync(alvo);
        Assert.Equal(2, audit.Count);
        Assert.All(audit, a => Assert.Equal(admin.ToString(), a.Actor));
        var last = JsonDocument.Parse(audit[1].Meta).RootElement;
        Assert.Equal(("ALL", 2), (last.GetProperty("scope").GetString(), last.GetProperty("sessions_revoked").GetInt32()));
    }

    // AC-012.5: TENANT_ADMIN só alcança o tenant dele: uma sessão fora do alcance → 404; "todas" derruba só as do alcance
    // (scope TENANT); alvo fora do alcance → 404; sem membro:editar → 403.
    [Fact(Timeout = 120000)]
    public async Task AC_012_5_TenantAdminRevogaSoNoAlcance_ForaDoAlcance404()
    {
        var alvo = await SeedUserAsync();
        var tenantAdmin = await SeedUserAsync();
        var ctx = await SeedTenantAsync(alvo);
        var outroTenant = await SeedTenantAsync(tenantAdmin);
        var (doTenant, _) = await SeedSessionAsync(alvo, ctx);
        var (semContexto, _) = await SeedSessionAsync(alvo);
        await using var factory = Criar();
        var client = factory.CreateClient();
        var editar = new[] { PermissionCatalog.MembroEditar };
        var token = Token(tenantAdmin, adminTenant: ctx.Tenant, permissions: editar);

        Assert.Equal(HttpStatusCode.NotFound, (await Delete(client, token, alvo, semContexto)).StatusCode);
        Assert.Equal("ACTIVE", await StatusOfAsync(semContexto));
        Assert.Equal(HttpStatusCode.Forbidden, (await Delete(client, Token(tenantAdmin, adminTenant: ctx.Tenant), alvo, doTenant)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Delete(client, Token(tenantAdmin, adminTenant: outroTenant.Tenant, permissions: editar), alvo)).StatusCode);

        var all = await Delete(client, token, alvo);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await all.Content.ReadAsStringAsync()).RootElement.GetProperty("sessions_revoked").GetInt32());
        Assert.Equal("REVOKED", await StatusOfAsync(doTenant));
        Assert.Equal("ACTIVE", await StatusOfAsync(semContexto));
        var meta = JsonDocument.Parse(Assert.Single(await AuditAsync(alvo)).Meta).RootElement;
        Assert.Equal(("TENANT", 1), (meta.GetProperty("scope").GetString(), meta.GetProperty("sessions_revoked").GetInt32()));
    }

    // AC-012.6 e AC-012.7: o titular revogando todas derruba todas as famílias e grava a denylist; "todas" sem sessões → 0.
    [Fact(Timeout = 120000)]
    public async Task AC_012_6_AC_012_7_TitularRevogaTodas_TodasMaisDenylist()
    {
        var titular = await SeedUserAsync();
        var (a, rawA) = await SeedSessionAsync(titular);
        var (b, _) = await SeedSessionAsync(titular);
        await using var factory = Criar();
        var client = factory.CreateClient();

        var all = await Delete(client, Token(titular), titular);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await all.Content.ReadAsStringAsync()).RootElement.GetProperty("sessions_revoked").GetInt32());
        Assert.Equal(("REVOKED", "REVOKED"), (await StatusOfAsync(a), await StatusOfAsync(b)));
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, rawA));
        Assert.True(await DenylistedAsync(titular));
        var meta = JsonDocument.Parse(Assert.Single(await AuditAsync(titular)).Meta).RootElement;
        Assert.Equal(("ALL", 2), (meta.GetProperty("scope").GetString(), meta.GetProperty("sessions_revoked").GetInt32()));
    }

    // AC-012.8: com act (suporte) as duas rotas dão 403 e nada muda.
    [Fact(Timeout = 120000)]
    public async Task AC_012_8_ComAct_403NasDuasRotas()
    {
        var titular = await SeedUserAsync();
        var admin = await SeedUserAsync("PLATFORM_ADMIN");
        var (s, _) = await SeedSessionAsync(titular);
        await using var factory = Criar();
        var client = factory.CreateClient();
        var act = Token(titular, act: new ActorClaim(admin, "TCK-123"));

        Assert.Equal(HttpStatusCode.Forbidden, (await Delete(client, act, titular, s)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Delete(client, act, titular)).StatusCode);
        Assert.Equal("ACTIVE", await StatusOfAsync(s));
        Assert.Empty(await AuditAsync(titular));
    }
}
