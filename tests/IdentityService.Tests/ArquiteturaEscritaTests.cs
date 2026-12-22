using System.Reflection;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Auth;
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
/// no grupo de administração, ou o handler chama <c>WriteGuard.RequireSelf</c>, ou está na lista fechada das anônimas e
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
        // A credencial (senha, código ou refresh token) vem no corpo.
        "POST /api/v1/auth/change-password", "POST /api/v1/auth/invite/accept", "POST /api/v1/auth/login",
        "POST /api/v1/auth/password-reset/confirm", "POST /api/v1/auth/password-reset/request", "POST /api/v1/auth/refresh",
    ];

    // Exigem token e agem só sobre ele ou sobre a sessão dele: não há alvo a autorizar.
    private static readonly string[] OwnSessionRoutes = ["GET /api/v1/auth/me", "POST /api/v1/auth/logout"];

    private static readonly string[] OwnerRoutes =
    [
        "DELETE /api/v1/users/{user_id}/sessions", "DELETE /api/v1/users/{user_id}/sessions/{session_id}",
        "GET /api/v1/users/{user_id}/data-export", "GET /api/v1/users/{user_id}/sessions",
        "PATCH /api/v1/users/{user_id}", "POST /api/v1/users/{user_id}/anonymization-request",
        "POST /api/v1/users/{user_id}/email-change", "POST /api/v1/users/{user_id}/email-change/confirm",
    ];

    private static readonly Regex CallsRequireSelf = new(@"WriteGuard\.RequireSelf\(", RegexOptions.Compiled);

    [Fact]
    public async Task Toda_rota_autenticada_e_de_administracao_ou_do_titular()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.UseSetting("METRICS_ENABLED", "true"); // sem isso a rota /metrics não existe
            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01")));
        });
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
    [InlineData("var isSelf = WriteGuard.RequireSelf(authContext, userId, allowPlatformAdmin: true);", true)]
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
