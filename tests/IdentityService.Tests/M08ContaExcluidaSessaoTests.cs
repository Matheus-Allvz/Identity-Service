using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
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

/// <summary>
/// Gestão de usuários, T-007: a C1 em refresh, troca de contexto, impersonation e PATCH de status (pontos 8 a 12 do
/// inventário da RFC-001, TDD §7). A conta entra com sessão válida enquanto <c>ACTIVE</c> e depois é gravada
/// <c>DELETED</c> direto no banco (com <c>deleted_at</c> e <c>status_before_delete</c>, como os checks exigem), sem
/// passar por denylist: o que recusa é só a regra de status.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M08ContaExcluidaSessaoTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M08ContaExcluidaSessaoTests(TestcontainersFixture fixture)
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
            builder.ConfigureTestServices(services => services.AddSingleton<ISigningKey>(_signingKey));
        });

    // ---- dados ----

    private sealed record Conta(Guid Id, string Email, string Password);

    private static string NewEmail() => $"excluida.{Guid.NewGuid():N}@example.test";

    private async Task<Conta> SeedAsync(string status, string platformRole = "NONE", int failedAttempts = 0)
    {
        var id = Guid.NewGuid();
        var email = NewEmail();
        var password = "Senha#Teste-" + Guid.NewGuid().ToString("N")[..12];
        var deleted = status == "DELETED";
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, " +
            "deleted_at, status_before_delete, created_at, updated_at) " +
            "VALUES (@id, @e, @h, 'Conta Teste', @s, @r, @f, false, @da, @sb, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(password));
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("r", platformRole);
        cmd.Parameters.AddWithValue("f", failedAttempts);
        cmd.Parameters.AddWithValue("da", deleted ? DateTimeOffset.UtcNow.AddMinutes(-5) : DBNull.Value);
        cmd.Parameters.AddWithValue("sb", deleted ? "ACTIVE" : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return new Conta(id, email, password);
    }

    /// <summary>Grava a exclusão direto no banco, sem revogar nada (a T-017 é que revoga).</summary>
    private async Task ExcluirNoBancoAsync(Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE user_account SET status = 'DELETED', status_before_delete = 'ACTIVE', deleted_at = now() WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    private async Task<(Guid GroupId, Guid TenantId)> SeedTenantComMembroAsync(Guid userId, bool isOwner = true)
    {
        var now = DateTimeOffset.UtcNow;
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var cnpj = string.Concat(Enumerable.Range(0, 14).Select(_ => (char)('0' + Random.Shared.Next(10))));
        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "Grupo Teste", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantId, GroupId = groupId, Cnpj = cnpj, LegalName = "Tenant Teste", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = tenantId, Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });
        db.TenantMembers.Add(new TenantMember { Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, IsOwner = isOwner, CanViewGroup = true, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return (groupId, tenantId);
    }

    private sealed record Estado(string Status, int FailedAttempts, bool HasLockedUntil, bool HasDeletedAt);

    private async Task<Estado> EstadoAsync(Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT status, failed_login_attempts, locked_until IS NOT NULL, deleted_at IS NOT NULL FROM user_account WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new Estado(reader.GetString(0), reader.GetInt32(1), reader.GetBoolean(2), reader.GetBoolean(3));
    }

    private static void ContinuaExcluida(Estado estado, int failedAttempts = 0)
    {
        Assert.Equal("DELETED", estado.Status);
        Assert.Equal(failedAttempts, estado.FailedAttempts);
        Assert.False(estado.HasLockedUntil);
        Assert.True(estado.HasDeletedAt);
    }

    private async Task<List<string>> RefreshStatusesAsync(Guid userId)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT status::text FROM refresh_token WHERE user_id = @id", c);
        cmd.Parameters.AddWithValue("id", userId);
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private async Task<long> CountAuditAsync(Guid userId, string eventType)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM auth_audit_log WHERE user_id = @id AND event_type::text = @t", c);
        cmd.Parameters.AddWithValue("id", userId);
        cmd.Parameters.AddWithValue("t", eventType);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    // ---- utilitários ----

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<(string AccessToken, string RefreshToken)> LoginAsync(HttpClient client, Conta conta)
    {
        var response = await client.PostAsync("/api/v1/auth/login", Json(new { email = conta.Email, password = conta.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("access_token").GetString()!, doc.RootElement.GetProperty("refresh_token").GetString()!);
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string url, string? bearer, object body)
    {
        var req = new HttpRequestMessage(method, url) { Content = Json(body) };
        if (bearer != null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return client.SendAsync(req);
    }

    private static async Task<string> ErrorCode(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    // ---- AC-005.5: refresh ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_5_Refresh_ContaExcluida_RecusadoEFamiliaRevogada()
    {
        var conta = await SeedAsync("ACTIVE");
        await using var factory = Criar();
        var client = factory.CreateClient();
        var (_, refresh) = await LoginAsync(client, conta);

        await ExcluirNoBancoAsync(conta.Id);

        var response = await Send(client, HttpMethod.Post, "/api/v1/auth/refresh", null, new { refresh_token = refresh });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("ERR-AUTH-004", await ErrorCode(response));

        // Nenhuma família segue ativa e a conta continua DELETED.
        var statuses = await RefreshStatusesAsync(conta.Id);
        Assert.NotEmpty(statuses);
        Assert.DoesNotContain("ACTIVE", statuses);
        ContinuaExcluida(await EstadoAsync(conta.Id));

        // Um segundo uso do mesmo refresh também não renova.
        var again = await Send(client, HttpMethod.Post, "/api/v1/auth/refresh", null, new { refresh_token = refresh });
        Assert.NotEqual(HttpStatusCode.OK, again.StatusCode);
    }

    // ---- AC-005.6: token de acesso ainda válido e troca de contexto ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_6_TrocaDeContexto_TokenDeAcessoAindaValidoDeContaExcluida_Recusada()
    {
        var conta = await SeedAsync("ACTIVE");
        var (groupId, tenantId) = await SeedTenantComMembroAsync(conta.Id);
        await using var factory = Criar();
        var client = factory.CreateClient();
        var (access, _) = await LoginAsync(client, conta);

        await ExcluirNoBancoAsync(conta.Id);

        // Contexto único (SINGLE) e grupo (MACRO_GROUP): a regra de status recusa antes de olhar o alvo.
        var single = await Send(client, HttpMethod.Post, "/api/v1/auth/switch-context", access,
            new { view_mode = "SINGLE", target_scope = "BUYER", target_tenant_id = tenantId.ToString("D") });
        Assert.Equal(HttpStatusCode.Forbidden, single.StatusCode);
        Assert.Equal("ERR-AUTH-004", await ErrorCode(single));

        var macro = await Send(client, HttpMethod.Post, "/api/v1/auth/switch-context", access,
            new { view_mode = "MACRO_GROUP", target_scope = "BUYER", target_group_id = groupId.ToString("D"), target_tenants = new[] { tenantId.ToString("D") } });
        Assert.Equal(HttpStatusCode.Forbidden, macro.StatusCode);
        Assert.Equal("ERR-AUTH-004", await ErrorCode(macro));

        Assert.Equal(0, await CountAuditAsync(conta.Id, "CONTEXT_SWITCHED"));
        ContinuaExcluida(await EstadoAsync(conta.Id));
    }

    // ---- RT-6: contexto único (login com contexto SINGLE, explícito ou automático) ----

    /// <summary>
    /// O login com contexto único não chama o <c>CheckUserAsync</c>: a conta <c>DELETED</c> é recusada antes, pela C1
    /// do login (<c>LoginEndpoint</c>, "TreatAsNonexistent"), antes do <c>SingleContextResolver</c>. A troca de
    /// contexto SINGLE com token já emitido, que passa pelo <c>CheckUserAsync</c>, está no teste AC_005_6_.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task RT_6_LoginComContextoUnico_ContaExcluida_RecusadoComoInexistenteSemSessao()
    {
        var conta = await SeedAsync("ACTIVE");
        var (_, tenantId) = await SeedTenantComMembroAsync(conta.Id);
        await ExcluirNoBancoAsync(conta.Id);

        await using var factory = Criar();
        var client = factory.CreateClient();

        var explicito = await Send(client, HttpMethod.Post, "/api/v1/auth/login", null, new
        {
            email = conta.Email,
            password = conta.Password,
            target_tenant_id = tenantId.ToString("D"),
            target_scope = "BUYER"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, explicito.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(explicito));

        var automatico = await Send(client, HttpMethod.Post, "/api/v1/auth/login", null, new
        {
            email = conta.Email,
            password = conta.Password,
            auto_context = true
        });
        Assert.Equal(HttpStatusCode.Unauthorized, automatico.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(automatico));

        // Nenhuma sessão, nenhum contexto registrado, contador intacto e a conta continua DELETED.
        Assert.Empty(await RefreshStatusesAsync(conta.Id));
        Assert.Equal(0, await CountAuditAsync(conta.Id, "CONTEXT_SWITCHED"));
        Assert.Equal(0, await CountAuditAsync(conta.Id, "LOGIN_SUCCESS"));
        ContinuaExcluida(await EstadoAsync(conta.Id));
    }

    // ---- RT-6: impersonation ----

    [Fact(Timeout = 120000)]
    public async Task RT_6_Impersonation_AlvoExcluido_RecusadoComoInexistente()
    {
        var operador = await SeedAsync("ACTIVE", platformRole: "SUPPORT_AGENT");
        var alvo = await SeedAsync("ACTIVE");
        var (_, tenantId) = await SeedTenantComMembroAsync(alvo.Id);
        await ExcluirNoBancoAsync(alvo.Id);

        await using var factory = Criar();
        var client = factory.CreateClient();
        var (opAccess, _) = await LoginAsync(client, operador);

        var response = await Send(client, HttpMethod.Post, "/api/v1/auth/impersonate", opAccess, new
        {
            target_user_id = alvo.Id.ToString("D"),
            target_tenant_id = tenantId.ToString("D"),
            target_scope = "BUYER",
            ticket_id = "CHAMADO-7007"
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCode(response));
        Assert.Equal(0, await CountAuditAsync(alvo.Id, "IMPERSONATION_STARTED"));
        ContinuaExcluida(await EstadoAsync(alvo.Id));
    }

    // ---- AC-009.5 + RT-6: PATCH de status global ----

    [Theory(Timeout = 120000)]
    [InlineData("ACTIVE")]
    [InlineData("SUSPENDED")]
    public async Task AC_009_5_RT_6_PatchDeStatusGlobal_ContaExcluida_404EContinuaExcluida(string novoStatus)
    {
        var admin = await SeedAsync("ACTIVE", platformRole: "PLATFORM_ADMIN");
        var alvo = await SeedAsync("DELETED", failedAttempts: 3);

        await using var factory = Criar();
        var client = factory.CreateClient();
        var (adminAccess, _) = await LoginAsync(client, admin);

        var response = await Send(client, HttpMethod.Patch, $"/api/v1/users/{alvo.Id:D}/status", adminAccess,
            new { status = novoStatus, reason = "Teste de conta excluida" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCode(response));
        ContinuaExcluida(await EstadoAsync(alvo.Id), failedAttempts: 3);
        Assert.Equal(0, await CountAuditAsync(alvo.Id, "USER_STATUS_CHANGED"));
    }

    // ---- AC-009.5 + RT-6: PATCH de status por grupo ----

    /// <summary>
    /// Caminho por grupo (TENANT_ADMIN com <c>usuario:suspender</c>): alvo inexistente responde <c>403 ERR-CTX-007</c>
    /// (contrato anterior, a C9 fica falsa), e a conta excluída responde igual, para não se distinguir de inexistente.
    /// O <c>404</c> é só do caminho global. O alvo é membro comum (não dono) do grupo: sem a C1 no endpoint, o PATCH
    /// passaria e gravaria o vínculo.
    /// </summary>
    [Theory(Timeout = 120000)]
    [InlineData("ACTIVE")]
    [InlineData("SUSPENDED")]
    public async Task AC_009_5_RT_6_PatchDeStatusPorGrupo_ContaExcluida_403IgualAInexistenteENadaMuda(string novoStatus)
    {
        var admin = await SeedAsync("ACTIVE");
        var alvo = await SeedAsync("ACTIVE", failedAttempts: 3);
        var (groupId, tenantId) = await SeedTenantComMembroAsync(alvo.Id, isOwner: false);
        await ExcluirNoBancoAsync(alvo.Id);

        var token = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: admin.Id,
            FamilyId: Guid.NewGuid(),
            PlatformRole: PlatformRole.NONE,
            ViewMode: ViewMode.SINGLE,
            GroupId: groupId,
            TenantId: tenantId,
            AllowedTenants: [tenantId],
            ActiveScope: OperationalScope.TENANT_ADMIN,
            Roles: [],
            Permissions: ["usuario:suspender"])).AccessToken;

        await using var factory = Criar();
        var client = factory.CreateClient();
        var body = new { status = novoStatus, reason = "Teste de conta excluida" };

        var inexistente = await Send(client, HttpMethod.Patch, $"/api/v1/users/{Guid.NewGuid():D}/status", token, body);
        var excluida = await Send(client, HttpMethod.Patch, $"/api/v1/users/{alvo.Id:D}/status", token, body);

        Assert.Equal(HttpStatusCode.Forbidden, inexistente.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, excluida.StatusCode);
        Assert.Equal("ERR-CTX-007", await ErrorCode(inexistente));
        Assert.Equal("ERR-CTX-007", await ErrorCode(excluida));
        ContinuaExcluida(await EstadoAsync(alvo.Id), failedAttempts: 3);
        Assert.Equal(0, await CountAuditAsync(alvo.Id, "USER_STATUS_CHANGED"));

        await using var db = _fixture.CreateDbContext();
        var vinculo = db.TenantMembers.Single(m => m.TenantId == tenantId && m.UserId == alvo.Id);
        Assert.Equal(EntityStatus.ACTIVE, vinculo.Status);
    }

    // ---- RT-6: cadastro com o e-mail reservado por conta excluída (AC-005.10 completo é da T-017) ----

    [Fact(Timeout = 120000)]
    public async Task RT_6_Cadastro_EmailDeContaExcluida_409EContaIntacta()
    {
        var admin = await SeedAsync("ACTIVE", platformRole: "PLATFORM_ADMIN");
        var excluida = await SeedAsync("DELETED");

        await using var factory = Criar();
        var client = factory.CreateClient();
        var (adminAccess, _) = await LoginAsync(client, admin);

        var response = await Send(client, HttpMethod.Post, "/api/v1/platform/users", adminAccess,
            new { email = excluida.Email, name = "Outra Pessoa", platform_role = "SUPPORT_AGENT" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("ERR-CTX-005", await ErrorCode(response));
        ContinuaExcluida(await EstadoAsync(excluida.Id));
    }
}
