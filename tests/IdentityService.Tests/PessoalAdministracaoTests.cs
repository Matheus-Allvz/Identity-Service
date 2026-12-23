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
        "DELETE /api/v1/users/{user_id}/mfa",
        "GET /api/v1/projects",
        "GET /api/v1/projects/{id}/access",
        "GET /api/v1/users",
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

    // Tudo o que as rotas de conta e de administração podem gravar no banco.
    private const string StateSql = "SELECT concat_ws('|', (SELECT string_agg(t::text, ',' ORDER BY id) FROM user_account t), (SELECT string_agg(t::text, ',' ORDER BY id) FROM project t), " +
        "(SELECT string_agg(t::text, ',' ORDER BY user_id, project_id) FROM project_access t), (SELECT string_agg(t::text, ',' ORDER BY id) FROM refresh_token t), (SELECT count(*) FROM auth_audit_log))";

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
            // As listas de projetos e de contas não têm alvo nem corpo: para o administrador é 200.
            var passou = $"{method} {path}" is "GET /api/v1/projects" or "GET /api/v1/users"
                ? admin.Status == HttpStatusCode.OK
                : admin.Status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest;
            Assert.True(passou, $"{method} {path}: {admin.Status} para o administrador");
        }
    }

    [Theory(Timeout = 120000)]
    [Trait("Category", "e2e")]
    [InlineData("UPDATE refresh_token SET status = 'REVOKED', revoked_at = now() WHERE user_id = @u", HttpStatusCode.Unauthorized, "ERR-AUTH-002")]
    [InlineData("UPDATE refresh_token SET created_at = now() - interval '8 days', expires_at = now() - interval '1 second' WHERE user_id = @u", HttpStatusCode.Unauthorized, "ERR-AUTH-002")]
    [InlineData("UPDATE refresh_token SET user_id = @outra WHERE user_id = @u", HttpStatusCode.Unauthorized, "ERR-AUTH-002")]
    [InlineData("UPDATE user_account SET status = 'SUSPENDED' WHERE id = @u", HttpStatusCode.Unauthorized, "ERR-AUTH-002")]
    [InlineData("UPDATE user_account SET platform_role = 'NONE' WHERE id = @u", HttpStatusCode.Forbidden, "ERR-CTX-007")]
    public async Task AC_005_4_administracao_confere_sessao_e_papel_no_banco_antes_de_gravar(string cut, HttpStatusCode status, string code)
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var (adminId, adminEmail) = await SeedAsync("PLATFORM_ADMIN");
        var (otherId, _) = await SeedAsync("NONE");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginTokenAsync(client, adminEmail));
        string NewProject() => $$"""{"slug":"p-{{Guid.NewGuid():N}}","name":"Projeto","url":"https://x.example.test"}""";
        var created = await SendJsonAsync(client, "POST", "/api/v1/projects", NewProject());
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var project = $"/api/v1/projects/{created.Body.GetProperty("id").GetString()}";

        // Direto no banco, sem denylist: o token do administrador continua assinado, válido e com o papel antigo.
        await ScalarAsync(cut.Replace("@u", $"'{adminId}'").Replace("@outra", $"'{otherId}'"));
        var before = await ScalarAsync(StateSql);

        // Pedidos que gravariam.
        foreach (var (method, path, json) in new[]
        {
            ("PUT", $"{project}/access/{otherId}", """{"role":"ADMIN"}"""),
            ("POST", "/api/v1/projects", NewProject()),
            ("PATCH", project, """{"name":"Outro","status":"SUSPENDED"}"""),
            ("PATCH", $"/api/v1/users/{otherId}/status", """{"status":"SUSPENDED","reason":"Teste de corte"}"""),
            ("DELETE", $"/api/v1/users/{otherId}", "{}")
        })
        {
            var response = await SendJsonAsync(client, method, path, json);
            Assert.True((status, code) == (response.Status, Code(response.Body)), $"{method} {path}: {response.Status} {Code(response.Body)}");
        }

        // Todas as rotas do grupo, e antes de o handler ler o caminho.
        foreach (var route in AdminRoutes)
        {
            var parts = route.Split(' ');
            var response = await SendJsonAsync(client, parts[0], parts[1].Replace("{user_id}", "nao-e-uuid").Replace("{id}", "nao-e-uuid"), null);
            Assert.True((status, code) == (response.Status, Code(response.Body)), $"{route}: {response.Status} {Code(response.Body)}");
        }

        Assert.Equal(before, await ScalarAsync(StateSql));
    }

    /// <summary>As rotas do titular, tiradas do app: têm a conta no caminho e não são do grupo de administração.</summary>
    private static List<(string Method, string Path)> OwnerRoutes(WebApplicationFactory<Program> factory)
    {
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.Contains("{user_id}") && e.Metadata.GetMetadata<RequirePlatformAdmin>() is null)
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(m => (m, e.RoutePattern.RawText!)))
            .ToList();
        Assert.Equal(8, routes.Count);
        return routes;
    }

    /// <summary>Pedido válido, que leria ou gravaria se a autorização deixasse passar.</summary>
    private static Task<(HttpStatusCode Status, JsonElement Body)> SendOwnerAsync(HttpClient client, (string Method, string Path) route, Guid target, Guid session) =>
        SendJsonAsync(client, route.Method, route.Path.Replace("{user_id}", $"{target}").Replace("{session_id}", $"{session}"), route.Path.Split('/')[^1] switch
        {
            "{user_id}" => """{"name":"Nome Trocado"}""",
            "email-change" => $$"""{"new_email":"{{Guid.NewGuid():N}}@example.test"}""",
            "confirm" => """{"code":"ABCD-2345"}""",
            _ => null
        });

    [Theory(Timeout = 120000)]
    [Trait("Category", "e2e")]
    [InlineData("UPDATE refresh_token SET status = 'REVOKED', revoked_at = now() WHERE user_id = @u", HttpStatusCode.Unauthorized, "ERR-AUTH-002")]
    [InlineData("UPDATE refresh_token SET created_at = now() - interval '8 days', expires_at = now() - interval '1 second' WHERE user_id = @u", HttpStatusCode.Unauthorized, "ERR-AUTH-002")]
    [InlineData("UPDATE refresh_token SET user_id = @outra WHERE user_id = @u", HttpStatusCode.Unauthorized, "ERR-AUTH-002")]
    [InlineData("UPDATE user_account SET status = 'SUSPENDED' WHERE id = @u", HttpStatusCode.Unauthorized, "ERR-AUTH-002")]
    [InlineData("UPDATE user_account SET platform_role = 'NONE' WHERE id = @u", HttpStatusCode.Forbidden, "ERR-CTX-007")]
    public async Task AC_005_4_rotas_do_titular_conferem_sessao_e_papel_no_banco(string cut, HttpStatusCode status, string code)
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var (adminId, adminEmail) = await SeedAsync("PLATFORM_ADMIN");
        var (otherId, _) = await SeedAsync("NONE");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginTokenAsync(client, adminEmail));

        // Direto no banco, sem denylist: o token segue assinado, válido e com o papel antigo.
        await ScalarAsync(cut.Replace("@u", $"'{adminId}'").Replace("@outra", $"'{otherId}'"));
        // Outra sessão da mesma conta não vale pela do token; e a rota de revogar uma sessão tem o que revogar.
        var sessions = new Dictionary<Guid, Guid> { [otherId] = fixture.OpenSession(otherId), [adminId] = fixture.OpenSession(adminId) };
        var redis = factory.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
        string RedisKeys() => string.Join(',', redis.GetServer(redis.GetEndPoints()[0]).Keys(pattern: "*").Select(k => k.ToString())
            .Where(k => k.Contains($"{adminId}") || k.Contains($"{otherId}")).Order());
        var before = (await ScalarAsync(StateSql), RedisKeys());

        // Sessão fora de uso: nem sobre a própria conta. Rebaixado: segue titular, mas não alcança conta alheia.
        var wrong = new List<string>();
        foreach (var target in status == HttpStatusCode.Unauthorized ? new[] { otherId, adminId } : [otherId])
        {
            foreach (var route in OwnerRoutes(factory))
            {
                var response = await SendOwnerAsync(client, route, target, sessions[target]);
                if ((status, code) != (response.Status, Code(response.Body)))
                    wrong.Add($"{route.Method} {route.Path} ({(target == adminId ? "própria" : "alheia")}): {(int)response.Status} {Code(response.Body)}");
            }
        }

        Assert.True(wrong.Count == 0, $"passaram: {string.Join("; ", wrong)}");
        Assert.Equal(before, (await ScalarAsync(StateSql), RedisKeys()));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_4_rotas_do_titular_aceitam_o_promovido_com_token_antigo_menos_nas_que_sao_so_do_titular()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var (id, email) = await SeedAsync("NONE");
        var (otherId, _) = await SeedAsync("NONE");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginTokenAsync(client, email));
        var routes = OwnerRoutes(factory);
        async Task<string[]> RefusedAsync(Guid target)
        {
            var refused = new List<string>();
            foreach (var route in routes)
            {
                if ((await SendOwnerAsync(client, route, target, fixture.OpenSession(target))).Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                    refused.Add(route.Path.Split('/')[^1]);
            }

            return [.. refused.Order(StringComparer.Ordinal)];
        }

        Assert.Equal(8, (await RefusedAsync(otherId)).Length);

        await ScalarAsync($"UPDATE user_account SET platform_role = 'PLATFORM_ADMIN' WHERE id = '{id}'");

        Assert.Equal(["anonymization-request", "confirm"], await RefusedAsync(otherId));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "e2e")]
    public async Task AC_005_4_conta_travada_administra_e_o_papel_novo_vale_com_o_token_antigo()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var (id, email) = await SeedAsync("NONE");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginTokenAsync(client, email));
        Assert.Equal(HttpStatusCode.Forbidden, (await SendJsonAsync(client, "GET", "/api/v1/projects", null)).Status);

        await ScalarAsync($"UPDATE user_account SET platform_role = 'PLATFORM_ADMIN', status = 'LOCKED', locked_until = now() + interval '15 minutes' WHERE id = '{id}'");

        Assert.Equal(HttpStatusCode.OK, (await SendJsonAsync(client, "GET", "/api/v1/projects", null)).Status);
    }

    // Rotas de escrita que ignoram o corpo.
    private static readonly string[] BodylessRoutes =
    [
        "DELETE /api/v1/projects/{id}/access/{user_id}", "DELETE /api/v1/users/{user_id}/mfa", "DELETE /api/v1/users/{user_id}/sessions",
        "DELETE /api/v1/users/{user_id}/sessions/{session_id}", "POST /api/v1/users/{user_id}/unlock",
    ];

    /// <summary>
    /// Metade solta de um par substituto (<c>\ud800</c>) é JSON bem formado, mas não é texto. Toda rota que lê corpo a trata
    /// como malformado, em nome de chave e em valor. As rotas saem do app e os nomes de chave, do OpenAPI.
    /// </summary>
    [Fact(Timeout = 120000)]
    [Trait("Category", "e2e")]
    public async Task T009_corpo_com_unicode_invalido_da_400_em_toda_rota_que_le_corpo()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var (_, email) = await SeedAsync("PLATFORM_ADMIN");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginTokenAsync(client, email));
        using var openApi = JsonDocument.Parse(await client.GetStringAsync("/openapi.json"));
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => (Method: m, Path: e.RoutePattern.RawText!)))
            .Where(r => r.Method != "GET");

        var bodyless = new List<string>();
        var wrong = new List<string>();
        foreach (var (method, path) in routes)
        {
            async Task<string> SendBodyAsync(string json)
            {
                var url = path.Replace("{user_id}", $"{Guid.NewGuid()}").Replace("{id}", $"{Guid.NewGuid()}").Replace("{session_id}", $"{Guid.NewGuid()}");
                var response = await SendJsonAsync(client, method, url, json);
                return $"{(int)response.Status} {Code(response.Body)}";
            }

            const string invalid = "400 ERR-VAL-001";
            if (await SendBodyAsync("{") != invalid)
            {
                bodyless.Add($"{method} {path}");
                continue;
            }

            var operation = openApi.RootElement.GetProperty("paths").GetProperty(path).GetProperty(method.ToLowerInvariant());
            string[] keys = operation.TryGetProperty("requestBody", out var body)
                ? Keys(Schema(openApi.RootElement, body).GetProperty("properties")) : [];
            var bodies = keys.Select(k => $$"""{"{{k}}":"\ud800"}""")
                .Concat(keys.Select(k => $"{{{string.Join(',', keys.Select(o => $"\"{o}\":\"{(o == k ? "\\ud800" : "x")}\""))}}}"))
                .Append("""{"\ud800":"x"}""");
            foreach (var json in bodies)
            {
                var answer = await SendBodyAsync(json);
                if (answer != invalid) wrong.Add($"{method} {path} {json}: {answer}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.Equal(BodylessRoutes, bodyless.Order(StringComparer.Ordinal));
    }

    private static JsonElement Schema(JsonElement openApi, JsonElement requestBody)
    {
        var schema = requestBody.GetProperty("content").GetProperty("application/json").GetProperty("schema");
        return schema.TryGetProperty("$ref", out var reference)
            ? openApi.GetProperty("components").GetProperty("schemas").GetProperty(reference.GetString()!.Split('/')[^1])
            : schema;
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

    private static string? Code(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var code) ? code.GetString() : null;

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendJsonAsync(HttpClient client, string method, string path, string? json)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text.Length == 0 ? "null" : text);
        return (response.StatusCode, doc.RootElement.Clone());
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync())!;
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
        (await ReadAsync(await SegundoFator.EntrarAsync(client, email, Password))).GetProperty("access_token").GetString()!;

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
