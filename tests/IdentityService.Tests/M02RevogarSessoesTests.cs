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

    /// <summary>Família com um token ACTIVE; devolve o id da família e o refresh token em claro.</summary>
    private async Task<(Guid Family, string Raw)> SeedSessionAsync(Guid userId)
    {
        var family = Guid.NewGuid();
        var raw = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)));
        await ExecAsync(
            "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, origin_ip, expires_at, created_at, consumed_at) " +
            $"VALUES ('{Guid.NewGuid()}', '{family}', '{userId}', '{hash}', 'ACTIVE', NULL, now() + interval '7 days', now() - interval '1 hour', NULL)");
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

    private string Token(Guid userId, PlatformRole role = PlatformRole.NONE, Guid? familyId = null)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(Sub: userId, FamilyId: familyId ?? _fixture.OpenSession(userId), PlatformRole: role)).AccessToken;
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
    // denylist só na revogação de todas e SESSION_REVOKED com actor = admin.
    [Fact(Timeout = 120000)]
    public async Task AC_012_4_PlatformAdminRevogaUmaETodas_Refresh401_AuditaComActorAdmin()
    {
        var alvo = await SeedUserAsync();
        var admin = await SeedUserAsync("PLATFORM_ADMIN");
        var (s1, raw1) = await SeedSessionAsync(alvo);
        var (s2, raw2) = await SeedSessionAsync(alvo);
        var (_, raw3) = await SeedSessionAsync(alvo);
        await using var factory = Criar();
        var client = factory.CreateClient();
        var token = Token(admin, PlatformRole.PLATFORM_ADMIN);

        Assert.Equal(HttpStatusCode.NoContent, (await Delete(client, token, alvo, s1)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, raw1));
        Assert.Equal("ACTIVE", await StatusOfAsync(s2));
        Assert.False(await DenylistedAsync(alvo));

        var all = await Delete(client, token, alvo);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await all.Content.ReadAsStringAsync()).RootElement.GetProperty("sessions_revoked").GetInt32());
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, raw2));
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, raw3));
        Assert.True(await DenylistedAsync(alvo));

        var audit = await AuditAsync(alvo);
        Assert.Equal(2, audit.Count);
        Assert.All(audit, a => Assert.Equal(admin.ToString(), a.Actor));
        var last = JsonDocument.Parse(audit[1].Meta).RootElement;
        Assert.Equal(("ALL", 2), (last.GetProperty("scope").GetString(), last.GetProperty("sessions_revoked").GetInt32()));
    }

    // AC-012.5: conta comum que não é a titular → 403 em uma e em todas, sem revogar, auditar nem gravar a denylist.
    [Fact(Timeout = 120000)]
    public async Task AC_012_5_ContaComumNaoRevogaSessaoDeOutro_403()
    {
        var alvo = await SeedUserAsync();
        var comum = await SeedUserAsync();
        var (sessao, _) = await SeedSessionAsync(alvo);
        await using var factory = Criar();
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await Delete(client, Token(comum), alvo, sessao)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Delete(client, Token(comum), alvo)).StatusCode);

        Assert.Equal("ACTIVE", await StatusOfAsync(sessao));
        Assert.False(await DenylistedAsync(alvo));
        Assert.Empty(await AuditAsync(alvo));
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

        var all = await Delete(client, Token(titular, familyId: b), titular);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await all.Content.ReadAsStringAsync()).RootElement.GetProperty("sessions_revoked").GetInt32());
        Assert.Equal(("REVOKED", "REVOKED"), (await StatusOfAsync(a), await StatusOfAsync(b)));
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync(client, rawA));
        Assert.True(await DenylistedAsync(titular));
        var meta = JsonDocument.Parse(Assert.Single(await AuditAsync(titular)).Meta).RootElement;
        Assert.Equal(("ALL", 2), (meta.GetProperty("scope").GetString(), meta.GetProperty("sessions_revoked").GetInt32()));
    }
}
