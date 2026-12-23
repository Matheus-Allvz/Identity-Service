using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Teste de arquitetura da autorização (ADR-27 §2.2): toda rota registrada no serviço, de leitura ou de escrita, está
/// no grupo de administração, ou o handler chama <c>WriteGuard.RequireSelfAsync</c>, ou está na lista fechada das anônimas e
/// das que agem só sobre a própria sessão. Rota nova fora disso quebra este teste.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class ArquiteturaEscritaTests(TestcontainersFixture fixture)
{
    private static readonly string[] AnonymousRoutes =
    [
        "GET /.well-known/jwks.json", "GET /health", "GET /health/live", "GET /health/ready", "GET /metrics",
        "GET /openapi.json", "GET /swagger",
        // A credencial (senha, código, mfa_token ou refresh token) vem no corpo.
        "POST /api/v1/auth/change-password", "POST /api/v1/auth/invite/accept", "POST /api/v1/auth/login",
        "POST /api/v1/auth/mfa/confirm", "POST /api/v1/auth/mfa/enroll", "POST /api/v1/auth/mfa/verify",
        "POST /api/v1/auth/password-reset/confirm", "POST /api/v1/auth/password-reset/request", "POST /api/v1/auth/refresh",
    ];

    // Exigem token e agem só sobre ele ou sobre a sessão dele: não há alvo a autorizar.
    private static readonly string[] OwnSessionRoutes = ["GET /api/v1/auth/me", "GET /api/v1/auth/me/projects", "POST /api/v1/auth/logout"];

    private static readonly string[] OwnerRoutes =
    [
        "DELETE /api/v1/auth/me/mfa",
        "DELETE /api/v1/users/{user_id}/sessions", "DELETE /api/v1/users/{user_id}/sessions/{session_id}",
        "GET /api/v1/users/{user_id}/data-export", "GET /api/v1/users/{user_id}/sessions",
        "PATCH /api/v1/users/{user_id}", "POST /api/v1/auth/me/mfa/confirm", "POST /api/v1/auth/me/mfa/enroll",
        "POST /api/v1/auth/me/mfa/recovery-codes", "POST /api/v1/users/{user_id}/anonymization-request",
        "POST /api/v1/users/{user_id}/email-change", "POST /api/v1/users/{user_id}/email-change/confirm",
    ];

    private static readonly Regex CallsRequireSelf = new(@"await WriteGuard\.RequireSelfAsync\(httpContext, ", RegexOptions.Compiled);

    private readonly TestSigningKey _signingKey = new("key-2026-01");

    private WebApplicationFactory<Program> CreateFactory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
        builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
        builder.UseSetting("METRICS_ENABLED", "true"); // sem isso a rota /metrics não existe
        builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(_signingKey));
    });

    private static async Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpClient client, string route, string? bearer)
    {
        var parts = route.Replace("{user_id}", Guid.NewGuid().ToString()).Replace("{session_id}", Guid.NewGuid().ToString()).Split(' ');
        var request = new HttpRequestMessage(new HttpMethod(parts[0]), parts[1]);
        if (parts[0] is "POST" or "PATCH") request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        var response = await client.SendAsync(request);
        if (response.Content.Headers.ContentType?.MediaType != "application/problem+json") return (response.StatusCode, null);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Rota_anonima_ignora_o_Authorization_e_as_demais_exigem_token()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();

        foreach (var route in AnonymousRoutes.Append("POST /api/v1/auth/login/")) // a rota aceita a barra final
        {
            Assert.NotEqual("ERR-AUTH-002", (await SendAsync(client, route, null)).Code);
            Assert.NotEqual("ERR-AUTH-002", (await SendAsync(client, route, "vencido.ou.invalido")).Code);
        }

        foreach (var route in OwnSessionRoutes.Concat(OwnerRoutes))
        {
            Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-002"), await SendAsync(client, route, null));
        }
    }

    [Theory]
    [InlineData("GET /api/v1/rota-nova")]
    [InlineData("POST /API/V1/rota-nova")]
    [InlineData("GET /api/v1/auth/login/rota-nova")]
    public async Task Rota_desconhecida_da_api_nega_sem_token_e_da_404_com_token(string route)
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<ITokenIssuer>()
            .Issue(new AccessTokenClaims(Guid.NewGuid(), Guid.NewGuid(), PlatformRole.NONE)).AccessToken;

        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-002"), await SendAsync(client, route, null));
        Assert.Equal((HttpStatusCode.NotFound, "ERR-REQ-001"), await SendAsync(client, route, token));
        Assert.Equal((HttpStatusCode.NotFound, "ERR-REQ-001"), await SendAsync(client, "GET /fora-da-api", null));
    }

    [Fact]
    public async Task Toda_rota_autenticada_e_de_administracao_ou_do_titular()
    {
        await using var factory = CreateFactory();
        var modules = Path.Combine(FindRepoRoot(), "src", "IdentityService", "Modules");

        var unguarded = new List<string>();
        var owner = new List<string>();
        foreach (var endpoint in factory.Services.GetRequiredService<EndpointDataSource>().Endpoints)
        {
            if (endpoint.Metadata.GetMetadata<RequirePlatformAdmin>() is not null)
                continue;

            // Sem HttpMethodMetadata a rota aceita qualquer método: aparece como "*" e não casa com as listas.
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"];
            var path = (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? endpoint.DisplayName;
            var handler = endpoint.Metadata.GetMetadata<MethodInfo>()?.DeclaringType?.Name;
            var file = Directory.EnumerateFiles(modules, "*.cs", SearchOption.AllDirectories)
                .SingleOrDefault(f => Path.GetFileNameWithoutExtension(f) == handler);
            var guarded = file is not null && CallsRequireSelf.IsMatch(File.ReadAllText(file));
            (guarded ? owner : unguarded).AddRange(methods.Select(m => $"{m} {path}"));
        }

        Assert.Equal(AnonymousRoutes.Concat(OwnSessionRoutes).Order(StringComparer.Ordinal), unguarded.Order(StringComparer.Ordinal));
        Assert.Equal(OwnerRoutes, owner.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("var isSelf = await WriteGuard.RequireSelfAsync(httpContext, userId, allowPlatformAdmin: true);", true)]
    [InlineData("_ = WriteGuard.RequireSelfAsync(httpContext, userId, allowPlatformAdmin: true);", false)]
    [InlineData("var isSelf = authContext.UserId == userId;", false)]
    public void Detector_reconhece_o_guarda(string code, bool expected) =>
        Assert.Equal(expected, CallsRequireSelf.IsMatch(code));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IdentityService.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Raiz do repositório não encontrada.");
    }
}
