using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Feature 007 (T-003 e T-004): sem personificação, contas de serviço, contexto, tenants nem papéis (ADR-27 §2.2, D-45).</summary>
[Collection("SharedContainers")]
public class PessoalRotasRemovidasTests(TestcontainersFixture fixture)
{
    private static readonly string Senha = "Senha#Teste-" + Guid.NewGuid().ToString("N");
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    private WebApplicationFactory<Program> Criar() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(_signingKey));
        });

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("/api/v1/auth/impersonate")]
    [InlineData("/api/v1/auth/token")]
    [InlineData("/api/v1/auth/introspect")]
    [InlineData("/api/v1/platform/users")]
    [InlineData("/api/v1/platform/users/01900000-0000-7000-8000-000000000001/temporary-password")]
    [InlineData("/api/v1/tenants/01900000-0000-7000-8000-000000000001/users")]
    [InlineData("/api/v1/tenants/01900000-0000-7000-8000-000000000001/users/01900000-0000-7000-8000-000000000002/invite")]
    [InlineData("/api/v1/tenants/01900000-0000-7000-8000-000000000001/users/01900000-0000-7000-8000-000000000002/temporary-password")]
    public async Task T003_RotaRemovida_Responde404(string rota)
    {
        await using var factory = Criar();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(await SeedAdminAsync()));

        var response = await client.PostAsync(rota, Json(new { }));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("leitura", HttpStatusCode.OK)]
    [InlineData("escrita", HttpStatusCode.OK)]
    [InlineData("administracao", HttpStatusCode.Created)]
    public async Task T003_TokenComAct_Recusado401(string rota, HttpStatusCode semAct)
    {
        await using var factory = Criar();
        var client = factory.CreateClient();
        var admin = await SeedAdminAsync();

        async Task<HttpResponseMessage> Chamar(bool comAct)
        {
            var request = rota switch
            {
                "leitura" => new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me"),
                "escrita" => new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/users/{admin:D}") { Content = Json(new { name = "Nome Novo" }) },
                _ => new HttpRequestMessage(HttpMethod.Post, "/api/v1/users")
                {
                    Content = Json(new { email = $"novo.{Guid.NewGuid():N}@example.test", name = "Pessoa Nova", platform_role = "PLATFORM_ADMIN", current_password = Senha })
                }
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(admin, comAct));
            return await client.SendAsync(request);
        }

        var recusado = await Chamar(comAct: true);
        Assert.Equal(HttpStatusCode.Unauthorized, recusado.StatusCode);
        using (var doc = JsonDocument.Parse(await recusado.Content.ReadAsStringAsync()))
        {
            Assert.Equal("ERR-AUTH-002", doc.RootElement.GetProperty("code").GetString());
        }

        Assert.Equal(semAct, (await Chamar(comAct: false)).StatusCode);
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("POST", "/api/v1/auth/switch-context")]
    [InlineData("POST", "/api/v1/economic-groups")]
    [InlineData("POST", "/api/v1/tenants")]
    [InlineData("PATCH", "/api/v1/tenants/01900000-0000-7000-8000-000000000001/status")]
    [InlineData("GET", "/api/v1/roles")]
    [InlineData("GET", "/api/v1/tenants/01900000-0000-7000-8000-000000000001/members")]
    [InlineData("POST", "/api/v1/tenants/01900000-0000-7000-8000-000000000001/members")]
    [InlineData("GET", "/api/v1/tenants/01900000-0000-7000-8000-000000000001/members/01900000-0000-7000-8000-000000000002")]
    [InlineData("PATCH", "/api/v1/tenants/01900000-0000-7000-8000-000000000001/members/01900000-0000-7000-8000-000000000002")]
    [InlineData("DELETE", "/api/v1/tenants/01900000-0000-7000-8000-000000000001/members/01900000-0000-7000-8000-000000000002")]
    [InlineData("PATCH", "/api/v1/tenants/01900000-0000-7000-8000-000000000001/members/01900000-0000-7000-8000-000000000002/status")]
    [InlineData("PUT", "/api/v1/tenants/01900000-0000-7000-8000-000000000001/members/01900000-0000-7000-8000-000000000002/roles")]
    public async Task T004_RotaDeTenantContextoOuPapel_Responde404(string metodo, string rota)
    {
        await using var factory = Criar();
        var client = factory.CreateClient();
        var request = new HttpRequestMessage(new HttpMethod(metodo), rota);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(await SeedAdminAsync()));
        if (metodo is not "GET" and not "DELETE") request.Content = Json(new { });

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(request)).StatusCode);
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("GET", "/api/v1/auth/me", HttpStatusCode.OK)]
    [InlineData("POST", "/api/v1/auth/logout", HttpStatusCode.NoContent)]
    public async Task T003_TokenSemSessao_Recusado401(string metodo, string rota, HttpStatusCode comSessao)
    {
        await using var factory = Criar();
        var client = factory.CreateClient();
        var admin = await SeedAdminAsync();

        async Task<HttpResponseMessage> Chamar(bool comFid)
        {
            var request = new HttpRequestMessage(new HttpMethod(metodo), rota);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(admin, comFid: comFid));
            return await client.SendAsync(request);
        }

        var recusado = await Chamar(comFid: false);
        Assert.Equal(HttpStatusCode.Unauthorized, recusado.StatusCode);
        using (var doc = JsonDocument.Parse(await recusado.Content.ReadAsStringAsync()))
        {
            Assert.Equal("ERR-AUTH-002", doc.RootElement.GetProperty("code").GetString());
        }

        Assert.Equal(comSessao, (await Chamar(comFid: true)).StatusCode);
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("identity-service", "identity", HttpStatusCode.OK)]
    [InlineData("identity-service", "outro-publico", HttpStatusCode.Unauthorized)]
    [InlineData("outro-emissor", "identity", HttpStatusCode.Unauthorized)]
    public async Task ADR_27_EmissorEPublicoDoToken_SaoConferidos(string iss, string aud, HttpStatusCode esperado)
    {
        await using var factory = Criar();
        var response = await MeAsync(factory.CreateClient(), Token(await SeedAdminAsync(), iss: iss, aud: aud));

        Assert.Equal(esperado, response.StatusCode);
        if (esperado == HttpStatusCode.Unauthorized)
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("ERR-AUTH-002", doc.RootElement.GetProperty("code").GetString());
            Assert.Equal("urn:identity:error:ERR-AUTH-002", doc.RootElement.GetProperty("type").GetString());
        }
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "e2e")]
    [InlineData("", "identity-service", "identity")]
    [InlineData("meu-valor", "meu-valor", "meu-valor")]
    public async Task ADR_27_EmissorEPublico_VariavelVaziaValeComoAusente_ETokenEmitidoEhAceito(string valor, string iss, string aud)
    {
        // O compose passa como vazia a variável que não foi definida.
        await using var factory = Criar().WithWebHostBuilder(b => b.UseSetting("JWT_ISSUER", valor).UseSetting("JWT_AUDIENCE", valor));
        var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<ITokenIssuer>()
            .Issue(new AccessTokenClaims(Guid.NewGuid(), Guid.NewGuid(), PlatformRole.NONE)).AccessToken;

        var jwt = new JsonWebToken(token);
        Assert.Equal((iss, aud), (jwt.Issuer, Assert.Single(jwt.Audiences)));
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(client, token)).StatusCode);
    }

    private static Task<HttpResponseMessage> MeAsync(HttpClient client, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    // Token válido em tudo (chave, prazo); variam só a claim act, a sessão (fid), o emissor e o público.
    private string Token(Guid sub, bool comAct = false, bool comFid = true, string iss = "identity-service", string aud = "identity")
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = new Dictionary<string, object?>
        {
            ["jti"] = Guid.NewGuid().ToString("D"),
            ["sub"] = sub.ToString("D"),
            ["iat"] = now,
            ["exp"] = now + 900,
            ["iss"] = iss,
            ["aud"] = aud,
            ["platform_role"] = "PLATFORM_ADMIN"
        };
        if (comFid)
        {
            payload["fid"] = fixture.OpenSession(sub).ToString("D");
        }

        if (comAct)
        {
            payload["act"] = new { sub = Guid.NewGuid().ToString("D"), ticket_id = "SUP-1" };
        }

        return new JsonWebTokenHandler().CreateToken(
            JsonSerializer.Serialize(payload),
            new SigningCredentials(_signingKey.SigningKey, SecurityAlgorithms.RsaSha256));
    }

    private async Task<Guid> SeedAdminAsync()
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, " +
            "must_change_password, created_at, updated_at) " +
            "VALUES (@id, @e, @h, 'Admin Teste', 'ACTIVE', 'PLATFORM_ADMIN', 0, false, now(), now())", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("e", $"admin.{id:N}@example.test");
        command.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(Senha));
        await command.ExecuteNonQueryAsync();
        return id;
    }
}
