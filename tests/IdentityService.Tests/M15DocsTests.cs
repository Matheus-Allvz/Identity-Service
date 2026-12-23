using System.Net;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

// QW-04 / EP-13, EP-14: OpenAPI 3.1 e Swagger UI, contra o Program real.
[Trait("Fase", "F06")]
[Collection("SharedContainers")]
public class M15DocsTests
{
    private static readonly string[] HttpVerbs = ["get", "post", "put", "patch", "delete"];

    private readonly TestcontainersFixture _fixture;

    public M15DocsTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplicationFactory<Program> CreateFactory(string? openApiEnabled = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            if (openApiEnabled != null)
            {
                builder.UseSetting("OPENAPI_ENABLED", openApiEnabled);
            }

            builder.ConfigureTestServices(services =>
                services.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01")));
        });

    [Fact(Timeout = 60000)]
    public async Task CA_QW04_1_OpenApiJson_DevolveDocumento31Valido()
    {
        await using var factory = CreateFactory();
        var response = await factory.CreateClient().GetAsync("/openapi.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(TimeSpan.FromSeconds(300), response.Headers.CacheControl!.MaxAge);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.StartsWith("3.1", doc.RootElement.GetProperty("openapi").GetString());
        var problem = doc.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("Problem");
        // T-015: acréscimo ao contrato, então opcional.
        Assert.Equal("string", problem.GetProperty("properties").GetProperty("field").GetProperty("type").GetString());
        Assert.DoesNotContain("field", problem.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact(Timeout = 60000)]
    public async Task CA_QW04_2_Deriva_RotasDoCodigoIguaisAsDoDocumento()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();

        var mapped = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(m => $"{m.ToUpperInvariant()} {e.RoutePattern.RawText}"))
            .Where(r => r is not ("GET /openapi.json" or "GET /swagger" or "GET /metrics")) // NEW-09 (RN-NEW09.7): /metrics é de infraestrutura
            .Order(StringComparer.Ordinal)
            .ToArray();

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi.json"));
        var documented = doc.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject()
                .Where(op => HttpVerbs.Contains(op.Name))
                .Select(op => $"{op.Name.ToUpperInvariant()} {p.Name}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(mapped);
        Assert.Equal(mapped, documented);

        // NEW-08 e EP-54: as rotas de conta têm de estar no código e no documento, explicitamente.
        string[] newRoutes =
        [
            "GET /api/v1/users",
            "POST /api/v1/users",
            "POST /api/v1/users/{user_id}/invite",
            "POST /api/v1/users/{user_id}/temporary-password",
            "POST /api/v1/auth/change-password"
        ];
        foreach (var route in newRoutes)
        {
            Assert.Contains(route, mapped);
            Assert.Contains(route, documented);
        }
    }

    [Fact(Timeout = 60000)]
    public async Task Descricao_geral_lista_todos_os_tipos_de_auditoria_e_os_erros_de_toda_rota_com_token()
    {
        await using var factory = CreateFactory();
        using var doc = JsonDocument.Parse(await factory.CreateClient().GetStringAsync("/openapi.json"));
        var description = doc.RootElement.GetProperty("info").GetProperty("description").GetString()!;

        var types = Enum.GetNames<AuditEventType>();
        Assert.EndsWith($"**Tipos de auditoria ({types.Length}):** {string.Join(", ", types.Select(t => $"`{t}`"))}.", description);
        Assert.Contains("Toda rota com token também pode responder `403 ERR-AUTH-004`", description);
        Assert.Contains("`503 ERR-SYS-002`", description);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_QW04_2b_Contrato_RotasDeConta_CorpoSucessoErrosECabecalhosDeSenha()
    {
        await using var factory = CreateFactory();
        var text = await factory.CreateClient().GetStringAsync("/openapi.json");
        using var doc = JsonDocument.Parse(text);
        var paths = doc.RootElement.GetProperty("paths");

        // código de resposta -> faz parte do contrato real de cada rota
        var expected = new Dictionary<string, string[]>
        {
            ["/api/v1/users"] = ["201", "400", "401", "403", "409", "422", "503"],
            ["/api/v1/users/{user_id}/invite"] = ["202", "400", "401", "403", "404", "422", "503"],
            ["/api/v1/users/{user_id}/temporary-password"] = ["200", "400", "401", "403", "404", "422", "503"]
        };

        foreach (var (path, codes) in expected)
        {
            var post = paths.GetProperty(path).GetProperty("post");
            Assert.True(post.TryGetProperty("requestBody", out var body), $"{path}: sem requestBody");
            Assert.True(body.GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
            Assert.Equal(codes.Order(StringComparer.Ordinal), post.GetProperty("responses").EnumerateObject().Select(r => r.Name).Order(StringComparer.Ordinal));
            Assert.True(post.TryGetProperty("security", out _), $"{path}: sem security");
        }

        // Criação de conta e senha temporária documentam Cache-Control: no-store e Pragma: no-cache.
        foreach (var (path, code) in new[]
        {
            ("/api/v1/users", "201"),
            ("/api/v1/users/{user_id}/temporary-password", "200")
        })
        {
            var headers = paths.GetProperty(path).GetProperty("post").GetProperty("responses").GetProperty(code).GetProperty("headers");
            Assert.Equal("no-store", headers.GetProperty("Cache-Control").GetProperty("schema").GetProperty("const").GetString());
            Assert.Equal("no-cache", headers.GetProperty("Pragma").GetProperty("schema").GetProperty("const").GetString());
        }

        var reissue = paths.GetProperty("/api/v1/users/{user_id}/temporary-password").GetProperty("post").GetProperty("responses");
        Assert.Contains("excluída", reissue.GetProperty("404").GetProperty("description").GetString());

        // temporary_password só aparece como placeholder, nunca como valor real.
        foreach (var (path, code) in new[]
        {
            ("/api/v1/users/{user_id}/temporary-password", "200")
        })
        {
            var example = paths.GetProperty(path).GetProperty("post").GetProperty("responses").GetProperty(code)
                .GetProperty("content").GetProperty("application/json").GetProperty("example");
            Assert.Equal("<senha-temporaria>", example.GetProperty("temporary_password").GetString());
        }

        // Em todo o documento, nenhum exemplo de temporary_password é um valor real.
        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(text, @"""temporary_password""\s*:\s*""([^""]*)"""))
        {
            Assert.Equal("<senha-temporaria>", match.Groups[1].Value);
        }
    }

    [Fact(Timeout = 60000)]
    public async Task CA_QW04_3_Swagger_DevolveHtmlApontandoParaODocumento()
    {
        await using var factory = CreateFactory();
        // Um Authorization inválido não pode quebrar rota anónima.
        var request = new HttpRequestMessage(HttpMethod.Get, "/swagger");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer lixo");
        var response = await factory.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("/openapi.json", await response.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = 60000)]
    public async Task CA_QW04_4_Desativado_DevolveRotaInexistente()
    {
        await using var factory = CreateFactory(openApiEnabled: "false");
        var client = factory.CreateClient();

        foreach (var path in new[] { "/openapi.json", "/swagger" })
        {
            var response = await client.GetAsync(path);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("ERR-REQ-001", doc.RootElement.GetProperty("code").GetString());
        }
    }
}
