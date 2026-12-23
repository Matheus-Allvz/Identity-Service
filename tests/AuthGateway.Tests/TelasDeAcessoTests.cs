using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>As telas de acesso além do login: segundo fator, cadastro do aparelho, troca e redefinição de senha e convite.</summary>
[Collection("SharedContainers")]
public class TelasDeAcessoTests(TestcontainersFixture fixture) : TelasTests(fixture)
{
    private const string Destino = Planner + "/semana?a=1&b=2";
    private static readonly string Volta = "?voltar=" + Uri.EscapeDataString(Destino);

    /// <summary>
    /// Todas as páginas, inclusive as que vierem depois. Sem isto, o método que a tela não atende a desenharia sem conferir a
    /// sessão.
    /// </summary>
    [Fact]
    public async Task Metodo_que_a_tela_nao_atende_recebe_405_antes_de_desenhar()
    {
        await CriarAdminAsync();
        var admin = Abrir(SegundoFator.NovoIp());
        await CadastrarAsync(admin);
        var rotas = Gateway.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<PageActionDescriptor>() != null)
            .Select(e => "/" + Regex.Replace(e.RoutePattern.RawText!.TrimStart('/'), "\\{[^}]+\\}", Guid.NewGuid().ToString()))
            .Distinct().ToList();
        Assert.Contains("/conta", rotas);
        Assert.InRange(rotas.Count, 20, 100);
        Ponte.Pedidos.Clear();
        Logs.Linhas.Clear();
        foreach (var rota in rotas)
        {
            foreach (var metodo in new[] { "PUT", "PATCH", "DELETE", "OPTIONS", "TRACE", "INVENTADO" })
            {
                foreach (var navegador in new[] { admin, Abrir() })
                {
                    var pedido = new HttpRequestMessage(new HttpMethod(metodo), rota);
                    pedido.Headers.Add("Origin", Publico);
                    var tela = await navegador.EnviarAsync(pedido, []);
                    Assert.Equal((405, rota, metodo), (tela.Status, rota, metodo));
                    Assert.Equal(rota is "/" or "/Index" ? "GET, HEAD" : "GET, HEAD, POST", string.Join(", ", tela.Resposta.Content.Headers.Allow));
                    Assert.Contains("Página não encontrada", tela.Texto);
                    Assert.DoesNotContain("<form", tela.Html);
                }
            }
        }

        // Nem a sessão foi conferida, nem ficou pilha no log.
        Assert.Empty(Ponte.Pedidos);
        Assert.DoesNotContain(Logs.Linhas, l => l.StartsWith("Error") || l.Contains("   at "));

        // O portal não tem formulário próprio, mas todo mundo tem um token que ele aceitaria.
        var envio = await admin.PreencherAsync("/", await admin.GetAsync("/"));
        Assert.Equal((405, "GET, HEAD"), (envio.Status, string.Join(", ", envio.Resposta.Content.Headers.Allow)));
        // Ler segue valendo em toda tela, e os outros endereços seguem como eram.
        foreach (var rota in rotas.Where(r => r != "/aviso"))
            Assert.NotEqual((405, rota), ((await Abrir().GetAsync(rota)).Status, rota));
        Assert.Equal(404, (await admin.PostAsync("/nao-existe", [])).Status);
        Assert.Equal("", (await admin.EnviarAsync(new HttpRequestMessage(HttpMethod.Head, "/conta"), [])).Html);
        Assert.Equal(200, (await admin.EnviarAsync(new HttpRequestMessage(HttpMethod.Head, "/conta"), [])).Status);
        var saude = new HttpRequestMessage(HttpMethod.Put, "/health");
        Assert.Equal(405, (await admin.EnviarAsync(saude, [])).Status);
    }

    // ---- cadastro do segundo fator no login ----

    [Fact]
    public async Task AC_006_1_tela_administrador_novo_cadastra_o_segundo_fator_e_entra()
    {
        await CriarAdminAsync();
        await CriarProjetoAsync("planner", "Planner", Planner, liberado: false);
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador, voltar: Destino);
        Assert.Equal("/entrar/configurar" + Volta, url);
        Assert.Contains("<svg", tela.Html);
        Assert.Matches("^([A-Z2-7]{4} ){7}[A-Z2-7]{4}$", Chave(tela));
        Assert.Empty(SessoesNoRedis());

        // O código aceita espaço e hífen.
        var pronto = await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin).Insert(3, " - ")));
        Assert.Equal(200, pronto.Status);
        Assert.Equal(10, Recuperacao(pronto).Distinct().Count());
        Assert.Single(SessoesNoRedis());
        Assert.Equal(1, await SessoesNoIdentityAsync());
        var cookie = Assert.Single(pronto.Resposta.Headers.GetValues("Set-Cookie"), c => c.StartsWith(Navegador.Sessao)).ToLowerInvariant();
        foreach (var atributo in new[] { "domain=exemplo.test", "path=/", "secure", "httponly", "samesite=lax", "max-age=2592000" })
            Assert.Contains(atributo, cookie);

        // Os códigos aparecem uma vez: abrir a tela de novo leva adiante, sem eles.
        var deNovo = await navegador.GetAsync(url);
        Assert.Equal((302, "/entrar" + Volta), StatusEDestino(deNovo));

        var continuar = await navegador.PreencherAsync(url, pronto, ("Acao", "continuar"));
        Assert.Equal((302, "/entrar" + Volta), StatusEDestino(continuar));
        Assert.DoesNotContain(Pendente, navegador.Cookies.Keys);
        Assert.Equal((302, Destino), StatusEDestino(await navegador.GetAsync(continuar.Destino!)));
        Assert.Contains("Pessoa Teste", (await navegador.GetAsync("/")).Html);
    }

    [Fact]
    public async Task Recarregar_o_cadastro_mostra_o_mesmo_qr_sem_pedir_outro_segredo()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        var iguais = await Task.WhenAll(navegador.GetAsync(url), navegador.GetAsync(url));
        foreach (var outra in iguais)
        {
            Assert.Equal(Chave(tela), Chave(outra));
            Assert.Equal(Qr(tela), Qr(outra));
        }

        Assert.Equal(1, Ponte.Chamadas("/mfa/enroll"));

        // Código errado também não troca o QR.
        var errada = await navegador.PreencherAsync(url, tela, ("Codigo", "000000"));
        Assert.Equal(401, errada.Status);
        Assert.Equal(Qr(tela), Qr(errada));
        Assert.Equal(1, Ponte.Chamadas("/mfa/enroll"));

        static string Qr(Pagina pagina) => Regex.Match(pagina.Html, "<svg.*</svg>", RegexOptions.Singleline).Value;
    }

    /// <summary>O endereço lido por um leitor independente está no relatório da tarefa; aqui, o desenho é o desse endereço.</summary>
    [Fact]
    public async Task Qr_leva_o_endereco_que_o_identity_deu_e_nada_mais_o_mostra()
    {
        await CriarAdminAsync();
        var (_, tela) = await AbrirCadastroAsync(Abrir(SegundoFator.NovoIp()));
        var resposta = JsonDocument.Parse(Ponte.Respostas.Single(r => r.Rota.EndsWith("/mfa/enroll")).Corpo).RootElement;
        var endereco = resposta.GetProperty("otpauth_uri").GetString()!;
        Assert.StartsWith("otpauth://totp/", endereco);
        Assert.Contains(Pages.ConfigurarModel.Desenhar(endereco), tela.Html);
        Assert.Equal(resposta.GetProperty("secret_base32").GetString(), Chave(tela).Replace(" ", ""));
        Assert.DoesNotContain("otpauth", tela.Html);
        Assert.DoesNotContain("style=", tela.Html);
    }

    [Fact]
    public async Task Envio_duplo_simultaneo_do_confirm_da_a_mesma_tela_e_uma_sessao_so()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        // A resposta do primeiro só sai depois de o segundo chegar ao gateway.
        var antes = Desistencias.Recebidos;
        Ponte.Depois = async rota =>
        {
            if (rota.EndsWith("/mfa/confirm"))
                Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Recebidos >= antes + 2)));
        };
        var codigo = Codigo(Admin);
        var copia = new Navegador(Cliente(Gateway), "198.51.100.20") { Cookies = new(navegador.Cookies) };
        var respostas = await Task.WhenAll(
            navegador.PreencherAsync(url, tela, ("Codigo", codigo)),
            copia.PreencherAsync(url, tela, ("Codigo", codigo)));

        Assert.All(respostas, r => Assert.Equal(200, r.Status));
        Assert.Equal(10, Recuperacao(respostas[0]).Length);
        Assert.Equal(Recuperacao(respostas[0]), Recuperacao(respostas[1]));
        Assert.Equal(navegador.Cookies[Navegador.Sessao], copia.Cookies[Navegador.Sessao]);
        Assert.Equal(1, Ponte.Chamadas("/mfa/confirm"));
        Assert.Single(SessoesNoRedis());
        Assert.Equal(1, await SessoesNoIdentityAsync());
    }

    /// <summary>O código entra aos 4:59 e a resposta se perde: o cookie ainda precisa valer para os códigos de recuperação.</summary>
    [Fact]
    public async Task Confirm_no_fim_do_prazo_ainda_repete_os_codigos()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        void Passar(int segundos)
        {
            Relogio.Advance(TimeSpan.FromSeconds(segundos));
            navegador.Envelhecer(TimeSpan.FromSeconds(segundos));
        }

        Passar(299);
        var codigo = Codigo(Admin);
        var primeira = await navegador.PreencherAsync(url, tela, ("Codigo", codigo));
        Assert.Equal(10, Recuperacao(primeira).Length);
        Passar(59);
        Assert.Equal(Recuperacao(primeira), Recuperacao(await navegador.PreencherAsync(url, tela, ("Codigo", codigo))));
    }

    [Fact]
    public async Task Confirm_repetido_da_a_mesma_tela_por_60_segundos_e_so_com_o_mesmo_codigo()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        var codigo = Codigo(Admin);
        var primeira = await navegador.PreencherAsync(url, tela, ("Codigo", codigo));
        var sessao = navegador.Cookies[Navegador.Sessao];

        Relogio.Advance(TimeSpan.FromSeconds(59));
        var repetida = await navegador.PreencherAsync(url, tela, ("Codigo", codigo));
        Assert.Equal(200, repetida.Status);
        Assert.Equal(Recuperacao(primeira), Recuperacao(repetida));
        Assert.Equal(sessao, navegador.Cookies[Navegador.Sessao]);

        // O cookie pendente sozinho não basta para ver os códigos nem para ganhar a sessão.
        var semSessao = Abrir();
        foreach (var (nome, valor) in navegador.Cookies.Where(c => c.Key != Navegador.Sessao))
            semSessao.Cookies[nome] = valor;
        var outroCodigo = await semSessao.PreencherAsync(url, tela, ("Codigo", "000000"));
        VoltaAoLogin(semSessao, outroCodigo, "entrada-vencida");

        await CriarAdminAsync("outro@example.test");
        var outro = Abrir(SegundoFator.NovoIp());
        (url, tela) = await AbrirCadastroAsync(outro, "outro@example.test");
        codigo = Codigo("outro@example.test");
        await outro.PreencherAsync(url, tela, ("Codigo", codigo));
        Relogio.Advance(TimeSpan.FromSeconds(60));
        var tarde = await outro.PreencherAsync(url, tela, ("Codigo", codigo));
        Assert.Equal((302, "/entrar?aviso=entrada-vencida"), StatusEDestino(tarde));
        // Quem já entrou segue para o portal, sem ver o aviso.
        Assert.Equal((302, "/"), StatusEDestino(await outro.GetAsync(tarde.Destino!)));
        Assert.Equal(2, Ponte.Chamadas("/mfa/confirm"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pagina_fechada_durante_o_confirm_entrega_a_resposta_a_quem_repete_ou_encerra_a_sessao(bool repete)
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        var codigo = Codigo(Admin);
        using var fechar = new CancellationTokenSource();
        Ponte.PrazoReal = true; // a desistência chega à chamada ao Identity
        Ponte.Depois = async rota =>
        {
            if (!rota.EndsWith("/mfa/confirm"))
                return;
            await fechar.CancelAsync();
            Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Total > 0)));
        };
        var pedido = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["Codigo"] = codigo, [Navegador.Token] = Navegador.LerToken(tela) })
        };
        pedido.Headers.Add("Origin", Publico);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navegador.EnviarAsync(pedido, [], fechar.Token));
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);

        if (repete)
        {
            var segunda = await navegador.PreencherAsync(url, tela, ("Codigo", codigo));
            Assert.Equal(10, Recuperacao(segunda).Length);
            Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        }

        Assert.True(await EsperarAsync(() => Task.FromResult(SessoesNoRedis().Length == 1)));
        Relogio.Advance(TimeSpan.FromSeconds(60));
        await Abrir().GetAsync("/entrar/codigo");
        var esperadas = repete ? 1 : 0;
        Assert.True(await EsperarAsync(async () => SessoesNoRedis().Length == esperadas && await SessoesNoIdentityAsync() == esperadas));
        Assert.Equal(1, Ponte.Chamadas("/mfa/confirm"));
    }

    [Fact]
    public async Task Desistir_durante_o_confirm_nao_deixa_sessao_e_ainda_mostra_os_codigos()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        var outraAba = new Navegador(Cliente(Gateway), "198.51.100.20") { Cookies = new(navegador.Cookies) };
        Ponte.Depois = async rota =>
        {
            if (rota.EndsWith("/mfa/confirm"))
                Assert.Equal((302, "/entrar"), StatusEDestino(await outraAba.PreencherAsync(url, tela, ("Acao", "desistir"))));
        };
        var pronto = await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)));
        Assert.Equal(10, Recuperacao(pronto).Length); // o aparelho já ficou cadastrado
        Assert.Contains("entre de novo", pronto.Html);
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());
        Assert.Equal(0, await SessoesNoIdentityAsync());
    }

    [Fact]
    public async Task Envio_que_esperava_a_vez_nao_segue_depois_da_desistencia()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        Navegador OutraAba() => new(Cliente(Gateway), "198.51.100.20") { Cookies = new(navegador.Cookies) };
        var (espera, desiste) = (OutraAba(), OutraAba());
        Task<Pagina>? segundo = null;
        Ponte.Depois = async rota =>
        {
            if (!rota.EndsWith("/mfa/confirm") || segundo != null)
                return;
            var antes = Desistencias.Recebidos;
            segundo = espera.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)));
            Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Recebidos > antes)));
            await desiste.PreencherAsync(url, tela, ("Acao", "desistir"));
        };
        Assert.Equal(401, (await navegador.PreencherAsync(url, tela, ("Codigo", "000000"))).Status);
        VoltaAoLogin(espera, await segundo!, "entrada-vencida", jaTinhaSaido: true);
        Assert.Equal(1, Ponte.Chamadas("/mfa/confirm"));
    }

    [Theory]
    [InlineData("projetos")]
    [InlineData("redis")]
    public async Task Sessao_que_nao_abre_depois_do_confirm_nao_perde_os_codigos_de_recuperacao(string fora)
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        if (fora == "projetos")
            Ponte.Fora = rota => rota.EndsWith("/me/projects");
        else
            Pausa.AntesDeCriar = () => throw new StackExchange.Redis.RedisConnectionException(StackExchange.Redis.ConnectionFailureType.UnableToConnect, "fora");

        var pronto = await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)));
        Assert.Equal(200, pronto.Status);
        Assert.Contains("entre de novo", pronto.Html);
        var codigos = Recuperacao(pronto);
        Assert.Equal(10, codigos.Length);
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());
        Assert.Equal(0, await SessoesNoIdentityAsync());

        (Ponte.Fora, Pausa.AntesDeCriar) = (_ => false, () => { });
        Assert.Equal((302, "/entrar"), StatusEDestino(await navegador.PreencherAsync(url, pronto, ("Acao", "continuar"))));
        url = await SenhaCertaAsync(navegador, Admin);
        Assert.Equal((302, "/"), StatusEDestino(await navegador.PreencherAsync(url, await navegador.GetAsync(url), ("Recuperacao", codigos[0]))));
    }

    // ---- código do segundo fator ----

    [Fact]
    public async Task AC_006_2_tela_com_segundo_fator_a_sessao_so_nasce_depois_do_codigo()
    {
        await CriarComSegundoFatorAsync();
        await CriarProjetoAsync("planner", "Planner", Planner, liberado: false);
        var navegador = Abrir(SegundoFator.NovoIp());
        var login = await navegador.EntrarAsync(Admin, Senha, Destino);
        Assert.Equal((302, "/entrar/codigo" + Volta), StatusEDestino(login));

        var cookie = Assert.Single(login.Resposta.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(Pendente + "=", cookie);
        Assert.Equal(43, navegador.Cookies[Pendente].Length); // 256 bits em base64url
        cookie = cookie.ToLowerInvariant();
        foreach (var atributo in new[] { "path=/", "secure", "httponly", "samesite=lax", "max-age=360" })
            Assert.Contains(atributo, cookie);
        Assert.DoesNotContain("domain", cookie);

        var url = login.Destino!;
        var tela = await navegador.GetAsync(url);
        Assert.Contains("código de recuperação", tela.Html);
        Assert.Empty(SessoesNoRedis());

        var certa = await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin).Insert(3, " ")));
        Assert.Equal((302, Destino), StatusEDestino(certa));
        Assert.DoesNotContain(Pendente, navegador.Cookies.Keys);
        Assert.Single(SessoesNoRedis());
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);

        // Cada tela no lugar da outra: quem tem aparelho não cadastra de novo.
        var outro = Abrir(SegundoFator.NovoIp());
        await SenhaCertaAsync(outro, Admin);
        Assert.Equal((302, "/entrar/codigo"), StatusEDestino(await outro.GetAsync("/entrar/configurar")));
    }

    [Fact]
    public async Task Codigo_novo_encerra_a_sessao_anterior_do_navegador()
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        // Quem já entrou segue de /entrar ao portal: o formulário vem de uma aba aberta antes.
        var formulario = Navegador.Campos(await navegador.GetAsync("/entrar"), Admin, Senha);
        await navegador.EntrarAsync(Email, Senha);
        var antigo = navegador.Cookies[Navegador.Sessao];
        var url = (await navegador.PostAsync("/entrar", formulario)).Destino!;
        Assert.Equal("/entrar/codigo", url);
        Assert.Equal(200, (await navegador.GetAsync("/")).Status); // até o código, a sessão de antes continua

        var certa = await navegador.PreencherAsync(url, await navegador.GetAsync(url), ("Codigo", Codigo(Admin)));
        Assert.Equal((302, "/"), StatusEDestino(certa));
        Assert.NotEqual(antigo, navegador.Cookies[Navegador.Sessao]);
        Assert.Single(SessoesNoRedis());
        Assert.Equal(1, await SessoesNoIdentityAsync());
    }

    [Fact]
    public async Task AC_006_4_tela_codigo_de_recuperacao_vale_uma_vez()
    {
        var codigos = await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        // Minúsculas, sem hífen e com espaço.
        var digitado = codigos[0].Replace("-", " ").ToLowerInvariant();
        Assert.Equal((302, "/"), StatusEDestino(await navegador.PreencherAsync(url, await navegador.GetAsync(url), ("Recuperacao", digitado))));

        var outro = Abrir(SegundoFator.NovoIp());
        url = await SenhaCertaAsync(outro, Admin);
        var usado = await outro.PreencherAsync(url, await outro.GetAsync(url), ("Recuperacao", codigos[0]));
        Assert.Equal(401, usado.Status);
        Assert.DoesNotContain(codigos[0], usado.Html);
        Assert.Equal((302, "/"), StatusEDestino(await outro.PreencherAsync(url, usado, ("Recuperacao", codigos[1]))));
    }

    [Fact]
    public async Task AC_006_3_tela_codigo_usado_nao_vale_e_o_quinto_erro_leva_ao_login()
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        var usado = Codigo(Admin);
        Assert.Equal(302, (await navegador.PreencherAsync(url, await navegador.GetAsync(url), ("Codigo", usado))).Status);

        var outro = Abrir(SegundoFator.NovoIp());
        url = await SenhaCertaAsync(outro, Admin, Destino);
        var tela = await outro.GetAsync(url);
        foreach (var errado in new[] { usado, "123456", "abc", "123456" })
        {
            tela = await outro.PreencherAsync(url, tela, ("Codigo", errado));
            Assert.Equal(401, tela.Status);
            Assert.Contains("role=\"alert\"", tela.Html);
            // O Identity não informa quantas tentativas restam, então a tela também não.
            Assert.DoesNotMatch("(?i)tentativas? restante|restam", tela.Html);
            Assert.DoesNotContain($"\"{errado}\"", tela.Html);
        }

        VoltaAoLogin(outro, await outro.PreencherAsync(url, tela, ("Codigo", "123456")), "codigos-esgotados", Destino);
        Assert.Contains("role=\"status\"", (await outro.GetAsync("/entrar?aviso=codigos-esgotados")).Html);
        Assert.Single(SessoesNoRedis()); // só a de quem usou o código primeiro
    }

    [Fact]
    public async Task Codigo_em_branco_nao_gasta_tentativa()
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        var tela = await navegador.GetAsync(url);
        for (var i = 0; i < 6; i++)
            Assert.Equal(422, (await navegador.PreencherAsync(url, tela, ("Codigo", " - "))).Status);
        Assert.Equal(0, Ponte.Chamadas("/mfa/verify"));
        Assert.Equal((302, "/"), StatusEDestino(await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)))));
    }

    // ---- o login pendente ----

    [Fact]
    public async Task Cookie_pendente_nao_vale_como_sessao_e_nada_dele_vai_para_o_redis()
    {
        await CriarAdminAsync();
        await CriarProjetoAsync("planner", "Planner", Planner, liberado: false);
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        var pendente = navegador.Cookies[Pendente];
        var segredos = new[] { pendente, Token("mfa_token", "/auth/login"), Chave(tela).Replace(" ", ""), Chave(tela) };

        async Task NaoEntraAsync()
        {
            foreach (var nome in new[] { Pendente, Navegador.Sessao })
            {
                var intruso = Abrir();
                intruso.Cookies[nome] = pendente;
                Assert.Equal((302, "/entrar"), StatusEDestino(await intruso.GetAsync("/")));
                Assert.Equal(200, (await intruso.GetAsync("/entrar")).Status);
                var verificar = new HttpRequestMessage(HttpMethod.Get, "/verificar?projeto=planner") { Headers = { Host = "planner.exemplo.test" } };
                var barrado = await intruso.EnviarAsync(verificar, [("X-Forwarded-Method", "POST"), ("X-Forwarded-Host", "planner.exemplo.test"), ("X-Forwarded-Uri", "/")]);
                Assert.Equal(401, barrado.Status);
                Assert.Equal("", barrado.Cabecalho("X-Auth-Email"));
            }
        }

        await NaoEntraAsync();
        await NadaNoRedisAsync(segredos);
        var pronto = await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)));
        await NaoEntraAsync();
        await NadaNoRedisAsync([.. segredos, .. Recuperacao(pronto)]);
    }

    [Fact]
    public async Task Login_pendente_de_outra_pessoa_nao_se_mistura()
    {
        await CriarComSegundoFatorAsync();
        await CriarComSegundoFatorAsync("outra@example.test");
        var (ana, bia) = (Abrir(SegundoFator.NovoIp()), Abrir(SegundoFator.NovoIp()));
        var url = await SenhaCertaAsync(ana, Admin);
        await SenhaCertaAsync(bia, "outra@example.test");
        Assert.NotEqual(ana.Cookies[Pendente], bia.Cookies[Pendente]);

        // O código de uma não conclui o login da outra.
        Assert.Equal(401, (await ana.PreencherAsync(url, await ana.GetAsync(url), ("Codigo", Codigo("outra@example.test")))).Status);
        Assert.Empty(SessoesNoRedis());

        // Cookie inventado, ou plantado com outra grafia, não é login nenhum.
        foreach (var (nome, valor) in new[] { (Pendente, new string('a', 43)), (Pendente.ToLowerInvariant(), ana.Cookies[Pendente]) })
        {
            var intruso = Abrir();
            intruso.Cookies[nome] = valor;
            Assert.Equal((302, "/entrar?aviso=entrada-vencida"), StatusEDestino(await intruso.GetAsync(url)));
        }

        Assert.Equal((302, "/"), StatusEDestino(await bia.PreencherAsync(url, await bia.GetAsync(url), ("Codigo", Codigo("outra@example.test")))));
        Assert.Contains("Pessoa Teste", (await bia.GetAsync("/")).Html);
    }

    [Theory]
    [InlineData("codigo")]
    [InlineData("configurar")]
    public async Task Reinicio_do_gateway_no_meio_leva_ao_login_com_aviso(string etapa)
    {
        if (etapa == "codigo") await CriarComSegundoFatorAsync(); else await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin, Destino);
        Assert.StartsWith("/entrar/" + etapa, url);
        var tela = await navegador.GetAsync(url);

        await Gateway.DisposeAsync();
        await using var novo = SubirGateway();
        var depois = navegador.Trocar(Cliente(novo));
        VoltaAoLogin(depois, await depois.PreencherAsync(url, tela, ("Codigo", "123456")), "entrada-vencida", Destino, jaTinhaSaido: true);
        VoltaAoLogin(depois, await depois.GetAsync(url), "entrada-vencida", Destino, jaTinhaSaido: true);
        var login = await depois.GetAsync("/entrar?aviso=entrada-vencida");
        Assert.Equal(200, login.Status);
        Assert.Contains("role=\"status\"", login.Html);
        Assert.Equal(0, Ponte.Chamadas("/mfa/verify") + Ponte.Chamadas("/mfa/confirm"));
    }

    [Fact]
    public async Task Login_pendente_vence_em_5_minutos()
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        Relogio.Advance(TimeSpan.FromSeconds(299));
        var tela = await navegador.GetAsync(url);
        Assert.Equal(200, tela.Status);
        Relogio.Advance(TimeSpan.FromSeconds(1));
        VoltaAoLogin(navegador, await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin))), "entrada-vencida", jaTinhaSaido: true);
        Assert.Equal(0, Ponte.Chamadas("/mfa/verify"));
    }

    [Fact]
    public async Task Mfa_token_que_o_identity_esqueceu_leva_o_cadastro_ao_login()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        foreach (var chave in Redis.GetServers()[0].Keys(pattern: "mfa:token:*"))
            await Redis.GetDatabase().KeyDeleteAsync(chave);
        VoltaAoLogin(navegador, await navegador.GetAsync(url), "entrada-vencida");
    }

    [Theory]
    [InlineData("desistir")]
    [InlineData("outro login")]
    [InlineData("outro login com senha errada")]
    public async Task Login_pendente_some_ao_desistir_e_ao_comecar_outro(string caso)
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin, Destino);
        var antigo = navegador.Cookies[Pendente];
        var tela = await navegador.GetAsync(url);
        if (caso == "desistir")
            Assert.Equal((302, "/entrar" + Volta), StatusEDestino(await navegador.PreencherAsync(url, tela, ("Acao", "desistir"))));
        else
            await navegador.EntrarAsync(Email, caso == "outro login" ? Senha : SenhaErrada);
        Assert.DoesNotContain(Pendente, navegador.Cookies.Keys);

        // Nem o cookie guardado vale mais.
        var guardado = Abrir(SegundoFator.NovoIp());
        guardado.Cookies[Pendente] = antigo;
        guardado.Cookies["__Host-ma_formulario"] = navegador.Cookies["__Host-ma_formulario"];
        VoltaAoLogin(guardado, await guardado.PreencherAsync(url, tela, ("Codigo", Codigo(Admin))), "entrada-vencida", Destino, jaTinhaSaido: true);
        Assert.Equal(0, Ponte.Chamadas("/mfa/verify"));
    }

    // ---- mais de uma aba, resposta perdida e saída ----

    private Navegador OutraAba(Navegador navegador) => new(Cliente(Gateway), "198.51.100.20") { Cookies = new(navegador.Cookies) };

    /// <summary>O navegador aceita o nome com um espaço destes na frente, de qualquer subdomínio: não é o <c>__Host-</c>.</summary>
    [Theory]
    [InlineData('\u2000')]
    [InlineData('\u00A0')]
    [InlineData('\u0085')]
    [InlineData('\u3000')]
    public async Task Cookie_plantado_com_espaco_unicode_nao_toma_o_lugar_do_verdadeiro(char espaco)
    {
        await CriarComSegundoFatorAsync();
        await CriarAdminAsync("atacante@example.test");
        var atacante = Abrir(SegundoFator.NovoIp());
        await SenhaCertaAsync(atacante, "atacante@example.test");

        // Sozinho não é login pendente nenhum.
        var vitima = Abrir(SegundoFator.NovoIp());
        vitima.Cookies[espaco + Pendente] = atacante.Cookies[Pendente];
        Assert.Equal((302, "/entrar?aviso=entrada-vencida"), StatusEDestino(await vitima.GetAsync("/entrar/configurar")));

        // Depois do verdadeiro, não o esconde.
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        navegador.Cookies[espaco + Pendente] = "lixo";
        Assert.Equal((302, "/"), StatusEDestino(await navegador.PreencherAsync(url, await navegador.GetAsync(url), ("Codigo", Codigo(Admin)))));
        navegador.Cookies[espaco + Navegador.Sessao] = "lixo";
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        var intruso = Abrir();
        intruso.Cookies[espaco + Navegador.Sessao] = navegador.Cookies[Navegador.Sessao];
        Assert.Equal((302, "/entrar"), StatusEDestino(await intruso.GetAsync("/")));
    }

    [Fact]
    public async Task Resposta_de_um_envio_antigo_nao_apaga_o_login_novo_de_outra_aba()
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        var tela = await navegador.GetAsync(url);
        var antiga = OutraAba(navegador);
        await SenhaCertaAsync(navegador, Admin); // na aba nova: o login anterior sai

        var resposta = await antiga.PreencherAsync(url, tela, ("Codigo", "123456"));
        Assert.Equal((302, "/entrar?aviso=entrada-vencida"), StatusEDestino(resposta));
        Assert.DoesNotContain(Pendente, resposta.Cabecalho("Set-Cookie"));
        // Se a resposta mexesse no cookie, seria no do login novo, que segue valendo.
        Assert.Equal((302, "/"), StatusEDestino(await navegador.PreencherAsync(url, await navegador.GetAsync(url), ("Codigo", Codigo(Admin)))));
    }

    [Theory]
    [InlineData("/mfa/confirm")]
    [InlineData("/me/projects")]
    public async Task Desistir_durante_a_conclusao_mantem_a_sessao_que_ja_havia(string momento)
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var formulario = Navegador.Campos(await navegador.GetAsync("/entrar"), Admin, Senha);
        await navegador.EntrarAsync(Email, Senha);
        var url = (await navegador.PostAsync("/entrar", formulario)).Destino!;
        var tela = await navegador.GetAsync(url);
        LerAparelho(Admin, tela);
        var outraAba = OutraAba(navegador);
        Ponte.Depois = async rota =>
        {
            if (rota.EndsWith(momento))
                Assert.Equal((302, "/entrar"), StatusEDestino(await outraAba.PreencherAsync(url, tela, ("Acao", "desistir"))));
        };
        var pronto = await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)));
        Ponte.Depois = _ => Task.CompletedTask;
        Assert.Equal(10, Recuperacao(pronto).Length); // o aparelho já ficou cadastrado
        Assert.Contains("entre de novo", pronto.Html);
        Assert.Contains("Pessoa Teste", (await navegador.GetAsync("/")).Html);
        Assert.Single(SessoesNoRedis());
        Assert.Equal(1, await SessoesNoIdentityAsync());
    }

    [Fact]
    public async Task Sair_esquece_o_login_pendente_e_os_codigos_dele()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        var codigo = Codigo(Admin);
        Assert.Equal(10, Recuperacao(await navegador.PreencherAsync(url, tela, ("Codigo", codigo))).Length);
        var guardado = OutraAba(navegador);
        await navegador.SairAsync();
        Assert.DoesNotContain(Pendente, navegador.Cookies.Keys);

        // Nem com os cookies de antes.
        foreach (var aba in new[] { navegador, guardado })
        {
            var repetido = await aba.PreencherAsync(url, tela, ("Codigo", codigo));
            Assert.Equal((302, "/entrar?aviso=entrada-vencida"), StatusEDestino(repetido));
            Assert.Empty(Recuperacao(repetido));
        }

        Assert.Empty(SessoesNoRedis());
    }

    [Fact]
    public async Task Confirm_sem_resposta_que_ja_valeu_leva_ao_login_com_o_aviso_do_aplicativo()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador, voltar: Destino);
        // Uma recusa comum, antes, não muda nada.
        Assert.Equal(401, (await navegador.PreencherAsync(url, tela, ("Codigo", "123456"))).Status);
        Ponte.Depois = rota => rota.EndsWith("/mfa/confirm") ? throw new HttpRequestException("a resposta se perdeu") : Task.CompletedTask;
        var codigo = Codigo(Admin);
        Assert.Equal(503, (await navegador.PreencherAsync(url, tela, ("Codigo", codigo))).Status);
        Ponte.Depois = _ => Task.CompletedTask;

        var recusado = await navegador.PreencherAsync(url, tela, ("Codigo", codigo));
        VoltaAoLogin(navegador, recusado, "aparelho-incerto", Destino);
        var login = await navegador.GetAsync(recusado.Destino!);
        Assert.Contains("role=\"status\"", login.Html);
        Assert.Contains("Minha conta", login.Html);
        Assert.Contains("código dele", login.Texto);
        url = await SenhaCertaAsync(navegador, Admin);
        Assert.Equal("/entrar/codigo", url);
        Assert.Equal((302, "/"), StatusEDestino(await navegador.PreencherAsync(url, await navegador.GetAsync(url), ("Codigo", Codigo(Admin)))));
    }

    [Fact]
    public async Task Confirm_que_nao_chegou_ao_identity_pode_ser_reenviado()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        Ponte.Fora = rota => rota.EndsWith("/mfa/confirm");
        var codigo = Codigo(Admin);
        Assert.Equal(503, (await navegador.PreencherAsync(url, tela, ("Codigo", codigo))).Status);
        Ponte.Fora = _ => false;
        Assert.Equal(10, Recuperacao(await navegador.PreencherAsync(url, tela, ("Codigo", codigo))).Length);
    }

    [Fact]
    public async Task Verify_sem_resposta_nao_fala_em_aplicativo_cadastrado()
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        var tela = await navegador.GetAsync(url);
        Ponte.Fora = _ => true;
        Assert.Equal(503, (await navegador.PreencherAsync(url, tela, ("Codigo", "123456"))).Status);
        Ponte.Fora = _ => false;
        Assert.Equal(401, (await navegador.PreencherAsync(url, tela, ("Codigo", "123456"))).Status);
    }

    /// <summary>
    /// O login vence entre a procura e a entrega. O instante é curto demais para acertar de fora: o encerramento é chamado
    /// direto, com o login ainda na tabela.
    /// </summary>
    [Fact]
    public async Task Sessao_ja_encerrada_nao_e_entregue_ao_envio_repetido()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador);
        var pedido = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
        pedido.Headers.Cookie = $"{Pendente}={navegador.Cookies[Pendente]}";
        var login = Gateway.Services.GetRequiredService<PendingLogins>().Find(pedido)!;
        var codigo = Codigo(Admin);
        using var fechar = new CancellationTokenSource();
        Ponte.PrazoReal = true; // a desistência chega à chamada ao Identity
        Ponte.Depois = async rota =>
        {
            if (!rota.EndsWith("/mfa/confirm"))
                return;
            await fechar.CancelAsync();
            Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Total > 0)));
        };
        var fechado = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["Codigo"] = codigo, [Navegador.Token] = Navegador.LerToken(tela) })
        };
        fechado.Headers.Add("Origin", Publico);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navegador.EnviarAsync(fechado, [], fechar.Token));
        Assert.True(await EsperarAsync(() => Task.FromResult(login.Answer != null)));
        typeof(PendingLogin).GetMethod("Discard", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(login, null);

        VoltaAoLogin(navegador, await navegador.PreencherAsync(url, tela, ("Codigo", codigo)), "entrada-vencida");
        Assert.True(await EsperarAsync(async () => SessoesNoRedis().Length == 0 && await SessoesNoIdentityAsync() == 0));
    }

    [Theory]
    [InlineData("projetos")]
    [InlineData("redis")]
    public async Task Codigo_certo_cuja_sessao_nao_abre_encerra_o_login_pendente(string fora)
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(navegador, Admin);
        var tela = await navegador.GetAsync(url);
        if (fora == "projetos")
            Ponte.Fora = rota => rota.EndsWith("/me/projects");
        else
            Pausa.AntesDeCriar = () => throw new StackExchange.Redis.RedisConnectionException(StackExchange.Redis.ConnectionFailureType.UnableToConnect, "fora");
        Assert.Equal(503, (await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)))).Status);
        Assert.DoesNotContain(Pendente, navegador.Cookies.Keys);
        Assert.Equal(0, await SessoesNoIdentityAsync());

        // O mfa_token já foi gasto: insistir só daria "código incorreto".
        (Ponte.Fora, Pausa.AntesDeCriar) = (_ => false, () => { });
        Assert.Equal((302, "/entrar?aviso=entrada-vencida"), StatusEDestino(await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)))));
        Assert.Equal(1, Ponte.Chamadas("/mfa/verify"));
    }

    [Fact]
    public async Task Prazo_do_login_pendente_conta_do_envio_e_nao_da_resposta()
    {
        await CriarComSegundoFatorAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        Ponte.Depois = rota =>
        {
            if (rota.EndsWith("/auth/login"))
                Relogio.Advance(TimeSpan.FromSeconds(8));
            return Task.CompletedTask;
        };
        var url = await SenhaCertaAsync(navegador, Admin);
        Relogio.Advance(TimeSpan.FromSeconds(291));
        Assert.Equal(200, (await navegador.GetAsync(url)).Status);
        Relogio.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((302, "/entrar?aviso=entrada-vencida"), StatusEDestino(await navegador.GetAsync(url)));
    }

    // ---- senha temporária ----

    [Fact]
    public async Task AC_002_5_senha_temporaria_e_trocada_antes_de_criar_a_sessao()
    {
        await CriarTemporariaAsync("temporaria@example.test");
        await CriarProjetoAsync("planner", "Planner", Planner);
        var navegador = Abrir();
        var login = await navegador.EntrarAsync("temporaria@example.test", Senha, Destino);
        Assert.Equal((302, "/trocar-senha" + Volta), StatusEDestino(login));
        Assert.DoesNotContain(Pendente, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());

        var tela = await navegador.GetAsync(login.Destino!);
        Assert.Contains("sessões", tela.Html);
        Assert.DoesNotContain("temporaria@", tela.Html);
        Assert.DoesNotContain(Senha, tela.Html);
        var pronto = await navegador.PreencherAsync(login.Destino!, tela, ("Email", "temporaria@example.test"), ("Atual", Senha), ("Nova", SenhaNova));
        Assert.Equal((302, "/entrar?aviso=senha-nova&voltar=" + Uri.EscapeDataString(Destino)), StatusEDestino(pronto));
        Assert.Empty(SessoesNoRedis());

        // O formulário vai para o endereço atual, com o aviso e o voltar.
        var entrada = await navegador.GetAsync(pronto.Destino!);
        Assert.Contains("Senha nova salva", entrada.Html);
        Assert.Equal(401, (await navegador.PostAsync(pronto.Destino!, Navegador.Campos(entrada, "temporaria@example.test", Senha))).Status);
        var certa = await navegador.PostAsync(pronto.Destino!, Navegador.Campos(entrada, "temporaria@example.test", SenhaNova));
        Assert.Equal(302, certa.Status);
        Assert.Contains(Navegador.Sessao, navegador.Cookies.Keys);
    }

    [Fact]
    public async Task Trocar_a_senha_encerra_a_sessao_deste_navegador()
    {
        await CriarTemporariaAsync("temporaria@example.test");
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        var tela = await navegador.GetAsync("/trocar-senha");
        // Errar não desloga.
        Assert.Equal(401, (await navegador.PreencherAsync("/trocar-senha", tela, ("Email", "temporaria@example.test"), ("Atual", SenhaErrada), ("Nova", SenhaNova))).Status);
        Assert.Single(SessoesNoRedis());

        var pronto = await navegador.PreencherAsync("/trocar-senha", tela, ("Email", "temporaria@example.test"), ("Atual", Senha), ("Nova", SenhaNova));
        Assert.Equal((302, "/entrar?aviso=senha-nova"), StatusEDestino(pronto));
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());
        Assert.Equal(0, await SessoesNoIdentityAsync());
        Assert.Equal(200, (await navegador.GetAsync(pronto.Destino!)).Status);
    }

    [Fact]
    public async Task Trocar_senha_recusa_igual_e_mostra_a_regra_ao_lado_do_campo()
    {
        await CriarTemporariaAsync("temporaria@example.test");
        await CriarContaAsync(Guid.NewGuid(), "suspensa@example.test",
            u => (u.Status, u.MustChangePassword, u.TemporaryPasswordExpiresAt) = (UserStatus.SUSPENDED, true, Relogio.GetUtcNow().AddHours(1)));
        async Task<(int, string)> TrocarAsync(string email, string atual, string nova)
        {
            var navegador = Abrir();
            var tela = await navegador.GetAsync("/trocar-senha");
            var pagina = await navegador.PreencherAsync("/trocar-senha", tela, ("Email", email), ("Atual", atual), ("Nova", nova));
            Assert.DoesNotContain(atual, pagina.Html);
            Assert.DoesNotContain(nova, pagina.Html);
            return (pagina.Status, pagina.Html.Replace(Navegador.LerToken(pagina), "TOKEN").Replace($"value=\"{email}\"", "EMAIL"));
        }

        // Sem senha temporária pendente, o Identity recusa mesmo a senha certa: a tela aponta o caminho por e-mail.
        var recusa = await TrocarAsync("temporaria@example.test", SenhaErrada, SenhaNova);
        Assert.Equal(401, recusa.Item1);
        Assert.Contains("href=\"/esqueci\"", recusa.Item2);
        Assert.Equal(recusa, await TrocarAsync(Email, Senha, SenhaNova));
        Assert.Equal(recusa, await TrocarAsync("ninguem@example.test", Senha, SenhaNova));
        Assert.Equal(recusa, await TrocarAsync("suspensa@example.test", Senha, SenhaNova));
        Assert.Equal(recusa, await TrocarAsync("temporaria@example.test", "curta", SenhaNova));

        foreach (var fraca in new[] { "curta", "semnumeronemsimbolo", Senha })
        {
            var (status, html) = await TrocarAsync("temporaria@example.test", Senha, fraca);
            Assert.Equal(422, status);
            Assert.Matches("id=\"nova\"[^>]*aria-invalid=\"true\"", html);
            Assert.Contains("12 a 128 caracteres", html);
        }

        var (emailInvalido, comEmail) = await TrocarAsync("isto-nao-e-email", Senha, SenhaNova);
        Assert.Equal(422, emailInvalido);
        Assert.Matches("id=\"email\"[^>]*aria-invalid=\"true\"", comEmail);
        Assert.Equal(422, (await TrocarAsync("", Senha, SenhaNova + "x")).Item1);
    }

    // ---- redefinição e convite ----

    [Fact]
    public async Task AC_002_7_redefinicao_pela_tela_troca_a_senha_e_termina_no_login()
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        var pedido = await navegador.PreencherAsync("/esqueci" + Volta, await navegador.GetAsync("/esqueci" + Volta), ("Email", Email));
        Assert.Equal(200, pedido.Status);
        Assert.Contains($"href=\"/redefinir{Volta}\"", pedido.Html);
        var codigo = await Correio.CodigoAsync(Email);

        var url = "/redefinir" + Volta;
        var tela = await navegador.GetAsync(url);
        var errado = await navegador.PreencherAsync(url, tela, ("Email", Email), ("Codigo", "AAAA-AAAA"), ("Nova", SenhaNova));
        Assert.Equal(401, errado.Status);
        // Senha fraca ou igual à atual não gasta o código, que continua digitado.
        foreach (var ruim in new[] { "fraca", Senha })
        {
            var fraca = await navegador.PreencherAsync(url, tela, ("Email", Email), ("Codigo", codigo), ("Nova", ruim));
            Assert.Equal(422, fraca.Status);
            Assert.Matches("id=\"nova\"[^>]*aria-invalid=\"true\"", fraca.Html);
            Assert.Contains($"value=\"{codigo}\"", fraca.Html);
            Assert.DoesNotContain(ruim, fraca.Html);
        }

        Assert.Single(SessoesNoRedis());
        var pronto = await navegador.PreencherAsync(url, tela, ("Email", Email), ("Codigo", codigo.Replace("-", " ").ToLowerInvariant()), ("Nova", SenhaNova));
        Assert.Equal((302, "/entrar?aviso=senha-nova&voltar=" + Uri.EscapeDataString(Destino)), StatusEDestino(pronto));
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());

        var entrada = await navegador.GetAsync(pronto.Destino!);
        Assert.Contains("Senha nova salva", entrada.Html);
        // O corte do Identity vale até o fim do segundo da redefinição, e o relógio do teste está parado.
        Relogio.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((302, Destino), StatusEDestino(await navegador.PostAsync(pronto.Destino!, Navegador.Campos(entrada, Email, SenhaNova))));
    }

    [Fact]
    public async Task Esqueci_mostra_a_mesma_mensagem_para_email_inexistente()
    {
        await CriarContaAsync(Guid.NewGuid(), "suspensa@example.test", u => u.Status = UserStatus.SUSPENDED);
        async Task<string> PedirAsync(string email)
        {
            var navegador = Abrir();
            var pagina = await navegador.PreencherAsync("/esqueci", await navegador.GetAsync("/esqueci"), ("Email", email));
            Assert.Equal(200, pagina.Status);
            Assert.DoesNotContain(email, pagina.Html);
            return pagina.Html;
        }

        var existe = await PedirAsync(Email);
        Assert.Contains("Se houver uma conta", existe);
        Assert.Equal(existe, await PedirAsync("ninguem@example.test"));
        Assert.Equal(existe, await PedirAsync("suspensa@example.test"));
        for (var i = 0; i < 4; i++) // o limite de pedidos por e-mail também não aparece
            Assert.Equal(existe, await PedirAsync(Email));
        await Correio.CodigoAsync(Email);
        Assert.All(Correio.Enviados, e => Assert.Equal(Email, e.Email));

        var invalido = Abrir();
        var tela = await invalido.PreencherAsync("/esqueci", await invalido.GetAsync("/esqueci"), ("Email", "isto-nao-e-email"));
        Assert.Equal(422, tela.Status);
        Assert.Matches("id=\"email\"[^>]*aria-invalid=\"true\"", tela.Html);
    }

    [Fact]
    public async Task AC_002_7_convite_pela_tela_leva_o_convidado_ao_portal()
    {
        const string convidado = "convidado@example.test";
        await CriarAdminAsync();
        var admin = Abrir(SegundoFator.NovoIp());
        await CadastrarAsync(admin);
        var sessao = await new GatewaySessions(Redis, Relogio).GetAsync(admin.Cookies[Navegador.Sessao], default);
        using var api = Identity.CreateClient();
        api.DefaultRequestHeaders.Authorization = new("Bearer", sessao!.AccessToken);
        var criada = await api.PostAsJsonAsync("/api/v1/users", new { email = convidado, name = "Convidada", platform_role = "NONE" });
        Assert.Equal(HttpStatusCode.Created, criada.StatusCode);
        var codigo = await Correio.CodigoAsync(convidado);

        // O e-mail não tem link: a tela é alcançada pelo login.
        var navegador = Abrir();
        Assert.Contains("href=\"/convite\"", (await navegador.GetAsync("/entrar")).Html);
        var tela = await navegador.GetAsync("/convite");
        Assert.Equal(401, (await navegador.PreencherAsync("/convite", tela, ("Email", convidado), ("Codigo", "AAAA-AAAA"), ("Nova", SenhaNova))).Status);
        var fraca = await navegador.PreencherAsync("/convite", tela, ("Email", convidado), ("Codigo", codigo), ("Nova", "fraca"));
        Assert.Equal(422, fraca.Status);
        Assert.Matches("id=\"nova\"[^>]*aria-invalid=\"true\"", fraca.Html);

        var pronto = await navegador.PreencherAsync("/convite", tela, ("Email", convidado), ("Codigo", codigo), ("Nova", SenhaNova));
        Assert.Equal((302, "/entrar?aviso=senha-nova"), StatusEDestino(pronto));
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Equal((302, "/"), StatusEDestino(await navegador.EntrarAsync(convidado, SenhaNova)));
        Assert.Contains("Convidada", (await navegador.GetAsync("/")).Html);

        // Usado, não vale de novo.
        Assert.Equal(401, (await Abrir().EnviarConviteAsync(convidado, codigo, SenhaNova + "x")).Status);
    }

    // ---- comum a todas as telas ----

    public static TheoryData<string> Telas => ["/entrar/codigo", "/entrar/configurar", "/trocar-senha", "/esqueci", "/redefinir", "/convite"];

    /// <summary>A tela aberta, com o login pendente que ela pedir.</summary>
    private async Task<(Navegador Navegador, Pagina Tela)> AbrirTelaAsync(string rota)
    {
        var navegador = Abrir(SegundoFator.NovoIp());
        if (rota == "/entrar/codigo") await CriarComSegundoFatorAsync();
        if (rota == "/entrar/configurar") await CriarAdminAsync();
        if (rota.StartsWith("/entrar/")) await SenhaCertaAsync(navegador, Admin);
        Ponte.Pedidos.Clear();
        var tela = await navegador.GetAsync(rota);
        Assert.Equal(200, tela.Status);
        return (navegador, tela);
    }

    private static readonly (string, string)[] Preenchido =
        [("Email", Email), ("Atual", Senha), ("Nova", SenhaNova), ("Codigo", "123456")];

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Telas_funcionam_sem_javascript_e_com_campos_rotulados(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var respostas = new[] { tela, await navegador.PreencherAsync(rota, tela, ("Email", "x"), ("Atual", "x"), ("Nova", "x"), ("Codigo", "x")) };
        foreach (var pagina in respostas)
        {
            Assert.DoesNotContain("<script", pagina.Html);
            Assert.DoesNotContain("style=", pagina.Html);
            Assert.StartsWith("default-src 'none'; style-src 'self'; img-src 'self'; ", pagina.Cabecalho("Content-Security-Policy"));
            Assert.Contains("no-store", pagina.Cabecalho("Cache-Control"));
            var campos = Regex.Matches(pagina.Html, "<input(?![^>]*type=\"hidden\")[^>]*>").Select(m => m.Value).ToList();
            Assert.NotEmpty(campos);
            foreach (var campo in campos)
            {
                Assert.Contains($"<label for=\"{Regex.Match(campo, " id=\"([^\"]+)\"").Groups[1].Value}\">", pagina.Html);
                Assert.Matches("autocomplete=\"(username|current-password|new-password|one-time-code|off)\"", campo);
                foreach (var id in Regex.Match(campo, "aria-describedby=\"([^\"]*)\"").Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    Assert.Contains($"id=\"{id}\"", pagina.Html);
            }

            // Um foco só. No cadastro, a tela abre no começo: o foco no campo esconderia o QR em um celular.
            Assert.Equal(rota == "/entrar/configurar" && pagina == tela ? 0 : 1, campos.Count(c => c.Contains("autofocus")));
        }

        Assert.Contains("role=\"alert\"", respostas[1].Html);
        Assert.Contains("<title>Erro", respostas[1].Html);
    }

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Formulario_vencido_e_origem_alheia_nao_chegam_ao_identity(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        Ponte.Pedidos.Clear();
        foreach (var origem in new[] { "https://planner.exemplo.test", "null", null })
        {
            var campos = Preenchido.Append((Navegador.Token, Navegador.LerToken(tela))).ToDictionary(c => c.Item1, c => c.Item2);
            Assert.Equal(403, (await navegador.PostAsync(rota, campos, origem)).Status);
        }

        var vencido = await navegador.PostAsync(rota, Preenchido.Append((Navegador.Token, "lixo")).ToDictionary(c => c.Item1, c => c.Item2));
        Assert.Equal(400, vencido.Status);
        Assert.Contains("ente de novo", vencido.Html);
        Assert.Contains("<form", vencido.Html);
        Assert.DoesNotContain(Senha, vencido.Html);
        Assert.Empty(Ponte.Pedidos);
        Assert.NotEqual(400, (await navegador.PreencherAsync(rota, vencido, Preenchido)).Status);
    }

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Telas_entram_no_limite_de_envios(string rota)
    {
        // A mesma cota do login: os envios de uma tela gastam os da outra.
        var ip = SegundoFator.NovoIp();
        for (var i = 0; i < 20; i++)
            Assert.NotEqual(429, (await Abrir(ip).PostAsync(i % 2 == 0 ? rota : "/entrar", [])).Status);
        var barrado = await Abrir(ip).PostAsync(rota + Volta, []);
        Assert.Equal(429, barrado.Status);
        Assert.Contains("Muitas tentativas", barrado.Html);
        Assert.Contains($"href=\"{rota}{Volta}\"", barrado.Html);
        Assert.Equal(429, (await Abrir(ip).PostAsync("/entrar", [])).Status);
    }

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Identity_fora_tem_mensagem_propria_e_deixa_tentar_de_novo(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        Ponte.Fora = _ => true;
        var fora = await navegador.PreencherAsync(rota, tela, Preenchido);
        Assert.Equal(503, fora.Status);
        Assert.Contains("fora do ar", fora.Html);
        Assert.Contains("<form", fora.Html);
        Assert.DoesNotContain("incorret", fora.Html);
        Ponte.Fora = _ => false;
        Assert.NotEqual(503, (await navegador.PreencherAsync(rota, fora, Preenchido)).Status);
    }

    [Theory]
    [InlineData("codigo")]
    [InlineData("configurar")]
    public async Task Limite_do_identity_tem_mensagem_propria(string etapa)
    {
        if (etapa == "codigo") await CriarComSegundoFatorAsync(); else await CriarAdminAsync();
        var ip = SegundoFator.NovoIp();
        var navegador = Abrir(ip);
        var url = await SenhaCertaAsync(navegador, Admin);
        var tela = etapa == "codigo" ? await navegador.GetAsync(url) : null;
        // A cota do segundo fator é do Identity: 20 pedidos em 15 minutos por origem.
        using var api = Identity.CreateClient();
        for (var i = 0; i < 20; i++)
            await SegundoFator.PostAsync(api, "verify", new { mfa_token = "x", code = "1" }, ip);

        var barrado = tela == null ? await navegador.GetAsync(url) : await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)));
        Assert.Equal(429, barrado.Status);
        Assert.Contains("15 minutos", barrado.Html);
        Assert.DoesNotContain("incorret", barrado.Html);
        Assert.DoesNotContain("fora do ar", barrado.Html);
        Assert.Contains(Pendente, navegador.Cookies.Keys);
    }

    [Fact]
    public async Task Avisos_do_login_vem_de_uma_lista_fixa()
    {
        var navegador = Abrir();
        foreach (var (aviso, texto) in new[]
                 {
                     ("senha-nova", "Senha nova salva"), ("entrada-vencida", "Entre de novo"), ("codigos-esgotados", "errados demais"),
                     ("aparelho-incerto", "pode já estar cadastrado")
                 })
            Assert.Contains(texto, (await navegador.GetAsync("/entrar?aviso=" + aviso)).Texto);
        foreach (var texto in new[] { "Ligue+para+0800", "senha-nova&aviso=x", "" })
        {
            var tela = await navegador.GetAsync("/entrar?aviso=" + texto);
            Assert.Equal(200, tela.Status);
            Assert.DoesNotContain("role=\"status\"", tela.Html);
            Assert.DoesNotContain("0800", tela.Html);
        }
    }

    [Fact]
    public async Task Todas_as_telas_sao_alcancaveis_pelo_login_com_o_endereco_de_volta()
    {
        var navegador = Abrir();
        var login = await navegador.GetAsync("/entrar" + Volta);
        foreach (var rota in new[] { "/trocar-senha", "/esqueci", "/convite" })
        {
            Assert.Contains($"href=\"{rota}{Volta}\"", login.Html);
            Assert.Contains($"href=\"/entrar{Volta}\"", (await navegador.GetAsync(rota + Volta)).Html);
        }

        Assert.Contains($"href=\"/redefinir{Volta}\"", (await navegador.GetAsync("/esqueci" + Volta)).Html);
    }

    [Fact]
    public async Task Log_das_telas_nao_leva_segredo_codigo_senha_nem_email()
    {
        await CriarAdminAsync();
        await CriarTemporariaAsync("temporaria@example.test");
        var navegador = Abrir(SegundoFator.NovoIp());
        var (url, tela) = await AbrirCadastroAsync(navegador, voltar: Planner + "/marca-do-voltar");
        var pendente = navegador.Cookies[Pendente];
        var codigo = Codigo(Admin);
        await navegador.PreencherAsync(url, tela, ("Codigo", "987654"));
        var pronto = await navegador.PreencherAsync(url, tela, ("Codigo", codigo));
        await navegador.SairAsync();

        var outro = Abrir(SegundoFator.NovoIp());
        await SenhaCertaAsync(outro, Admin);
        tela = await outro.GetAsync("/entrar/codigo");
        Ponte.Fora = _ => true;
        await outro.PreencherAsync("/entrar/codigo", tela, ("Recuperacao", Recuperacao(pronto)[0]));
        Ponte.Fora = _ => false;
        await outro.PreencherAsync("/entrar/codigo", tela, ("Recuperacao", Recuperacao(pronto)[0]));
        foreach (var rota in new[] { "/esqueci", "/redefinir", "/convite", "/trocar-senha" })
        {
            var pessoa = rota == "/trocar-senha" ? "temporaria@example.test" : Email;
            var form = await outro.GetAsync(rota);
            await outro.PreencherAsync(rota, form, ("Email", pessoa), ("Atual", Senha), ("Nova", SenhaNova), ("Codigo", "ZZZZ-9999"));
            Ponte.Fora = _ => true;
            await outro.PreencherAsync(rota, form, ("Email", pessoa), ("Atual", Senha), ("Nova", SenhaNova), ("Codigo", "ZZZZ-9999"));
            Ponte.Fora = _ => false;
        }

        string[] segredos =
        [
            Admin, Email, "temporaria@example.test", Senha, SenhaNova, "marca-do-voltar", pendente, codigo, "987654", "ZZZZ-9999", "ZZZZ9999",
            Chave(await AbrirChaveAsync()), .. Recuperacao(pronto), .. Recuperacao(pronto).Select(c => c.Replace("-", "")),
            Token("secret_base32", "/mfa/enroll"), Token("mfa_token", "/auth/login"), .. outro.Cookies.Values, .. navegador.Cookies.Values
        ];
        Assert.Contains(Logs.Linhas, l => l.StartsWith("Warning"));
        LogSem(segredos);
    }

    private async Task<Pagina> AbrirChaveAsync()
    {
        await CriarAdminAsync("terceiro@example.test");
        return (await AbrirCadastroAsync(Abrir(SegundoFator.NovoIp()), "terceiro@example.test")).Tela;
    }
}

internal static class EnvioDeConvite
{
    public static async Task<Pagina> EnviarConviteAsync(this Navegador navegador, string email, string codigo, string nova) =>
        await navegador.PreencherAsync("/convite", await navegador.GetAsync("/convite"), ("Email", email), ("Codigo", codigo), ("Nova", nova));
}
