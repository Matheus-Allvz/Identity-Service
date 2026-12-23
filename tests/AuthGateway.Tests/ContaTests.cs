using System.Net;
using System.Text.RegularExpressions;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>A tela <c>/conta</c>: sessões, segundo fator e e-mail de quem já entrou.</summary>
[Collection("SharedContainers")]
public class ContaTests(TestcontainersFixture fixture) : TelasTests(fixture)
{
    private const string EmailNovo = "novo@example.test";
    private const string Conta = "/conta", Aparelho = "/conta/aparelho", Confirmar = "/conta/aparelho/confirmar",
        Codigos = "/conta/codigos", Desligar = "/conta/desligar", TrocaDeEmail = "/conta/email", CodigoDoEmail = "/conta/email/codigo";

    public static TheoryData<string> Telas => [Conta, Aparelho, Confirmar, Codigos, Desligar, TrocaDeEmail, CodigoDoEmail];
    public static TheoryData<string> ComCampos => [Aparelho, Confirmar, Codigos, Desligar, TrocaDeEmail, CodigoDoEmail];

    // ---- apoio ----

    private async Task<Navegador> EntrarAsync(string email = Email, string? ip = null)
    {
        var navegador = Abrir(ip ?? SegundoFator.NovoIp());
        Assert.Equal((302, "/"), StatusEDestino(await navegador.EntrarAsync(email, Senha)));
        return navegador;
    }

    private static async Task<Pagina> EnviarAsync(Navegador navegador, string url, params (string, string)[] campos)
    {
        var tela = await navegador.GetAsync(url);
        Assert.Equal((200, url), (tela.Status, url));
        return await navegador.PreencherAsync(url, tela, campos);
    }

    /// <summary>Do pedido ao QR do aparelho novo. Quem já tem um manda o código dele.</summary>
    private async Task<Pagina> AbrirAparelhoAsync(Navegador navegador, string? codigo = null)
    {
        (string, string)[] campos = codigo == null ? [("Senha", Senha)] : [("Senha", Senha), ("Codigo", codigo)];
        Assert.Equal((302, Confirmar), StatusEDestino(await EnviarAsync(navegador, Aparelho, campos)));
        var tela = await navegador.GetAsync(Confirmar);
        Assert.Equal(200, tela.Status);
        return tela;
    }

    /// <summary>Liga o segundo fator pela tela e devolve os códigos de recuperação.</summary>
    private async Task<string[]> LigarAsync(Navegador navegador, string email = Email)
    {
        var tela = await AbrirAparelhoAsync(navegador);
        LerAparelho(email, tela);
        var pronto = await navegador.PreencherAsync(Confirmar, tela, ("Codigo", Codigo(email)));
        Assert.Equal(200, pronto.Status);
        return Recuperacao(pronto);
    }

    /// <summary>A pessoa na tela pedida, com o que ela exige já feito.</summary>
    private async Task<(Navegador Navegador, Pagina Tela)> AbrirTelaAsync(string rota)
    {
        var navegador = await EntrarAsync();
        if (rota is Aparelho or Codigos or Desligar)
            await LigarAsync(navegador);
        if (rota == Confirmar)
            LerAparelho(Email, await AbrirAparelhoAsync(navegador));
        if (rota == CodigoDoEmail)
            await PedirTrocaAsync(navegador);
        var tela = await navegador.GetAsync(rota);
        Assert.Equal(200, tela.Status);
        Ponte.Pedidos.Clear();
        return (navegador, tela);
    }

    /// <summary>O que cada tela aceita: só o envio certo passa.</summary>
    private async Task<(string, string)[]> CertoAsync(string rota) => rota switch
    {
        Confirmar => [("Codigo", Codigo(Email))],
        TrocaDeEmail => [("Email", EmailNovo), ("Senha", Senha)],
        CodigoDoEmail => [("Codigo", await Correio.CodigoAsync(EmailNovo))],
        Conta => [("Sessao", Guid.NewGuid().ToString())],
        _ => [("Senha", Senha), ("Codigo", Codigo(Email))]
    };

    /// <summary>A rota do Identity que o envio da tela chama.</summary>
    private static string Acao(string rota) => rota switch
    {
        Conta => "/sessions",
        Aparelho => "/me/mfa/enroll",
        Confirmar => "/me/mfa/confirm",
        Codigos => "/me/mfa/recovery-codes",
        Desligar => "/me/mfa",
        TrocaDeEmail => "/email-change",
        _ => "/email-change/confirm"
    };

    private static async Task PedirTrocaAsync(Navegador navegador, string email = EmailNovo) =>
        Assert.Equal((302, CodigoDoEmail), StatusEDestino(await EnviarAsync(navegador, TrocaDeEmail, ("Email", email), ("Senha", Senha))));

    private static string[] Sessoes(Pagina tela) =>
        Regex.Matches(tela.Texto, "name=\"Sessao\" value=\"([0-9a-f-]{36})\"").Select(m => m.Groups[1].Value).ToArray();

    private static string[] Itens(Pagina tela) =>
        Regex.Matches(tela.Texto, "<li>.*?</li>", RegexOptions.Singleline).Select(m => m.Value).Where(i => i.Contains("name=\"Sessao\"")).ToArray();

    private static void ErroNoCampo(Pagina tela, string campo)
    {
        Assert.Contains("role=\"alert\"", tela.Texto);
        Assert.Contains("<title>Erro", tela.Texto);
        var comErro = Assert.Single(Regex.Matches(tela.Texto, "<input[^>]*aria-invalid=\"true\"[^>]*>")).Value;
        Assert.Contains($" id=\"{campo}\"", comErro);
        Assert.Contains("autofocus", comErro);
        Assert.Single(Regex.Matches(tela.Texto, "\\sautofocus"));
    }

    private Task RevogarTudoAsync() => ContarAsync(db => db.RefreshTokens.ExecuteUpdateAsync(
        s => s.SetProperty(r => r.Status, RefreshTokenStatus.REVOKED).SetProperty(r => r.RevokedAt, Relogio.GetUtcNow())));

    private async Task<int> ContarAsync(Func<IdentityDbContext, Task<int>> consulta)
    {
        await using var db = Fixture.CreateDbContext();
        return await consulta(db);
    }

    private async Task<bool> TemSegundoFatorAsync(string email = Email) =>
        await ContarAsync(db => db.UserAccounts.CountAsync(u => u.Email == email && u.MfaEnabledAt != null)) == 1;

    private Task<Pagina> VerificarAsync(Navegador navegador) => navegador.EnviarAsync(
        new HttpRequestMessage(HttpMethod.Get, "/verificar?projeto=planner") { Headers = { Host = "planner.exemplo.test" } },
        [("X-Forwarded-Method", "POST"), ("X-Forwarded-Host", "planner.exemplo.test"), ("X-Forwarded-Uri", "/")]);

    /// <summary>O mesmo navegador em outra aba, para dois pedidos ao mesmo tempo.</summary>
    private Navegador OutraAba(Navegador navegador, string ip = "198.51.100.20") => new(Cliente(Gateway), ip) { Cookies = new(navegador.Cookies) };

    /// <summary>Dois envios iguais; a resposta do primeiro só sai do Identity depois de o segundo chegar ao gateway.</summary>
    private async Task<Pagina[]> EnviarDuasVezesAsync(Navegador navegador, string rota, Pagina tela, params (string, string)[] campos)
    {
        var antes = Desistencias.Recebidos;
        Ponte.Depois = async chamada =>
        {
            if (chamada.EndsWith(Acao(rota)))
                Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Recebidos >= antes + 2)));
        };
        var respostas = await Task.WhenAll(navegador.PreencherAsync(rota, tela, campos), OutraAba(navegador).PreencherAsync(rota, tela, campos));
        Ponte.Depois = _ => Task.CompletedTask;
        return respostas;
    }

    // ---- quem entra ----

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Sem_sessao_a_conta_leva_ao_login_e_volta(string rota)
    {
        var navegador = Abrir(SegundoFator.NovoIp());
        var login = "/entrar?voltar=" + Uri.EscapeDataString(rota);
        Assert.Equal((302, login), StatusEDestino(await navegador.GetAsync(rota)));
        Assert.Equal((302, rota), StatusEDestino(await navegador.EntrarAsync(Email, Senha, rota)));
        // Quem já entrou também segue.
        Assert.Equal((302, rota), StatusEDestino(await navegador.GetAsync(login)));
        // O cadastro só existe depois de começado, na tela anterior.
        Assert.Equal(rota == Confirmar || rota is Codigos or Desligar ? 302 : 200, (await navegador.GetAsync(rota)).Status);
    }

    [Theory]
    [InlineData("/conta/../sair")]
    [InlineData("/contas")]
    [InlineData("/conta?a=1")]
    [InlineData("//portal.exemplo.test/conta")]
    [InlineData("https://portal.exemplo.test/conta")]
    [InlineData("/sair")]
    [InlineData("/")]
    public async Task Volta_do_login_so_segue_as_telas_da_conta(string voltar) =>
        Assert.Equal((302, "/?aviso=endereco"), StatusEDestino(await Abrir().EntrarAsync(Email, Senha, voltar)));

    [Fact]
    public async Task Portal_leva_a_conta_e_a_conta_leva_a_troca_de_senha()
    {
        var navegador = await EntrarAsync();
        Assert.Contains("href=\"/conta\"", (await navegador.GetAsync("/")).Texto);
        var tela = await navegador.GetAsync(Conta);
        Assert.Contains("href=\"/\"", tela.Texto);
        Assert.Contains("href=\"/esqueci\"", tela.Texto);
        Assert.Contains("href=\"/conta/email\"", tela.Texto);
        Assert.Contains(Email, tela.Texto);
        Assert.Contains("Pessoa Teste", tela.Texto);
    }

    [Fact]
    public async Task Conta_usa_a_renovacao_do_gateway_e_nao_desloga_depois_de_o_identity_voltar()
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromMinutes(20)); // o token de acesso venceu
        Ponte.Fora = _ => true;
        var fora = await navegador.GetAsync(Conta);
        Assert.Equal(503, fora.Status);
        Assert.Contains("href=\"/conta\"", fora.Texto);
        Ponte.Fora = _ => false;
        Ponte.Pedidos.Clear();

        var telas = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => OutraAba(navegador).GetAsync(Conta)));
        Assert.All(telas, t => Assert.Equal(200, t.Status));
        Assert.Equal(1, Ponte.Chamadas("/auth/refresh"));
        Assert.Single(SessoesNoRedis());
    }

    /// <summary>O portal já conferia a sessão quando ela caiu: a resposta dele não serve para a conta.</summary>
    [Fact]
    public async Task Conta_nao_aproveita_uma_conferencia_que_ja_corria()
    {
        var navegador = await EntrarAsync();
        Relogio.Advance(TimeSpan.FromSeconds(60));
        Task<Pagina>? conta = null;
        Ponte.Depois = async chamada =>
        {
            if (!chamada.EndsWith("/me/projects") || conta != null)
                return;
            await RevogarTudoAsync();
            var leu = false;
            Pausa.DepoisDeLer = () =>
            {
                leu = true;
                return Task.CompletedTask;
            };
            conta = OutraAba(navegador).GetAsync(TrocaDeEmail);
            // Leu a sessão: o passo seguinte dela é a conferência em andamento.
            Assert.True(await EsperarAsync(() => Task.FromResult(leu)));
        };
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        Assert.Equal((302, "/entrar?voltar=%2Fconta%2Femail"), StatusEDestino(await conta!));
    }

    // ---- sessões ----

    [Fact]
    public async Task Sessoes_mostram_inicio_ultima_atividade_origem_e_qual_e_esta()
    {
        var antiga = await EntrarAsync(ip: "198.51.100.31");
        Relogio.Advance(TimeSpan.FromMinutes(20));
        await antiga.GetAsync("/"); // renova: é a última atividade
        Relogio.Advance(TimeSpan.FromMinutes(5));
        var atual = await EntrarAsync(ip: "198.51.100.32");
        await CriarContaAsync(Guid.NewGuid(), "outra@example.test");
        await EntrarAsync("outra@example.test", "198.51.100.33");

        var itens = Itens(await atual.GetAsync(Conta));
        Assert.Equal(2, itens.Length);
        Assert.Contains("Esta sessão", itens[0]); // a atual vem primeiro
        Assert.Contains("198.51.100.32", itens[0]);
        Assert.Contains("02/11/2026 às 19:25", itens[0]);
        Assert.DoesNotContain("Esta sessão", itens[1]);
        Assert.Contains("198.51.100.31", itens[1]);
        Assert.Contains("02/11/2026 às 19:00", itens[1]);
        Assert.Contains("02/11/2026 às 19:20", itens[1]);
        Assert.DoesNotContain("198.51.100.33", string.Concat(itens));
    }

    [Fact]
    public async Task Encerrar_outra_sessao_derruba_so_ela()
    {
        var (atual, outra) = (await EntrarAsync(), await EntrarAsync());
        var tela = await atual.GetAsync(Conta);
        var id = Sessoes(tela)[1];
        for (var i = 0; i < 2; i++) // o envio repetido dá no mesmo
            Assert.Equal((302, "/conta?aviso=sessao-encerrada"), StatusEDestino(await atual.PreencherAsync(Conta, tela, ("Sessao", id))));
        var depois = await atual.GetAsync("/conta?aviso=sessao-encerrada");
        Assert.Contains("role=\"status\"", depois.Texto);
        Assert.Single(Itens(depois));
        Assert.Equal(1, await SessoesNoIdentityAsync());

        Relogio.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal((302, "/entrar"), StatusEDestino(await outra.GetAsync("/")));
        Assert.Equal(200, (await atual.GetAsync("/")).Status);
    }

    [Fact]
    public async Task Sessao_que_caiu_entre_a_lista_e_o_pedido_conta_como_encerrada()
    {
        var (atual, _) = (await EntrarAsync(), await EntrarAsync());
        var tela = await atual.GetAsync(Conta);
        var id = Guid.Parse(Sessoes(tela)[1]);
        Ponte.Depois = chamada => chamada.EndsWith("/sessions")
            ? ContarAsync(db => db.RefreshTokens.Where(r => r.FamilyId == id).ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, RefreshTokenStatus.REVOKED).SetProperty(r => r.RevokedAt, Relogio.GetUtcNow())))
            : Task.CompletedTask;
        Assert.Equal((302, "/conta?aviso=sessao-encerrada"), StatusEDestino(await atual.PreencherAsync(Conta, tela, ("Sessao", id.ToString()))));
        Assert.Equal(1, Ponte.Chamadas("/sessions/" + id));
        Assert.Equal(200, (await atual.GetAsync(Conta)).Status);
    }

    [Fact]
    public async Task Encerrar_a_sessao_atual_equivale_a_sair()
    {
        var (atual, outra) = (await EntrarAsync(), await EntrarAsync());
        var tela = await atual.GetAsync(Conta);
        Assert.Equal((302, "/entrar"), StatusEDestino(await atual.PreencherAsync(Conta, tela, ("Sessao", Sessoes(tela)[0]))));
        Assert.DoesNotContain(Navegador.Sessao, atual.Cookies.Keys);
        Assert.Single(SessoesNoRedis());
        Assert.Equal(1, await SessoesNoIdentityAsync());
        Assert.Equal(200, (await outra.GetAsync(Conta)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // o Identity deixaria o administrador encerrar a de qualquer conta
    public async Task Sessao_de_outra_pessoa_nao_se_encerra_por_aqui(bool administrador)
    {
        var outra = Guid.NewGuid();
        await CriarContaAsync(outra, "outra@example.test");
        var vitima = await EntrarAsync("outra@example.test");
        var alvo = Assert.Single(Sessoes(await vitima.GetAsync(Conta)));
        Navegador navegador;
        if (administrador)
        {
            await CriarAdminAsync();
            navegador = Abrir(SegundoFator.NovoIp());
            await CadastrarAsync(navegador);
        }
        else
        {
            navegador = await EntrarAsync();
        }

        await EnviarAsync(navegador, Conta, ("Sessao", alvo), ("UserId", outra.ToString()), ("user_id", outra.ToString()));
        await EnviarAsync(navegador, Conta, ("Sessao", $"../../{outra}/sessions/{alvo}"));
        await EnviarAsync(navegador, Conta);
        Assert.Equal(2, await SessoesNoIdentityAsync());
        Relogio.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(200, (await vitima.GetAsync("/")).Status);
        Assert.DoesNotContain(Ponte.Pedidos, p => p.Rota.EndsWith(alvo));
    }

    // ---- segundo fator ----

    [Fact]
    public async Task AC_006_5_convidado_liga_e_desliga_o_segundo_fator_pela_conta()
    {
        var (navegador, outra) = (await EntrarAsync(), await EntrarAsync());
        var antes = await navegador.GetAsync(Conta);
        Assert.Contains("href=\"/conta/aparelho\"", antes.Texto);
        Assert.DoesNotContain("href=\"/conta/codigos\"", antes.Texto);
        Assert.DoesNotContain("href=\"/conta/desligar\"", antes.Texto);

        var tela = await AbrirAparelhoAsync(navegador);
        Assert.Contains("<svg", tela.Texto);
        Assert.False(await TemSegundoFatorAsync());
        LerAparelho(Email, tela);
        var pronto = await navegador.PreencherAsync(Confirmar, tela, ("Codigo", Codigo(Email).Insert(3, " ")));
        Assert.Equal(200, pronto.Status);
        Assert.Equal(10, Recuperacao(pronto).Distinct().Count());
        Assert.True(await TemSegundoFatorAsync());

        // O segredo já não está em lugar nenhum, e os códigos não aparecem de novo.
        Assert.Null(NaMemoria(navegador.Cookies[Navegador.Sessao], AccountSubject.Device)!.Enrollment);
        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(await navegador.GetAsync(Confirmar)));

        // Esta sessão continua e já mostra o estado novo; as outras caem.
        Assert.Contains("href=\"/conta/desligar\"", (await navegador.GetAsync(Conta)).Texto);
        Assert.Equal(1, await SessoesNoIdentityAsync());
        Relogio.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal(302, (await outra.GetAsync("/")).Status);

        // O login passa a pedir o código.
        var novo = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(novo, Email);
        Assert.Equal((302, "/"), StatusEDestino(await novo.PreencherAsync(url, await novo.GetAsync(url), ("Codigo", Codigo(Email)))));

        var desligado = await EnviarAsync(navegador, Desligar, ("Senha", Senha), ("Codigo", Codigo(Email)));
        Assert.Equal((302, "/conta?aviso=segundo-fator-desligado"), StatusEDestino(desligado));
        Assert.False(await TemSegundoFatorAsync());
        var depois = await navegador.GetAsync(desligado.Destino!);
        Assert.Contains("role=\"status\"", depois.Texto);
        Assert.DoesNotContain("href=\"/conta/desligar\"", depois.Texto);
        Assert.Equal(1, await SessoesNoIdentityAsync());
        Assert.Equal((302, "/"), StatusEDestino(await Abrir(SegundoFator.NovoIp()).EntrarAsync(Email, Senha)));
    }

    [Fact]
    public async Task AC_006_6_troca_de_aparelho_confirma_senha_e_codigo_e_aposenta_o_antigo()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        var antigos = await CadastrarAsync(navegador);
        Relogio.Advance(TimeSpan.FromSeconds(90));

        var tela = await AbrirAparelhoAsync(navegador, Codigo(Admin));
        var doAntigo = Codigo(Admin);
        // O aparelho antigo não confirma o novo e segue valendo até a confirmação.
        Assert.Equal(401, (await navegador.PreencherAsync(Confirmar, tela, ("Codigo", doAntigo))).Status);
        LerAparelho(Admin, tela);
        var pronto = await navegador.PreencherAsync(Confirmar, tela, ("Codigo", Codigo(Admin)));
        var novos = Recuperacao(pronto);
        Assert.Equal(10, novos.Length);
        Assert.Empty(novos.Intersect(antigos));
        Assert.Equal(200, (await navegador.GetAsync(Conta)).Status);

        var outro = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(outro, Admin);
        tela = await outro.GetAsync(url);
        Assert.Equal(401, (await outro.PreencherAsync(url, tela, ("Codigo", doAntigo))).Status);
        Assert.Equal(401, (await outro.PreencherAsync(url, tela, ("Recuperacao", antigos[0]))).Status);
        Assert.Equal((302, "/"), StatusEDestino(await outro.PreencherAsync(url, tela, ("Codigo", Codigo(Admin)))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // quem perdeu o aparelho usa um código de recuperação
    public async Task AC_006_6_novos_codigos_de_recuperacao_substituem_os_antigos(bool comRecuperacao)
    {
        var navegador = await EntrarAsync();
        var antigos = await LigarAsync(navegador);
        var tela = await navegador.GetAsync(Codigos);
        var pronto = await navegador.PreencherAsync(Codigos, tela, ("Senha", Senha),
            ("Codigo", comRecuperacao ? antigos[0].Replace("-", " ").ToLowerInvariant() : Codigo(Email)));
        Assert.Equal(200, pronto.Status);
        var novos = Recuperacao(pronto);
        Assert.Equal(10, novos.Distinct().Count());
        Assert.Empty(novos.Intersect(antigos));
        Assert.Empty(Recuperacao(await navegador.GetAsync(Codigos)));

        var outro = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(outro, Email);
        tela = await outro.GetAsync(url);
        Assert.Equal(401, (await outro.PreencherAsync(url, tela, ("Recuperacao", antigos[1]))).Status);
        Assert.Equal((302, "/"), StatusEDestino(await outro.PreencherAsync(url, tela, ("Recuperacao", novos[0]))));
    }

    [Fact]
    public async Task Administrador_nao_desliga_nem_por_fora_da_tela()
    {
        await CriarAdminAsync();
        var navegador = Abrir(SegundoFator.NovoIp());
        await CadastrarAsync(navegador);
        var conta = await navegador.GetAsync(Conta);
        Assert.DoesNotContain("href=\"/conta/desligar\"", conta.Texto);
        Assert.Contains("Administrador não pode desligar", conta.Texto);
        Assert.Contains("href=\"/conta/codigos\"", conta.Texto);
        var direto = await navegador.GetAsync(Desligar);
        Assert.Contains("Administrador não pode desligar", direto.Texto);
        Assert.DoesNotContain("<form", direto.Texto);

        var forcado = await navegador.PreencherAsync(Desligar, await navegador.GetAsync(Codigos), ("Senha", Senha), ("Codigo", Codigo(Admin)));
        Assert.Equal(409, forcado.Status);
        Assert.Contains("Administrador não pode desligar", forcado.Texto);
        Assert.DoesNotContain("fora do ar", forcado.Texto);
        Assert.True(await TemSegundoFatorAsync(Admin));
        Assert.Equal(200, (await navegador.GetAsync(Conta)).Status);
    }

    [Fact]
    public async Task Recarregar_o_cadastro_mostra_o_mesmo_qr_e_so_nesta_sessao()
    {
        var (navegador, outra) = (await EntrarAsync(), await EntrarAsync());
        var tela = await AbrirAparelhoAsync(navegador);
        Assert.Equal(Chave(tela), Chave(await navegador.GetAsync(Confirmar)));
        Assert.Equal(1, Ponte.Chamadas("/me/mfa/enroll"));
        Assert.Contains(Pages.ConfigurarModel.Desenhar(Token("otpauth_uri", "/me/mfa/enroll")), tela.Texto);
        Assert.DoesNotContain("otpauth", tela.Texto);
        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(await outra.GetAsync(Confirmar)));

        // Sair e entrar de novo é outra sessão.
        await navegador.SairAsync();
        await navegador.EntrarAsync(Email, Senha);
        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(await navegador.GetAsync(Confirmar)));
    }

    [Fact]
    public async Task Cadastro_vence_em_5_minutos_e_no_quinto_codigo_errado()
    {
        var navegador = await EntrarAsync();
        var tela = await AbrirAparelhoAsync(navegador);
        Relogio.Advance(TimeSpan.FromSeconds(299));
        Assert.Equal(200, (await navegador.GetAsync(Confirmar)).Status);
        Relogio.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(await navegador.PreencherAsync(Confirmar, tela, ("Codigo", "123456"))));
        Assert.Equal(0, Ponte.Chamadas("/me/mfa/confirm"));

        tela = await AbrirAparelhoAsync(navegador);
        for (var i = 0; i < 4; i++)
            Assert.Equal(401, (await navegador.PreencherAsync(Confirmar, tela, ("Codigo", "12345" + i))).Status);
        var quinto = await navegador.PreencherAsync(Confirmar, tela, ("Codigo", "123459"));
        Assert.Equal((302, "/conta?aviso=codigos-esgotados"), StatusEDestino(quinto));
        Assert.Contains("role=\"status\"", (await navegador.GetAsync(quinto.Destino!)).Texto);
        Assert.Equal(302, (await navegador.GetAsync(Confirmar)).Status);
        Assert.False(await TemSegundoFatorAsync());

        // Recomeçar dá outras cinco tentativas.
        LerAparelho(Email, tela = await AbrirAparelhoAsync(navegador));
        Assert.Equal(401, (await navegador.PreencherAsync(Confirmar, tela, ("Codigo", "123456"))).Status);
        Assert.Equal(200, (await navegador.PreencherAsync(Confirmar, tela, ("Codigo", Codigo(Email)))).Status);
    }

    [Fact]
    public async Task Reinicio_do_gateway_durante_o_cadastro_nao_desloga_e_deixa_recomecar()
    {
        var navegador = await EntrarAsync();
        var tela = await AbrirAparelhoAsync(navegador);
        await Gateway.DisposeAsync();
        await using var novo = SubirGateway();
        var depois = navegador.Trocar(Cliente(novo));
        var perdido = await depois.PreencherAsync(Confirmar, tela, ("Codigo", "123456"));
        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(perdido));
        Assert.Contains("role=\"status\"", (await depois.GetAsync(perdido.Destino!)).Texto);
        Assert.Equal(0, Ponte.Chamadas("/me/mfa/confirm"));
        Assert.Equal(10, (await LigarAsync(depois)).Length);
    }

    // ---- envio repetido ----

    [Theory]
    [InlineData(Confirmar)]
    [InlineData(Codigos)]
    public async Task Envio_duplo_simultaneo_mostra_os_mesmos_codigos(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var respostas = await EnviarDuasVezesAsync(navegador, rota, tela, await CertoAsync(rota));
        Assert.All(respostas, r => Assert.Equal(200, r.Status));
        Assert.Equal(10, Recuperacao(respostas[0]).Length);
        Assert.Equal(Recuperacao(respostas[0]), Recuperacao(respostas[1]));
        Assert.Equal(1, Ponte.Chamadas(Acao(rota)));
    }

    [Theory]
    [InlineData(Confirmar)]
    [InlineData(Codigos)]
    public async Task Envio_repetido_mostra_os_mesmos_codigos_por_60_segundos_e_so_com_os_mesmos_campos(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var campos = await CertoAsync(rota);
        var primeira = await navegador.PreencherAsync(rota, tela, campos);
        Relogio.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(Recuperacao(primeira), Recuperacao(await navegador.PreencherAsync(rota, tela, campos)));

        // Senha errada com o código certo não mostra nada, nem outra sessão com tudo certo.
        if (rota == Codigos)
        {
            var errada = await navegador.PreencherAsync(rota, tela, ("Senha", SenhaErrada), campos[1]);
            Assert.Equal((401, 0), (errada.Status, Recuperacao(errada).Length));
        }

        var outro = Abrir(SegundoFator.NovoIp());
        var url = await SenhaCertaAsync(outro, Email);
        await outro.PreencherAsync(url, await outro.GetAsync(url), ("Codigo", Codigo(Email)));
        Assert.Empty(Recuperacao(await outro.PreencherAsync(rota, await outro.GetAsync(Conta), campos)));

        Relogio.Advance(TimeSpan.FromSeconds(1));
        var tarde = await navegador.PreencherAsync(rota, tela, campos);
        Assert.Empty(Recuperacao(tarde));
        Assert.Equal(rota == Confirmar ? 302 : 401, tarde.Status);
        Assert.Equal(200, (await navegador.GetAsync(Conta)).Status);
    }

    [Theory]
    [InlineData(Confirmar)]
    [InlineData(Codigos)]
    public async Task Envio_repetido_depois_de_a_sessao_cair_nao_mostra_os_codigos(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var campos = await CertoAsync(rota);
        Assert.Equal(10, Recuperacao(await navegador.PreencherAsync(rota, tela, campos)).Length);
        await RevogarTudoAsync(); // encerrada em outro lugar: a memória do gateway ainda tem os códigos
        await ExigirLoginAsync(navegador, rota, await navegador.PreencherAsync(rota, tela, campos));
    }

    [Theory]
    [InlineData(Confirmar)]
    [InlineData(Codigos)]
    public async Task Pagina_fechada_antes_dos_codigos_os_entrega_a_quem_repete(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var campos = await CertoAsync(rota);
        using var fechar = new CancellationTokenSource();
        Ponte.Depois = async chamada =>
        {
            if (!chamada.EndsWith(Acao(rota)))
                return;
            await fechar.CancelAsync();
            Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Total > 0)));
        };
        var pedido = new HttpRequestMessage(HttpMethod.Post, rota)
        {
            Content = new FormUrlEncodedContent(campos.Append((Navegador.Token, Navegador.LerToken(tela))).ToDictionary(c => c.Item1, c => c.Item2))
        };
        pedido.Headers.Add("Origin", Publico);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navegador.EnviarAsync(pedido, [], fechar.Token));

        Assert.Equal(10, Recuperacao(await navegador.PreencherAsync(rota, tela, campos)).Length);
        Assert.Equal(1, Ponte.Chamadas(Acao(rota)));
    }

    [Theory]
    [InlineData(Aparelho, "/conta/aparelho/confirmar")]
    [InlineData(Desligar, "/conta?aviso=segundo-fator-desligado")]
    [InlineData(TrocaDeEmail, "/conta/email/codigo")]
    [InlineData(CodigoDoEmail, "/entrar?aviso=email-novo")]
    public async Task Envio_duplo_dos_outros_formularios_leva_ao_mesmo_lugar(string rota, string destino)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var campos = await CertoAsync(rota);
        var copia = OutraAba(navegador);
        copia.Cookies.Remove(DoCadastro); // o de um cadastro anterior
        var respostas = await EnviarDuasVezesAsync(navegador, rota, tela, campos);
        Assert.All(respostas, r => Assert.Equal((302, destino), StatusEDestino(r)));
        // Também para o que chega logo depois, com os cookies de antes.
        Assert.Equal((302, destino), StatusEDestino(await copia.PreencherAsync(rota, tela, campos)));
        Assert.Equal(1, Ponte.Chamadas(Acao(rota)));
        // Quem repetiu também enviou a senha: vê o QR, mesmo que a primeira resposta não tenha chegado.
        if (rota == Aparelho)
            Assert.Equal(200, (await copia.GetAsync(Confirmar)).Status);
    }

    // ---- sessão roubada ----

    private const string DoCadastro = "__Host-ma_conta";

    /// <summary>De outra origem, com o cookie de sessão da pessoa ou com todos os dela, menos o que só a senha dá.</summary>
    private Navegador Roubar(Navegador dono, bool soASessao)
    {
        var ladrao = OutraAba(dono, SegundoFator.NovoIp());
        foreach (var nome in ladrao.Cookies.Keys.Where(n => soASessao ? n != Navegador.Sessao : n == DoCadastro).ToList())
            ladrao.Cookies.Remove(nome);
        return ladrao;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sessao_roubada_sem_a_senha_nao_ve_o_cadastro_nem_o_confirma(bool soASessao)
    {
        var dono = await EntrarAsync();
        var tela = await AbrirAparelhoAsync(dono);
        LerAparelho(Email, tela);
        var campos = await CertoAsync(Confirmar);
        var ladrao = Roubar(dono, soASessao);
        Assert.Equal(200, (await ladrao.GetAsync(Conta)).Status); // a sessão vale
        var formulario = soASessao ? await ladrao.GetAsync(Conta) : tela;

        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(await ladrao.GetAsync(Confirmar)));
        // Nem com o código certo, nem gastando as tentativas da pessoa.
        for (var i = 0; i < 6; i++)
            Assert.Equal((302, "/conta?aviso=cadastro-vencido"),
                StatusEDestino(await ladrao.PreencherAsync(Confirmar, formulario, i == 0 ? campos : [("Codigo", "12345" + i)])));
        ladrao.Cookies[DoCadastro] = "inventado";
        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(await ladrao.GetAsync(Confirmar)));
        Assert.Equal(0, Ponte.Chamadas(Acao(Confirmar)));

        Assert.Equal(Chave(tela), Chave(await dono.GetAsync(Confirmar)));
        Assert.Equal(10, Recuperacao(await dono.PreencherAsync(Confirmar, tela, campos)).Length);
    }

    [Theory]
    [InlineData(Confirmar, true)]
    [InlineData(Confirmar, false)]
    [InlineData(Codigos, true)]
    [InlineData(Codigos, false)]
    public async Task Sessao_roubada_sem_a_senha_nao_recebe_os_codigos(string rota, bool soASessao)
    {
        var (dono, tela) = await AbrirTelaAsync(rota);
        var campos = await CertoAsync(rota);
        var ladrao = Roubar(dono, soASessao);
        var formulario = soASessao ? await ladrao.GetAsync(Conta) : tela;
        // O mesmo envio, com tudo o que não é a senha.
        (string, string)[] semSenha = [.. campos.Select(c => c.Item1 == "Senha" ? ("Senha", SenhaErrada) : c)];
        Pagina? durante = null;
        Ponte.Depois = async chamada =>
        {
            if (chamada.EndsWith(Acao(rota)) && durante == null)
                durante = await ladrao.GetAsync(rota);
        };
        Assert.Equal(10, Recuperacao(await dono.PreencherAsync(rota, tela, campos)).Length);
        foreach (var pagina in new[] { durante!, await ladrao.GetAsync(rota), await ladrao.PreencherAsync(rota, formulario, semSenha) })
            Assert.Empty(Recuperacao(pagina));
        Assert.Equal(10, Recuperacao(await dono.PreencherAsync(rota, tela, campos)).Length);
    }

    [Fact]
    public async Task Cookie_do_cadastro_e_proprio_curto_e_so_sai_com_a_senha_certa()
    {
        var navegador = await EntrarAsync();
        Assert.Equal(401, (await EnviarAsync(navegador, Aparelho, ("Senha", SenhaErrada))).Status);
        Assert.DoesNotContain(DoCadastro, navegador.Cookies.Keys);
        var cookie = (await EnviarAsync(navegador, Aparelho, ("Senha", Senha))).Cabecalho("Set-Cookie");
        Assert.Matches("^" + DoCadastro + "=[A-Za-z0-9_-]{43};", cookie);
        foreach (var parte in new[] { "max-age=360", "path=/", "secure", "samesite=lax", "httponly" })
            Assert.Contains("; " + parte, cookie);
        Assert.DoesNotContain("domain", cookie);

        // Outra sessão da mesma pessoa tem outro.
        var outra = await EntrarAsync();
        await AbrirAparelhoAsync(outra);
        Assert.NotEqual(navegador.Cookies[DoCadastro], outra.Cookies[DoCadastro]);
    }

    /// <summary>O código entra aos 4:59 e a resposta se perde: o cookie ainda precisa valer para os códigos de recuperação.</summary>
    [Fact]
    public async Task Confirmacao_no_fim_do_prazo_ainda_repete_os_codigos()
    {
        var (navegador, tela) = await AbrirTelaAsync(Confirmar);
        void Passar(int segundos)
        {
            Relogio.Advance(TimeSpan.FromSeconds(segundos));
            navegador.Envelhecer(TimeSpan.FromSeconds(segundos));
        }

        Passar(299);
        var campos = await CertoAsync(Confirmar);
        var primeira = await navegador.PreencherAsync(Confirmar, tela, campos);
        Assert.Equal(10, Recuperacao(primeira).Length);
        Passar(59);
        Assert.Equal(Recuperacao(primeira), Recuperacao(await navegador.PreencherAsync(Confirmar, tela, campos)));
    }

    /// <summary>Duas abas começam o cadastro; a resposta da primeira chega por último.</summary>
    [Fact]
    public async Task Resposta_de_um_cadastro_antigo_nao_troca_o_cookie_do_novo()
    {
        var navegador = await EntrarAsync();
        await AbrirAparelhoAsync(navegador);
        var antigo = navegador.Cookies[DoCadastro];
        await AbrirAparelhoAsync(navegador);
        navegador.Cookies[DoCadastro] = antigo;
        Assert.Equal(200, (await navegador.GetAsync(Confirmar)).Status);
    }

    // ---- memória, saída e outra aba ----

    private AccountChange? NaMemoria(string cookie, AccountSubject assunto) =>
        Gateway.Services.GetRequiredService<AccountChanges>().Find(cookie, assunto);

    [Theory]
    [InlineData("sair")]
    [InlineData("encerrar")]
    [InlineData("outro login")]
    public async Task Sair_esquece_o_segredo_e_os_codigos(string caso)
    {
        var (navegador, tela) = await AbrirTelaAsync(Codigos);
        var campos = await CertoAsync(Codigos);
        Assert.Equal(10, Recuperacao(await navegador.PreencherAsync(Codigos, tela, campos)).Length);
        await AbrirAparelhoAsync(navegador, Codigo(Email));
        var (cookie, guardado) = (navegador.Cookies[Navegador.Sessao], OutraAba(navegador));
        Assert.NotNull(NaMemoria(cookie, AccountSubject.Device));
        Assert.NotNull(NaMemoria(cookie, AccountSubject.RecoveryCodes));

        if (caso == "sair")
        {
            await navegador.SairAsync();
        }
        else if (caso == "encerrar")
        {
            var conta = await navegador.GetAsync(Conta);
            await navegador.PreencherAsync(Conta, conta, ("Sessao", Sessoes(conta)[0]));
        }
        else
        {
            await CriarContaAsync(Guid.NewGuid(), "outra@example.test");
            var formulario = Navegador.Campos(await Abrir().GetAsync("/entrar"), "outra@example.test", Senha);
            formulario[Navegador.Token] = Navegador.LerToken(tela);
            Assert.Equal(302, (await navegador.PostAsync("/entrar", formulario)).Status);
        }

        Assert.Null(NaMemoria(cookie, AccountSubject.Device));
        Assert.Null(NaMemoria(cookie, AccountSubject.RecoveryCodes));
        var repetido = await guardado.PreencherAsync(Codigos, tela, campos);
        Assert.Equal((302, "/entrar?aviso=sessao-terminada&voltar=%2Fconta%2Fcodigos"), StatusEDestino(repetido));
    }

    [Theory]
    [InlineData(Confirmar, AccountSubject.Device)]
    [InlineData(Codigos, AccountSubject.RecoveryCodes)]
    public async Task Sair_durante_o_envio_mostra_os_codigos_a_quem_enviou_e_nao_os_guarda(string rota, AccountSubject assunto)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var (cookie, outraAba) = (navegador.Cookies[Navegador.Sessao], OutraAba(navegador));
        Ponte.Depois = async chamada =>
        {
            if (chamada.EndsWith(Acao(rota)))
                await outraAba.SairAsync();
        };
        // O Identity já trocou os códigos: sem esta resposta, eles se perderiam.
        Assert.Equal(10, Recuperacao(await navegador.PreencherAsync(rota, tela, await CertoAsync(rota))).Length);
        Assert.Null(NaMemoria(cookie, assunto));
    }

    /// <summary>O repetido esperava a vez quando a pessoa saiu: já não recebe os códigos.</summary>
    [Theory]
    [InlineData(Confirmar)]
    [InlineData(Codigos)]
    public async Task Sair_com_um_envio_repetido_na_fila_nao_mostra_os_codigos_a_ele(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var (campos, repetido, saida) = (await CertoAsync(rota), OutraAba(navegador), OutraAba(navegador));
        var antes = Ponte.Respostas.Count(r => r.Rota.EndsWith("/me/projects"));
        Task<Pagina>? naFila = null;
        Ponte.Depois = async chamada =>
        {
            if (!chamada.EndsWith(Acao(rota)) || naFila != null)
                return;
            naFila = repetido.PreencherAsync(rota, tela, campos);
            Assert.True(await EsperarAsync(() => Task.FromResult(Ponte.Respostas.Count(r => r.Rota.EndsWith("/me/projects")) >= antes + 2)));
            await saida.SairAsync();
        };
        Assert.Equal(10, Recuperacao(await navegador.PreencherAsync(rota, tela, campos)).Length);
        var resposta = await naFila!;
        Assert.Equal(302, resposta.Status);
        Assert.Empty(Recuperacao(resposta));
    }

    /// <summary>O prazo do que está guardado acaba com o envio em andamento: a limpeza espera, e o repetido vê os mesmos códigos.</summary>
    [Theory]
    [InlineData(Confirmar, "/me/projects")]
    [InlineData(Confirmar, "")]
    [InlineData(Codigos, "/me/projects")]
    [InlineData(Codigos, "")]
    public async Task Prazo_que_vence_durante_o_envio_nao_perde_os_codigos(string rota, string momento)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        if (rota == Codigos) // o assunto entra na memória no primeiro envio, mesmo recusado
            Assert.Equal(401, (await navegador.PreencherAsync(rota, tela, ("Senha", SenhaErrada), ("Codigo", "123456"))).Status);
        Relogio.Advance(TimeSpan.FromSeconds(299));
        Codigo(Email); // o do passo anterior venceria no meio do envio
        var campos = await CertoAsync(rota);
        var venceu = false;
        Ponte.Depois = chamada =>
        {
            if (!venceu && chamada.EndsWith(momento == "" ? Acao(rota) : momento))
            {
                venceu = true;
                Relogio.Advance(TimeSpan.FromSeconds(2));
                NaMemoria(navegador.Cookies[Navegador.Sessao], AccountSubject.Email); // todo acesso à memória a limpa
            }

            return Task.CompletedTask;
        };
        var primeira = Recuperacao(await navegador.PreencherAsync(rota, tela, campos));
        Assert.True(venceu);
        Assert.Equal(10, primeira.Length);
        Assert.Equal(primeira, Recuperacao(await navegador.PreencherAsync(rota, tela, campos)));
        Relogio.Advance(TimeSpan.FromSeconds(60));
        Assert.Empty(Recuperacao(await navegador.PreencherAsync(rota, tela, campos)));
    }

    [Fact]
    public async Task Prazo_do_cadastro_conta_do_envio_e_nao_da_resposta()
    {
        var navegador = await EntrarAsync();
        Ponte.Depois = chamada =>
        {
            if (chamada.EndsWith(Acao(Aparelho)))
                Relogio.Advance(TimeSpan.FromSeconds(10));
            return Task.CompletedTask;
        };
        await AbrirAparelhoAsync(navegador);
        Relogio.Advance(TimeSpan.FromSeconds(289));
        Assert.Equal(200, (await navegador.GetAsync(Confirmar)).Status);
        Relogio.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(await navegador.GetAsync(Confirmar)));
    }

    [Fact]
    public async Task Desligar_descarta_o_cadastro_e_os_codigos_abertos_em_outra_aba()
    {
        var (navegador, _) = await AbrirTelaAsync(Codigos);
        Assert.Equal(10, Recuperacao(await EnviarAsync(navegador, Codigos, ("Senha", Senha), ("Codigo", Codigo(Email)))).Length);
        var aberta = await AbrirAparelhoAsync(navegador, Codigo(Email));
        Relogio.Advance(TimeSpan.FromSeconds(30)); // já foram três códigos
        Assert.NotNull(NaMemoria(navegador.Cookies[Navegador.Sessao], AccountSubject.RecoveryCodes));
        Assert.Equal((302, "/conta?aviso=segundo-fator-desligado"),
            StatusEDestino(await EnviarAsync(navegador, Desligar, ("Senha", Senha), ("Codigo", Codigo(Email)))));

        Assert.Null(NaMemoria(navegador.Cookies[Navegador.Sessao], AccountSubject.Device));
        Assert.Null(NaMemoria(navegador.Cookies[Navegador.Sessao], AccountSubject.RecoveryCodes));
        Ponte.Pedidos.Clear();
        LerAparelho(Email, aberta);
        Assert.Equal((302, "/conta?aviso=cadastro-vencido"), StatusEDestino(await navegador.PreencherAsync(Confirmar, aberta, ("Codigo", Codigo(Email)))));
        Assert.Equal(0, Ponte.Chamadas(Acao(Confirmar)));
        Assert.False(await TemSegundoFatorAsync());
    }

    [Theory]
    [MemberData(nameof(ComCampos))]
    public async Task Cookie_inventado_nao_ocupa_a_memoria(string rota)
    {
        var navegador = Abrir(SegundoFator.NovoIp());
        var tela = await navegador.GetAsync("/entrar");
        navegador.Cookies[Navegador.Sessao] = "inventado";
        var recusado = await navegador.PreencherAsync(rota, tela, ("Email", EmailNovo), ("Senha", Senha), ("Codigo", "123456"));
        Assert.Equal((302, "/entrar?aviso=sessao-terminada&voltar=" + Uri.EscapeDataString(rota)), StatusEDestino(recusado));
        Assert.All(Enum.GetValues<AccountSubject>(), assunto => Assert.Null(NaMemoria("inventado", assunto)));
    }

    [Fact]
    public async Task Resposta_da_troca_de_email_nao_apaga_a_sessao_nova_de_outra_aba()
    {
        await CriarContaAsync(Guid.NewGuid(), "outra@example.test");
        var (navegador, tela) = await AbrirTelaAsync(CodigoDoEmail);
        var outraAba = OutraAba(navegador);
        var formulario = Navegador.Campos(await Abrir().GetAsync("/entrar"), "outra@example.test", Senha);
        formulario[Navegador.Token] = Navegador.LerToken(tela);
        Ponte.Depois = async chamada =>
        {
            if (chamada.EndsWith(Acao(CodigoDoEmail)))
                Assert.Equal(302, (await outraAba.PostAsync("/entrar", formulario)).Status);
        };
        var pronto = await navegador.PreencherAsync(CodigoDoEmail, tela, await CertoAsync(CodigoDoEmail));
        Assert.Equal((302, "/entrar?aviso=email-novo"), StatusEDestino(pronto));
        Assert.DoesNotContain(Navegador.Sessao, pronto.Cabecalho("Set-Cookie"));
        Assert.Contains("outra@example.test", (await outraAba.GetAsync(Conta)).Texto);
    }

    [Fact]
    public async Task Confirmacao_sem_resposta_que_ja_valeu_diz_como_seguir()
    {
        var (navegador, tela) = await AbrirTelaAsync(Confirmar);
        Ponte.Depois = rota => rota.EndsWith(Acao(Confirmar)) ? throw new HttpRequestException("a resposta se perdeu") : Task.CompletedTask;
        var campos = await CertoAsync(Confirmar);
        var perdida = await navegador.PreencherAsync(Confirmar, tela, campos);
        Assert.Equal(503, perdida.Status);
        Assert.Contains("pode já ter valido", perdida.Texto);
        Ponte.Depois = _ => Task.CompletedTask;

        var recusada = await navegador.PreencherAsync(Confirmar, tela, campos);
        Assert.Equal((302, "/conta?aviso=aparelho-incerto"), StatusEDestino(recusada));
        var conta = await navegador.GetAsync(recusada.Destino!);
        Assert.Contains("role=\"status\"", conta.Texto);
        Assert.Contains("href=\"/conta/codigos\"", conta.Texto);
        Assert.Equal(10, Recuperacao(await EnviarAsync(navegador, Codigos, ("Senha", Senha), ("Codigo", Codigo(Email)))).Length);
    }

    [Fact]
    public async Task Cadastro_novo_nao_herda_a_duvida_do_anterior()
    {
        var (navegador, tela) = await AbrirTelaAsync(Confirmar);
        Ponte.Fora = chamada => chamada.EndsWith(Acao(Confirmar));
        Assert.Equal(503, (await navegador.PreencherAsync(Confirmar, tela, ("Codigo", "123456"))).Status);
        Ponte.Fora = _ => false;
        tela = await AbrirAparelhoAsync(navegador);
        Assert.Equal(401, (await navegador.PreencherAsync(Confirmar, tela, ("Codigo", "123456"))).Status);
    }

    [Fact]
    public async Task Limite_na_confirmacao_nao_deixa_duvida_sobre_o_aparelho()
    {
        var (navegador, tela) = await AbrirTelaAsync(Confirmar);
        await Redis.GetDatabase().StringSetAsync($"mfa:wrong:{UserId}", 100);
        Assert.Equal(429, (await navegador.PreencherAsync(Confirmar, tela, ("Codigo", "123456"))).Status);
        await Redis.GetDatabase().KeyDeleteAsync($"mfa:wrong:{UserId}");
        Assert.Equal(401, (await navegador.PreencherAsync(Confirmar, tela, ("Codigo", "123456"))).Status);
        Assert.Equal(200, (await navegador.PreencherAsync(Confirmar, tela, await CertoAsync(Confirmar))).Status);
    }

    // ---- e-mail ----

    [Fact]
    public async Task Trocar_o_email_pede_a_senha_e_o_codigo_e_termina_no_login()
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        var (navegador, outra) = (await EntrarAsync(), await EntrarAsync());
        Assert.Equal(Email, (await VerificarAsync(outra)).Cabecalho("X-Auth-Email"));
        var tela = await navegador.GetAsync(TrocaDeEmail);
        Assert.Contains("todas as sessões", tela.Texto);
        Assert.Contains(Email, tela.Texto);
        await PedirTrocaAsync(navegador);
        var codigo = await Correio.CodigoAsync(EmailNovo);
        Assert.DoesNotContain(Correio.Enviados, e => e.Email == Email);
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        Assert.DoesNotContain(EmailNovo, (await navegador.GetAsync(Conta)).Texto);

        var pronto = await EnviarAsync(navegador, CodigoDoEmail, ("Codigo", codigo.Replace("-", " ").ToLowerInvariant()));
        Assert.Equal((302, "/entrar?aviso=email-novo"), StatusEDestino(pronto));
        // Neste navegador, na hora; nos outros, na conferência seguinte.
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Single(SessoesNoRedis());
        Assert.Equal(0, await SessoesNoIdentityAsync());
        Assert.Contains("e-mail novo", (await navegador.GetAsync(pronto.Destino!)).Texto);
        Relogio.Advance(TimeSpan.FromSeconds(60));
        var barrado = await VerificarAsync(outra);
        Assert.Equal((401, ""), (barrado.Status, barrado.Cabecalho("X-Auth-Email")));

        Assert.Equal(401, (await Abrir().EntrarAsync(Email, Senha)).Status);
        var novo = await EntrarAsync(EmailNovo);
        Assert.Equal(EmailNovo, (await VerificarAsync(novo)).Cabecalho("X-Auth-Email"));
        Assert.Contains(EmailNovo, (await novo.GetAsync(Conta)).Texto);
    }

    [Fact]
    public async Task Redis_fora_depois_da_troca_do_email_nao_vira_erro_nem_deixa_o_cookie()
    {
        var (navegador, tela) = await AbrirTelaAsync(CodigoDoEmail);
        Ponte.Depois = rota =>
        {
            if (rota.EndsWith("/email-change/confirm"))
                Pausa.DepoisDeLer = () => throw new StackExchange.Redis.RedisConnectionException(StackExchange.Redis.ConnectionFailureType.UnableToConnect, "fora");
            return Task.CompletedTask;
        };
        var pronto = await navegador.PreencherAsync(CodigoDoEmail, tela, await CertoAsync(CodigoDoEmail));
        Assert.Equal((302, "/entrar?aviso=email-novo"), StatusEDestino(pronto));
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
    }

    [Theory]
    [InlineData("outra@example.test", 409)]
    [InlineData("OUTRA@example.test", 409)]
    [InlineData("isto-nao-e-email", 422)]
    [InlineData("a@bc", 422)] // curto demais para o Identity
    [InlineData("LONGO", 422)] // 321 caracteres
    [InlineData("", 422)]
    [InlineData(" PESSOA@example.test ", 422)] // o que a conta já tem
    public async Task Email_que_nao_serve_e_recusado_no_campo_dele(string email, int status)
    {
        await CriarContaAsync(Guid.NewGuid(), "outra@example.test");
        email = email == "LONGO" ? new string('a', 321 - "@example.test".Length) + "@example.test" : email;
        var navegador = await EntrarAsync();
        var recusado = await EnviarAsync(navegador, TrocaDeEmail, ("Email", email), ("Senha", Senha));
        Assert.Equal(status, recusado.Status);
        ErroNoCampo(recusado, "email");
        Assert.DoesNotContain("fora do ar", recusado.Texto);
        Assert.DoesNotContain(Logs.Linhas, l => l.Contains("indisponível")); // recusa não é queda do Identity
        Assert.Equal(email.Contains("PESSOA"), recusado.Texto.Contains("Este já é o e-mail da sua conta"));
        // Sem a senha certa, a resposta não diz se o e-mail é de alguém.
        if (status == 409)
            ErroNoCampo(await EnviarAsync(navegador, TrocaDeEmail, ("Email", email), ("Senha", SenhaErrada)), "senha");
        Assert.Empty(Correio.Enviados);
        Assert.Equal(200, (await navegador.GetAsync(Conta)).Status);
    }

    [Theory]
    [InlineData("errado", 401)]
    [InlineData("vencido", 401)]
    [InlineData("email ocupado depois do pedido", 409)]
    public async Task Codigo_do_email_que_nao_serve_deixa_tudo_como_estava(string caso, int status)
    {
        var (navegador, tela) = await AbrirTelaAsync(CodigoDoEmail);
        var codigo = await Correio.CodigoAsync(EmailNovo);
        if (caso == "vencido") // o prazo é do Redis do Identity
            Assert.True(await Redis.GetDatabase().KeyDeleteAsync($"email-change:code:{UserId}"));
        if (status == 409)
            await CriarContaAsync(Guid.NewGuid(), EmailNovo);

        var recusado = await navegador.PreencherAsync(CodigoDoEmail, tela, ("Codigo", caso == "errado" ? "AAAA-AAAA" : codigo));
        Assert.Equal(status, recusado.Status);
        ErroNoCampo(recusado, "codigo");
        Assert.Contains("href=\"/conta/email\"", recusado.Texto);
        Assert.Contains(Email, (await navegador.GetAsync(Conta)).Texto);
        Assert.Equal(1, await SessoesNoIdentityAsync());
        if (caso == "errado")
            Assert.Equal((302, "/entrar?aviso=email-novo"), StatusEDestino(await navegador.PreencherAsync(CodigoDoEmail, tela, ("Codigo", codigo))));
    }

    [Fact]
    public async Task Pedir_outro_codigo_de_email_manda_outro_e_cancela_o_anterior()
    {
        var navegador = await EntrarAsync();
        await PedirTrocaAsync(navegador);
        var primeiro = await Correio.CodigoAsync(EmailNovo);
        await PedirTrocaAsync(navegador); // o mesmo e-mail e a mesma senha, em uma tela aberta de novo
        Assert.Equal(2, Ponte.Chamadas("/email-change"));
        Assert.Equal(401, (await EnviarAsync(navegador, CodigoDoEmail, ("Codigo", primeiro))).Status);
    }

    [Fact]
    public async Task Pedidos_demais_de_troca_de_email_tem_mensagem_propria()
    {
        var navegador = await EntrarAsync();
        for (var i = 0; i < 3; i++)
            await PedirTrocaAsync(navegador, $"novo{i}@example.test");
        var quarto = await EnviarAsync(navegador, TrocaDeEmail, ("Email", "novo3@example.test"), ("Senha", Senha));
        Assert.Equal(429, quarto.Status);
        Assert.Contains("uma hora", quarto.Texto);
        Assert.Contains("role=\"alert\"", quarto.Texto);
    }

    // ---- erros ----

    [Theory]
    [InlineData(Aparelho, "Senha")]
    [InlineData(Aparelho, "Codigo")]
    [InlineData(Confirmar, "Codigo")]
    [InlineData(Codigos, "Senha")]
    [InlineData(Codigos, "Codigo")]
    [InlineData(Desligar, "Senha")]
    [InlineData(Desligar, "Codigo")]
    [InlineData(TrocaDeEmail, "Senha")]
    [InlineData(CodigoDoEmail, "Codigo")]
    public async Task Errar_a_senha_ou_o_codigo_em_conta_nao_desloga(string rota, string campo)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var certo = await CertoAsync(rota);
        // Fora da regra de senha, em branco e do tamanho certo: tudo é a mesma senha errada.
        foreach (var (errado, status) in campo == "Senha" ? [(SenhaErrada, 401), ("curta", 401), ("", 422)] : new[] { ("654321", 401), ("ZZZZ-9999-ZZZZ-9999", 401), (" - ", 422) })
        {
            var recusado = await navegador.PreencherAsync(rota, tela, certo.Select(c => c.Item1 == campo ? (campo, errado) : c).ToArray());
            Assert.Equal(status, recusado.Status);
            ErroNoCampo(recusado, campo.ToLowerInvariant());
            Assert.DoesNotContain("fora do ar", recusado.Texto);
            if (errado.Length > 3)
                Assert.DoesNotContain(errado, recusado.Texto);
            Assert.DoesNotContain(Senha, recusado.Texto);
        }

        Assert.Contains(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        Assert.Equal(200, (await navegador.GetAsync(Conta)).Status);
        Assert.Equal(1, await SessoesNoIdentityAsync());
        // Os códigos certos não foram gastos.
        var pronto = await navegador.PreencherAsync(rota, tela, certo);
        Assert.True(pronto.Status is 200 or 302, pronto.Texto);
    }

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Sessao_revogada_antes_do_envio_leva_ao_login(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var campos = await CertoAsync(rota);
        await RevogarTudoAsync();
        await ExigirLoginAsync(navegador, rota, await navegador.PreencherAsync(rota, tela, campos));
        Assert.Equal(0, Ponte.Chamadas(Acao(rota)));
    }

    /// <summary>A sessão cai entre a conferência do gateway e a ação: quem diz é a rota da ação.</summary>
    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Sessao_revogada_durante_o_envio_leva_ao_login(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var campos = await CertoAsync(rota);
        Ponte.Depois = chamada => chamada.EndsWith("/me/projects") ? RevogarTudoAsync() : Task.CompletedTask;
        await ExigirLoginAsync(navegador, rota, await navegador.PreencherAsync(rota, tela, campos));
        Assert.Equal(1, Ponte.Chamadas(Acao(rota)));
    }

    private async Task ExigirLoginAsync(Navegador navegador, string rota, Pagina resposta)
    {
        Assert.Equal((302, "/entrar?aviso=sessao-terminada&voltar=" + Uri.EscapeDataString(rota)), StatusEDestino(resposta));
        Assert.Empty(SessoesNoRedis());
        var login = await navegador.GetAsync(resposta.Destino!);
        Assert.Equal(200, login.Status);
        Assert.Contains("Sua sessão terminou", login.Texto);
        Assert.Equal(1, await ContarAsync(db => db.UserAccounts.CountAsync(u => u.Email == Email)));
    }

    [Theory]
    [MemberData(nameof(ComCampos))]
    public async Task Identity_fora_tem_mensagem_propria_e_deixa_tentar_de_novo(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var campos = await CertoAsync(rota);
        foreach (var tudo in new[] { true, false })
        {
            Ponte.Fora = chamada => tudo || chamada.EndsWith(Acao(rota));
            var fora = await navegador.PreencherAsync(rota, tela, campos);
            Assert.Equal(503, fora.Status);
            Assert.Contains("fora do ar", fora.Texto);
            Assert.Contains("role=\"alert\"", fora.Texto);
            Assert.Equal(tudo ? 503 : 200, (await navegador.GetAsync(rota)).Status);
            Assert.Contains("<form", fora.Texto);
            Assert.DoesNotContain("incorret", fora.Texto);
            Assert.Single(Regex.Matches(fora.Texto, "\\sautofocus"));
        }

        Ponte.Fora = _ => false;
        Assert.True((await navegador.PreencherAsync(rota, tela, campos)).Status is 200 or 302);
    }

    [Theory]
    [InlineData(Aparelho)]
    [InlineData(Confirmar)]
    [InlineData(Codigos)]
    [InlineData(Desligar)]
    public async Task Limite_do_identity_tem_mensagem_propria(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        // Cem códigos errados da conta: só o de recuperação passa.
        await Redis.GetDatabase().StringSetAsync($"mfa:wrong:{UserId}", 100);
        var barrado = await navegador.PreencherAsync(rota, tela, await CertoAsync(rota));
        Assert.Equal(429, barrado.Status);
        Assert.Contains("15 minutos", barrado.Texto);
        Assert.Contains("role=\"alert\"", barrado.Texto);
        Assert.Equal(rota != Confirmar, barrado.Texto.Contains("use um código de recuperação"));
        Assert.DoesNotContain("incorret", barrado.Texto);
        Assert.DoesNotContain("fora do ar", barrado.Texto);
        Assert.Equal(200, (await navegador.GetAsync(Conta)).Status);
    }

    /// <summary>Quem liga o segundo fator não tem código de recuperação para usar.</summary>
    [Fact]
    public async Task Limite_do_identity_nao_cita_codigo_de_recuperacao_a_quem_nao_tem_segundo_fator()
    {
        var ip = SegundoFator.NovoIp();
        var navegador = await EntrarAsync(ip: ip);
        // A cota do segundo fator por origem.
        await Redis.GetDatabase().StringSetAsync($"mfa:rl:ip:{LoginThrottle.Origin(ip)}", 1000, TimeSpan.FromMinutes(15));
        var barrado = await EnviarAsync(navegador, Aparelho, ("Senha", Senha));
        Assert.Equal(429, barrado.Status);
        Assert.Contains("15 minutos", barrado.Texto);
        Assert.DoesNotContain("recuperação", barrado.Texto);
    }

    /// <summary>O segundo fator foi ligado entre a conferência da sessão e o envio: a tela ainda não tem o campo do código.</summary>
    [Fact]
    public async Task Erro_de_um_campo_que_a_tela_nao_mostra_vira_erro_geral()
    {
        var navegador = await EntrarAsync();
        var tela = await navegador.GetAsync(Aparelho);
        Ponte.Depois = chamada => chamada.EndsWith("/me/projects")
            ? ContarAsync(db => db.UserAccounts.ExecuteUpdateAsync(s => s
                .SetProperty(u => u.TotpSecretEnc, new byte[48]).SetProperty(u => u.MfaEnabledAt, Relogio.GetUtcNow())))
            : Task.CompletedTask;
        var recusado = await navegador.PreencherAsync(Aparelho, tela, ("Senha", Senha));
        Assert.Equal(401, recusado.Status);
        Assert.Matches("<p class=\"erro\" id=\"erro\" role=\"alert\">[^<]*segundo fator[^<]*</p>", recusado.Texto);
        Assert.DoesNotContain("id=\"codigo\"", recusado.Texto);
        Assert.Single(Regex.Matches(recusado.Texto, "\\sautofocus"));
        // Enviar de novo já mostra o campo.
        ErroNoCampo(await navegador.PreencherAsync(Aparelho, recusado, ("Senha", Senha)), "codigo");
    }

    // ---- comum a todas as telas ----

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Telas_da_conta_entram_no_limite_de_envios(string rota)
    {
        var ip = SegundoFator.NovoIp();
        for (var i = 0; i < 20; i++)
            Assert.NotEqual(429, (await Abrir(ip).PostAsync(i % 2 == 0 ? rota : "/entrar", [])).Status);
        var barrado = await Abrir(ip).PostAsync(rota, []);
        Assert.Equal(429, barrado.Status);
        Assert.Contains("Muitas tentativas", barrado.Texto);
        Assert.Contains($"href=\"{rota}\"", barrado.Texto);
    }

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Formulario_vencido_e_origem_alheia_nao_mudam_nada(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var campos = (await CertoAsync(rota)).ToDictionary(c => c.Item1, c => c.Item2);
        foreach (var origem in new[] { "https://planner.exemplo.test", "null", null })
            Assert.Equal(403, (await navegador.PostAsync(rota, new(campos) { [Navegador.Token] = Navegador.LerToken(tela) }, origem)).Status);
        var vencido = await navegador.PostAsync(rota, new(campos) { [Navegador.Token] = "lixo" });
        Assert.Equal(400, vencido.Status);
        Assert.Contains("ente de novo", vencido.Texto);
        Assert.Contains("role=\"alert\"", vencido.Texto);
        Assert.Contains("<form", vencido.Texto);
        Assert.DoesNotContain(Senha, vencido.Texto);
        Assert.Equal(rota == Conta ? 1 : 0, Ponte.Chamadas(Acao(rota))); // em /conta, só a lista da própria tela
        Assert.NotEqual(400, (await navegador.PreencherAsync(rota, vencido, [.. campos.Select(c => (c.Key, c.Value))])).Status);
    }

    [Theory]
    [MemberData(nameof(Telas))]
    public async Task Telas_da_conta_funcionam_sem_javascript_e_com_campos_rotulados(string rota)
    {
        var (navegador, tela) = await AbrirTelaAsync(rota);
        var paginas = new List<Pagina> { tela };
        if (rota != Conta)
            paginas.Add(await navegador.PreencherAsync(rota, tela, ("Email", "x"), ("Senha", "x"), ("Codigo", "x")));
        if (rota is Confirmar or Codigos)
            paginas.Add(await navegador.PreencherAsync(rota, tela, await CertoAsync(rota)));
        foreach (var pagina in paginas)
        {
            Assert.DoesNotContain("<script", pagina.Texto);
            Assert.DoesNotContain("style=", pagina.Texto);
            Assert.StartsWith("default-src 'none'; style-src 'self'; img-src 'self'; ", pagina.Cabecalho("Content-Security-Policy"));
            Assert.Contains("no-store", pagina.Cabecalho("Cache-Control"));
            Assert.Contains("href=\"/conta\"", pagina.Texto);
            foreach (Match campo in Regex.Matches(pagina.Texto, "<input(?![^>]*type=\"hidden\")[^>]*>"))
            {
                Assert.Contains($"<label for=\"{Regex.Match(campo.Value, " id=\"([^\"]+)\"").Groups[1].Value}\">", pagina.Texto);
                Assert.Matches("autocomplete=\"(email|current-password|one-time-code)\"", campo.Value);
            }

            foreach (var id in Regex.Matches(pagina.Texto, "aria-describedby=\"([^\"]*)\"").SelectMany(m => m.Groups[1].Value.Split(' ')))
                Assert.Single(Regex.Matches(pagina.Texto, $" id=\"{id}\""));
        }
    }

    [Theory]
    [InlineData(Conta, "o mesmo que sair")]
    [InlineData(Aparelho, "o aparelho atual continua valendo")]
    [InlineData(Confirmar, "outras sessões")]
    [InlineData(Codigos, "param de valer")]
    [InlineData(Desligar, "só a senha")]
    [InlineData(TrocaDeEmail, "inclusive esta")]
    [InlineData(CodigoDoEmail, "inclusive esta")]
    public async Task Consequencia_aparece_antes_do_botao(string rota, string texto)
    {
        var (_, tela) = await AbrirTelaAsync(rota);
        var principal = tela.Texto[tela.Texto.IndexOf("<main", StringComparison.Ordinal)..];
        Assert.InRange(principal.IndexOf(texto, StringComparison.OrdinalIgnoreCase), 0, principal.IndexOf("<button", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Confirmar_a_troca_de_aparelho_avisa_que_o_antigo_para_de_valer()
    {
        var navegador = await EntrarAsync();
        Assert.DoesNotContain("aparelho antigo", (await AbrirAparelhoAsync(navegador)).Texto);
        await LigarAsync(navegador);
        var tela = (await AbrirAparelhoAsync(navegador, Codigo(Email))).Texto;
        Assert.InRange(tela.IndexOf("aparelho antigo", StringComparison.Ordinal), 0, tela.IndexOf("<button", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Avisos_da_conta_vem_de_uma_lista_fixa()
    {
        var navegador = await EntrarAsync();
        foreach (var texto in new[] { "Ligue+para+0800", "sessao-encerrada&aviso=x", "" })
        {
            var tela = await navegador.GetAsync("/conta?aviso=" + texto);
            Assert.DoesNotContain("role=\"status\"", tela.Texto);
            Assert.DoesNotContain("0800", tela.Texto);
        }
    }

    [Fact]
    public async Task Segredo_codigos_senha_e_email_nao_vao_ao_redis_nem_ao_log()
    {
        var navegador = await EntrarAsync();
        var segredos = new List<string> { Senha, SenhaErrada, EmailNovo, "987654" };
        async Task FalharAsync(string rota, Pagina tela, params (string, string)[] campos)
        {
            await navegador.PreencherAsync(rota, tela, campos);
            Ponte.Fora = chamada => chamada.EndsWith(Acao(rota));
            await navegador.PreencherAsync(rota, tela, campos);
            Ponte.Fora = _ => false;
        }

        await FalharAsync(Aparelho, await navegador.GetAsync(Aparelho), ("Senha", SenhaErrada));
        var tela = await AbrirAparelhoAsync(navegador);
        LerAparelho(Email, tela);
        segredos.AddRange([Chave(tela), Chave(tela).Replace(" ", ""), Token("otpauth_uri", "/me/mfa/enroll")]);
        await FalharAsync(Confirmar, tela, ("Codigo", "987654"));
        await NadaNoRedisAsync([.. segredos]);
        var codigo = Codigo(Email);
        var pronto = await navegador.PreencherAsync(Confirmar, tela, ("Codigo", codigo));
        segredos.AddRange([codigo, .. Recuperacao(pronto), .. Recuperacao(pronto).Select(c => c.Replace("-", ""))]);
        await FalharAsync(Codigos, await navegador.GetAsync(Codigos), ("Senha", Senha), ("Codigo", "987654"));
        codigo = Codigo(Email);
        pronto = await EnviarAsync(navegador, Codigos, ("Senha", Senha), ("Codigo", codigo));
        Assert.Equal(10, Recuperacao(pronto).Length);
        segredos.AddRange([codigo, .. Recuperacao(pronto)]);
        await FalharAsync(Desligar, await navegador.GetAsync(Desligar), ("Senha", Senha), ("Codigo", "987654"));
        await NadaNoRedisAsync([.. segredos]);

        await FalharAsync(TrocaDeEmail, await navegador.GetAsync(TrocaDeEmail), ("Email", EmailNovo), ("Senha", SenhaErrada));
        await PedirTrocaAsync(navegador);
        var doEmail = await Correio.CodigoAsync(EmailNovo);
        await FalharAsync(CodigoDoEmail, await navegador.GetAsync(CodigoDoEmail), ("Codigo", "987654"));
        var cookies = navegador.Cookies.Values.ToArray();
        Assert.Equal(302, (await EnviarAsync(navegador, CodigoDoEmail, ("Codigo", doEmail))).Status);

        Assert.Contains(Logs.Linhas, l => l.StartsWith("Warning"));
        LogSem([.. segredos, Email, doEmail, doEmail.Replace("-", ""), .. cookies]);
    }
}
