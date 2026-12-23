using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Testcontainers.Redis;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>A rota que o Caddy chama antes de cada acesso (ADR-27 §2.7). O relógio é do teste: nenhum prazo é esperado de verdade.</summary>
[Collection("SharedContainers")]
public class VerificarTests(TestcontainersFixture fixture) : GatewayTests(fixture)
{
    private const string Html = "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8";
    private const string Projetos = "/me/projects";
    private const string Refresh = "/refresh";
    private static readonly string[] Identidade = ["X-Auth-Email", "X-Auth-User", "X-Auth-UserId", "X-Auth-Role"];

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await CriarProjetoAsync("planner", "Planner", Planner);
    }

    /// <summary>O pedido como o forward_auth do Caddy o monta: sempre GET, com o original nos X-Forwarded-*.</summary>
    private static Task<Pagina> VerificarAsync(Navegador navegador, string consulta = "projeto=planner", string metodo = "GET", string? aceita = Html,
        string uri = "/", string host = "planner.exemplo.test", CancellationToken ct = default, params (string, string)[] extras)
    {
        var pedido = new HttpRequestMessage(HttpMethod.Get, "/verificar?" + consulta);
        pedido.Headers.Host = host;
        var cabecalhos = new List<(string, string)> { ("X-Forwarded-Method", metodo), ("X-Forwarded-Host", host), ("X-Forwarded-Uri", uri) };
        if (aceita != null)
            cabecalhos.Add(("Accept", aceita));
        return navegador.EnviarAsync(pedido, [.. cabecalhos, .. extras], ct);
    }

    private async Task<Navegador> EntrarAsync()
    {
        var navegador = Abrir();
        Assert.Equal(302, (await navegador.EntrarAsync(Email, Senha)).Status);
        Ponte.Pedidos.Clear();
        return navegador;
    }

    private async Task AlterarAsync(Func<IdentityDbContext, Task<int>> mudanca)
    {
        await using var db = Fixture.CreateDbContext();
        Assert.Equal(1, await mudanca(db));
    }

    private Task RemoverAcessoAsync() => AlterarAsync(db => db.ProjectAccesses.Where(a => a.UserId == UserId).ExecuteDeleteAsync());

    private static async Task EsperarAsync(Func<Task<bool>> condicao, string falha)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await condicao())
                return;
            await Task.Delay(20);
        }

        Assert.Fail(falha);
    }

    /// <summary>Segura a resposta do Identity nesta rota até o teste soltar.</summary>
    private (Task Chegou, TaskCompletionSource Soltar) Segurar(string rota)
    {
        var (chegou, soltar) = (new TaskCompletionSource(), new TaskCompletionSource());
        Ponte.Depois = r =>
        {
            if (!r.EndsWith(rota))
                return Task.CompletedTask;
            chegou.TrySetResult();
            return soltar.Task;
        };
        return (chegou.Task.WaitAsync(TimeSpan.FromSeconds(10)), soltar);
    }

    private static void SemIdentidade(Pagina pagina)
    {
        foreach (var nome in Identidade)
            Assert.False(pagina.Resposta.Headers.Contains(nome), nome);
        Assert.Contains("no-store", pagina.Cabecalho("Cache-Control"));
    }

    private static void MandaEntrar(Pagina pagina, string endereco = Planner + "/")
    {
        Assert.Equal((302, $"{Publico}/entrar?voltar={Uri.EscapeDataString(endereco)}"), (pagina.Status, pagina.Destino));
        SemIdentidade(pagina);
    }

    // ---- quem passa e quem não passa ----

    [Theory]
    [InlineData("nao liberado")]
    [InlineData("suspenso")]
    public async Task AC_003_2_projeto_fechado_da_403_e_a_tela_sem_acesso_com_a_volta_ao_portal(string caso)
    {
        await CriarProjetoAsync("fechado", "Fechado", "https://fechado.exemplo.test", liberado: caso == "suspenso", ativo: caso != "suspenso");
        var navegador = await EntrarAsync();
        var tela = await VerificarAsync(navegador, "projeto=fechado", host: "fechado.exemplo.test");
        Assert.Equal(403, tela.Status);
        SemIdentidade(tela);
        Assert.Contains("<h1>Sem acesso</h1>", tela.Html);
        Assert.Contains($"href=\"{Publico}/\"", tela.Html);

        // A tela sai no domínio do projeto: nada nela pode apontar para ele.
        var enderecos = Regex.Matches(tela.Html, "(?:href|src|action)=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(3, enderecos.Count);
        Assert.All(enderecos, e => Assert.StartsWith(Publico + "/", e));
        var csp = tela.Cabecalho("Content-Security-Policy");
        Assert.StartsWith($"default-src 'none'; style-src {Publico}; img-src {Publico}; ", csp);
        Assert.DoesNotContain("'self'", csp);

        // Os arquivos existem no endereço apontado.
        foreach (var arquivo in enderecos.Where(e => e.Contains('.', StringComparison.Ordinal) && e.Contains("?v=")))
            Assert.Equal(200, (await navegador.GetAsync(arquivo[Publico.Length..])).Status);
        Assert.Equal(2, enderecos.Count(e => e.Contains("?v=")));

        var texto = await VerificarAsync(navegador, "projeto=fechado", aceita: "application/json");
        Assert.Equal(403, texto.Status);
        Assert.Equal("text/plain", texto.Resposta.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("<", texto.Html);
        Assert.InRange(texto.Html.Length, 5, 200);

        // Barrar um projeto não derruba a sessão.
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/semana?a=1&b=2")]
    [InlineData("/busca?q=%C3%A7+x%20y&url=https%3A%2F%2Fmal.example%2F%3Fz%3D1&voltar=/x")]
    public async Task AC_003_3_navegador_sem_sessao_vai_ao_login_e_volta_ao_endereco_completo(string uri)
    {
        var navegador = Abrir();
        var barrado = await VerificarAsync(navegador, uri: uri);
        MandaEntrar(barrado, Planner + uri);

        var url = barrado.Destino![Publico.Length..];
        var login = await navegador.PostAsync(url, Navegador.Campos(await navegador.GetAsync(url), Email, Senha));
        Assert.Equal((302, Planner + uri), (login.Status, login.Destino));
        Assert.Equal(200, (await VerificarAsync(navegador, uri: uri)).Status);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2000, false)]
    public async Task Endereco_longo_demais_para_o_login_vai_sem_voltar(int excesso, bool inteiro)
    {
        // A linha do envio do formulário, que é a mais longa, tem de caber nos 8 KB do gateway, com folga para as outras telas.
        var fixo = $"POST /entrar?voltar={Uri.EscapeDataString(Planner + "/")} HTTP/1.1\r\n".Length + 32;
        var uri = "/" + new string('a', 8192 - fixo + excesso);
        var navegador = Abrir();
        var barrado = await VerificarAsync(navegador, uri: uri);
        Assert.Equal((302, Publico + "/entrar" + (inteiro ? "?voltar=" + Uri.EscapeDataString(Planner + uri) : "")), (barrado.Status, barrado.Destino));

        var url = barrado.Destino![Publico.Length..];
        var login = await navegador.PostAsync(url, Navegador.Campos(await navegador.GetAsync(url), Email, Senha));
        Assert.Equal((302, inteiro ? Planner + uri : "/"), (login.Status, login.Destino));

        // A tela mais longa e o aviso mais longo do caminho também cabem.
        var volta = url["/entrar".Length..];
        foreach (var rota in new[] { "/entrar/configurar" + volta, "/entrar?aviso=codigos-esgotados" + volta.Replace('?', '&') })
            Assert.NotEqual(414, (await Abrir().PostAsync(rota, [])).Status);
    }

    [Fact]
    public async Task Projeto_fora_do_dominio_do_cookie_nao_entra_em_circulo()
    {
        // O cookie nunca chega lá: o /verificar mandaria ao login, e o login de volta ao projeto, sem fim.
        const string fora = "https://projeto.fora.test";
        await CriarProjetoAsync("fora", "Projeto de fora", fora);
        await CriarProjetoAsync("parecido", "Parecido", "https://malexemplo.test");
        var navegador = await EntrarAsync();
        var barrado = await VerificarAsync(Abrir(), "projeto=fora", host: "projeto.fora.test");
        MandaEntrar(barrado, fora + "/");
        Assert.Equal("/?aviso=endereco", (await navegador.GetAsync(barrado.Destino![Publico.Length..])).Destino);
        Assert.Equal("/?aviso=endereco", (await navegador.GetAsync("/entrar?voltar=" + Uri.EscapeDataString("https://malexemplo.test/"))).Destino);
        // Nem o portal leva até lá: quem administra o log vê por quê.
        var portal = await navegador.GetAsync("/");
        Assert.DoesNotContain("fora.test", portal.Html);
        Assert.DoesNotContain("malexemplo.test", portal.Html);
        Assert.Contains(Logs.Linhas, l => l.StartsWith("Warning: Projeto fora fora da lista"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*/*")]
    [InlineData("application/json")]
    [InlineData("text/html;q=0, application/json")]
    public async Task AC_003_3_chamada_que_nao_aceita_html_recebe_401(string? aceita)
    {
        var resposta = await VerificarAsync(Abrir(), aceita: aceita);
        Assert.Equal((401, null), (resposta.Status, resposta.Destino));
        Assert.Equal("text/plain", resposta.Resposta.Content.Headers.ContentType?.MediaType);
        SemIdentidade(resposta);
    }

    [Theory]
    [InlineData("GET", true)] // WebSocket, mesmo dizendo que aceita HTML
    [InlineData("HEAD", false)]
    [InlineData("PUT", false)]
    [InlineData("CONNECT", false)]
    [InlineData("get", false)]
    public async Task AC_003_3_so_navegacao_e_redirecionada(string metodo, bool webSocket)
    {
        (string, string)[] extras = webSocket ? [("Connection", "Upgrade"), ("Upgrade", "websocket"), ("Sec-WebSocket-Version", "13")] : [];
        Assert.Equal(401, (await VerificarAsync(Abrir(), metodo: metodo, extras: extras)).Status);
    }

    [Theory]
    [InlineData("X-Forwarded-Method", false)]
    [InlineData("X-Forwarded-Host", false)]
    [InlineData("X-Forwarded-Uri", false)]
    [InlineData("X-Forwarded-Method", true)]
    [InlineData("X-Forwarded-Host", true)]
    public async Task Pedido_original_incompleto_ou_repetido_nao_e_navegacao(string cabecalho, bool repetido)
    {
        var pedido = new HttpRequestMessage(HttpMethod.Get, "/verificar?projeto=planner");
        var cabecalhos = new List<(string Nome, string Valor)>
        {
            ("Accept", Html), ("X-Forwarded-Method", "GET"), ("X-Forwarded-Host", "planner.exemplo.test"), ("X-Forwarded-Uri", "/")
        };
        if (repetido) // o HttpClient junta os dois em um valor só, com vírgula
            cabecalhos.Add(cabecalhos.Single(c => c.Nome == cabecalho));
        else
            cabecalhos.RemoveAll(c => c.Nome == cabecalho);
        Assert.Equal(401, (await Abrir().EnviarAsync(pedido, [.. cabecalhos])).Status);
    }

    [Fact]
    public async Task Post_sem_sessao_recebe_401()
    {
        // O navegador que enviou um formulário aceita HTML: redirecionar descartaria os dados em silêncio.
        var resposta = await VerificarAsync(Abrir(), metodo: "POST");
        Assert.Equal((401, null), (resposta.Status, resposta.Destino));
        Assert.Contains("Sua sessão terminou", WebUtility.HtmlDecode(resposta.Html));
        Assert.Contains($"href=\"{Publico}/\"", resposta.Html);
        SemIdentidade(resposta);
    }

    [Fact]
    public async Task AC_003_4_dois_projetos_em_abas_diferentes_mantem_a_sessao()
    {
        await CriarProjetoAsync("grafana", "Grafana", "https://grafana.exemplo.test");
        var navegador = await EntrarAsync();
        for (var i = 0; i < 3; i++)
        {
            Relogio.Advance(TimeSpan.FromMinutes(20));
            var abas = await Task.WhenAll(VerificarAsync(navegador), VerificarAsync(navegador, "projeto=grafana", host: "grafana.exemplo.test"));
            Assert.All(abas, a => Assert.Equal(200, a.Status));
        }

        Assert.Equal(1, await SessoesNoIdentityAsync());
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
    }

    [Fact]
    public async Task AC_003_5_varias_requisicoes_na_renovacao_nao_causam_logout()
    {
        var navegador = await EntrarAsync();
        for (var i = 1; i <= 4; i++)
        {
            // Além dos 30 s em que o Identity tolera o mesmo refresh token: usar o antigo derrubaria a sessão.
            Relogio.Advance(TimeSpan.FromSeconds(14 * 60 + 1));
            var respostas = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => VerificarAsync(navegador)));
            Assert.All(respostas, r => Assert.Equal(200, r.Status));
            Assert.Equal((i, i), (Ponte.Chamadas(Refresh), Ponte.Chamadas(Projetos)));
        }
    }

    [Fact]
    public async Task AC_003_6_identidade_vem_do_gateway_e_o_forjado_pelo_cliente_e_ignorado()
    {
        (string, string)[] forjados =
        [
            ("X-Auth-Email", "outro@example.test"), ("X-Auth-User", "Outro"), ("X-Auth-UserId", Guid.NewGuid().ToString()), ("X-Auth-Role", "ADMIN"),
            ("X-Original-Method", "POST"), ("X-Forwarded-For", "192.0.2.66"), ("CF-Connecting-IP", "192.0.2.77")
        ];
        MandaEntrar(await VerificarAsync(Abrir(), extras: forjados));

        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(1));
        var resposta = await VerificarAsync(navegador, extras: forjados);
        Assert.Equal(200, resposta.Status);
        Assert.Equal([Email, "Pessoa Teste", UserId.ToString(), "USER"], Identidade.Select(resposta.Cabecalho));
        Assert.Equal("", resposta.Html);
        Assert.Contains("no-store", resposta.Cabecalho("Cache-Control"));
        Assert.All(Ponte.Pedidos, p => Assert.Equal(["198.51.100.20"], p.ForwardedFor));
    }

    [Fact]
    public async Task Endereco_original_forjado_nao_leva_a_outro_site_depois_do_login()
    {
        var navegador = Abrir();
        var barrado = await VerificarAsync(navegador, extras: [], uri: "/x", host: "mal.example");
        Assert.StartsWith(Publico + "/entrar?voltar=", barrado.Destino);
        var url = barrado.Destino![Publico.Length..];
        Assert.Equal("/?aviso=endereco", (await navegador.PostAsync(url, Navegador.Campos(await navegador.GetAsync(url), Email, Senha))).Destino);

        // Sem a barra, o texto mudaria o host.
        Assert.Equal(401, (await VerificarAsync(Abrir(), uri: "@mal.example/")).Status);
        Assert.Equal(401, (await VerificarAsync(Abrir(), uri: ".mal.example/")).Status);
    }

    [Fact]
    public async Task Conexao_de_fora_da_rede_do_proxy_nao_e_verificada()
    {
        await using var gateway = SubirGateway(trustedProxy: "172.30.0.0/24");
        var resposta = await VerificarAsync((await EntrarAsync()).Trocar(Cliente(gateway)));
        Assert.Equal(400, resposta.Status);
        SemIdentidade(resposta);
    }

    // ---- pedido que vem de outro subdomínio ----

    private const string Forca = "https://forca.exemplo.test";

    /// <summary>O que o navegador e o Caddy mandam num WebSocket.</summary>
    private static readonly (string, string)[] WebSocket = [("Connection", "Upgrade"), ("Upgrade", "websocket"), ("Sec-WebSocket-Version", "13")];

    /// <summary>De onde o pedido partiu. Nulo: o cabeçalho não vem.</summary>
    private static (string, string)[] De(string? origin, string? site) =>
        [.. origin == null ? Array.Empty<(string, string)>() : [("Origin", origin)], .. site == null ? Array.Empty<(string, string)>() : [("Sec-Fetch-Site", site)]];

    [Theory]
    // O próprio projeto: formulário, fetch e, com Referrer-Policy no-referrer, o formulário que manda null.
    [InlineData(Planner, "same-origin", true)]
    [InlineData(Planner, null, true)]
    [InlineData("null", "same-origin", true)]
    [InlineData("null", "none", true)]
    [InlineData(null, "same-origin", true)]
    [InlineData(null, "none", true)]
    // Não é navegador: monitor, curl, integração.
    [InlineData(null, null, true)]
    // Outro subdomínio, outro site e quem esconde de onde veio.
    [InlineData(Forca, "same-site", false)]
    [InlineData(Forca, null, false)]
    [InlineData(Forca, "same-origin", false)] // o Origin decide sozinho
    [InlineData("https://mal.example", "cross-site", false)]
    [InlineData("null", "same-site", false)]
    [InlineData("null", "cross-site", false)]
    [InlineData("null", null, false)]
    [InlineData(null, "same-site", false)]
    [InlineData(null, "cross-site", false)]
    [InlineData(null, "inventado", false)]
    [InlineData(null, "", false)]
    // Quase o mesmo endereço.
    [InlineData("http://planner.exemplo.test", "same-site", false)]
    [InlineData(Planner + ":8443", "same-site", false)]
    [InlineData(Planner + ".mal.example", "cross-site", false)]
    [InlineData("https://xplanner.exemplo.test", "same-site", false)]
    [InlineData(Planner + "/", null, false)]
    [InlineData(Planner + ", " + Forca, null, false)]
    [InlineData("", null, false)]
    public async Task Envio_e_websocket_de_outro_lugar_sao_recusados_e_a_leitura_segue(string? origin, string? site, bool aceito)
    {
        var navegador = await EntrarAsync();
        foreach (var metodo in new[] { "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "CONNECT", "get" })
            await ConferirAsync(aceito, metodo, De(origin, site));
        await ConferirAsync(aceito, "GET", [.. WebSocket, .. De(origin, site)]);
        await ConferirAsync(aceito, "GET", [("Connection", "Upgrade"), ("Upgrade", "h2c"), .. De(origin, site)]);
        foreach (var metodo in new[] { "GET", "HEAD" })
            await ConferirAsync(true, metodo, De(origin, site));

        async Task ConferirAsync(bool passa, string metodo, (string, string)[] extras)
        {
            var resposta = await VerificarAsync(navegador, metodo: metodo, extras: extras);
            Assert.True(passa == (resposta.Status == 200), $"{metodo}: {resposta.Status}");
            if (passa)
                return;
            Assert.Equal(403, resposta.Status);
            SemIdentidade(resposta);
        }
    }

    [Theory]
    [InlineData("planner.exemplo.test:8443", "https://planner.exemplo.test:8443", true)]
    [InlineData("planner.exemplo.test:8443", Planner, false)]
    [InlineData("planner.exemplo.test:443", Planner, true)]
    [InlineData("PLANNER.Exemplo.test", Planner, true)]
    [InlineData("planner.exemplo.test", "https://PLANNER.exemplo.TEST", true)]
    [InlineData("forca.exemplo.test", Planner, false)]
    public async Task Origem_e_comparada_com_o_endereco_aberto_com_porta_e_sem_diferenca_de_maiusculas(string host, string origin, bool aceito) =>
        Assert.Equal(aceito ? 200 : 403, (await VerificarAsync(await EntrarAsync(), metodo: "POST", host: host, extras: De(origin, null))).Status);

    /// <summary>Em linhas separadas, como o Caddy repassa: o HttpClient juntaria as duas.</summary>
    [Theory]
    [InlineData("X-Forwarded-Method: POST", "Origin: " + Planner, 200)]
    [InlineData("X-Forwarded-Method: POST", "Origin: " + Planner + "\r\nOrigin: " + Forca, 403)]
    [InlineData("X-Forwarded-Method: POST", "Origin: " + Planner + "\r\nOrigin: " + Planner, 403)]
    [InlineData("X-Forwarded-Method: POST", "Sec-Fetch-Site: same-origin\r\nSec-Fetch-Site: same-site", 403)]
    [InlineData("X-Forwarded-Method: POST", "Origin: " + Planner + "\r\nX-Forwarded-Host: forca.exemplo.test", 403)]
    [InlineData("X-Forwarded-Method: GET", "Origin: " + Forca, 200)]
    [InlineData("X-Forwarded-Method: GET\r\nX-Forwarded-Method: POST", "Origin: " + Forca, 403)]
    [InlineData("X-Outro: 1", "Origin: " + Forca, 403)] // sem o método, vale o pior
    public async Task Cabecalho_repetido_ou_ausente_nao_passa_por_seguro(string metodo, string origem, int status)
    {
        var navegador = await EntrarAsync();
        var endereco = Cliente(Gateway).BaseAddress!;
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(endereco.Host, endereco.Port);
        await tcp.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(
            $"GET /verificar?projeto=planner HTTP/1.1\r\nHost: planner.exemplo.test\r\nX-Forwarded-Host: planner.exemplo.test\r\nX-Real-IP: 198.51.100.20\r\n"
            + $"{metodo}\r\n{origem}\r\nCookie: {Navegador.Sessao}={navegador.Cookies[Navegador.Sessao]}\r\nConnection: close\r\n\r\n"));
        using var leitor = new StreamReader(tcp.GetStream());
        Assert.StartsWith($"HTTP/1.1 {status} ", await leitor.ReadLineAsync());
    }

    [Fact]
    public async Task Pedido_de_outro_lugar_tem_texto_proprio_e_vai_ao_log_sem_dado_pessoal()
    {
        var navegador = await EntrarAsync();
        var tela = await VerificarAsync(navegador, metodo: "POST", extras: De(Forca, "same-site"));
        Assert.Contains("<h1>Envio recusado</h1>", tela.Html);
        Assert.Contains("não partiu de uma página deste projeto", tela.Texto);
        Assert.DoesNotContain("Sua conta não tem acesso", tela.Texto);
        Assert.Contains($"href=\"{Publico}/\"", tela.Html);
        var texto = await VerificarAsync(navegador, metodo: "POST", aceita: "*/*", extras: De(null, "same-site"));
        Assert.Equal("O pedido não partiu de uma página deste projeto.", texto.Html);

        List<string> Avisos() => Logs.Linhas.Where(l => l.StartsWith("Warning: Pedido ao projeto")).ToList();
        var avisos = Avisos();
        Assert.Equal(2, avisos.Count);
        Assert.All(avisos, l => Assert.Contains("\"planner\"", l));
        Assert.Contains("Origin de outro endereço", avisos[0]);
        Assert.Contains("Sec-Fetch-Site", avisos[1]);

        // Uma página em laço não enche o log: uma linha por projeto, por motivo e por minuto. O WebSocket conta igual.
        Relogio.Advance(TimeSpan.FromSeconds(59));
        for (var i = 0; i < 5; i++)
            Assert.Equal(403, (await VerificarAsync(navegador, extras: [.. WebSocket, .. De("null", null)])).Status);
        Assert.Equal(2, Avisos().Count);
        Relogio.Advance(TimeSpan.FromSeconds(1));
        await VerificarAsync(navegador, extras: [.. WebSocket, .. De("null", null)]);
        Assert.Equal(3, Avisos().Count);
        avisos = Avisos();
        foreach (var dado in new[] { UserId.ToString(), Email, "198.51.100.20", "forca" })
            Assert.All(avisos, l => Assert.DoesNotContain(dado, l));

        // Quem não tem sessão, ou não tem o projeto, recebe a resposta de sempre.
        Assert.Equal(401, (await VerificarAsync(Abrir(), metodo: "POST", extras: De(Forca, "same-site"))).Status);
        Assert.Contains("Sua conta não tem acesso", (await VerificarAsync(navegador, "projeto=outro", metodo: "POST", extras: De(Forca, "same-site"))).Texto);
    }

    [Theory]
    [InlineData("projeto=inventado", "inventado")]
    [InlineData("projeto=PLANNER", "PLANNER")]
    [InlineData("", "")]
    [InlineData("projeto=", "")]
    [InlineData("projeto=planner&projeto=planner", "planner,planner")]
    [InlineData("projeto=a%0D%0AWarning:%20falso%E2%80%A8%1B[31m", "a??Warning: falso??[31m")]
    public async Task Slug_desconhecido_da_403_e_registra_aviso(string consulta, string registrado)
    {
        var navegador = await EntrarAsync();
        Assert.Equal(403, (await VerificarAsync(navegador, consulta)).Status);
        var aviso = Assert.Single(Logs.Linhas, l => l.StartsWith("Warning") && l.Contains(UserId.ToString()));
        Assert.Contains($"\"{registrado}\"", aviso);
        Assert.DoesNotContain(aviso, c => char.IsControl(c) || c == '\u2028');
    }

    [Fact]
    public async Task Slug_enorme_e_cortado_no_log()
    {
        var navegador = await EntrarAsync();
        Assert.Equal(403, (await VerificarAsync(navegador, "projeto=" + new string('a', 5000))).Status);
        Assert.InRange(Assert.Single(Logs.Linhas, l => l.StartsWith("Warning") && l.Contains(UserId.ToString())).Length, 1, 250);
    }

    [Fact]
    public async Task Nome_com_acento_e_quebra_de_linha_nao_quebra_cabecalho()
    {
        const string nome = "José 100% + Cia\r\nX-Auth-Role: ADMIN 日本 😀";
        const string email = "josé+100%@example.test";
        var navegador = await EntrarAsync();
        await AlterarAsync(db => db.UserAccounts.Where(u => u.Id == UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.Name, nome).SetProperty(u => u.Email, email)));
        Relogio.Advance(TimeSpan.FromMinutes(1));

        var resposta = await VerificarAsync(navegador);
        Assert.Equal(200, resposta.Status);
        Assert.Equal("Jos%C3%A9 100%25 + Cia%0D%0AX-Auth-Role: ADMIN %E6%97%A5%E6%9C%AC %F0%9F%98%80", resposta.Cabecalho("X-Auth-User"));
        Assert.Equal("jos%C3%A9+100%25@example.test", resposta.Cabecalho("X-Auth-Email"));
        Assert.Equal(nome, Uri.UnescapeDataString(resposta.Cabecalho("X-Auth-User")));
        Assert.Equal("USER", resposta.Cabecalho("X-Auth-Role"));
    }

    [Theory]
    [InlineData("portal.exemplo.test")]
    [InlineData("PORTAL.Exemplo.TEST")]
    [InlineData("portal.exemplo.test:443")]
    [InlineData("portal.exemplo.test.")]
    [InlineData("Portal.exemplo.test.:8443")]
    public async Task No_endereco_publico_a_rota_nao_existe(string host)
    {
        var navegador = await EntrarAsync();
        foreach (var visitante in new[] { navegador, Abrir() })
        {
            foreach (var consulta in new[] { "projeto=planner", "projeto=inventado" })
            {
                var resposta = await VerificarAsync(visitante, consulta, host: host);
                Assert.Equal(404, resposta.Status);
                SemIdentidade(resposta);
            }
        }

        var post = new HttpRequestMessage(HttpMethod.Post, "/Verificar/?projeto=planner");
        post.Headers.Host = host;
        Assert.Equal(404, (await navegador.EnviarAsync(post, [("Origin", Publico)])).Status);
        Assert.DoesNotContain(Logs.Linhas, l => l.StartsWith("Warning") && l.Contains("inventado"));
    }

    [Fact]
    public async Task Cookie_repetido_vale_a_sessao_verdadeira_e_nao_a_plantada()
    {
        await CriarContaAsync(Guid.NewGuid(), "atacante@example.test", u => u.Name = "Atacante");
        var atacante = Abrir();
        await atacante.EntrarAsync("atacante@example.test", Senha);
        var navegador = await EntrarAsync();
        var cookies = $"{Navegador.Sessao}={atacante.Cookies[Navegador.Sessao]}; {Navegador.Sessao}={navegador.Cookies[Navegador.Sessao]}";
        var resposta = await VerificarAsync(Abrir(), extras: ("Cookie", cookies));
        Assert.Equal((200, "Pessoa Teste"), (resposta.Status, resposta.Cabecalho("X-Auth-User")));
    }

    // ---- a conferência ----

    [Theory]
    [InlineData("acesso removido", 1, 403)]
    [InlineData("projeto suspenso", 1, 403)]
    [InlineData("conta suspensa", 1, 302)]
    [InlineData("sessao revogada", 1, 302)]
    [InlineData("acesso removido", 20, 403)]
    [InlineData("conta suspensa", 20, 302)] // com o token de acesso vencido, quem recusa é o refresh
    [InlineData("sessao revogada", 20, 302)]
    public async Task AC_004_1_corte_vale_apos_60s(string corte, int minutos, int esperado)
    {
        var navegador = await EntrarAsync();
        await (corte switch
        {
            "acesso removido" => RemoverAcessoAsync(),
            "projeto suspenso" => AlterarAsync(db => db.Projects.ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.SUSPENDED))),
            "conta suspensa" => AlterarAsync(db => db.UserAccounts.ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.SUSPENDED))),
            _ => AlterarAsync(db => db.RefreshTokens.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, RefreshTokenStatus.REVOKED).SetProperty(r => r.RevokedAt, Relogio.GetUtcNow())))
        });
        if (minutos == 1)
        {
            Relogio.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(200, (await VerificarAsync(navegador)).Status);
            Assert.Empty(Ponte.Pedidos);
            Relogio.Advance(TimeSpan.FromSeconds(1));
        }
        else
        {
            Relogio.Advance(TimeSpan.FromMinutes(minutos));
        }

        // Todas as que chegam juntas esperam a mesma resposta.
        var respostas = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => VerificarAsync(navegador)));
        Assert.All(respostas, r => Assert.Equal(esperado, r.Status));
        Assert.All(respostas, SemIdentidade);
        Assert.Equal(esperado == 403 ? 1 : 0, SessoesNoRedis().Length);
    }

    /// <summary>Sem isto, a pessoa voltava ao login e nada dizia por quê, nem qual registro do Identity procurar.</summary>
    [Theory]
    [InlineData(1, "ERR-AUTH-002", "/api/v1/auth/me/projects")]
    [InlineData(20, "ERR-AUTH-004", "/api/v1/auth/refresh")]
    public async Task Sessao_recusada_pelo_identity_vai_ao_log_com_o_codigo_a_conta_e_a_correlacao(int minutos, string codigo, string rota)
    {
        var navegador = await EntrarAsync();
        await AlterarAsync(db => db.UserAccounts.ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.SUSPENDED)));
        Relogio.Advance(TimeSpan.FromMinutes(minutos));
        Ponte.Correlacoes.Clear();
        Logs.Linhas.Clear();

        Assert.Equal(302, (await VerificarAsync(navegador)).Status);

        Assert.Equal(rota, Ponte.Pedidos.Last().Rota);
        var linha = Assert.Single(Logs.Linhas, l => l.StartsWith("Warning: Sessão"));
        Assert.Contains(codigo, linha);
        Assert.Contains(UserId.ToString("D"), linha);
        Assert.Contains(Assert.Single(Ponte.Correlacoes), linha);
        Assert.DoesNotContain(Email, linha);
        Assert.DoesNotContain("198.51.100", linha);
    }

    private async Task RenomearAsync(string de, string para)
    {
        await using var db = Fixture.CreateDbContext();
#pragma warning disable EF1002 // nomes fixos do teste
        await db.Database.ExecuteSqlRawAsync($"ALTER TABLE {de} RENAME TO {para}");
#pragma warning restore EF1002
    }

    [Fact]
    public async Task Identity_que_falha_vai_ao_log_com_a_correlacao_e_cada_chamada_tem_a_sua()
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(20));
        await VerificarAsync(navegador); // renova o token e confere
        Assert.Equal(Ponte.Correlacoes.Count, Ponte.Correlacoes.Distinct().Count());

        await RenomearAsync("project_access", "project_access_fora");
        try
        {
            Relogio.Advance(TimeSpan.FromMinutes(1));
            Ponte.Correlacoes.Clear();
            Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        }
        finally
        {
            await RenomearAsync("project_access_fora", "project_access");
        }

        var linha = Assert.Single(Logs.Linhas, l => l.Contains("Identity indisponível"));
        Assert.Contains("respondeu 500", linha);
        Assert.Contains(Assert.Single(Ponte.Correlacoes), linha);
    }

    [Fact]
    public async Task Papel_e_projetos_mudam_na_conferencia_seguinte()
    {
        await CriarProjetoAsync("fechado", "Fechado", "https://fechado.exemplo.test", liberado: false);
        var navegador = await EntrarAsync();
        async Task<(int, string)> PapelAsync(string slug)
        {
            var resposta = await VerificarAsync(navegador, "projeto=" + slug);
            return (resposta.Status, resposta.Cabecalho("X-Auth-Role"));
        }

        Assert.Equal((200, "USER"), await PapelAsync("planner"));
        await AlterarAsync(db => db.ProjectAccesses.ExecuteUpdateAsync(s => s.SetProperty(a => a.Role, ProjectRole.ADMIN)));
        Assert.Equal((200, "USER"), await PapelAsync("planner"));
        Relogio.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((200, "ADMIN"), await PapelAsync("planner"));
        Assert.Equal((403, ""), await PapelAsync("fechado"));

        // Administrador da plataforma passa em todo projeto ativo, e só nos ativos.
        await AlterarAsync(db => db.UserAccounts.ExecuteUpdateAsync(s => s.SetProperty(u => u.PlatformRole, PlatformRole.PLATFORM_ADMIN)));
        Relogio.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((200, "ADMIN"), await PapelAsync("fechado"));
        await AlterarAsync(db => db.Projects.Where(p => p.Slug == "fechado").ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.SUSPENDED)));
        Relogio.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((403, ""), await PapelAsync("fechado"));
        Assert.Equal((200, "ADMIN"), await PapelAsync("planner"));
    }

    private async Task<long> SessoesLidasAsync() => (await Redis.GetServers()[0].InfoAsync("commandstats")).SelectMany(g => g)
        .Where(s => s.Key is "cmdstat_expire" or "cmdstat_pexpire")
        .Sum(s => long.Parse(Regex.Match(s.Value, "calls=(\\d+)").Groups[1].Value));

    [Theory]
    [InlineData(1, 0)]
    [InlineData(20, 1)]
    public async Task Cinquenta_requisicoes_paralelas_fazem_uma_so_conferencia(int minutos, int renovacoes)
    {
        var navegador = await EntrarAsync();
        var outro = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(minutos));
        var lidas = await SessoesLidasAsync();
        var (chegou, soltar) = Segurar(Projetos);

        // O portal e a tela de login entram na mesma conferência.
        var portal = navegador.GetAsync("/");
        var login = navegador.GetAsync("/entrar");
        var pedidos = Enumerable.Range(0, 48).Select(_ => VerificarAsync(navegador)).ToArray();
        await chegou;
        await EsperarAsync(async () => await SessoesLidasAsync() - lidas >= 51, "as 50 requisições não chegaram a esperar");
        Assert.DoesNotContain(pedidos, p => p.IsCompleted);
        soltar.SetResult();

        Assert.All(await Task.WhenAll(pedidos), r => Assert.Equal(200, r.Status));
        Assert.Equal(200, (await portal).Status);
        Assert.Equal((302, "/"), ((await login).Status, (await login).Destino));
        Assert.Equal((renovacoes, 1), (Ponte.Chamadas(Refresh), Ponte.Chamadas(Projetos)));

        // A conferência é de cada sessão: a outra tem a sua.
        Assert.Equal(200, (await VerificarAsync(outro)).Status);
        Assert.Equal((2 * renovacoes, 2), (Ponte.Chamadas(Refresh), Ponte.Chamadas(Projetos)));
    }

    [Theory]
    [InlineData(Projetos)]
    [InlineData(Refresh)]
    public async Task Quem_iniciou_a_conferencia_desiste_e_ela_termina_para_as_outras(string momento)
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(20));
        var (chegou, soltar) = Segurar(momento);
        using var fechar = new CancellationTokenSource();
        Ponte.PrazoReal = true; // a desistência chega à chamada ao Identity
        var primeira = VerificarAsync(navegador, ct: fechar.Token);
        await chegou;
        var segunda = VerificarAsync(navegador);
        await fechar.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => primeira);
        await EsperarAsync(() => Task.FromResult(Desistencias.Total == 1), "o gateway não percebeu a conexão fechada");
        Assert.False(segunda.IsCompleted);
        soltar.SetResult();

        Assert.Equal(200, (await segunda).Status);
        Assert.Equal((1, 1), (Ponte.Chamadas(Refresh), Ponte.Chamadas(Projetos)));

        // Os tokens novos ficaram guardados, e a conferência terminada não é reaproveitada.
        Relogio.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.Equal((2, 2), (Ponte.Chamadas(Refresh), Ponte.Chamadas(Projetos)));
    }

    [Fact]
    public async Task Quem_leu_a_sessao_antes_de_a_conferencia_gravar_nao_repete_a_conferencia()
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(20));
        var (leu, seguir) = (new TaskCompletionSource(), new TaskCompletionSource());
        Pausa.DepoisDeLer = () =>
        {
            Pausa.DepoisDeLer = () => Task.CompletedTask; // só a primeira leitura espera
            leu.SetResult();
            return seguir.Task;
        };
        var atrasada = VerificarAsync(navegador);
        await leu.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);

        // Com o refresh token antigo na mão, repetir a renovação derrubaria a sessão passados os 30 s de tolerância.
        Relogio.Advance(TimeSpan.FromSeconds(40));
        seguir.SetResult();
        Assert.Equal(200, (await atrasada).Status);
        Assert.Equal((1, 1), (Ponte.Chamadas(Refresh), Ponte.Chamadas(Projetos)));
        Assert.Equal(1, await SessoesNoIdentityAsync());
    }

    [Theory]
    [InlineData(Projetos, 1)]
    [InlineData(Projetos, 20)]
    [InlineData(Refresh, 20)]
    public async Task Sair_durante_a_conferencia_nao_deixa_a_sessao_voltar(string momento, int minutos)
    {
        var navegador = await EntrarAsync();
        var token = Navegador.LerToken(await navegador.GetAsync("/"));
        Relogio.Advance(TimeSpan.FromMinutes(minutos));
        var (chegou, soltar) = Segurar(momento);
        // A mesma pessoa em outra aba, com o cookie que a saída apaga desta.
        var aba = Abrir();
        aba.Cookies[Navegador.Sessao] = navegador.Cookies[Navegador.Sessao];
        var pedido = VerificarAsync(aba);
        await chegou;

        // O Identity já respondeu que sim; a saída acontece antes de a resposta chegar ao gateway.
        Ponte.Depois = _ => Task.CompletedTask;
        Assert.Equal(302, (await navegador.PostAsync("/sair", new() { [Navegador.Token] = token })).Status);
        soltar.SetResult();

        MandaEntrar(await pedido);
        Assert.Equal(momento == Refresh ? 0 : 1, Ponte.Chamadas(Projetos)); // sem sessão, não segue para o EP-51
        Assert.Empty(SessoesNoRedis());
        Assert.Equal(0, await SessoesNoIdentityAsync());
        MandaEntrar(await VerificarAsync(aba));
    }

    [Theory]
    [InlineData(Projetos, 1)]
    [InlineData(Refresh, 20)]
    public async Task Sair_com_o_identity_fora_durante_a_conferencia_nao_libera(string momento, int minutos)
    {
        var navegador = await EntrarAsync();
        var token = Navegador.LerToken(await navegador.GetAsync("/"));
        var aba = Abrir();
        aba.Cookies[Navegador.Sessao] = navegador.Cookies[Navegador.Sessao];
        Relogio.Advance(TimeSpan.FromMinutes(minutos));

        // A saída acontece com a chamada da conferência no ar, e só depois ela falha.
        var saiu = 0;
        Ponte.Fora = rota =>
        {
            if (rota.EndsWith(momento) && Interlocked.Exchange(ref saiu, 1) == 0)
                Assert.Equal(302, navegador.PostAsync("/sair", new() { [Navegador.Token] = token }).GetAwaiter().GetResult().Status);
            return true;
        };
        MandaEntrar(await VerificarAsync(aba));
        Assert.Equal(1, saiu);
        Assert.Empty(SessoesNoRedis());
    }

    [Theory]
    [InlineData(Projetos, 1)]
    [InlineData(Refresh, 20)]
    public async Task Redis_que_recusa_a_gravacao_no_meio_nao_prende_a_sessao(string momento, int minutos)
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(minutos));
        var redis = Redis.GetServers()[0];
        try
        {
            // Sem a réplica exigida, o Redis recusa toda gravação.
            Ponte.Depois = rota => rota.EndsWith(momento) ? redis.ConfigSetAsync("min-replicas-to-write", 1) : Task.CompletedTask;
            Assert.Equal(503, (await VerificarAsync(navegador)).Status);
            Assert.StartsWith("Error: Redis fora: NOREPLICAS", Assert.Single(Logs.Linhas, l => l.Contains("Redis fora")));
        }
        finally
        {
            Ponte.Depois = _ => Task.CompletedTask;
            await redis.ConfigSetAsync("min-replicas-to-write", 0);
        }

        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.Equal(1, await SessoesNoIdentityAsync());
    }

    [Fact]
    public async Task Validade_da_conferencia_conta_do_inicio_da_chamada()
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(1));
        Ponte.Depois = rota =>
        {
            if (rota.EndsWith(Projetos))
                Relogio.Advance(TimeSpan.FromSeconds(30));
            return Task.CompletedTask;
        };
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Ponte.Depois = _ => Task.CompletedTask;
        Relogio.Advance(TimeSpan.FromSeconds(29));
        await VerificarAsync(navegador);
        Assert.Equal(1, Ponte.Chamadas(Projetos));
        Relogio.Advance(TimeSpan.FromSeconds(1));
        await VerificarAsync(navegador);
        Assert.Equal(2, Ponte.Chamadas(Projetos));
    }

    [Fact]
    public async Task Relogio_que_volta_nao_estica_a_validade()
    {
        var navegador = await EntrarAsync();
        await RemoverAcessoAsync();
        Relogio.Advance(TimeSpan.FromMinutes(-5));
        Assert.Equal(403, (await VerificarAsync(navegador)).Status);
    }

    [Theory]
    [InlineData(14 * 60, 0)]
    [InlineData(14 * 60 + 1, 1)]
    public async Task Token_so_e_renovado_quando_faltam_menos_de_60s(int segundos, int renovacoes)
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromSeconds(segundos));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.Equal((renovacoes, 1), (Ponte.Chamadas(Refresh), Ponte.Chamadas(Projetos)));
    }

    [Theory]
    [InlineData(Refresh, HttpStatusCode.Unauthorized, """{"code":"ERR-AUTH-005"}""")]
    [InlineData(Refresh, HttpStatusCode.Forbidden, """{"code":"ERR-AUTH-004"}""")]
    [InlineData(Projetos, HttpStatusCode.Unauthorized, """{"code":"ERR-AUTH-002"}""")]
    [InlineData(Projetos, HttpStatusCode.Forbidden, """{"code":"ERR-CTX-007"}""")]
    [InlineData(Projetos, HttpStatusCode.Unauthorized, "")]
    [InlineData(Refresh, HttpStatusCode.Forbidden, "<html>")]
    public async Task Recusa_do_identity_apaga_a_sessao(string rota, HttpStatusCode status, string corpo)
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(20));
        Ponte.Resposta = r => r.EndsWith(rota) ? new HttpResponseMessage(status) { Content = new StringContent(corpo) } : null;
        MandaEntrar(await VerificarAsync(navegador));
        Assert.Empty(SessoesNoRedis());

        // Sem sessão, não há o que conferir.
        Ponte.Pedidos.Clear();
        Assert.Equal(401, (await VerificarAsync(navegador, metodo: "POST")).Status);
        Assert.Empty(Ponte.Pedidos);
    }

    [Fact]
    public async Task Portal_e_entrar_passam_pela_mesma_conferencia()
    {
        await CriarProjetoAsync("grafana", "Grafana", "https://grafana.exemplo.test");
        var navegador = await EntrarAsync();
        await AlterarAsync(db => db.ProjectAccesses.Where(a => db.Projects.Any(p => p.Id == a.ProjectId && p.Slug == "planner")).ExecuteDeleteAsync());
        Assert.Contains("Planner", (await navegador.GetAsync("/")).Html);
        Relogio.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("/?aviso=endereco", (await navegador.GetAsync("/entrar?voltar=" + Uri.EscapeDataString(Planner))).Destino);
        Assert.Equal(1, Ponte.Chamadas(Projetos));
        var portal = await navegador.GetAsync("/");
        Assert.DoesNotContain("Planner", portal.Html);
        Assert.Contains("Grafana", portal.Html);
        Assert.Equal(1, Ponte.Chamadas(Projetos));

        await AlterarAsync(db => db.UserAccounts.ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.SUSPENDED)));
        Relogio.Advance(TimeSpan.FromMinutes(1));
        var login = await navegador.GetAsync("/entrar");
        Assert.Equal(200, login.Status);
        Assert.Contains("name=\"Senha\"", login.Html);
        Assert.Equal((302, "/entrar"), ((await navegador.GetAsync("/")).Status, (await navegador.GetAsync("/")).Destino));
        Assert.Empty(SessoesNoRedis());
    }

    // ---- Identity ou Redis fora ----

    [Fact]
    public async Task AC_007_1_identity_fora_por_59min_libera()
    {
        await CriarProjetoAsync("fechado", "Fechado", "https://fechado.exemplo.test", liberado: false);
        var navegador = await EntrarAsync();
        Ponte.Fora = _ => true;
        for (var minuto = 1; minuto <= 59; minuto += 29)
        {
            Relogio.Advance(TimeSpan.FromMinutes(minuto == 1 ? 1 : 29));
            var resposta = await VerificarAsync(navegador);
            Assert.Equal((200, Email), (resposta.Status, resposta.Cabecalho("X-Auth-Email")));
            Assert.Equal(403, (await VerificarAsync(navegador, "projeto=fechado")).Status);
            Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        }
    }

    [Fact]
    public async Task AC_007_2_identity_fora_por_61min_da_503()
    {
        var navegador = await EntrarAsync();
        Ponte.Fora = _ => true;
        // As tentativas no meio do caminho não esticam a hora.
        Relogio.Advance(TimeSpan.FromMinutes(40));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Relogio.Advance(TimeSpan.FromMinutes(21));

        var tela = await VerificarAsync(navegador);
        Assert.Equal(503, tela.Status);
        SemIdentidade(tela);
        Assert.Contains("fora do ar", tela.Html);
        Assert.Contains($"href=\"{Publico}/\"", tela.Html);
        Assert.Contains($"style-src {Publico};", tela.Cabecalho("Content-Security-Policy"));
        Assert.Equal(503, (await VerificarAsync(navegador, metodo: "POST", aceita: "*/*")).Status);
        Assert.Equal(503, (await navegador.GetAsync("/")).Status);
        Assert.Equal(503, (await navegador.GetAsync("/entrar")).Status);

        // A sessão não foi apagada: com o Identity de volta, a pessoa segue sem novo login.
        Ponte.Fora = _ => false;
        Relogio.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Resposta_que_nao_e_recusa_conta_como_identity_fora(HttpStatusCode status)
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(20));
        Ponte.Resposta = _ => new HttpResponseMessage(status) { Content = new StringContent("""{"code":"ERR-REQ-005"}""") };
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.Single(SessoesNoRedis());
    }

    [Theory]
    [InlineData(Projetos, 1)]
    [InlineData(Refresh, 20)]
    public async Task Depois_de_uma_falha_o_gateway_espera_10s(string rota, int minutos)
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(minutos));
        Ponte.Fora = r => r.EndsWith(rota);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => VerificarAsync(navegador)));
        Assert.Equal(1, Ponte.Chamadas(rota));
        Relogio.Advance(TimeSpan.FromSeconds(9.9));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        Assert.Equal(1, Ponte.Chamadas(rota));

        await RemoverAcessoAsync();
        Relogio.Advance(TimeSpan.FromSeconds(0.1));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.Equal(2, Ponte.Chamadas(rota));

        Ponte.Fora = _ => false;
        Relogio.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(403, (await VerificarAsync(navegador)).Status);
        Assert.Equal(3, Ponte.Chamadas(rota));
    }

    [Fact]
    public async Task Falha_de_uma_sessao_nao_adia_a_conferencia_das_outras()
    {
        var (navegador, outro) = (await EntrarAsync(), await EntrarAsync());
        Relogio.Advance(TimeSpan.FromMinutes(1));
        Ponte.Fora = _ => true;
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Ponte.Fora = _ => false;
        await RemoverAcessoAsync();
        Assert.Equal(403, (await VerificarAsync(outro)).Status);
    }

    [Fact]
    public async Task Resposta_perdida_do_refresh_nao_derruba_a_sessao()
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(20));
        Ponte.Depois = rota => rota.EndsWith(Refresh) ? throw new HttpRequestException("Connection reset") : Task.CompletedTask;
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Ponte.Depois = _ => Task.CompletedTask;
        Relogio.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.Equal((2, 1), (Ponte.Chamadas(Refresh), Ponte.Chamadas(Projetos)));
    }

    [Fact]
    public async Task Tokens_renovados_ficam_guardados_antes_do_EP_51_mesmo_que_ele_falhe()
    {
        var navegador = await EntrarAsync();
        string Guardado() => JsonDocument.Parse(Redis.GetDatabase().StringGet(SessoesNoRedis()[0]).ToString()).RootElement.GetProperty("RefreshToken").GetString()!;
        var (antigo, noEP51) = (Guardado(), "");
        Relogio.Advance(TimeSpan.FromMinutes(20));
        Ponte.Fora = rota =>
        {
            if (rota.EndsWith(Projetos))
                noEP51 = Guardado();
            return rota.EndsWith(Projetos);
        };
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.NotEqual(antigo, noEP51);
        Assert.Equal(Guardado(), noEP51);

        // Passada a tolerância de 30 s, o token antigo derrubaria a sessão.
        Ponte.Fora = _ => false;
        Relogio.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        Assert.Equal(1, await SessoesNoIdentityAsync());
    }

    [Fact]
    public async Task AC_007_2_redis_fora_da_503()
    {
        await using var redis = new RedisBuilder("redis:7.4.6").Build();
        await redis.StartAsync();
        await using var gateway = SubirGateway(redis.GetConnectionString() + ",asyncTimeout=500,syncTimeout=500");
        var navegador = Abrir(gateway: gateway);
        await navegador.EntrarAsync(Email, Senha);
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        await redis.StopAsync();

        foreach (var aceita in new[] { Html, "*/*" })
        {
            var resposta = await VerificarAsync(navegador, aceita: aceita);
            Assert.Equal(503, resposta.Status);
            SemIdentidade(resposta);
            Assert.DoesNotContain("Redis", resposta.Html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Redis_fora_falha_em_cerca_de_1s_com_uma_linha_no_log_e_uma_oscilacao_nao_derruba()
    {
        // Porta fixa: a sorteada muda quando o contêiner volta.
        using var livre = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        livre.Start();
        var porta = ((IPEndPoint)livre.LocalEndpoint).Port;
        livre.Stop();
        await using var redis = new RedisBuilder("redis:7.4.6").WithPortBinding(porta, 6379).Build();
        await redis.StartAsync();
        await using var gateway = SubirGateway(redis.GetConnectionString()); // os prazos são os do gateway
        var navegador = Abrir(gateway: gateway);
        await navegador.EntrarAsync(Email, Senha);

        // Conexão derrubada, e Redis parado por menos que o prazo. Quem conta a pausa é o Redis: a do Docker varia com a carga.
        for (var i = 0; i < 5; i++)
        {
            await redis.ExecAsync(["redis-cli", "CLIENT", "KILL", "TYPE", "normal"]);
            Assert.Equal(200, (await VerificarAsync(navegador)).Status);
        }

        await redis.ExecAsync(["redis-cli", "CLIENT", "PAUSE", "500", "ALL"]);
        Assert.Equal(200, (await VerificarAsync(navegador)).Status);

        // Sem resposta (parado) e sem conexão (desligado).
        foreach (var derrubar in new Func<Task>[] { () => redis.PauseAsync(), async () => { await redis.UnpauseAsync(); await redis.StopAsync(); } })
        {
            await derrubar();
            for (var i = 0; i < 3; i++)
            {
                Logs.Linhas.Clear();
                var relogio = System.Diagnostics.Stopwatch.StartNew();
                Assert.Equal(503, (await VerificarAsync(navegador)).Status);
                Assert.InRange(relogio.ElapsedMilliseconds, 0, 2000);
                var linha = Assert.Single(Logs.Linhas, l => !l.StartsWith("Trace") && !l.StartsWith("Debug") && !l.StartsWith("escopo"));
                Assert.StartsWith("Error: Redis fora", linha);
                Assert.DoesNotContain("\n", linha);
                Assert.DoesNotContain("gw:sess", linha);
            }
        }

        // De volta, atende logo, com a mesma sessão.
        await redis.StartAsync();
        var volta = System.Diagnostics.Stopwatch.StartNew();
        while ((await VerificarAsync(navegador)).Status != 200)
            Assert.InRange(volta.ElapsedMilliseconds, 0, 2000);
    }

    [Fact]
    public async Task Log_nao_leva_email_token_cookie_nem_o_endereco_aberto()
    {
        const string marca = "/marca-do-endereco?x=marca-da-consulta";
        await VerificarAsync(Abrir(), uri: marca);
        var navegador = await EntrarAsync();
        var segredos = new List<string> { Email, Uri.EscapeDataString(Email), "marca-do", "marca-da", "Pessoa Teste", navegador.Cookies[Navegador.Sessao] };
        async Task GuardarTokensAsync()
        {
            var sessao = JsonDocument.Parse((await Redis.GetDatabase().StringGetAsync(SessoesNoRedis()[0])).ToString()).RootElement;
            segredos.AddRange([sessao.GetProperty("AccessToken").GetString()!, sessao.GetProperty("RefreshToken").GetString()!]);
        }

        await GuardarTokensAsync();
        await VerificarAsync(navegador, uri: marca);
        await VerificarAsync(navegador, "projeto=inventado", uri: marca);
        Relogio.Advance(TimeSpan.FromMinutes(20));
        await VerificarAsync(navegador, uri: marca);
        await GuardarTokensAsync();
        Relogio.Advance(TimeSpan.FromMinutes(20));
        Ponte.Fora = _ => true;
        await VerificarAsync(navegador, uri: marca);
        Relogio.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(503, (await VerificarAsync(navegador, uri: marca)).Status);
        Ponte.Fora = _ => false;
        await AlterarAsync(db => db.UserAccounts.ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.SUSPENDED)));
        Relogio.Advance(TimeSpan.FromSeconds(10));
        MandaEntrar(await VerificarAsync(navegador, uri: marca), Planner + marca);

        Assert.Contains(Logs.Linhas, l => l.StartsWith("Warning"));
        foreach (var segredo in segredos)
            Assert.DoesNotContain(Logs.Linhas, l => l.Contains(segredo, StringComparison.OrdinalIgnoreCase));
    }
}
