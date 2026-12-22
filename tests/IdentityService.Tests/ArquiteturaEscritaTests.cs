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
/// Teste de arquitetura da autorização (ADR-27 §2.2): toda rota de escrita (POST, PUT, PATCH, DELETE) registrada no
/// serviço está no grupo de administração, ou o handler chama <c>WriteGuard.RequireSelf</c>, ou está na lista fechada
/// das rotas que agem sem token ou só sobre a própria sessão. Rota nova fora disso quebra este teste.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class ArquiteturaEscritaTests(TestcontainersFixture fixture)
{
    // Rotas sem token: a credencial (senha, código ou refresh token) vem no corpo.
    private static readonly string[] AnonymousHandlers =
    [
        "AcceptInviteEndpoint", "ChangePasswordEndpoint", "ConfirmPasswordResetEndpoint", "LoginEndpoint",
        "RefreshEndpoint", "RequestPasswordResetEndpoint",
    ];

    // Encerra só a sessão do token apresentado: não há alvo a autorizar.
    private const string OwnSessionHandler = "LogoutEndpoint";

    private static readonly string[] WriteMethods = ["POST", "PUT", "PATCH", "DELETE"];

    private static readonly Regex CallsRequireSelf = new(@"WriteGuard\.RequireSelf\(", RegexOptions.Compiled);

    [Fact]
    public async Task Toda_rota_de_escrita_autenticada_e_de_administracao_ou_do_titular()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01")));
        });
        var modules = Path.Combine(FindRepoRoot(), "src", "IdentityService", "Modules");

        var unguarded = new List<string>();
        var owner = new List<string>();
        foreach (var endpoint in factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            if (!methods.Any(WriteMethods.Contains) || endpoint.Metadata.GetMetadata<RequirePlatformAdmin>() is not null)
                continue;

            var handler = endpoint.Metadata.GetRequiredMetadata<MethodInfo>().DeclaringType!.Name;
            var file = Directory.EnumerateFiles(modules, handler + ".cs", SearchOption.AllDirectories).SingleOrDefault();
            if (file is not null && CallsRequireSelf.IsMatch(File.ReadAllText(file)))
                owner.Add(handler);
            else
                unguarded.Add(handler);
        }

        Assert.Equal(AnonymousHandlers.Append(OwnSessionHandler).Order(StringComparer.Ordinal), unguarded.Order(StringComparer.Ordinal));
        Assert.Equal(
            ["AnonymizationRequestEndpoint", "ConfirmEmailChangeEndpoint", "RequestEmailChangeEndpoint",
             "RevokeAllSessionsEndpoint", "RevokeSessionEndpoint", "UpdateUserEndpoint"],
            owner.Order(StringComparer.Ordinal));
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
