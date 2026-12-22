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

/// <summary>Gestão de usuários, T-034: EP-40 (<c>GET /api/v1/users/{user_id}/sessions</c>), REQ-012.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M02ListarSessoesTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private static readonly string Hash = new PasswordHasher().HashPassword("Senha#Teste-" + Guid.NewGuid().ToString("N")[..12]);

    public M02ListarSessoesTests(TestcontainersFixture fixture)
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

    /// <summary>Família com um token CONSUMED (o login) e o ACTIVE da rotação; devolve o id da família e o hash ativo.</summary>
    private async Task<(Guid Family, string ActiveHash)> SeedSessionAsync(Guid userId, string? originIp)
    {
        var family = Guid.NewGuid();
        var consumed = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var active = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var ip = originIp == null ? "NULL" : $"'{originIp}'";
        const string cols = "(id, family_id, user_id, token_hash, status, view_mode, allowed_tenants, origin_ip, expires_at, created_at, consumed_at)";
        await ExecAsync(
            $"INSERT INTO refresh_token {cols} VALUES ('{Guid.NewGuid()}', '{family}', '{userId}', '{consumed}', 'CONSUMED', 'NONE', '{{}}', {ip}, now() + interval '1 day', now() - interval '2 hours', now() - interval '1 hour');" +
            $"INSERT INTO refresh_token {cols} VALUES ('{Guid.NewGuid()}', '{family}', '{userId}', '{active}', 'ACTIVE', 'NONE', '{{}}', {ip}, now() + interval '7 days', now() - interval '1 hour', NULL);");
        return (family, active);
    }

    private async Task<List<string>> AuditAsync(Guid userId)
    {
        var rows = new List<string>();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT metadata::text FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'SESSIONS_LISTED' ORDER BY created_at, id", c);
        cmd.Parameters.AddWithValue("id", userId);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add(r.GetString(0));
        }

        return rows;
    }

    private string Token(Guid userId, PlatformRole role = PlatformRole.NONE, Guid? familyId = null)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(Sub: userId, FamilyId: familyId ?? Guid.NewGuid(), PlatformRole: role)).AccessToken;
    }

    private static async Task<(HttpStatusCode Status, string Body)> Listar(HttpClient client, string? bearer, Guid target)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/users/{target:D}/sessions");
        if (bearer != null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        var r = await client.SendAsync(req);
        return (r.StatusCode, await r.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement[]> Ok(HttpClient client, string bearer, Guid target)
    {
        var (status, body) = await Listar(client, bearer, target);
        Assert.True(status == HttpStatusCode.OK, $"esperado 200, veio {(int)status}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    // AC-012.1: o titular vê as famílias ativas com criação, último uso, origem e "current"; nunca o token; sem token → 401;
    // a listagem do titular não gera auditoria.
    [Fact(Timeout = 120000)]
    public async Task AC_012_1_TitularListaSessoesAtivas_SemToken_ComOrigemECurrent()
    {
        var titular = await SeedUserAsync();
        var (atual, hashAtual) = await SeedSessionAsync(titular, "203.0.113.7");
        var (antiga, hashAntiga) = await SeedSessionAsync(titular, null);
        await ExecAsync($"INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, view_mode, allowed_tenants, expires_at, created_at, revoked_at) " +
                        $"VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', '{titular}', '{Guid.NewGuid():N}{Guid.NewGuid():N}', 'REVOKED', 'NONE', '{{}}', now() + interval '1 day', now(), now())");
        await using var factory = Criar();
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Listar(client, null, titular)).Status);

        var (status, body) = await Listar(client, Token(titular, familyId: atual), titular);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(hashAtual, body);
        Assert.DoesNotContain(hashAntiga, body);
        Assert.DoesNotContain("token", body);

        var items = JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        var a = items.Single(i => i.GetProperty("session_id").GetString() == atual.ToString("D"));
        var b = items.Single(i => i.GetProperty("session_id").GetString() == antiga.ToString("D"));
        Assert.True(a.GetProperty("current").GetBoolean());
        Assert.False(b.GetProperty("current").GetBoolean());
        Assert.Equal("203.0.113.7", a.GetProperty("origin_ip").GetString());
        Assert.Equal(JsonValueKind.Null, b.GetProperty("origin_ip").ValueKind);
        Assert.Equal(["session_id", "created_at", "last_used_at", "expires_at", "origin_ip", "current"], a.EnumerateObject().Select(x => x.Name));
        Assert.True(a.GetProperty("created_at").GetDateTimeOffset() < a.GetProperty("last_used_at").GetDateTimeOffset(),
            "criação = primeiro token da família; último uso = token ativo");
        Assert.True(a.GetProperty("expires_at").GetDateTimeOffset() > DateTimeOffset.UtcNow);

        Assert.Empty(await AuditAsync(titular));
    }

    // AC-012.4 (listagem): PLATFORM_ADMIN lista tudo, com a origem, e grava SESSIONS_LISTED {sessions_count}; conta comum
    // que não é a titular → 403; alvo inexistente → 404. Nunca token nem IP na metadata.
    [Fact(Timeout = 120000)]
    public async Task AC_012_4_PlatformAdminLista_GravaSessionsListed_TitularNao_ContaComum403()
    {
        var alvo = await SeedUserAsync();
        var admin = await SeedUserAsync("PLATFORM_ADMIN");
        var comum = await SeedUserAsync();
        await SeedSessionAsync(alvo, "198.51.100.9");
        await SeedSessionAsync(alvo, "203.0.113.7");
        await using var factory = Criar();
        var client = factory.CreateClient();
        var tokenAdmin = Token(admin, PlatformRole.PLATFORM_ADMIN);

        var todas = await Ok(client, tokenAdmin, alvo);
        Assert.Equal(["198.51.100.9", "203.0.113.7"], todas.Select(i => i.GetProperty("origin_ip").GetString()).Order());
        Assert.All(todas, i => Assert.False(i.GetProperty("current").GetBoolean()));

        Assert.Equal(HttpStatusCode.Forbidden, (await Listar(client, Token(comum), alvo)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Listar(client, tokenAdmin, Guid.NewGuid())).Status);

        // O titular listando as próprias sessões não grava.
        await Ok(client, Token(alvo), alvo);

        var audit = Assert.Single(await AuditAsync(alvo));
        var meta = JsonDocument.Parse(audit).RootElement;
        Assert.Equal(["sessions_count"], meta.EnumerateObject().Select(x => x.Name));
        Assert.Equal(2, meta.GetProperty("sessions_count").GetInt32());
    }
}
