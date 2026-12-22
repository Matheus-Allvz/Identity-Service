using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Feature 007 (T-004, ADR-27 §2.2): login sem contexto e rotas de administração só para PLATFORM_ADMIN.</summary>
[Collection("SharedContainers")]
public class PessoalAdministracaoTests(TestcontainersFixture fixture)
{
    private const string Password = "Senha#Pessoal-2026";

    private static readonly string[] AdminRoutes =
    [
        "DELETE /api/v1/projects/{id}/access/{user_id}",
        "DELETE /api/v1/users/{user_id}",
        "GET /api/v1/projects",
        "GET /api/v1/projects/{id}/access",
        "GET /api/v1/users/{user_id}/audit-events",
        "PATCH /api/v1/projects/{id}",
        "PATCH /api/v1/users/{user_id}/status",
        "POST /api/v1/projects",
        "POST /api/v1/users",
        "POST /api/v1/users/{user_id}/anonymize",
        "POST /api/v1/users/{user_id}/invite",
        "POST /api/v1/users/{user_id}/restore",
        "POST /api/v1/users/{user_id}/temporary-password",
        "POST /api/v1/users/{user_id}/unlock",
        "PUT /api/v1/projects/{id}/access/{user_id}",
    ];

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01")));
        });

    [Fact(Timeout = 120000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_4_rota_de_administracao_recusa_quem_nao_e_admin()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<RequirePlatformAdmin>() is not null)
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(m => (Method: m, Path: e.RoutePattern.RawText!)))
            .ToList();
        Assert.Equal(AdminRoutes, routes.Select(r => $"{r.Method} {r.Path}").Order(StringComparer.Ordinal));

        var (userId, userEmail) = await SeedAsync("NONE");
        var (_, adminEmail) = await SeedAsync("PLATFORM_ADMIN");
        var userToken = await LoginTokenAsync(client, userEmail);
        var adminToken = await LoginTokenAsync(client, adminEmail);

        foreach (var (method, path) in routes)
        {
            // Nem sobre a própria conta: ser o titular não abre rota de administração.
            // E a recusa vem antes da validação: id malformado também é 403.
            foreach (var target in new[] { userId.ToString("D"), "nao-e-uuid" })
            {
                var refused = await SendAsync(client, method, path, target, userToken);
                Assert.True(refused.Status == HttpStatusCode.Forbidden, $"{method} {path} ({target}): {refused.Status} para conta comum");
                Assert.Equal("ERR-CTX-007", refused.Code);
            }

            var anonymous = await SendAsync(client, method, path, userId.ToString("D"), null);
            Assert.True(anonymous.Status == HttpStatusCode.Unauthorized, $"{method} {path}: {anonymous.Status} sem token");
            Assert.Equal("ERR-AUTH-002", anonymous.Code);

            // Com o papel, passa do filtro: alvo inexistente ou corpo vazio é problema do handler.
            var admin = await SendAsync(client, method, path, Guid.NewGuid().ToString("D"), adminToken);
            // A lista de projetos não tem alvo nem corpo: para o administrador é 200.
            var passou = $"{method} {path}" == "GET /api/v1/projects"
                ? admin.Status == HttpStatusCode.OK
                : admin.Status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest;
            Assert.True(passou, $"{method} {path}: {admin.Status} para o administrador");
        }
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task T004_login_de_conta_sem_vinculo_entra_sem_contexto_e_token_so_tem_as_claims_do_contrato()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var (userId, email) = await SeedAsync("NONE");

        var login = await PostAsync(client, "/api/v1/auth/login", new { email, password = Password });

        Assert.Equal(HttpStatusCode.OK, login.Status);
        string[] session = ["access_token", "token_type", "expires_in", "refresh_token", "refresh_expires_in"];
        Assert.Equal([.. session, "user"], Keys(login.Body));
        Assert.Equal(["id", "email", "name", "platform_role"], Keys(login.Body.GetProperty("user")));
        AssertClaims(login.Body, userId);

        var refresh = await PostAsync(client, "/api/v1/auth/refresh", new { refresh_token = login.Body.GetProperty("refresh_token").GetString() });
        Assert.Equal(HttpStatusCode.OK, refresh.Status);
        Assert.Equal(session, Keys(refresh.Body));
        AssertClaims(refresh.Body, userId);

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", refresh.Body.GetProperty("access_token").GetString());
        using var me = JsonDocument.Parse(await client.GetStringAsync("/api/v1/auth/me"));
        Assert.Equal(["sub", "platform_role", "jti", "iat", "exp"], Keys(me.RootElement));
        Assert.Equal(userId.ToString("D"), me.RootElement.GetProperty("sub").GetString());
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("""{"tenant_id":"01900000-0000-7000-8000-000000000010"}""")]
    [InlineData("""{"target_tenant_id":"01900000-0000-7000-8000-000000000010","target_scope":"BUYER"}""")]
    [InlineData("""{"auto_context":true}""")]
    public async Task T004_login_com_chave_de_contexto_responde_400(string extraJson)
    {
        await using var factory = CreateFactory();
        var (userId, email) = await SeedAsync("NONE");

        var json = $$"""{"email":"{{email}}","password":"{{Password}}",{{extraJson[1..]}}""";
        var response = await factory.CreateClient().PostAsync("/api/v1/auth/login", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("ERR-VAL-001", (await ReadAsync(response)).GetProperty("code").GetString());
        await using var db = fixture.CreateDbContext();
        Assert.DoesNotContain(db.RefreshTokens, r => r.UserId == userId);
    }

    private static void AssertClaims(JsonElement body, Guid userId)
    {
        var payload = body.GetProperty("access_token").GetString()!.Split('.')[1];
        using var doc = JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(payload));
        Assert.Equal(["jti", "sub", "iat", "exp", "iss", "aud", "platform_role", "fid"], Keys(doc.RootElement));
        Assert.Equal(userId.ToString("D"), doc.RootElement.GetProperty("sub").GetString());
        Assert.Equal("NONE", doc.RootElement.GetProperty("platform_role").GetString());
    }

    private static string[] Keys(JsonElement body) => body.EnumerateObject().Select(p => p.Name).ToArray();

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, string path, object body)
    {
        var response = await client.PostAsync(path, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
        return (response.StatusCode, await ReadAsync(response));
    }

    private static async Task<string> LoginTokenAsync(HttpClient client, string email) =>
        (await PostAsync(client, "/api/v1/auth/login", new { email, password = Password })).Body.GetProperty("access_token").GetString()!;

    private static async Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpClient client, string method, string path, string userId, string? token)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path.Replace("{user_id}", userId).Replace("{id}", userId));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await client.SendAsync(request);
        var body = await ReadAsync(response);
        return (response.StatusCode, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    private async Task<(Guid Id, string Email)> SeedAsync(string platformRole)
    {
        var id = Guid.NewGuid();
        var email = $"{id:N}@example.test";
        await using var connection = new NpgsqlConnection(fixture.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, created_at, updated_at) " +
            "VALUES (@id, @e, @h, 'Pessoa Teste', 'ACTIVE', @r, now(), now())", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("e", email);
        command.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(Password));
        command.Parameters.AddWithValue("r", platformRole);
        await command.ExecuteNonQueryAsync();
        return (id, email);
    }
}
