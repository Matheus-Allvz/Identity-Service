using System.Diagnostics;
using IdentityService.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AuthGateway.Tests;

public class GatewaySettingsTests
{
    private static readonly Dictionary<string, string?> Validas = new()
    {
        ["IDENTITY_URL"] = "http://identity:8080",
        ["REDIS_CONNECTION_STRING"] = "redis:6379,password=segredo-do-redis",
        ["PUBLIC_URL"] = "https://portal.exemplo.test/",
        ["COOKIE_DOMAIN"] = "exemplo.test",
        ["TRUSTED_PROXY"] = "172.30.0.0/24"
    };

    private static GatewaySettings Carregar(string? nome = null, string? valor = null)
    {
        var valores = new Dictionary<string, string?>(Validas);
        if (nome != null)
            valores[nome] = valor;
        return GatewaySettings.Load(new ConfigurationBuilder().AddInMemoryCollection(valores).Build());
    }

    [Fact]
    public void Configuracao_valida_e_lida()
    {
        var lida = Carregar();
        Assert.Equal("https://portal.exemplo.test", lida.PublicOrigin);
        Assert.Equal("exemplo.test", lida.CookieDomain);
        Assert.Equal("segredo-do-redis", lida.Redis.Password);
    }

    [Theory]
    [InlineData("IDENTITY_URL", null)]
    [InlineData("IDENTITY_URL", "identity:8080")]
    [InlineData("IDENTITY_URL", "http://identity/api")]
    [InlineData("REDIS_CONNECTION_STRING", null)]
    [InlineData("REDIS_CONNECTION_STRING", " ")]
    [InlineData("REDIS_CONNECTION_STRING", "password=segredo-do-redis")]
    [InlineData("REDIS_CONNECTION_STRING", "redis:6379,opcao=segredo-do-redis")]
    [InlineData("PUBLIC_URL", null)]
    [InlineData("PUBLIC_URL", "http://portal.exemplo.test")]
    [InlineData("PUBLIC_URL", "https://portal.exemplo.test/entrar")]
    [InlineData("PUBLIC_URL", "https://portal.outro.test")]
    [InlineData("COOKIE_DOMAIN", null)]
    [InlineData("COOKIE_DOMAIN", ".exemplo.test")]
    [InlineData("COOKIE_DOMAIN", "test")]
    [InlineData("COOKIE_DOMAIN", "exemplo.test; script-src *")]
    [InlineData("TRUSTED_PROXY", null)]
    [InlineData("TRUSTED_PROXY", "caddy")]
    [InlineData("TRUSTED_PROXY", "0.0.0.0/0")]
    [InlineData("TRUSTED_PROXY", "::/0")]
    public void Valor_ausente_ou_invalido_e_recusado_pelo_nome_e_sem_mostrar_o_valor(string nome, string? valor)
    {
        var erro = Assert.Throws<InvalidOperationException>(() => Carregar(nome, valor)).ToString();
        // Domínio e endereço público são conferidos um contra o outro.
        Assert.Contains(nome is "PUBLIC_URL" && valor is "https://portal.outro.test" ? "COOKIE_DOMAIN" : nome, erro);
        Assert.DoesNotContain("segredo-do-redis", erro);
    }

    [Fact]
    public async Task Sem_configuracao_o_servico_nao_sobe_e_diz_o_que_falta()
    {
        var inicio = new ProcessStartInfo("dotnet", $"\"{typeof(Program).Assembly.Location}\"") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var (nome, valor) in Validas)
            inicio.Environment[nome] = valor;
        inicio.Environment.Remove("TRUSTED_PROXY");

        using var processo = OwnedProcess.Start(inicio);
        var erro = processo.Process.StandardError.ReadToEndAsync();
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await processo.Process.WaitForExitAsync(prazo.Token);

        Assert.Equal(1, processo.Process.ExitCode);
        Assert.Contains("TRUSTED_PROXY", await erro);
        Assert.DoesNotContain("segredo-do-redis", await erro);
    }
}
