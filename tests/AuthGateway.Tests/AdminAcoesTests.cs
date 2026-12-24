using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>O que o administrador faz com a conta de uma pessoa, a partir da ficha, e as contas excluídas (REQ-005).</summary>
[Collection("SharedContainers")]
public class AdminAcoesTests(TestcontainersFixture fixture) : PessoasTests(fixture)
{
    private const string Excluidas = "/admin/pessoas/excluidas", Novo = "novo@example.test";

    // ---- apoio ----

    private static void ComSegundoFator(UserAccount u) => (u.MfaEnabledAt, u.TotpSecretEnc) = (u.CreatedAt, [1]);

    private static void Travada(UserAccount u) => (u.Status, u.LockedUntil) = (UserStatus.LOCKED, u.CreatedAt.AddMinutes(15));

    private static void Suspensa(UserAccount u) => u.Status = UserStatus.SUSPENDED;

    private static void Excluida(UserAccount u) => (u.Status, u.DeletedAt, u.StatusBeforeDelete) = (UserStatus.DELETED, u.CreatedAt, UserStatus.ACTIVE);

    private Task<int> ExcluirNoBancoAsync(string pessoa) => MudarAsync(pessoa, s => s.SetProperty(u => u.Status, UserStatus.DELETED)
        .SetProperty(u => u.LockedUntil, (DateTimeOffset?)null).SetProperty(u => u.DeletedAt, Relogio.GetUtcNow()).SetProperty(u => u.StatusBeforeDelete, UserStatus.ACTIVE));

    private Task<int> PapelDaContaAsync(string pessoa, PlatformRole papel) => MudarAsync(pessoa, s => s.SetProperty(u => u.PlatformRole, papel));

    /// <param name="Prepara">Como a conta precisa estar.</param>
    /// <param name="Digitados">O que a tela pede, além da senha.</param>
    /// <param name="Destino">Para onde vai, com <c>{0}</c> no lugar da ficha; nulo, a resposta é a própria tela.</param>
    public sealed record Acao(string Nome, Action<UserAccount> Prepara, (string, string)[] Digitados, AuditEventType Evento, bool PedeSenha, string? Destino);

    private static readonly Acao[] Acoes =
    [
        new("senha-temporaria", Convidada, [], AuditEventType.TEMP_PASSWORD_REISSUED, true, null),
        new("segundo-fator", ComSegundoFator, [], AuditEventType.MFA_DISABLED, true, "{0}?aviso=fator-zerado"),
        new("email", _ => { }, [("Email", Novo)], AuditEventType.EMAIL_CHANGE_REQUESTED, true, "{0}?aviso=email-pedido"),
        new("destravar", Travada, [], AuditEventType.USER_UNLOCKED, true, "{0}?aviso=destravada"),
        new("suspender", _ => { }, [], AuditEventType.USER_STATUS_CHANGED, false, "{0}?aviso=suspensa"),
        new("reativar", Suspensa, [], AuditEventType.USER_STATUS_CHANGED, true, "{0}?aviso=reativada"),
        new("encerrar-sessoes", _ => { }, [], AuditEventType.SESSION_REVOKED, false, "{0}?aviso=sessoes-encerradas"),
        new("excluir", _ => { }, [], AuditEventType.USER_DELETED, false, Excluidas + "?aviso=excluida"),
        new("restaurar", Excluida, [], AuditEventType.USER_RESTORED, true, "{0}?aviso=restaurada"),
        new("anonimizar", _ => { }, [("Email", "ANA@example.test ")], AuditEventType.USER_ANONYMIZED, true, "/admin/pessoas?aviso=anonimizada")
    ];

    public static TheoryData<string, bool> CadaAcao()
    {
        var dados = new TheoryData<string, bool>();
        foreach (var acao in Acoes)
        {
            dados.Add(acao.Nome, false);
            dados.Add(acao.Nome, true);
        }

        return dados;
    }

    public static TheoryData<string> SoOsNomes() => [.. Acoes.Select(a => a.Nome)];

    private static Acao Achar(string nome) => Acoes.Single(a => a.Nome == nome);

    private Task<string> PrepararAsync(Acao acao, bool administra = false) => CriarPessoaAsync(ajuste: u =>
    {
        acao.Prepara(u);
        u.PlatformRole = administra ? PlatformRole.PLATFORM_ADMIN : PlatformRole.NONE;
    });

    /// <summary>O que a tela manda: os campos escondidos dela e os digitados.</summary>
    private static Task<Pagina> EnviarAsync(Navegador navegador, string url, Pagina tela, params (string, string)[] digitados) =>
        navegador.PreencherAsync(url, tela, [.. Escondidos(tela), .. digitados]);

    private static (string, string)[] Escondidos(Pagina tela) =>
        [.. new[] { "Conta", "Visto" }.Where(n => tela.Html.Contains($"name=\"{n}\"")).Select(n => (n, Valor(tela, n)))];

    /// <summary>O pedido é a última leitura antes da ação: o que muda depois dela, só o Identity vê.</summary>
    private bool UltimaLeitura(string acao, string pessoa, string rota) => acao switch
    {
        "senha-temporaria" => rota == $"{Api}/{Id(pessoa)}/audit-events",
        "restaurar" => rota == Api && Ponte.Enderecos.Last().Contains("deleted=true"),
        _ => rota == Api
    };

    private Task<int> FeitasAsync() => EventosAsync([.. Acoes.Select(a => a.Evento)]);

    private static string Senha_(Pagina tela) => WebUtility.HtmlDecode(Regex.Match(tela.Html, "<code id=\"temporaria\">([^<]*)</code>").Groups[1].Value);

    /// <summary>As ações que a ficha oferece: as que abrem uma tela e, entre parênteses, as que já valem no botão.</summary>
    private static string[] Oferecidas(Pagina ficha, string pessoa) =>
        [.. Regex.Matches(ficha.Html, $"(href|action)=\"{pessoa}/([a-z-]+)\"").Select(m => m.Groups[1].Value == "href" ? m.Groups[2].Value : $"({m.Groups[2].Value})")];

    // ---- o que a ficha oferece ----

    [Fact]
    public async Task Ficha_oferece_so_o_que_vale_para_a_situacao_da_conta()
    {
        var navegador = await EntrarComoAdminAsync();
        var i = 0;
        foreach (var (caso, prepara, administra, esperadas) in new (string, Action<UserAccount>, bool, string)[]
        {
            ("ativa", _ => { }, false, "email sessoes (destravar) suspender excluir anonimizar"),
            ("com segundo fator", ComSegundoFator, false, "segundo-fator email sessoes (destravar) suspender excluir anonimizar"),
            ("convidada", Convidada, false, "senha-temporaria suspender excluir anonimizar"),
            ("travada", Travada, false, "email sessoes (destravar) suspender excluir anonimizar"),
            ("suspensa", Suspensa, false, "(reativar) excluir anonimizar"),
            ("convidada e suspensa", u => { Convidada(u); Suspensa(u); }, false, "(reativar) excluir anonimizar"),
            // Com senha a pedir, o botão vira uma tela.
            ("administradora travada", u => { Travada(u); ComSegundoFator(u); }, true, "segundo-fator email sessoes destravar suspender excluir anonimizar"),
            ("administradora suspensa", Suspensa, true, "reativar excluir anonimizar")
        })
        {
            var pessoa = await CriarPessoaAsync($"p{i++}@example.test", ajuste: u =>
            {
                prepara(u);
                u.PlatformRole = administra ? PlatformRole.PLATFORM_ADMIN : PlatformRole.NONE;
            });
            var ficha = await navegador.GetAsync(pessoa);
            Assert.Equal((caso, esperadas), (caso, string.Join(' ', Oferecidas(ficha, pessoa))));
            Assert.DoesNotContain("href=\"/conta\">Minha conta</a>.", ficha.Html);
        }
    }

    [Fact]
    public async Task Na_propria_conta_o_painel_nao_oferece_nem_faz_nada()
    {
        var navegador = await EntrarComoAdminAsync();
        var propria = $"{Lista}/{(await LerAsync(Admin))!.Id}";
        var ficha = await navegador.GetAsync(propria);
        Assert.Empty(Oferecidas(ficha, propria));
        Assert.Contains("href=\"/conta\">Minha conta</a>.", ficha.Html);
        foreach (var acao in Acoes)
        {
            Assert.Equal((302, propria + "?aviso=propria"), StatusEDestino(await navegador.GetAsync($"{propria}/{acao.Nome}")));
            var recusado = await navegador.PreencherAsync($"{propria}/{acao.Nome}", ficha, ("Senha", Senha), ("Email", Admin));
            Assert.Equal((409, acao.Nome), (recusado.Status, acao.Nome));
            Assert.Contains("sua própria conta", Erro(recusado));
        }

        Assert.Contains("Minha conta", Aviso(await navegador.GetAsync(propria + "?aviso=propria")));
        Assert.Equal((302, "/conta"), StatusEDestino(await navegador.GetAsync(propria + "/sessoes")));
        Assert.DoesNotContain(Ponte.Pedidos, p => p.Rota.StartsWith(Api + "/") && !p.Rota.EndsWith("/audit-events"));
        Assert.Equal((0, 200), (await FeitasAsync(), (await navegador.GetAsync(propria)).Status));
    }

    // ---- cada ação ----

    [Theory]
    [MemberData(nameof(CadaAcao))]
    public async Task AC_005_2_cada_acao_diz_a_consequencia_e_vale_uma_vez(string nome, bool administra)
    {
        var acao = Achar(nome);
        var navegador = await EntrarComoAdminAsync();
        var pessoa = await PrepararAsync(acao, administra);
        var url = $"{pessoa}/{nome}";
        var tela = await navegador.GetAsync(url);
        Assert.Equal((200, 0), (tela.Status, await FeitasAsync())); // abrir não faz
        var principal = tela.Texto[tela.Texto.IndexOf("<h1", StringComparison.Ordinal)..];
        foreach (var dito in new[] { "Ana Ação", Ana })
            Assert.InRange(principal.IndexOf(dito, StringComparison.Ordinal), 0, principal.IndexOf("<button", StringComparison.Ordinal));
        // Cancelar volta para onde estava o link.
        Assert.Contains($"href=\"{(nome switch { "restaurar" => Excluidas, "encerrar-sessoes" => pessoa + "/sessoes", _ => pessoa })}\">Cancelar", tela.Html);
        Assert.Equal(nome == "anonimizar", principal.Contains("não tem volta"));

        // A senha de quem age, só quando devolve ou facilita o acesso a uma conta de administrador.
        Assert.Equal(administra && acao.PedeSenha, tela.Html.Contains("name=\"Senha\""));
        (string, string)[] senha = [];
        if (administra && acao.PedeSenha)
        {
            foreach (var (digitada, status) in new[] { ("", 422), (SenhaErrada, 401), ("x", 401) })
            {
                var recusado = await EnviarAsync(navegador, url, tela, [.. acao.Digitados, ("Senha", digitada)]);
                Assert.Equal((status, digitada), (recusado.Status, digitada));
                ErroNoCampo(recusado, "senha");
                Assert.Equal("", Valor(recusado, "Senha"));
                if (acao.Digitados.Length > 0)
                    Assert.Equal(acao.Digitados[0].Item2, Valor(recusado, "Email"));
            }

            Assert.Equal(0, await FeitasAsync());
            senha = [("Senha", Senha)];
        }

        var feita = await EnviarAsync(navegador, url, tela, [.. acao.Digitados, .. senha]);
        Assert.Equal((acao.Destino == null ? 200 : 302, acao.Destino?.Replace("{0}", pessoa)), StatusEDestino(feita));
        Assert.Equal(1, await EventosAsync(acao.Evento));
        if (acao.Destino != null)
            Assert.NotEqual("", Aviso(await navegador.GetAsync(feita.Destino!)));
        var conta = await LerAsync();
        Assert.Equal(nome switch
        {
            "suspender" => UserStatus.SUSPENDED,
            "excluir" => UserStatus.DELETED,
            "anonimizar" => null,
            _ => UserStatus.ACTIVE
        }, conta?.Status);
        Assert.Null(conta?.MfaEnabledAt);
        if (nome == "email")
            Assert.Equal(Novo, Assert.Single(Correio.Enviados).Email);
    }

    /// <summary>Os campos digitados não vão ao Identity quando não são pedidos: ele recusaria.</summary>
    [Theory]
    [MemberData(nameof(SoOsNomes))]
    public async Task Senha_que_nao_foi_pedida_nao_vai_ao_identity(string nome)
    {
        var acao = Achar(nome);
        var navegador = await EntrarComoAdminAsync();
        var pessoa = await PrepararAsync(acao);
        var tela = await navegador.GetAsync($"{pessoa}/{nome}");
        Assert.NotEqual(422, (await EnviarAsync(navegador, $"{pessoa}/{nome}", tela, [.. acao.Digitados, ("Senha", SenhaErrada)])).Status);
        Assert.Equal(1, await EventosAsync(acao.Evento));
    }

    [Fact]
    public async Task Destravar_e_reativar_conta_comum_valem_no_botao_da_ficha()
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var (nome, prepara) in new (string, Action<UserAccount>)[] { ("destravar", Travada), ("reativar", Suspensa) })
        {
            var pessoa = await CriarPessoaAsync($"{nome}@example.test", ajuste: prepara);
            var ficha = await navegador.GetAsync(pessoa);
            var formulario = Regex.Match(ficha.Html, $"<form[^>]*action=\"{pessoa}/{nome}\".*?</form>", RegexOptions.Singleline).Value;
            string Escondido(string campo) => WebUtility.HtmlDecode(Regex.Match(formulario, $"name=\"{campo}\"[^>]* value=\"([^\"]*)\"").Groups[1].Value);
            var feita = await navegador.PostAsync($"{pessoa}/{nome}", new() { [Navegador.Token] = Escondido(Navegador.Token), ["Conta"] = Escondido("Conta") });
            Assert.Equal((302, true), (feita.Status, feita.Destino!.StartsWith(pessoa + "?aviso=")));
            Assert.Equal(UserStatus.ACTIVE, (await LerAsync($"{nome}@example.test"))!.Status);
        }
    }

    [Fact]
    public async Task Suspender_derruba_a_sessao_e_reativar_devolve_a_entrada()
    {
        var navegador = await EntrarComoAdminAsync();
        var pessoa = $"{Lista}/{UserId}";
        var dela = await EntrarComoConvidadoAsync();
        Assert.Equal(302, (await EnviarAsync(navegador, pessoa + "/suspender", await navegador.GetAsync(pessoa + "/suspender"))).Status);
        Relogio.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(302, (await dela.GetAsync("/conta")).Status);
        Assert.NotEqual((302, "/"), StatusEDestino(await Abrir(SegundoFator.NovoIp()).EntrarAsync(Email, Senha)));
        Assert.Equal(302, (await EnviarAsync(navegador, pessoa + "/reativar", await navegador.GetAsync(pessoa + "/reativar"))).Status);
        Assert.Equal((302, "/"), StatusEDestino(await Abrir(SegundoFator.NovoIp()).EntrarAsync(Email, Senha)));
        await using var db = Fixture.CreateDbContext();
        Assert.All(await db.AuthAuditLogs.Where(e => e.EventType == AuditEventType.USER_STATUS_CHANGED).ToListAsync(), e => Assert.Contains("Pelo painel", e.Metadata));
    }

    // ---- senha temporária ----

    [Fact]
    public async Task Senha_temporaria_aparece_uma_vez()
    {
        var navegador = await EntrarComoAdminAsync();
        var pessoa = await CriarPessoaAsync(ajuste: Convidada);
        var url = pessoa + "/senha-temporaria";
        var tela = await navegador.GetAsync(url);
        var gerada = await EnviarAsync(navegador, url, tela);
        var senha = Senha_(gerada);
        Assert.Equal((200, true), (gerada.Status, senha.Length >= 12));
        Assert.Contains("no-store", gerada.Cabecalho("Cache-Control"));
        var prazo = (await LerAsync())!.TemporaryPasswordExpiresAt!.Value.ToOffset(TimeSpan.FromHours(-3));
        Assert.Contains(prazo.ToString("dd/MM/yyyy 'às' HH:mm"), gerada.Texto);
        Assert.Contains(Publico + "/trocar-senha", gerada.Texto);
        Assert.DoesNotContain("<form", gerada.Html[gerada.Html.IndexOf("<h1", StringComparison.Ordinal)..]);

        // Abrir de novo não a mostra, em lugar nenhum.
        foreach (var outra in new[] { url, pessoa, Lista, "/conta" })
            Assert.DoesNotContain(senha, (await navegador.GetAsync(outra)).Texto);
        // Um minuto depois, o envio repetido também não: nem mostra a antiga nem gera outra no lugar da que já foi entregue.
        Relogio.Advance(TimeSpan.FromSeconds(61));
        var tarde = await EnviarAsync(navegador, url, tela);
        Assert.Equal((409, ""), (tarde.Status, Senha_(tarde)));
        Assert.Contains("foi gerada depois que você abriu esta tela", Erro(tarde));
        Assert.DoesNotContain(senha, tarde.Texto);
        Assert.Equal(1, await EventosAsync(AuditEventType.TEMP_PASSWORD_REISSUED));

        // A entregue vale, e leva a pessoa a criar a dela.
        var dela = Abrir(SegundoFator.NovoIp());
        var trocada = await dela.PreencherAsync("/trocar-senha", await dela.GetAsync("/trocar-senha"), ("Email", Ana), ("Atual", senha), ("Nova", SenhaNova));
        Assert.Equal(302, trocada.Status);
        Assert.Equal((302, "/"), StatusEDestino(await dela.EntrarAsync(Ana, SenhaNova)));

        LogSem([senha]);
        await NadaNoRedisAsync([senha]);
        foreach (var texto in new[] { senha, WebUtility.UrlEncode(senha), Uri.EscapeDataString(senha) })
            Assert.DoesNotContain(Ponte.Enderecos, e => e.Contains(texto));
    }

    /// <summary>Quem viu que já havia outra e confirma de novo está decidindo.</summary>
    [Fact]
    public async Task Gerar_outra_senha_temporaria_pede_outra_confirmacao()
    {
        var navegador = await EntrarComoAdminAsync();
        var url = await CriarPessoaAsync(ajuste: Convidada) + "/senha-temporaria";
        var tela = await navegador.GetAsync(url);
        // A resposta se perde entre o Identity e o gateway: a senha existe, e ninguém a viu.
        Ponte.Depois = rota => rota.EndsWith("/temporary-password") ? throw new HttpRequestException("caiu") : Task.CompletedTask;
        var perdida = await EnviarAsync(navegador, url, tela);
        Ponte.Depois = _ => Task.CompletedTask;
        Assert.Equal((503, ""), (perdida.Status, Senha_(perdida)));
        Assert.Contains("pode já ter sido gerada", perdida.Texto);

        var aviso = await EnviarAsync(navegador, url, perdida);
        Assert.Equal((409, 1), (aviso.Status, await EventosAsync(AuditEventType.TEMP_PASSWORD_REISSUED)));
        var segunda = await EnviarAsync(navegador, url, aviso);
        Assert.Equal((200, 2), (segunda.Status, await EventosAsync(AuditEventType.TEMP_PASSWORD_REISSUED)));
        Assert.NotEqual("", Senha_(segunda));
        // Aberta de novo, é outro pedido.
        Assert.NotEqual(Senha_(segunda), Senha_(await EnviarAsync(navegador, url, await navegador.GetAsync(url))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Senha_temporaria_no_envio_repetido_e_a_mesma(bool aoMesmoTempo)
    {
        var navegador = await EntrarComoAdminAsync();
        var url = await CriarPessoaAsync(ajuste: Administradora) + "/senha-temporaria";
        var tela = await navegador.GetAsync(url);
        var antes = Desistencias.Recebidos;
        Ponte.Depois = async rota =>
        {
            if (aoMesmoTempo && rota.EndsWith("/temporary-password"))
                Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Recebidos >= antes + 2)));
        };
        var primeiro = EnviarAsync(OutraAba(navegador), url, tela, ("Senha", Senha));
        if (!aoMesmoTempo)
            await primeiro;
        var segundo = await EnviarAsync(OutraAba(navegador), url, tela, ("Senha", Senha));
        Assert.NotEqual("", Senha_(await primeiro));
        Assert.Equal(Senha_(await primeiro), Senha_(segundo));
        Assert.Equal(1, await EventosAsync(AuditEventType.TEMP_PASSWORD_REISSUED));

        // Só o mesmo formulário inteiro: sem a senha, com outra, ou para outra pessoa, não.
        foreach (var outra in new[] { "", SenhaErrada })
            Assert.Equal("", Senha_(await EnviarAsync(navegador, url, tela, ("Senha", outra))));
        var bia = await CriarPessoaAsync("bia@example.test", "Bia", Administradora) + "/senha-temporaria";
        Assert.Equal("", Senha_(await EnviarAsync(navegador, bia, tela, ("Senha", SenhaErrada))));
    }

    /// <summary>A sessão que acabou, ou deixou de administrar, não revê a senha, mesmo repetindo o envio certo.</summary>
    [Theory]
    [InlineData("saiu")]
    [InlineData("caiu")]
    [InlineData("papel")]
    public async Task Senha_temporaria_nao_volta_para_quem_perdeu_a_sessao(string como)
    {
        var navegador = await EntrarComoAdminAsync();
        var url = await CriarPessoaAsync(ajuste: Convidada) + "/senha-temporaria";
        var tela = await navegador.GetAsync(url);
        var aba = OutraAba(navegador);
        var senha = Senha_(await EnviarAsync(navegador, url, tela));
        Assert.NotEqual("", senha);
        var cookie = navegador.Cookies[Navegador.Sessao];
        AccountChange? NaMemoria() => Gateway.Services.GetRequiredService<AccountChanges>().Find(cookie, AccountSubject.TemporaryPassword);
        Assert.NotNull(NaMemoria());
        if (como == "saiu")
        {
            Assert.Equal(302, (await navegador.SairAsync()).Status);
            Assert.Null(NaMemoria()); // nem espera o prazo
        }
        else if (como == "caiu")
            await RevogarTudoAsync();
        else
            await RebaixarAsync();
        var repetido = await EnviarAsync(aba, url, tela);
        Assert.Equal(como == "papel" ? 403 : 302, repetido.Status);
        Assert.DoesNotContain(senha, repetido.Texto);
        Assert.Equal(1, await EventosAsync(AuditEventType.TEMP_PASSWORD_REISSUED));
    }

    // ---- a conta mudou com a tela aberta ----

    /// <summary>O alvo virou administrador: a tela diz, passa a pedir a senha e não faz nada antes de outra confirmação.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alvo_que_virou_administrador_pede_outra_confirmacao(bool noUltimoInstante)
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var acao in Acoes)
        {
            // Sem senha a pedir, o Identity não tem o que recusar no último instante.
            if (noUltimoInstante && !acao.PedeSenha)
                continue;
            var email = $"{acao.Nome}@example.test";
            var pessoa = await CriarPessoaAsync(email, ajuste: acao.Prepara);
            var url = $"{pessoa}/{acao.Nome}";
            var digitados = acao.Nome == "anonimizar" ? [("Email", email)] : acao.Digitados;
            var tela = await navegador.GetAsync(url);
            if (noUltimoInstante)
                Ponte.Depois = rota => UltimaLeitura(acao.Nome, pessoa, rota) ? PapelDaContaAsync(pessoa, PlatformRole.PLATFORM_ADMIN) : Task.CompletedTask;
            else
                await PapelDaContaAsync(pessoa, PlatformRole.PLATFORM_ADMIN);
            var mudou = await EnviarAsync(navegador, url, tela, digitados);
            Ponte.Depois = _ => Task.CompletedTask;
            Assert.Equal((acao.Nome, 409), (acao.Nome, mudou.Status));
            Assert.Contains("agora administra o portal", Erro(mudou));
            Assert.Equal((acao.Nome, 0), (acao.Nome, await EventosDeAsync(pessoa, acao.Evento)));
            Assert.Equal((acao.Nome, acao.PedeSenha), (acao.Nome, mudou.Html.Contains("name=\"Senha\"")));

            // Quem viu o que mudou e envia de novo está decidindo.
            var feita = await EnviarAsync(navegador, url, mudou, [.. digitados, .. acao.PedeSenha ? new[] { ("Senha", Senha) } : []]);
            Assert.Equal((acao.Nome, acao.Destino == null ? 200 : 302), (acao.Nome, feita.Status));
            Assert.Equal((acao.Nome, 1), (acao.Nome, await EventosDeAsync(pessoa, acao.Evento)));
        }
    }

    private Task<int> EventosDeAsync(string pessoa, AuditEventType tipo) =>
        ContarAsync(db => db.AuthAuditLogs.CountAsync(e => e.EventType == tipo && e.UserId == Guid.Parse(Id(pessoa))));

    [Fact]
    public async Task E_mail_trocado_no_meio_nao_anonimiza_a_pessoa_errada()
    {
        var navegador = await EntrarComoAdminAsync();
        var pessoa = await CriarPessoaAsync();
        var url = pessoa + "/anonimizar";
        var tela = await navegador.GetAsync(url);
        foreach (var errado in new[] { "", "ana", "outra@example.test" })
        {
            var recusado = await EnviarAsync(navegador, url, tela, ("Email", errado));
            Assert.Equal((422, errado), (recusado.Status, errado));
            ErroNoCampo(recusado, "email");
            Assert.Equal(errado, Valor(recusado, "Email"));
        }

        await MudarAsync(pessoa, s => s.SetProperty(u => u.Email, Novo));
        var mudou = await EnviarAsync(navegador, url, tela, ("Email", Ana));
        Assert.Equal(409, mudou.Status);
        Assert.Contains(Novo, Erro(mudou));
        Assert.Equal(422, (await EnviarAsync(navegador, url, mudou, ("Email", Ana))).Status);
        Assert.Equal(0, await FeitasAsync());
        Assert.Equal(302, (await EnviarAsync(navegador, url, mudou, ("Email", Novo))).Status);
    }

    /// <summary>O pedido repetido depois do minuto, ou o que outra pessoa já fez: a mesma resposta, sem fazer de novo.</summary>
    [Fact]
    public async Task O_que_ja_esta_feito_da_a_mesma_resposta()
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var nome in new[] { "segundo-fator", "suspender", "reativar", "excluir", "restaurar" })
        {
            var acao = Achar(nome);
            var pessoa = await CriarPessoaAsync($"{nome}@example.test", ajuste: acao.Prepara);
            var url = $"{pessoa}/{nome}";
            var tela = await navegador.GetAsync(url);
            var feita = await EnviarAsync(navegador, url, tela);
            Assert.Equal((302, acao.Destino!.Replace("{0}", pessoa)), StatusEDestino(feita));
            Relogio.Advance(TimeSpan.FromSeconds(61));
            var denovo = StatusEDestino(await EnviarAsync(navegador, url, tela));
            // Do segundo fator não dá para saber se foi este pedido ou a própria pessoa que o desligou, e só o pedido encerra as sessões.
            Assert.Equal(nome == "segundo-fator" ? (302, pessoa + "?aviso=fator-desligado") : StatusEDestino(feita), denovo);
            Assert.Equal((nome, 1), (nome, await EventosDeAsync(pessoa, acao.Evento)));
            // E abrir a confirmação do que já está feito leva a onde se vê isso.
            Assert.Equal((302, nome == "excluir" ? Excluidas : pessoa + "?aviso=nao-cabe"), StatusEDestino(await navegador.GetAsync(url)));
        }
    }

    /// <summary>A pessoa desligou o segundo fator sozinha, com a tela aberta: nada foi pedido ao Identity, e as sessões seguem.</summary>
    [Fact]
    public async Task Segundo_fator_ja_desligado_nao_diz_que_as_sessoes_terminaram()
    {
        var navegador = await EntrarComoAdminAsync();
        var pessoa = await CriarPessoaAsync(ajuste: ComSegundoFator);
        var tela = await navegador.GetAsync(pessoa + "/segundo-fator");
        await MudarAsync(pessoa, s => s.SetProperty(u => u.MfaEnabledAt, (DateTimeOffset?)null).SetProperty(u => u.TotpSecretEnc, (byte[]?)null));
        var enviado = await EnviarAsync(navegador, pessoa + "/segundo-fator", tela);
        Assert.Equal((302, 0), (enviado.Status, await FeitasAsync()));
        var aviso = Aviso(await navegador.GetAsync(enviado.Destino!));
        Assert.Contains("já estava desligado", aviso);
        Assert.Contains("encerre as sessões", aviso);
        Assert.DoesNotContain("terminaram", aviso);
    }

    [Fact]
    public async Task O_que_deixou_de_valer_e_recusado_com_o_motivo()
    {
        var navegador = await EntrarComoAdminAsync();
        var i = 0;
        foreach (var (nome, depois, texto) in new (string, Action<UserAccount>, string)[]
        {
            ("senha-temporaria", _ => { }, "já criou a própria senha"),
            ("senha-temporaria", u => { Convidada(u); Suspensa(u); }, "está suspensa"),
            ("email", Suspensa, "está suspensa"),
            ("email", Convidada, "ainda não criou a própria senha"),
            ("destravar", Suspensa, "está suspensa")
        })
        {
            var acao = Achar(nome);
            foreach (var noUltimoInstante in new[] { false, true })
            {
                var pessoa = await CriarPessoaAsync($"p{i++}@example.test", ajuste: acao.Prepara);
                var url = $"{pessoa}/{nome}";
                var tela = await navegador.GetAsync(url);
                // Só a senha temporária o Identity recusaria pela situação; as outras, quem confere é a tela.
                if (noUltimoInstante && nome != "senha-temporaria")
                    continue;
                async Task MudarTudo()
                {
                    await using var db = Fixture.CreateDbContext();
                    var conta = await db.UserAccounts.SingleAsync(u => u.Id == Guid.Parse(Id(pessoa)));
                    (conta.Status, conta.LockedUntil, conta.MustChangePassword, conta.TemporaryPasswordExpiresAt) = (UserStatus.ACTIVE, null, false, null);
                    depois(conta);
                    await db.SaveChangesAsync();
                }

                if (noUltimoInstante)
                    Ponte.Depois = rota => rota.EndsWith("/audit-events") ? MudarTudo() : Task.CompletedTask;
                else
                    await MudarTudo();
                var recusado = await EnviarAsync(navegador, url, tela, acao.Digitados);
                Ponte.Depois = _ => Task.CompletedTask;
                Assert.Equal((409, nome, noUltimoInstante), (recusado.Status, nome, noUltimoInstante));
                Assert.Contains(texto, Erro(recusado));
                Assert.Equal((302, pessoa + "?aviso=nao-cabe"), StatusEDestino(await navegador.GetAsync(url)));
                Assert.Contains("não vale", Aviso(await navegador.GetAsync(pessoa + "?aviso=nao-cabe")));
            }
        }

        Assert.Equal(0, await FeitasAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conta_excluida_ou_anonimizada_por_outra_pessoa_no_meio(bool noUltimoInstante)
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var acao in Acoes.Where(a => a.Nome is not ("restaurar" or "excluir")))
        {
            if (noUltimoInstante && acao.Nome == "encerrar-sessoes") // a exclusão já as encerrou, e o Identity responde que sim
                continue;
            var email = $"{acao.Nome}@example.test";
            var pessoa = await CriarPessoaAsync(email, ajuste: acao.Prepara);
            var url = $"{pessoa}/{acao.Nome}";
            var tela = await navegador.GetAsync(url);
            if (noUltimoInstante && acao.Nome != "anonimizar") // a excluída ainda pode ser anonimizada
                Ponte.Depois = rota => rota == (acao.Nome == "senha-temporaria" ? $"{Api}/{Id(pessoa)}/audit-events" : Api) ? ExcluirNoBancoAsync(pessoa) : Task.CompletedTask;
            else
                await ExcluirNoBancoAsync(pessoa);
            var recusado = await EnviarAsync(navegador, url, tela, acao.Nome == "anonimizar" ? [("Email", email)] : acao.Digitados);
            Ponte.Depois = _ => Task.CompletedTask;
            Assert.Equal((acao.Nome, 404), (acao.Nome, recusado.Status));
            Assert.Contains("excluída ou anonimizada", Erro(recusado));
            Assert.DoesNotContain("<form", recusado.Html[recusado.Html.IndexOf("<h1", StringComparison.Ordinal)..]);
        }

        Assert.Equal(0, await FeitasAsync());

        // Restaurar quem outra pessoa anonimizou.
        var excluida = await CriarPessoaAsync("excluida@example.test", ajuste: Excluida);
        var restaurar = await navegador.GetAsync(excluida + "/restaurar");
        await MudarAsync(excluida, s => s.SetProperty(u => u.AnonymizedAt, Relogio.GetUtcNow()));
        Assert.Equal(404, (await EnviarAsync(navegador, excluida + "/restaurar", restaurar)).Status);

        // Também depois da última leitura: o Identity recusa com o mesmo código do último administrador, e a tela não os confunde.
        var ultima = await CriarPessoaAsync("ultima@example.test", ajuste: Excluida);
        restaurar = await navegador.GetAsync(ultima + "/restaurar");
        Ponte.Depois = rota => UltimaLeitura("restaurar", ultima, rota) ? MudarAsync(ultima, s => s.SetProperty(u => u.AnonymizedAt, Relogio.GetUtcNow())) : Task.CompletedTask;
        var anonimizada = await EnviarAsync(navegador, ultima + "/restaurar", restaurar);
        Ponte.Depois = _ => Task.CompletedTask;
        Assert.Equal(404, anonimizada.Status);
        Assert.Contains("excluída ou anonimizada", Erro(anonimizada));
    }

    [Fact]
    public async Task AC_005_5_recusa_por_ficar_sem_administrador_diz_isso()
    {
        var navegador = await EntrarComoAdminAsync();
        Ponte.Resposta = rota => rota.EndsWith("/status") ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { code = "ERR-CTX-009" }) } : null;
        var url = await CriarPessoaAsync(ajuste: u => u.PlatformRole = PlatformRole.PLATFORM_ADMIN) + "/suspender";
        var recusado = await EnviarAsync(navegador, url, await navegador.GetAsync(url));
        Assert.Equal(409, recusado.Status);
        Assert.Contains("sem nenhum administrador", Erro(recusado));
        Assert.DoesNotContain("segundo fator", Erro(recusado));
    }

    // ---- e-mail ----

    [Fact]
    public async Task Troca_de_e_mail_pedida_pelo_painel_e_confirmada_pela_pessoa()
    {
        var navegador = await EntrarComoAdminAsync();
        var pessoa = $"{Lista}/{UserId}";
        var url = pessoa + "/email";
        var pedida = await EnviarAsync(navegador, url, await navegador.GetAsync(url), ("Email", $" {Novo} "));
        Assert.Contains("/conta/email/codigo", Aviso(await navegador.GetAsync(pedida.Destino!)));
        Assert.Contains(Email, (await navegador.GetAsync(pessoa)).Texto); // nada mudou ainda
        var dela = await EntrarComoConvidadoAsync();
        var trocada = await dela.PreencherAsync("/conta/email/codigo", await dela.GetAsync("/conta/email/codigo"), ("Codigo", await Correio.CodigoAsync(Novo)));
        Assert.Equal((302, "/entrar?aviso=email-novo"), StatusEDestino(trocada));
        Assert.Equal(UserId, (await LerAsync(Novo))!.Id);
    }

    /// <summary>Encerrar todas as sessões, por qualquer ação, invalida o código da troca no Identity: a tela diz antes.</summary>
    [Fact]
    public async Task Acao_que_cancela_a_troca_de_e_mail_avisa_antes()
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var nome in new[] { "segundo-fator", "suspender", "encerrar-sessoes" })
        {
            var outra = await CriarPessoaAsync($"{nome}@example.test", ajuste: ComSegundoFator);
            Assert.Contains("Uma troca de e-mail ainda não confirmada é cancelada", (await navegador.GetAsync($"{outra}/{nome}")).Texto);
        }

        var excluida = await CriarPessoaAsync("excluida@example.test", ajuste: Excluida);
        foreach (var url in new[] { excluida + "/restaurar", $"{Lista}/{UserId}/excluir" }) // quem apaga os códigos é a exclusão
            Assert.Contains("convite ou uma troca de e-mail que estava pendente", (await navegador.GetAsync(url)).Texto);

        var pessoa = $"{Lista}/{UserId}";
        await EnviarAsync(navegador, pessoa + "/email", await navegador.GetAsync(pessoa + "/email"), ("Email", Novo));
        var codigo = await Correio.CodigoAsync(Novo);
        await EnviarAsync(navegador, pessoa + "/encerrar-sessoes", await navegador.GetAsync(pessoa + "/encerrar-sessoes"));
        Relogio.Advance(TimeSpan.FromMinutes(1)); // o corte vale para o que foi emitido até o mesmo segundo
        var dela = await EntrarComoConvidadoAsync();
        Assert.Equal(401, (await dela.PreencherAsync("/conta/email/codigo", await dela.GetAsync("/conta/email/codigo"), ("Codigo", codigo))).Status);
        Assert.Null(await LerAsync(Novo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Erro_no_e_mail_novo_aparece_no_campo(bool administra)
    {
        var navegador = await EntrarComoAdminAsync();
        await CriarPessoaAsync("usado@example.test");
        await CriarPessoaAsync("excluida@example.test", ajuste: Excluida);
        var url = await PrepararAsync(Achar("email"), administra) + "/email";
        var tela = await navegador.GetAsync(url);
        (string, string)[] senha = administra ? [("Senha", Senha)] : [];
        foreach (var (email, status, texto) in new[]
        {
            ("", 422, "Digite o e-mail"), ("ana", 422, "endereço completo"), ("an\u200ba@example.test", 422, "invisíveis"), (" ANA@example.test", 422, "já é o e-mail"),
            ("usado@example.test", 409, "já é de outra conta"), ("excluida@example.test", 409, "já é de outra conta")
        })
        {
            var recusado = await EnviarAsync(navegador, url, tela, [("Email", email), .. senha]);
            Assert.Equal((email, status), (email, recusado.Status));
            ErroNoCampo(recusado, "email");
            Assert.Contains(texto, recusado.Texto);
            Assert.Equal(email, Valor(recusado, "Email"));
        }

        Assert.Empty(Correio.Enviados);
        Ponte.Resposta = rota => rota.EndsWith("/email-change") ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { code = "ERR-SYS-002" }) } : null;
        var desligado = await EnviarAsync(navegador, url, tela, [("Email", Novo), .. senha]);
        Assert.Equal(503, desligado.Status);
        Assert.Contains("não conseguiu enviar o código", Erro(desligado));
        Ponte.Resposta = rota => rota.EndsWith("/email-change") ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = JsonContent.Create(new { code = "ERR-REQ-005" }) } : null;
        var demais = await EnviarAsync(navegador, url, tela, [("Email", Novo), .. senha]);
        Assert.Equal(429, demais.Status);
        Assert.Contains("uma hora", Erro(demais));
    }

    // ---- sessões ----

    [Fact]
    public async Task AC_005_2_sessoes_da_pessoa_aparecem_e_terminam_uma_ou_todas()
    {
        var navegador = await EntrarComoAdminAsync();
        var pessoa = $"{Lista}/{UserId}";
        var url = pessoa + "/sessoes";
        Assert.Contains("Nenhuma sessão aberta", (await navegador.GetAsync(url)).Texto);
        var abas = new List<Navegador>();
        foreach (var ip in new[] { "198.51.100.71", "198.51.100.72", "198.51.100.73" })
        {
            abas.Add(Abrir(ip));
            Assert.Equal(302, (await abas[^1].EntrarAsync(Email, Senha)).Status);
            Relogio.Advance(TimeSpan.FromSeconds(1));
        }

        var tela = await navegador.GetAsync(url);
        var linhas = Regex.Matches(tela.Html, "<li>.*?</li>", RegexOptions.Singleline).Select(m => m.Value).ToArray();
        Assert.Equal(3, linhas.Length);
        string Sessao(string ip) => Regex.Match(Assert.Single(linhas, l => l.Contains(ip)), "name=\"Sessao\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.Contains($"href=\"{pessoa}/encerrar-sessoes\"", tela.Html);

        // Uma, mesmo sem dar para listar; repetir, ou encerrar a que já caiu, dá a mesma resposta. E encerrar não conta como olhar.
        var id = Sessao("198.51.100.72");
        Ponte.Pedidos.Clear();
        Ponte.Resposta = rota => rota == $"{Api}/{UserId}/sessions" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal((302, url + "?aviso=encerrada"), StatusEDestino(await navegador.PreencherAsync(url, tela, ("Sessao", id))));
            Relogio.Advance(TimeSpan.FromSeconds(61));
        }

        Assert.Equal(2, Ponte.Chamadas($"/sessions/{id}"));
        Assert.Equal(0, Ponte.Chamadas($"/{UserId}/sessions"));
        Assert.Equal(503, (await navegador.GetAsync(url)).Status);
        Ponte.Resposta = _ => null;
        var agora = await navegador.GetAsync(url + "?aviso=encerrada");
        Assert.Contains("encerrada", Aviso(agora));
        Assert.DoesNotContain("198.51.100.72", agora.Texto);
        Assert.Contains("198.51.100.71", agora.Texto);

        // Se o encerramento falha, a tela do erro ainda mostra a lista.
        Ponte.Fora = rota => rota.StartsWith($"{Api}/{UserId}/sessions/");
        var falhou = await navegador.PreencherAsync(url, agora, ("Sessao", Sessao("198.51.100.71")));
        Ponte.Fora = _ => false;
        Assert.Equal((503, true), (falhou.Status, falhou.Texto.Contains("198.51.100.71")));

        // A de outra conta não se encerra por esta tela, nem com o id certo.
        var minha = await ContarAsync(db => db.RefreshTokens.CountAsync(r => r.Status == RefreshTokenStatus.ACTIVE && r.UserId != UserId));
        var alheia = Guid.Empty;
        await using (var db = Fixture.CreateDbContext())
            alheia = (await db.RefreshTokens.Where(r => r.UserId != UserId).OrderByDescending(r => r.CreatedAt).FirstAsync()).FamilyId;
        Assert.Equal((302, url + "?aviso=encerrada"), StatusEDestino(await navegador.PreencherAsync(url, tela, ("Sessao", alheia.ToString()))));
        Assert.Equal(minha, await ContarAsync(db => db.RefreshTokens.CountAsync(r => r.Status == RefreshTokenStatus.ACTIVE && r.UserId != UserId)));

        var todas = pessoa + "/encerrar-sessoes";
        Assert.Equal((302, pessoa + "?aviso=sessoes-encerradas"), StatusEDestino(await EnviarAsync(navegador, todas, await navegador.GetAsync(todas))));
        Assert.Contains("Nenhuma sessão aberta", (await navegador.GetAsync(url)).Texto);
        Relogio.Advance(TimeSpan.FromMinutes(2));
        foreach (var aba in abas)
            Assert.StartsWith("/entrar", (await aba.GetAsync("/conta")).Destino);
        Assert.Equal(200, (await navegador.GetAsync("/conta")).Status);
    }

    // ---- excluídas ----

    [Fact]
    public async Task Excluidas_aparecem_em_lista_propria_e_voltam_por_ela()
    {
        var navegador = await EntrarComoAdminAsync();
        Assert.Contains("Nenhuma conta excluída", (await navegador.GetAsync(Excluidas)).Texto);
        var ana = await CriarPessoaAsync(ajuste: Excluida);
        var bia = await CriarPessoaAsync("bia@example.test", "Bia", u => { Excluida(u); u.PlatformRole = PlatformRole.PLATFORM_ADMIN; });
        await CriarPessoaAsync("anonima@example.test", "Usuário anonimizado", u => { Excluida(u); u.AnonymizedAt = u.CreatedAt; });
        Assert.Contains($"href=\"{Excluidas}\"", (await navegador.GetAsync(Lista)).Html);
        var tela = await navegador.GetAsync(Excluidas);
        Assert.Contains(Ana, Item(tela, "Ana Ação"));
        Assert.Contains(Relogio.GetUtcNow().ToOffset(TimeSpan.FromHours(-3)).ToString("dd/MM/yyyy"), Item(tela, "Ana Ação"));
        Assert.Contains("Administra o portal", Item(tela, "Bia"));
        Assert.DoesNotContain("anonimizado", tela.Texto);
        Assert.DoesNotContain(Email, tela.Texto);
        Assert.Equal(2, Regex.Count(tela.Html, "<li>"));
        const string pendentes = "convite ou uma troca de e-mail que estava pendente"; // a comum volta sem tela de confirmação
        Assert.Contains(pendentes, tela.Texto);

        // A comum, no botão; a de administrador, na tela que pede a senha.
        Assert.Equal(["(restaurar)"], Oferecidas(tela, ana));
        Assert.Equal(["restaurar"], Oferecidas(tela, bia));
        var versao = WebUtility.HtmlDecode(Regex.Match(tela.Html, "name=\"Conta\" value=\"([^\"]+)\"").Groups[1].Value);
        var restaurada = await navegador.PreencherAsync(ana + "/restaurar", tela, ("Conta", versao));
        Assert.Equal((302, ana + "?aviso=restaurada"), StatusEDestino(restaurada));
        var aviso = Aviso(await navegador.GetAsync(restaurada.Destino!));
        Assert.Contains("não voltam", aviso);
        Assert.Contains(pendentes, aviso);
        Assert.DoesNotContain(Ana, (await navegador.GetAsync(Excluidas)).Texto);
        Assert.Contains(Ana, (await navegador.GetAsync(Lista)).Texto);
    }

    // ---- quem entra, Identity fora e proteções ----

    /// <summary>Toda ação, com uma pessoa pronta para ela, mais o fim de uma sessão.</summary>
    private async Task<List<(string Caso, string Pessoa, string Url, Pagina Tela, (string, string)[] Campos, AuditEventType Evento)>> EnviosAsync(Navegador navegador)
    {
        var envios = new List<(string, string, string, Pagina, (string, string)[], AuditEventType)>();
        foreach (var acao in Acoes)
        {
            var email = $"{acao.Nome}@example.test";
            var pessoa = await CriarPessoaAsync(email, ajuste: acao.Prepara);
            var tela = await navegador.GetAsync($"{pessoa}/{acao.Nome}");
            Assert.Equal((acao.Nome, 200), (acao.Nome, tela.Status));
            envios.Add((acao.Nome, pessoa, $"{pessoa}/{acao.Nome}", tela,
                [.. Escondidos(tela), .. acao.Nome == "anonimizar" ? [("Email", email)] : acao.Digitados], acao.Evento));
        }

        await EntrarComoConvidadoAsync();
        var sessoes = await navegador.GetAsync($"{Lista}/{UserId}/sessoes");
        envios.Add(("sessoes", $"{Lista}/{UserId}", $"{Lista}/{UserId}/sessoes", sessoes, [("Sessao", Valor(sessoes, "Sessao"))], AuditEventType.SESSION_REVOKED));
        return envios;
    }

    [Fact]
    public async Task AC_005_4_quem_nao_administra_recebe_403_em_toda_acao()
    {
        var comum = await EntrarComoConvidadoAsync();
        var token = Navegador.LerToken(await comum.GetAsync("/"));
        var textos = new HashSet<string>();
        foreach (var pessoa in new[] { await CriarPessoaAsync(), await CriarPessoaAsync("e@example.test", ajuste: Excluida), $"{Lista}/{Guid.NewGuid()}", $"{Lista}/{UserId}" })
        {
            comum = comum.Trocar(outroIp: SegundoFator.NovoIp());
            Ponte.Pedidos.Clear();
            foreach (var url in Acoes.Select(a => $"{pessoa}/{a.Nome}").Concat([pessoa + "/sessoes", Excluidas, Excluidas + "?handler=x", pessoa + "/suspender?handler=x"]))
            {
                Assert.Equal(403, (await comum.EnviarAsync(new HttpRequestMessage(HttpMethod.Head, url), [])).Status);
                foreach (var resposta in new[] { await comum.GetAsync(url), await comum.PostAsync(url, new() { [Navegador.Token] = token, ["Senha"] = Senha, ["Email"] = Ana, ["Sessao"] = UserId.ToString() }) })
                {
                    Assert.Equal((403, url), (resposta.Status, url));
                    textos.Add(resposta.Texto);
                }

                foreach (var metodo in new[] { HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch })
                    Assert.Equal(405, (await comum.EnviarAsync(new HttpRequestMessage(metodo, url), [("Origin", Publico)])).Status);
            }

            Assert.DoesNotContain(Ponte.Pedidos, p => p.Rota.StartsWith(Api));
        }

        Assert.DoesNotContain("Ana", Assert.Single(textos));
        Assert.Equal(0, await FeitasAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Sessao_que_caiu_ou_perdeu_o_papel_no_meio_nao_faz_nada(bool perdeuOPapel, bool depoisDaLista)
    {
        var navegador = await EntrarComoAdminAsync();
        var envios = await EnviosAsync(navegador);
        var antes = await FeitasAsync();
        Task Derrubar() => perdeuOPapel ? RebaixarAsync() : RevogarTudoAsync();
        if (!depoisDaLista)
            await Derrubar();
        foreach (var (caso, pessoa, url, tela, campos, _) in envios)
        {
            var aba = OutraAba(navegador);
            if (perdeuOPapel && depoisDaLista)
                await ContarAsync(db => db.UserAccounts.Where(u => u.Email == Admin).ExecuteUpdateAsync(s => s.SetProperty(u => u.PlatformRole, PlatformRole.PLATFORM_ADMIN)));
            if (!perdeuOPapel && depoisDaLista)
            {
                // Cada ação com a sua sessão: a da anterior já caiu.
                Relogio.Advance(TimeSpan.FromSeconds(31));
                var nova = Abrir(SegundoFator.NovoIp());
                var codigo = await SenhaCertaAsync(nova, Admin);
                Assert.Equal(302, (await nova.PreencherAsync(codigo, await nova.GetAsync(codigo), ("Codigo", Codigo(Admin)))).Status);
                aba.Cookies[Navegador.Sessao] = nova.Cookies[Navegador.Sessao];
            }

            var caiu = false;
            Ponte.Depois = async rota =>
            {
                if (depoisDaLista && !caiu && UltimaLeitura(caso, pessoa, rota))
                {
                    caiu = true;
                    await Derrubar();
                }
            };
            var resposta = await aba.PreencherAsync(url, tela, campos);
            Ponte.Depois = _ => Task.CompletedTask;
            Assert.Equal((depoisDaLista, caso), (caiu, caso));
            if (perdeuOPapel)
                Assert.Equal((403, caso), (resposta.Status, caso));
            else
                Assert.Equal((302, "/entrar?aviso=sessao-terminada&voltar=%2Fadmin%2Fpessoas", caso), (resposta.Status, resposta.Destino, caso));
        }

        Assert.Equal(antes, await FeitasAsync());
    }

    [Fact]
    public async Task Identity_fora_do_ar_nao_desloga_e_diz_se_pode_ter_valido()
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var (caso, pessoa, url, tela, campos, evento) in await EnviosAsync(navegador))
        {
            foreach (var (fora, gravando) in new (Func<string, bool>, bool)[]
            {
                (_ => true, false), (rota => rota == Api, false),
                (rota => rota.StartsWith(Api + "/") && !rota.EndsWith("/audit-events") && !(caso == "sessoes" && rota.EndsWith("/sessions")), true)
            })
            {
                Ponte.Fora = fora;
                var falhou = await navegador.PreencherAsync(url, tela, campos);
                Ponte.Fora = _ => false;
                Assert.Equal((503, caso, gravando), (falhou.Status, caso, gravando));
                Assert.Contains("fora do ar", falhou.Texto);
                Assert.Contains("role=\"alert\"", falhou.Html);
                Assert.Equal((caso, gravando), (caso, falhou.Texto.Contains("pode já ter")));
                foreach (var (nome, valor) in campos.Where(c => c.Item1 == "Email"))
                    Assert.Equal(valor, Valor(falhou, nome));
            }

            var antes = await EventosDeAsync(pessoa, evento);
            Assert.InRange((await navegador.PreencherAsync(url, tela, campos)).Status, 200, 302);
            Assert.Equal((caso, antes + 1), (caso, await EventosDeAsync(pessoa, evento)));
            Ponte.Fora = _ => true;
            Assert.Equal(503, (await navegador.GetAsync(url)).Status);
            Ponte.Fora = _ => false;
        }

        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        Ponte.Fora = rota => rota == Api;
        Assert.Equal(503, (await navegador.GetAsync(Excluidas)).Status);
    }

    /// <summary>A mudança valeu e só a resposta se perdeu: repetir chega à mesma resposta, sem fazer duas vezes o que não pode.</summary>
    [Fact]
    public async Task Resposta_perdida_nao_vira_erro_no_envio_seguinte()
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var (caso, pessoa, url, tela, campos, _) in await EnviosAsync(navegador))
        {
            if (caso == "senha-temporaria") // tem teste próprio
                continue;
            Ponte.Depois = rota => rota.StartsWith(Api + "/") && !rota.EndsWith("/audit-events") && !(caso == "sessoes" && rota.EndsWith("/sessions"))
                ? throw new HttpRequestException("caiu") : Task.CompletedTask;
            var perdido = await navegador.PreencherAsync(url, tela, campos);
            Ponte.Depois = _ => Task.CompletedTask;
            Assert.Equal((caso, 503), (caso, perdido.Status));
            Assert.Contains("pode já ter", perdido.Texto);
            var repetido = await navegador.PreencherAsync(url, perdido, campos);
            // Da anonimizada não sobra nada por onde reconhecer o pedido: a tela diz que a conta não existe mais, que é o que se queria.
            Assert.Equal((caso, caso == "anonimizar" ? 404 : 302), (caso, repetido.Status));
            if (caso == "anonimizar")
            {
                Assert.Contains("excluída ou anonimizada", Erro(repetido));
                Assert.DoesNotContain("outra pessoa", repetido.Texto);
                Assert.DoesNotContain("ada foi feito", repetido.Texto);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Envio_repetido_vale_uma_vez_e_da_a_mesma_resposta(bool aoMesmoTempo)
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var (caso, pessoa, url, tela, campos, evento) in await EnviosAsync(navegador))
        {
            var (eventos, antes) = (await EventosDeAsync(pessoa, evento), Desistencias.Recebidos);
            Ponte.Depois = async _ =>
            {
                if (aoMesmoTempo)
                    Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Recebidos >= antes + 2)));
            };
            var primeiro = OutraAba(navegador).PreencherAsync(url, tela, campos);
            if (!aoMesmoTempo)
                await primeiro;
            var segundo = await OutraAba(navegador).PreencherAsync(url, tela, campos);
            Ponte.Depois = _ => Task.CompletedTask;
            Assert.Equal((caso, (await primeiro).Status, (await primeiro).Destino, Senha_(await primeiro)), (caso, segundo.Status, segundo.Destino, Senha_(segundo)));
            Assert.InRange(segundo.Status, 200, 302);
            Assert.Equal((caso, eventos + 1), (caso, await EventosDeAsync(pessoa, evento)));
        }
    }

    [Fact]
    public async Task Outro_subdominio_e_formulario_vencido_nao_fazem_nada()
    {
        var navegador = await EntrarComoAdminAsync();
        var envios = await EnviosAsync(navegador);
        var antes = await FeitasAsync();
        foreach (var (caso, _, url, tela, campos, _) in envios)
        {
            var envio = campos.ToDictionary(c => c.Item1, c => c.Item2);
            foreach (var origem in new[] { "https://planner.exemplo.test", "null", null })
                Assert.Equal((403, caso), ((await navegador.PostAsync(url, new(envio) { [Navegador.Token] = Navegador.LerToken(tela) }, origem)).Status, caso));
            var vencido = await navegador.PostAsync(url, new(envio) { [Navegador.Token] = "lixo" });
            Assert.Equal((400, caso), (vencido.Status, caso));
            Assert.Contains("tente de novo", vencido.Texto);
            foreach (var (nome, valor) in Escondidos(vencido))
                Assert.Equal((caso, envio[nome]), (caso, valor)); // o que mudou nesse tempo não passa por visto
        }

        Assert.Equal(antes, await FeitasAsync());
    }

    /// <summary>O formulário vencido volta com a conta de agora na tela, mas não diz o que mudou: quem envia de novo ainda não viu.</summary>
    [Fact]
    public async Task Conta_que_mudou_com_o_formulario_vencido_ainda_pede_outra_confirmacao()
    {
        var navegador = await EntrarComoAdminAsync();
        Task<Pagina> VencerAsync(string url, Pagina tela) => navegador.PostAsync(url, Escondidos(tela).ToDictionary(c => c.Item1, c => c.Item2));

        var pessoa = await CriarPessoaAsync();
        var suspender = pessoa + "/suspender";
        var tela = await navegador.GetAsync(suspender);
        await PapelDaContaAsync(pessoa, PlatformRole.PLATFORM_ADMIN);
        var vencida = await VencerAsync(suspender, tela);
        Assert.Equal(400, vencida.Status);
        var mudou = await EnviarAsync(navegador, suspender, vencida);
        Assert.Equal((409, 0), (mudou.Status, await EventosAsync(AuditEventType.USER_STATUS_CHANGED)));
        Assert.Contains("agora administra o portal", Erro(mudou));

        // Já havia uma senha temporária quando a tela abriu: o formulário vencido não a faz parecer nova.
        var gerar = await CriarPessoaAsync("bia@example.test", ajuste: Convidada) + "/senha-temporaria";
        Assert.Equal(200, (await EnviarAsync(navegador, gerar, await navegador.GetAsync(gerar))).Status);
        vencida = await VencerAsync(gerar, await navegador.GetAsync(gerar));
        Assert.Equal((400, 200), (vencida.Status, (await EnviarAsync(navegador, gerar, vencida)).Status));
    }

    [Fact]
    public async Task Pessoa_ou_acao_que_nao_existe_e_pagina_nao_encontrada()
    {
        var navegador = await EntrarComoAdminAsync();
        var (pessoa, falsa) = (await CriarPessoaAsync(), $"{Lista}/{Guid.NewGuid()}");
        foreach (var url in Acoes.Select(a => $"{falsa}/{a.Nome}").Concat([falsa + "/sessoes", pessoa + "/apagar-tudo", pessoa + "/excluir/ja", Excluidas + "/x"]))
            Assert.Equal((404, url), ((await navegador.GetAsync(url)).Status, url));
        // A caixa do endereço não muda a ação.
        Assert.Contains("Suspender", (await navegador.GetAsync(pessoa + "/SUSPENDER")).Texto);
        Assert.Equal((302, pessoa + "?aviso=suspensa"), StatusEDestino(await EnviarAsync(navegador, pessoa + "/Suspender", await navegador.GetAsync(pessoa + "/SUSPENDER"))));
    }

    // ---- privacidade, texto e acessibilidade ----

    [Fact]
    public async Task Dados_pessoais_e_senhas_nao_vao_para_log_endereco_titulo_nem_redis()
    {
        const string nome = "Beatriz Reservada", email = "bia.reservada@example.test", ip = "198.51.100.77";
        var navegador = await EntrarComoAdminAsync();
        var paginas = new List<Pagina>();
        var segredos = new List<string> { Senha, SenhaErrada };
        foreach (var acao in Acoes)
        {
            await ContarAsync(db => db.UserAccounts.Where(u => u.Email == email).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, $"velha-{acao.Nome}@example.test")));
            var pessoa = await CriarPessoaAsync(email, nome, u => { acao.Prepara(u); u.PlatformRole = PlatformRole.PLATFORM_ADMIN; });
            var url = $"{pessoa}/{acao.Nome}";
            var tela = await navegador.GetAsync(url);
            var digitados = acao.Nome == "anonimizar" ? [("Email", email)] : acao.Digitados;
            paginas.Add(tela);
            paginas.Add(await EnviarAsync(navegador, url, tela, [.. digitados, ("Senha", SenhaErrada)]));
            Ponte.Fora = rota => rota.StartsWith(Api + "/"); // o aviso do gateway cita a rota
            paginas.Add(await EnviarAsync(navegador, url, tela, [.. digitados, ("Senha", Senha)]));
            Ponte.Fora = _ => false;
            var feita = await EnviarAsync(navegador, url, tela, [.. digitados, ("Senha", Senha)]);
            if (acao.Destino == null)
                segredos.Add(Senha_(feita));
            else
                paginas.Add(feita);
            Relogio.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(200, (await Abrir(ip).GetAsync("/entrar")).Status);
        await Abrir(ip).EntrarAsync(Email, Senha);
        paginas.Add(await navegador.GetAsync($"{Lista}/{UserId}/sessoes"));
        Assert.Contains(ip, paginas[^1].Texto);
        paginas.Add(await navegador.GetAsync(Excluidas));

        string[] pessoais = [nome, email, Novo, ip];
        LogSem([.. pessoais, .. segredos]);
        await NadaNoRedisAsync([nome, email, .. segredos]); // o e-mail novo fica no do Identity, com o código, por 30 minutos
        foreach (var texto in pessoais.Concat(segredos).SelectMany(s => new[] { s, WebUtility.UrlEncode(s), Uri.EscapeDataString(s) }))
        {
            Assert.DoesNotContain(Ponte.Enderecos, e => e.Contains(texto, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(paginas, p => p.Destino?.Contains(texto, StringComparison.OrdinalIgnoreCase) == true);
            Assert.DoesNotContain(paginas, p => Regex.Match(p.Texto, "<title>.*?</title>", RegexOptions.Singleline).Value.Contains(texto));
            Assert.DoesNotContain(paginas, p => Regex.Matches(p.Texto, "(?:href|action)=\"([^\"]*)\"").Any(m => m.Value.Contains(texto)));
        }

        foreach (var segredo in segredos)
            Assert.DoesNotContain(paginas, p => p.Texto.Contains(segredo));
    }

    [Fact]
    public async Task Telas_das_acoes_funcionam_sem_javascript_com_rotulos_e_texto_escapado()
    {
        const string html = "<script>alert('é')</script> \"João\" & Cia";
        var navegador = await EntrarComoAdminAsync();
        var paginas = new List<Pagina> { await navegador.GetAsync(Excluidas) };
        var i = 0;
        foreach (var acao in Acoes)
        {
            var pessoa = await CriarPessoaAsync($"p{i++}@example.test", html, u => { acao.Prepara(u); u.PlatformRole = PlatformRole.PLATFORM_ADMIN; });
            var url = $"{pessoa}/{acao.Nome}";
            var tela = await navegador.GetAsync(url);
            Assert.Contains(html, tela.Texto);
            paginas.Add(tela);
            if (acao.PedeSenha)
                paginas.Add(await EnviarAsync(navegador, url, tela, ("Email", ""), ("Senha", "")));
            paginas.Add(await navegador.PreencherAsync(url, tela, ("Conta", "outra")));
            Assert.Matches("id=\"erro\" role=\"alert\"", paginas[^1].Html);
            if (acao.Nome == "senha-temporaria")
                paginas.Add(await EnviarAsync(navegador, url, tela, ("Senha", Senha)));
            if (acao.Nome != "restaurar")
                paginas.Add(await navegador.GetAsync(pessoa));
        }

        await EntrarComoConvidadoAsync();
        paginas.Add(await navegador.GetAsync($"{Lista}/{UserId}/sessoes"));
        await CriarPessoaAsync("fim@example.test", html, Excluida);
        paginas.Add(await navegador.GetAsync(Excluidas));
        Assert.Contains(html, paginas[^1].Texto);
        foreach (var pagina in paginas)
        {
            Assert.DoesNotContain("<script", pagina.Html);
            Assert.DoesNotContain("style=", pagina.Html);
            Assert.Contains("no-store", pagina.Cabecalho("Cache-Control"));
            Assert.Single(Regex.Matches(pagina.Html, "<h1"));
            Assert.InRange(Regex.Count(pagina.Html, "\\sautofocus"), 0, 1);
            Assert.DoesNotMatch("tabindex=\"[1-9]", pagina.Html);
            foreach (Match campo in Regex.Matches(pagina.Html, "<(?:input|select)(?![^>]*type=\"hidden\")[^>]*>"))
            {
                Assert.Contains($"<label for=\"{Regex.Match(campo.Value, " id=\"([^\"]+)\"").Groups[1].Value}\">", pagina.Html);
                Assert.Contains(campo.Value.Contains("type=\"password\"") ? "autocomplete=\"current-password\"" : "autocomplete=\"off\"", campo.Value);
            }

            var ids = Regex.Matches(pagina.Html, " id=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
            Assert.Equal(ids.Distinct(), ids);
            foreach (var id in Regex.Matches(pagina.Html, "aria-(?:describedby|labelledby)=\"([^\"]*)\"").SelectMany(m => m.Groups[1].Value.Split(' ')))
                Assert.Contains(id, ids);
        }
    }

    [Fact]
    public async Task Avisos_das_acoes_vem_de_uma_lista_fixa()
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var url in new[] { Lista, Excluidas, $"{Lista}/{UserId}/sessoes" })
            foreach (var texto in new[] { "Ligue+para+0800", "excluida&aviso=x", "" })
                Assert.DoesNotContain("role=\"status\"", (await navegador.GetAsync($"{url}?aviso={texto}")).Html);
    }
}
