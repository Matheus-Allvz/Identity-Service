using System.Net;
using System.Net.Http.Headers;
using System.Text;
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

/// <summary>Gestão de usuários, T-024: EP-37 (<c>POST /api/v1/users/{user_id}/unlock</c>), REQ-009.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01DesbloquearUsuarioTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M01DesbloquearUsuarioTests(TestcontainersFixture fixture)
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

    private sealed record Conta(Guid Id, string Email, string Password);

    private async Task<Conta> SeedAsync(string status = "ACTIVE", string platformRole = "NONE", int failed = 0, bool locked = false)
    {
        var id = Guid.NewGuid();
        var email = $"unlock.{Guid.NewGuid():N}@example.test";
        var password = "Senha#Teste-" + Guid.NewGuid().ToString("N")[..12];
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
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
        cmd.Parameters.AddWithValue("f", failed);
        cmd.Parameters.AddWithValue("l", locked ? DateTimeOffset.UtcNow.AddMinutes(10) : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return new Conta(id, email, password);
    }

    private async Task<Guid> SeedVinculoAsync(Guid userId)
    {
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"INSERT INTO economic_group (id, name, status, created_at, updated_at) VALUES ('{groupId}', 'Grupo Teste', 'ACTIVE', now(), now());" +
            "INSERT INTO tenant (id, group_id, cnpj, legal_name, branch_type, geo_lat, geo_lng, status, created_at, updated_at) " +
            $"VALUES ('{tenantId}', '{groupId}', '{Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999)}', 'Empresa Teste', 'HQ', 0, 0, 'ACTIVE', now(), now());" +
            $"INSERT INTO tenant_scope (id, tenant_id, scope, is_active, created_at) VALUES ('{Guid.NewGuid()}', '{tenantId}', 'BUYER', true, now());" +
            "INSERT INTO tenant_member (id, tenant_id, user_id, is_owner, can_view_group, status, created_at, updated_at) " +
            $"VALUES ('{Guid.NewGuid()}', '{tenantId}', '{userId}', false, false, 'ACTIVE', now(), now());", c);
        await cmd.ExecuteNonQueryAsync();
        return tenantId;
    }

    private string Token(Guid userId, PlatformRole role = PlatformRole.PLATFORM_ADMIN, ActorClaim? act = null,
        Guid? tenantId = null, IReadOnlyList<string>? permissions = null)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        var scoped = tenantId != null;
        return issuer.Issue(new AccessTokenClaims(
            Sub: userId,
            FamilyId: act == null ? Guid.NewGuid() : null,
            PlatformRole: role,
            ViewMode: scoped ? ViewMode.SINGLE : ViewMode.NONE,
            GroupId: scoped ? Guid.NewGuid() : null,
            TenantId: tenantId,
            AllowedTenants: scoped ? [tenantId!.Value] : [],
            ActiveScope: scoped ? OperationalScope.TENANT_ADMIN : null,
            Roles: [],
            Permissions: permissions ?? [],
            Act: act)).AccessToken;
    }

    private static Task<HttpResponseMessage> Unlock(HttpClient client, string? bearer, string target)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/users/{target}/unlock");
        if (bearer != null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return client.SendAsync(req);
    }

    private static Task<HttpResponseMessage> Unlock(HttpClient client, string bearer, Guid target) => Unlock(client, bearer, target.ToString("D"));

    private async Task<(string Status, int Failed, bool HasLock)> EstadoAsync(Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT status, failed_login_attempts, locked_until IS NOT NULL FROM user_account WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        return (r.GetString(0), r.GetInt32(1), r.GetBoolean(2));
    }

    private async Task<long> CountAsync(string sql, Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private Task<long> AuditAsync(Guid userId) =>
        CountAsync("SELECT count(*) FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'USER_UNLOCKED'", userId);

    private static async Task Is(HttpResponseMessage r, HttpStatusCode status, string? code = null)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"esperado {(int)status}, veio {(int)r.StatusCode}: {body}");
        if (code != null)
        {
            using var doc = JsonDocument.Parse(body);
            Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
        }
    }

    private static async Task<JsonElement> Body(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private async Task SeedRefreshAtivoAsync(Guid userId)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, view_mode, allowed_tenants, expires_at, created_at) " +
            "VALUES (@id, @fam, @u, @h, 'ACTIVE', 'NONE', @at, now() + interval '1 day', now())", c);
        cmd.Parameters.AddWithValue("id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("fam", Guid.NewGuid());
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("h", (Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")));
        cmd.Parameters.AddWithValue("at", Array.Empty<Guid>());
        await cmd.ExecuteNonQueryAsync();
    }

    private Task<long> RefreshAtivosAsync(Guid userId) =>
        CountAsync("SELECT count(*) FROM refresh_token WHERE user_id = @id AND status::text = 'ACTIVE'", userId);

    [Fact(Timeout = 120000)]
    public async Task AC_009_1_Locked_VoltaAActive_ZeraContadorEPrazo()
    {
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var alvo = await SeedAsync("LOCKED", failed: 5, locked: true);
        await using var factory = Criar();

        var resp = await Unlock(factory.CreateClient(), Token(admin.Id), alvo.Id);
        await Is(resp, HttpStatusCode.OK);
        var body = await Body(resp);
        Assert.Equal(alvo.Id.ToString("D"), body.GetProperty("user_id").GetString());
        Assert.Equal("ACTIVE", body.GetProperty("status").GetString());
        Assert.Equal(0, body.GetProperty("failed_login_attempts").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("locked_until").ValueKind);
        Assert.Equal(("ACTIVE", 0, false), await EstadoAsync(alvo.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_009_2_Login_FuncionaDepoisDoDesbloqueio()
    {
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var alvo = await SeedAsync("LOCKED", failed: 5, locked: true);
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Unlock(client, Token(admin.Id), alvo.Id), HttpStatusCode.OK);

        var login = await client.PostAsync("/api/v1/auth/login", new StringContent(
            JsonSerializer.Serialize(new { email = alvo.Email, password = alvo.Password }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_009_3_Idempotente_ActiveLimpoNadaMuda_SemAuditoria()
    {
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var limpo = await SeedAsync("ACTIVE");
        var travado = await SeedAsync("LOCKED", failed: 5, locked: true);
        await using var factory = Criar();
        var client = factory.CreateClient();

        var resp = await Unlock(client, Token(admin.Id), limpo.Id);
        await Is(resp, HttpStatusCode.OK);
        Assert.Equal("ACTIVE", (await Body(resp)).GetProperty("status").GetString());
        Assert.Equal(0, await AuditAsync(limpo.Id));

        // repetir o desbloqueio de uma conta já liberada: 200 e uma única auditoria
        await Is(await Unlock(client, Token(admin.Id), travado.Id), HttpStatusCode.OK);
        await Is(await Unlock(client, Token(admin.Id), travado.Id), HttpStatusCode.OK);
        Assert.Equal(1, await AuditAsync(travado.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_009_4_Auditoria_ComActorUserIdDoAdmin_SemMetadado_ENaoRevogaSessoes()
    {
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var alvo = await SeedAsync("LOCKED", failed: 5, locked: true);
        var ativoComContador = await SeedAsync("ACTIVE", failed: 3);
        await SeedRefreshAtivoAsync(alvo.Id);
        await using var factory = Criar();
        var client = factory.CreateClient();
        Assert.Equal(1, await RefreshAtivosAsync(alvo.Id));

        await Is(await Unlock(client, Token(admin.Id), alvo.Id), HttpStatusCode.OK);

        Assert.Equal(1, await CountAsync(
            $"SELECT count(*) FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'USER_UNLOCKED' AND actor_user_id = '{admin.Id}'", alvo.Id));
        Assert.Equal(1, await RefreshAtivosAsync(alvo.Id)); // sessões intactas

        // ACTIVE com contador > 0 só zera, e também audita
        await Is(await Unlock(client, Token(admin.Id), ativoComContador.Id), HttpStatusCode.OK);
        Assert.Equal(("ACTIVE", 0, false), await EstadoAsync(ativoComContador.Id));
        Assert.Equal(1, await AuditAsync(ativoComContador.Id));
    }

    [Theory(Timeout = 120000)]
    [InlineData("SUSPENDED")]
    [InlineData("DELETED")]
    [InlineData("INEXISTENTE")]
    public async Task AC_009_5_SuspensoContinuaSuspenso_ExcluidoOuInexistente404(string caso)
    {
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        await using var factory = Criar();
        var client = factory.CreateClient();

        if (caso == "SUSPENDED")
        {
            var suspenso = await SeedAsync("SUSPENDED", failed: 4);
            var resp = await Unlock(client, Token(admin.Id), suspenso.Id);
            await Is(resp, HttpStatusCode.OK);
            Assert.Equal("SUSPENDED", (await Body(resp)).GetProperty("status").GetString());
            Assert.Equal(("SUSPENDED", 0, false), await EstadoAsync(suspenso.Id));
            return;
        }

        var alvoId = Guid.NewGuid();
        if (caso == "DELETED")
        {
            alvoId = (await SeedAsync("ACTIVE")).Id;
            await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
            await c.OpenAsync();
            await new NpgsqlCommand(
                $"UPDATE user_account SET status='DELETED', status_before_delete='ACTIVE', deleted_at=now(), deleted_by='{admin.Id}' WHERE id='{alvoId}'", c)
                .ExecuteNonQueryAsync();
        }

        await Is(await Unlock(client, Token(admin.Id), alvoId), HttpStatusCode.NotFound, "ERR-CTX-008");
    }

    [Fact(Timeout = 120000)]
    public async Task AC_009_6_TenantAdmin_NoAlcanceDesbloqueia_ForaDoAlcance404()
    {
        var caller = await SeedAsync();
        var dentro = await SeedAsync("LOCKED", failed: 5, locked: true);
        var fora = await SeedAsync("LOCKED", failed: 5, locked: true);
        var tenant = await SeedVinculoAsync(dentro.Id);
        await SeedVinculoAsync(fora.Id); // outro tenant, fora do alcance
        var semVinculo = await SeedAsync("LOCKED", failed: 5, locked: true);
        var token = Token(caller.Id, PlatformRole.NONE, tenantId: tenant, permissions: ["usuario:suspender"]);
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Unlock(client, token, dentro.Id), HttpStatusCode.OK);
        await Is(await Unlock(client, token, fora.Id), HttpStatusCode.NotFound, "ERR-CTX-008");
        await Is(await Unlock(client, token, semVinculo.Id), HttpStatusCode.NotFound, "ERR-CTX-008");

        Assert.Equal(("ACTIVE", 0, false), await EstadoAsync(dentro.Id));
        Assert.Equal(("LOCKED", 5, true), await EstadoAsync(fora.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_009_7_SemPermissao_403_ETokenMalformadoOuAusente()
    {
        var caller = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var alvo = await SeedAsync("LOCKED", failed: 5, locked: true);
        var tenant = await SeedVinculoAsync(alvo.Id);
        await using var factory = Criar();
        var client = factory.CreateClient();

        // sem a permissão usuario:suspender
        await Is(await Unlock(client, Token(caller.Id, PlatformRole.NONE, tenantId: tenant, permissions: ["membro:listar"]), alvo.Id),
            HttpStatusCode.Forbidden, "ERR-CTX-007");
        // sem escopo de administrador
        await Is(await Unlock(client, Token(caller.Id, PlatformRole.NONE), alvo.Id), HttpStatusCode.Forbidden, "ERR-CTX-007");
        // id malformado e sem token
        await Is(await Unlock(client, Token(admin.Id), "abc"), HttpStatusCode.BadRequest, "ERR-VAL-001");
        await Is(await Unlock(client, null, alvo.Id.ToString("D")), HttpStatusCode.Unauthorized);

        Assert.Equal(("LOCKED", 5, true), await EstadoAsync(alvo.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_009_8_ComAct_403_ENadaMuda()
    {
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var alvo = await SeedAsync("LOCKED", failed: 5, locked: true);
        await using var factory = Criar();
        var act = new ActorClaim(Guid.NewGuid(), Guid.NewGuid().ToString("N"));

        await Is(await Unlock(factory.CreateClient(), Token(admin.Id, act: act), alvo.Id), HttpStatusCode.Forbidden, "ERR-CTX-007");

        Assert.Equal(("LOCKED", 5, true), await EstadoAsync(alvo.Id));
        Assert.Equal(0, await AuditAsync(alvo.Id));
    }
}
