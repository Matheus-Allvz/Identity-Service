using System.Net;
using IdentityService.Tests.Fixtures;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>De onde sai o IP que o Identity conta (ADR-27 §2.7), e o limite de envios por origem.</summary>
[Collection("SharedContainers")]
public class OrigemTests(TestcontainersFixture fixture) : GatewayTests(fixture)
{
    [Theory]
    [InlineData("198.51.100.20", "198.51.100.20")]
    [InlineData("::ffff:198.51.100.20", "198.51.100.20")]
    [InlineData("2001:db8:1::7", "2001:db8:1::7")]
    public async Task Identity_recebe_um_ip_so_e_o_forjado_pelo_cliente_e_ignorado(string real, string enviado)
    {
        var navegador = Abrir(real);
        await navegador.EntrarAsync(Email, Senha, null,
            ("X-Forwarded-For", "192.0.2.66"), ("CF-Connecting-IP", "192.0.2.77"), ("Forwarded", "for=192.0.2.88"));
        await navegador.SairAsync();

        Assert.Equal(["/api/v1/auth/login", "/api/v1/auth/me/projects", "/api/v1/auth/logout"], Ponte.Pedidos.Select(p => p.Rota));
        Assert.All(Ponte.Pedidos, p => Assert.Equal([enviado], p.ForwardedFor));
    }

    [Theory]
    [InlineData("")]
    [InlineData("desconhecido")]
    [InlineData("198.51.100.20:443")]
    [InlineData("[2001:db8::1]:443")]
    [InlineData("198.51.100.20, 192.0.2.1")]
    [InlineData("3325256724")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("fe80::1%3")]
    public async Task Sem_ip_valido_o_pedido_e_recusado(string ip)
    {
        var navegador = Abrir(ip);
        var extras = new[] { ("X-Forwarded-For", "192.0.2.66"), ("CF-Connecting-IP", "192.0.2.77") };
        Assert.Equal(400, (await navegador.GetAsync("/entrar", extras)).Status);
        Assert.Equal(400, (await navegador.PostAsync("/entrar", [], cabecalhos: extras)).Status);
        Assert.Equal(200, (await navegador.GetAsync("/health")).Status);
        Assert.Empty(Ponte.Pedidos);
    }

    [Fact]
    public async Task Dois_cabecalhos_de_ip_sao_recusados() =>
        Assert.Equal(400, (await Abrir().GetAsync("/entrar", ("X-Real-IP", "192.0.2.1"))).Status);

    [Fact]
    public async Task Conexao_de_fora_da_rede_do_proxy_e_recusada()
    {
        await using var gateway = SubirGateway(trustedProxy: "172.30.0.0/24");
        var navegador = Abrir(gateway: gateway);
        Assert.Equal(400, (await navegador.GetAsync("/entrar")).Status);
        Assert.Equal(200, (await navegador.GetAsync("/health")).Status);
    }

    /// <summary>
    /// Sem isto, um TRUSTED_PROXY errado ou o Caddy sem o X-Real-IP davam 400 em tudo, sem uma linha no log. Uma por motivo e por
    /// minuto: quem manda milhares de pedidos não enche o disco.
    /// </summary>
    [Fact]
    public async Task Recusa_antes_das_telas_vai_ao_log_uma_vez_por_motivo_e_por_minuto_sem_o_ip()
    {
        await using var fechado = SubirGateway(trustedProxy: "172.30.0.0/24");
        Logs.Linhas.Clear();
        string[] Recusas() => Logs.Linhas.Where(l => l.StartsWith("Warning: Pedido recusado")).ToArray();
        async Task RecusarAsync()
        {
            Assert.Equal(400, (await Abrir("nao-e-ip").GetAsync("/entrar")).Status);
            Assert.Equal(403, (await Abrir().PostAsync("/entrar", [], origin: "https://outro.exemplo.test")).Status);
            Assert.Equal(400, (await Abrir(gateway: fechado).GetAsync("/entrar")).Status);
        }

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => RecusarAsync()));
        var linhas = Recusas();
        Assert.Equal(3, linhas.Length);
        Assert.Single(linhas, l => l.Contains("400") && l.Contains("X-Real-IP"));
        Assert.Single(linhas, l => l.Contains("403") && l.Contains("Origin"));
        Assert.Single(linhas, l => l.Contains("400") && l.Contains("TRUSTED_PROXY"));
        Assert.All(linhas, l =>
        {
            foreach (var valor in new[] { "nao-e-ip", "198.51.100", "127.0.0.1", "outro.exemplo.test" })
                Assert.DoesNotContain(valor, l);
        });

        Relogio.Advance(TimeSpan.FromSeconds(59));
        await RecusarAsync();
        Assert.Equal(3, Recusas().Length);
        Relogio.Advance(TimeSpan.FromSeconds(1));
        await RecusarAsync();
        Assert.Equal(6, Recusas().Length);
    }

    [Fact]
    public async Task Rede_do_proxy_em_ipv4_vale_quando_a_escuta_e_em_ipv6()
    {
        // A conexão chega como ::ffff:127.0.0.1.
        await using var gateway = SubirGateway(escuta: IPAddress.IPv6Any);
        Assert.Equal(200, (await Abrir(gateway: gateway).GetAsync("/entrar")).Status);
    }

    [Fact]
    public async Task Cliente_bloqueado_nao_barra_outro()
    {
        // O atacante tenta passar pelo dono nos cabeçalhos que o gateway ignora.
        var forjado = ("X-Forwarded-For", "198.51.100.20");
        for (var i = 0; i < 5; i++)
            Assert.Equal(401, (await Abrir("203.0.113.7").EntrarAsync(Email, SenhaErrada, null, forjado)).Status);
        Assert.Equal(401, (await Abrir("203.0.113.7").EntrarAsync(Email, Senha, null, forjado)).Status);

        Assert.Equal(302, (await Abrir("198.51.100.20").EntrarAsync(Email, Senha)).Status);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7", "203.0.113.8")]
    [InlineData("2001:db8:1::7", "2001:db8:1:ffff::9", "2001:db8:2::7")]
    public async Task Limite_de_20_envios_por_minuto_vale_por_origem(string ip, string mesmaOrigem, string outraOrigem)
    {
        // Envio sem formulário válido também conta, e não chega ao Identity.
        for (var i = 0; i < 20; i++)
            Assert.Equal(400, (await Abrir(ip).PostAsync("/entrar", [])).Status);

        // Outra grafia da rota não escapa.
        foreach (var rota in new[] { "/entrar", "/Entrar/", "/entrar?voltar=x" })
        {
            var tela = await Abrir(mesmaOrigem).PostAsync(rota, []);
            Assert.Equal(429, tela.Status);
            Assert.Contains("Muitas tentativas", tela.Html);
        }

        Assert.Equal(200, (await Abrir(ip).GetAsync("/entrar")).Status);
        Assert.Equal(400, (await Abrir(outraOrigem).PostAsync("/entrar", [])).Status);
    }

    [Fact]
    public async Task Limite_de_300_envios_por_minuto_no_total_nao_conta_o_que_a_origem_ja_teve_recusado()
    {
        // Uma origem insistente gasta 20 do total, não os 300.
        for (var i = 0; i < 320; i++)
            await Abrir("203.0.113.7").PostAsync("/entrar", []);
        for (var i = 0; i < 280; i++)
            Assert.Equal(400, (await Abrir($"198.51.100.{1 + i / 20}").PostAsync("/entrar", [])).Status);
        Assert.Equal(429, (await Abrir("192.0.2.200").PostAsync("/entrar", [])).Status);
    }
}
