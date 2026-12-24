using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>O que os testes do painel de pessoas têm em comum.</summary>
public abstract class PessoasTests(TestcontainersFixture fixture) : TelasTests(fixture)
{
    protected const string Lista = "/admin/pessoas", Nova = "/admin/pessoas/nova", Projetos = "/admin/projetos";
    protected const string Api = "/api/v1/users", ApiProjetos = "/api/v1/projects";
    protected const string Ana = "ana@example.test";

    protected static (string, string)[] Campos(string email = Ana, string nome = "Ana Ação", string papel = "comum", string? senha = null) =>
        [("Email", email), ("Nome", nome), ("Papel", papel), .. senha == null ? Array.Empty<(string, string)>() : [("Senha", senha)]];

    protected static async Task<Pagina> ConvidarAsync(Navegador navegador, params (string, string)[] campos) =>
        await navegador.PreencherAsync(Nova, await navegador.GetAsync(Nova), campos);

    protected async Task<string> CriarPessoaAsync(string email = Ana, string nome = "Ana Ação", Action<UserAccount>? ajuste = null)
    {
        var id = Guid.NewGuid();
        await CriarContaAsync(id, email, u =>
        {
            u.Name = nome;
            ajuste?.Invoke(u);
        });
        return $"{Lista}/{id}";
    }

    protected static void Convidada(UserAccount u) => (u.MustChangePassword, u.TemporaryPasswordExpiresAt) = (true, u.CreatedAt.AddHours(1));

    protected static void Administradora(UserAccount u)
    {
        Convidada(u);
        u.PlatformRole = PlatformRole.PLATFORM_ADMIN;
    }

    protected async Task<string> CriarProjetoSemAcessoAsync(string slug = "planner", string nome = "Planner", string endereco = Planner, bool ativo = true)
    {
        await CriarProjetoAsync(slug, nome, endereco, liberado: false, ativo: ativo);
        await using var db = Fixture.CreateDbContext();
        return $"{Projetos}/{(await db.Projects.SingleAsync(p => p.Slug == slug)).Id}";
    }

    protected static string Id(string url) => url.Split('/')[3];

    protected static string Remover(string pessoa, string projeto) => $"{pessoa}/projetos/{Id(projeto)}/remover";

    protected async Task LiberarNoBancoAsync(string pessoa, string projeto, ProjectRole papel = ProjectRole.USER)
    {
        await using var db = Fixture.CreateDbContext();
        db.ProjectAccesses.Add(new ProjectAccess
        {
            UserId = Guid.Parse(Id(pessoa)), ProjectId = Guid.Parse(Id(projeto)), Role = papel, CreatedAt = Relogio.GetUtcNow(), CreatedBy = UserId
        });
        await db.SaveChangesAsync();
    }

    protected Task<int> TirarNoBancoAsync() => ContarAsync(db => db.ProjectAccesses.ExecuteDeleteAsync());

    protected Task<int> TrocarNoBancoAsync(ProjectRole papel) => ContarAsync(db => db.ProjectAccesses.ExecuteUpdateAsync(s => s.SetProperty(a => a.Role, papel)));

    protected async Task<string> PapelAsync(string pessoa, string projeto)
    {
        await using var db = Fixture.CreateDbContext();
        return (await db.ProjectAccesses.AsNoTracking().SingleOrDefaultAsync(a => a.UserId == Guid.Parse(Id(pessoa)) && a.ProjectId == Guid.Parse(Id(projeto))))?.Role.ToString() ?? "nenhum";
    }

    protected async Task<UserAccount?> LerAsync(string email = Ana)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.UserAccounts.AsNoTracking().SingleOrDefaultAsync(u => u.Email == email);
    }

    protected Task<int> MudarAsync(string pessoa, Action<UpdateSettersBuilder<UserAccount>> mudanca) =>
        ContarAsync(db => db.UserAccounts.Where(u => u.Id == Guid.Parse(Id(pessoa))).ExecuteUpdateAsync(mudanca));

    protected Task<int> EventosAsync(params AuditEventType[] tipos) => ContarAsync(db => db.AuthAuditLogs.CountAsync(e => tipos.Contains(e.EventType)));

    protected static readonly AuditEventType[] DeAcesso =
        [AuditEventType.PROJECT_ACCESS_GRANTED, AuditEventType.PROJECT_ACCESS_ROLE_CHANGED, AuditEventType.PROJECT_ACCESS_REMOVED];

    protected static readonly AuditEventType[] Todos =
        [.. DeAcesso, AuditEventType.USER_CREATED, AuditEventType.USER_UPDATED, AuditEventType.INVITE_SENT];

    protected static (string, string)[] Liberar(string alvo, string papel = "USER") => [("Acao", "liberar"), ("Alvo", Id(alvo)), ("Papel", papel)];

    /// <summary>Os campos da linha deste alvo, como estão na tela, com o papel escolhido.</summary>
    protected static (string, string)[] Trocar(Pagina tela, string alvo, string papel)
    {
        var visto = Regex.Match(tela.Html, $"name=\"Alvo\" value=\"{Id(alvo)}\">\\s*<input type=\"hidden\" name=\"Visto\" value=\"([^\"]*)\"");
        Assert.True(visto.Success, "o acesso não está na tela");
        return [("Acao", "papel"), ("Alvo", Id(alvo)), ("Papel", papel), ("Visto", visto.Groups[1].Value)];
    }

    protected static Task<Pagina> RenomearAsync(Navegador navegador, string url, Pagina tela, string nome) =>
        navegador.PreencherAsync(url, tela, ("Nome", nome), ("Versao", Valor(tela, "Versao")));

    protected static Task<Pagina> ConfirmarAsync(Navegador navegador, string url, Pagina tela) =>
        navegador.PreencherAsync(url, tela, ("Visto", Valor(tela, "Visto")));

    protected static string Erro(Pagina tela) =>
        WebUtility.HtmlDecode(Assert.Single(Regex.Matches(tela.Html, "<p class=\"erro\"[^>]*>([^<]*)</p>")).Groups[1].Value);

    protected static string Escolhido(Pagina tela, string id) =>
        Regex.Match(Regex.Match(tela.Html, $"<select id=\"{id}\".*?</select>", RegexOptions.Singleline).Value, "value=\"([^\"]*)\" selected").Groups[1].Value;

    protected static string[] Opcoes(Pagina tela, string id) =>
        [.. Regex.Matches(Regex.Match(tela.Html, $"<select id=\"{id}\".*?</select>", RegexOptions.Singleline).Value, "<option[^>]*>([^<]*)<").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))];

    /// <summary>O item da lista com este nome, sem as marcas.</summary>
    protected static string Item(Pagina tela, string nome) => Regex.Replace(WebUtility.HtmlDecode(Assert.Single(
        Regex.Matches(tela.Html, "<li>.*?</li>", RegexOptions.Singleline), m => WebUtility.HtmlDecode(m.Value).Contains($">{nome}<")).Value), "(?:<[^>]+>|\\s)+", " ");
}

/// <summary>O painel de pessoas, <c>/admin/pessoas</c>, e quem tem acesso a cada projeto (REQ-005).</summary>
[Collection("SharedContainers")]
public class AdminPessoasTests(TestcontainersFixture fixture) : PessoasTests(fixture)
{
    // ---- convidar ----

    [Fact]
    public async Task AC_005_2_administrador_convida_uma_pessoa_e_ela_cria_a_senha()
    {
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(Nova);
        Assert.DoesNotContain("name=\"Senha\"", tela.Html);
        var criada = await navegador.PreencherAsync(Nova, tela, Campos($" {Ana} ", " Ana Ação "));
        var conta = (await LerAsync())!;
        Assert.Equal(("Ana Ação", PlatformRole.NONE, true), (conta.Name, conta.PlatformRole, conta.MustChangePassword));
        Assert.Equal((302, $"{Lista}/{conta.Id}?aviso=convidada"), StatusEDestino(criada));
        var ficha = await navegador.GetAsync(criada.Destino!);
        Assert.Contains("convite enviado", Aviso(ficha));
        Assert.Contains("Convidada", ficha.Texto);

        // Com o código do e-mail, a pessoa entra.
        var pessoa = Abrir(SegundoFator.NovoIp());
        var aceito = await pessoa.PreencherAsync("/convite", await pessoa.GetAsync("/convite"),
            ("Email", Ana), ("Codigo", await Correio.CodigoAsync(Ana)), ("Nova", SenhaNova));
        Assert.Equal(302, aceito.Status);
        Assert.Contains("Ativa", Item(await navegador.GetAsync(Lista), "Ana Ação"));
    }

    [Fact]
    public async Task Criar_administrador_pede_a_senha_de_quem_cria_sem_perder_o_digitado()
    {
        var navegador = await EntrarComoAdminAsync();
        // Sem JavaScript, o campo só aparece depois da escolha: isto não é erro.
        var pede = await ConvidarAsync(navegador, Campos(papel: "administrador"));
        Assert.Equal(200, pede.Status);
        Assert.DoesNotContain("role=\"alert\"", pede.Html);
        Assert.Equal((Ana, "Ana Ação", "administrador"), (Valor(pede, "Email"), Valor(pede, "Nome"), Escolhido(pede, "papel")));
        Assert.Matches("<input id=\"senha\"[^>]* autofocus", pede.Html);
        Assert.Single(Regex.Matches(pede.Html, "\\sautofocus"));

        foreach (var (senha, status) in new[] { ("", 422), (SenhaErrada, 401), ("x", 401) })
        {
            var recusado = await navegador.PreencherAsync(Nova, pede, Campos(papel: "administrador", senha: senha));
            Assert.Equal((status, senha), (recusado.Status, senha));
            ErroNoCampo(recusado, "senha");
            Assert.Equal((Ana, "Ana Ação", "administrador", ""), (Valor(recusado, "Email"), Valor(recusado, "Nome"), Escolhido(recusado, "papel"), Valor(recusado, "Senha")));
        }

        // O Identity usa um código só para o e-mail e a senha fora da regra: o do e-mail não pode aparecer como senha errada.
        var invisivel = await navegador.PreencherAsync(Nova, pede, Campos("an\u200ba@example.test", papel: "administrador", senha: Senha));
        Assert.Equal(422, invisivel.Status);
        ErroNoCampo(invisivel, "email");
        Assert.Contains("invisíveis", invisivel.Texto);

        Assert.Null(await LerAsync());
        var criada = await navegador.PreencherAsync(Nova, pede, Campos(papel: "administrador", senha: Senha));
        Assert.StartsWith(Lista, criada.Destino);
        Assert.Equal(PlatformRole.PLATFORM_ADMIN, (await LerAsync())!.PlatformRole);
        Assert.Contains("Administra o portal", Item(await navegador.GetAsync(Lista), "Ana Ação"));
    }

    /// <summary>Quem desistiu de criar um administrador não precisa apagar a senha: ela nem vai ao Identity, que recusaria.</summary>
    [Fact]
    public async Task Senha_digitada_nao_vai_na_criacao_de_conta_comum()
    {
        var navegador = await EntrarComoAdminAsync();
        Assert.Equal(302, (await ConvidarAsync(navegador, Campos(senha: SenhaErrada))).Status);
        Assert.Equal(PlatformRole.NONE, (await LerAsync())!.PlatformRole);
    }

    [Fact]
    public async Task Senha_errada_demais_nas_telas_tranca_a_conta_como_no_login()
    {
        var pessoa = await CriarPessoaAsync(ajuste: Administradora);
        var navegador = await EntrarComoAdminAsync();
        var ficha = await navegador.GetAsync(pessoa);
        for (var i = 0; i < 5; i++)
            Assert.Equal(401, (await (i % 2 == 0
                ? ConvidarAsync(navegador, Campos("nova@example.test", papel: "administrador", senha: SenhaErrada + i))
                : navegador.PreencherAsync(pessoa, ficha, ("Acao", "convite"), ("Senha", SenhaErrada + i)))).Status);
        foreach (var travada in new[]
        {
            await ConvidarAsync(navegador, Campos("nova@example.test", papel: "administrador", senha: Senha)),
            await navegador.PreencherAsync(pessoa, ficha, ("Acao", "convite"), ("Senha", Senha))
        })
        {
            Assert.Equal(401, travada.Status);
            ErroNoCampo(travada, "senha");
            Assert.Contains("bloqueada", travada.Texto);
        }

        Assert.Null(await LerAsync("nova@example.test"));
        Assert.Empty(Correio.Enviados);
    }

    [Fact]
    public async Task Convite_que_nao_saiu_diz_o_que_fazer()
    {
        var navegador = await EntrarComoAdminAsync();
        var pessoa = await CriarPessoaAsync(ajuste: Convidada);
        // Assim responde o Identity com o envio desligado.
        Ponte.Resposta = rota => rota == Api
            ? new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(new { id = Id(pessoa), invite_sent = false }) } : null;
        var criada = await ConvidarAsync(navegador, Campos());
        Ponte.Resposta = _ => null;
        Assert.Equal((302, pessoa + "?aviso=sem-convite"), StatusEDestino(criada));
        var ficha = await navegador.GetAsync(criada.Destino!);
        Assert.Contains("não saiu", Aviso(ficha));
        Assert.Contains("reenvie", Aviso(ficha));
        Assert.Contains("Reenviar convite", ficha.Texto);
    }

    [Theory]
    [InlineData("Email", "ana")]
    [InlineData("Email", "")]
    [InlineData("Email", "an\u200ba@example.test")]
    [InlineData("Email", "\"an\u00a0a\"@example.test")]
    [InlineData("Nome", "A")]
    [InlineData("Nome", "")]
    [InlineData("Nome", "An\u200ba")]
    [InlineData("Papel", "")]
    [InlineData("Papel", "PLATFORM_ADMIN")]
    public async Task Erro_do_convite_aparece_no_campo_e_o_digitado_permanece(string campo, string valor)
    {
        var navegador = await EntrarComoAdminAsync();
        var campos = Campos().Select(c => c.Item1 == campo ? (campo, valor) : c).ToArray();
        var recusado = await ConvidarAsync(navegador, campos);
        Assert.Equal(422, recusado.Status);
        ErroNoCampo(recusado, campo.ToLowerInvariant());
        foreach (var (nome, digitado) in campos.Where(c => c.Item1 != "Papel"))
            Assert.Equal((nome, digitado), (nome, Valor(recusado, nome)));
        Assert.Null(await LerAsync());
        Assert.Equal(302, (await navegador.PreencherAsync(Nova, recusado, Campos())).Status);
    }

    [Fact]
    public async Task E_mail_que_ja_existe_diz_o_que_se_sabe()
    {
        var navegador = await EntrarComoAdminAsync();
        var pessoa = await CriarPessoaAsync(nome: "Ana <Outra>");
        await CriarPessoaAsync("excluida@example.test", "Segredo da Excluída",
            u => (u.Status, u.DeletedAt, u.StatusBeforeDelete) = (UserStatus.DELETED, u.CreatedAt, UserStatus.ACTIVE));

        var existe = await ConvidarAsync(navegador, Campos("ANA@example.test"));
        Assert.Equal(409, existe.Status);
        ErroNoCampo(existe, "email");
        Assert.Contains("Ana <Outra>", existe.Texto);
        Assert.DoesNotContain("<Outra>", existe.Html);
        Assert.Contains($"href=\"{pessoa}\"", existe.Html);
        Assert.Equal(("ANA@example.test", "Ana Ação"), (Valor(existe, "Email"), Valor(existe, "Nome")));

        // O da excluída leva para onde se restaura.
        const string excluidas = "href=\"/admin/pessoas/excluidas\"";
        var excluida = await ConvidarAsync(navegador, Campos("EXCLUIDA@example.test"));
        Assert.Equal(409, excluida.Status);
        ErroNoCampo(excluida, "email");
        Assert.Contains("conta excluída", excluida.Texto);
        Assert.Contains(excluidas, excluida.Html);
        Assert.DoesNotContain("Segredo", excluida.Texto);
        Assert.DoesNotContain(excluidas, existe.Html);

        // Saiu da lista entre a recusa e a consulta: a tela não afirma mais do que sabe.
        Ponte.Resposta = rota => rota == Api && Ponte.Pedidos.Last().Rota == Api && Ponte.Enderecos.Last() == Api
            ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { code = "ERR-CTX-005" }) } : null;
        var sumiu = await ConvidarAsync(navegador, Campos("sumiu@example.test"));
        Ponte.Resposta = _ => null;
        Assert.Equal(409, sumiu.Status);
        Assert.Contains("não aparece na lista", sumiu.Texto);
        Assert.DoesNotContain(excluidas, sumiu.Html);
        Assert.Equal(0, await EventosAsync(Todos));
    }

    /// <summary>A conta nasceu e só a resposta se perdeu: repetir leva à ficha dela, sem dizer que o convite saiu.</summary>
    [Fact]
    public async Task Resposta_perdida_ao_convidar_nao_vira_conflito_no_envio_seguinte()
    {
        var navegador = await EntrarComoAdminAsync();
        Ponte.Depois = rota => rota == Api ? throw new HttpRequestException("caiu") : Task.CompletedTask;
        var perdido = await ConvidarAsync(navegador, Campos());
        Ponte.Depois = _ => Task.CompletedTask;
        Assert.Equal(503, perdido.Status);
        Assert.Contains("pode já ter sido criada", perdido.Texto);

        // Com outro nome, ou outro papel, é outro pedido.
        Assert.Equal(409, (await navegador.PreencherAsync(Nova, perdido, Campos(nome: "Outra"))).Status);
        Assert.Equal(409, (await navegador.PreencherAsync(Nova, perdido, Campos(papel: "administrador", senha: Senha))).Status);
        var conta = (await LerAsync())!;
        var repetido = await navegador.PreencherAsync(Nova, perdido, Campos());
        Assert.Equal((302, $"{Lista}/{conta.Id}?aviso=ja-criada"), StatusEDestino(repetido));
        Assert.Contains("não dá para saber", Aviso(await navegador.GetAsync(repetido.Destino!)));

        // Quem já entrou não está à espera de convite: o pedido igual é conflito.
        await MudarAsync($"{Lista}/{conta.Id}", s => s.SetProperty(u => u.MustChangePassword, false).SetProperty(u => u.TemporaryPasswordExpiresAt, (DateTimeOffset?)null));
        Assert.Equal(409, (await ConvidarAsync(navegador, Campos())).Status);
        Assert.Equal(1, await EventosAsync(AuditEventType.USER_CREATED));
    }

    // ---- lista ----

    [Fact]
    public async Task Lista_mostra_papel_situacao_e_segundo_fator()
    {
        await CriarPessoaAsync(ajuste: Convidada);
        await CriarPessoaAsync("suspensa@example.test", "Suely", u =>
        {
            Convidada(u); // suspensa vale mais que convidada
            u.Status = UserStatus.SUSPENDED;
        });
        await CriarPessoaAsync("travada@example.test", "Tânia", u => (u.Status, u.LockedUntil) = (UserStatus.LOCKED, u.CreatedAt.AddMinutes(15)));
        await CriarPessoaAsync("excluida@example.test", "Eva Excluída", u => (u.Status, u.DeletedAt, u.StatusBeforeDelete) = (UserStatus.DELETED, u.CreatedAt, UserStatus.ACTIVE));
        var navegador = await EntrarComoAdminAsync();
        await ContarAsync(db => db.UserAccounts.Where(u => u.Email == Admin).ExecuteUpdateAsync(s => s.SetProperty(u => u.Name, "Zélia")));
        var tela = await navegador.GetAsync(Lista);
        foreach (var (nome, email, situacao, papel, fator) in new[]
        {
            ("Ana Ação", Ana, "Convidada", "Conta comum", "Sem"), ("Suely", "suspensa@example.test", "Suspensa", "Conta comum", "Sem"),
            ("Tânia", "travada@example.test", "Travada", "Conta comum", "Sem"), ("Pessoa Teste", Email, "Ativa", "Conta comum", "Sem"),
            ("Zélia", Admin, "Ativa", "Administra o portal", "Com")
        })
        {
            var item = Item(tela, nome);
            Assert.Contains(email, item);
            Assert.Contains(situacao, item);
            Assert.Contains(papel, item);
            Assert.Contains(fator + " segundo fator", item);
            Assert.Single(new[] { "Convidada", "Suspensa", "Travada", "Ativa" }, item.Contains);
        }

        Assert.DoesNotContain("Eva", tela.Texto);
        Assert.Contains($"href=\"{Lista}/{UserId}\"", tela.Html);
        Assert.Contains($"href=\"{Nova}\"", tela.Html);
        Assert.Matches("<a href=\"/admin/pessoas\" aria-current=\"page\">", tela.Html);
        foreach (var (email, texto) in new[] { (Ana, "Convidada."), ("suspensa@example.test", "Suspensa."), ("travada@example.test", "Travada."), (Email, "Ativa.") })
            Assert.Contains($"<strong>{texto}</strong>", (await navegador.GetAsync($"{Lista}/{(await LerAsync(email))!.Id}")).Texto);
    }

    [Fact]
    public async Task Lista_grande_sai_em_paginas_e_a_busca_olha_todas()
    {
        await using (var db = Fixture.CreateDbContext())
        {
            var agora = Relogio.GetUtcNow();
            db.UserAccounts.AddRange(Enumerable.Range(0, 120).Select(i => new UserAccount
            {
                Id = Guid.NewGuid(), Email = $"p{i:000}@example.test", Name = $"Gente {i:000}", PasswordHash = Hash, CreatedAt = agora, UpdatedAt = agora
            }));
            await db.SaveChangesAsync();
        }

        var navegador = await EntrarComoAdminAsync();
        static int Quantas(Pagina tela) => Regex.Count(tela.Html, "<li>");
        var paginas = new List<Pagina>();
        for (var i = 1; i <= 3; i++)
            paginas.Add(await navegador.GetAsync($"{Lista}?pagina={i}"));
        Assert.Equal([50, 50, 22], paginas.Select(Quantas)); // 120, a do teste e a de quem administra
        Assert.Equal(120, paginas.SelectMany(p => Regex.Matches(p.Texto, "Gente \\d+").Select(m => m.Value)).Distinct().Count());
        Assert.Contains("Página 1 de 3", (await navegador.GetAsync(Lista)).Texto);
        Assert.DoesNotContain("Anterior", paginas[0].Texto);
        Assert.Contains("href=\"/admin/pessoas?pagina=2\"", paginas[0].Html);
        Assert.DoesNotContain("Próxima", paginas[2].Texto);
        foreach (var (pedida, mostrada) in new[] { ("0", 1), ("-1", 1), ("99", 3), ("abc", 1), ("99999999999", 1) })
            Assert.Contains($"Página {mostrada} de 3", (await navegador.GetAsync($"{Lista}?pagina={pedida}")).Texto);

        var busca = await navegador.PreencherAsync(Lista, paginas[0], ("Busca", " gENTE 11 "));
        Assert.Equal((200, 10), (busca.Status, Quantas(busca)));
        Assert.Contains("10 pessoas encontradas", busca.Texto);
        Assert.DoesNotContain("Página 1", busca.Texto);
        Assert.Equal("gENTE 11", Valor(busca, "Busca"));
        Assert.Contains("p119@example.test", (await navegador.PreencherAsync(Lista, busca, ("Busca", "P119@"))).Texto);
        // A ficha acha quem está depois da centésima.
        var ultima = (await LerAsync("p119@example.test"))!;
        Assert.Contains("Gente 119", (await navegador.GetAsync($"{Lista}/{ultima.Id}")).Texto);
    }

    [Fact]
    public async Task Busca_ignora_acento_e_maiuscula()
    {
        await CriarPessoaAsync(nome: "José Ação");
        await CriarPessoaAsync("bia@example.test", "Beatriz Conceicao");
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(Lista);
        foreach (var (busca, achada) in new[] { ("jose a", "José Ação"), ("JOSÉ AÇ", "José Ação"), ("conceição", "Beatriz Conceicao"), ("BIA@", "Beatriz Conceicao") })
        {
            var achou = await navegador.PreencherAsync(Lista, tela, ("Busca", busca));
            Assert.Contains($"1 pessoa encontrada para “{busca}”", Regex.Replace(Regex.Replace(achou.Texto, "<[^>]+>", ""), "\\s+", " "));
            Assert.Contains(achada, Item(achou, achada));
        }
    }

    [Fact]
    public async Task Busca_sem_ninguem_diz_isso_e_com_o_identity_fora_nao()
    {
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(Lista);
        var vazia = await navegador.PreencherAsync(Lista, tela, ("Busca", "<b>ninguém</b>"));
        Assert.Contains("Ninguém encontrado", vazia.Texto);
        Assert.Contains("<b>ninguém</b>", vazia.Texto);
        Assert.DoesNotContain("<b>", vazia.Html);
        Assert.Contains($"href=\"{Lista}\"", vazia.Html);
        Assert.Contains("Pessoa Teste", (await navegador.PreencherAsync(Lista, tela, ("Busca", ""))).Texto);

        Ponte.Fora = rota => rota == Api;
        var fora = await navegador.PreencherAsync(Lista, tela, ("Busca", "ninguém"));
        Assert.Equal((503, "ninguém"), (fora.Status, Valor(fora, "Busca")));
        Assert.Contains("fora do ar", fora.Texto);
        Assert.DoesNotContain("Ninguém", fora.Texto);
    }

    // ---- ficha: nome ----

    [Fact]
    public async Task Nome_muda_pela_ficha_e_o_erro_fica_no_campo()
    {
        var url = await CriarPessoaAsync();
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        Assert.Equal("Ana Ação", Valor(tela, "Nome"));
        Assert.Contains(Ana, tela.Texto);
        Assert.DoesNotContain("name=\"Email\"", tela.Html);
        foreach (var invalido in new[] { "", "A", "An\u200ba", new string('a', 161) })
        {
            var recusado = await RenomearAsync(navegador, url, tela, invalido);
            Assert.Equal(422, recusado.Status);
            ErroNoCampo(recusado, "nome");
            Assert.Equal(invalido, Valor(recusado, "Nome"));
        }

        var salvo = await RenomearAsync(navegador, url, tela, " Ana <Nova> ");
        Assert.Equal((302, url + "?aviso=salvo"), StatusEDestino(salvo));
        Assert.Contains("Nome salvo", Aviso(await navegador.GetAsync(salvo.Destino!)));
        Assert.Equal("Ana <Nova>", (await LerAsync())!.Name);
    }

    [Fact]
    public async Task Nome_alterado_por_outra_pessoa_nao_e_sobrescrito_sem_aviso()
    {
        var url = await CriarPessoaAsync();
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        await MudarAsync(url, s => s.SetProperty(u => u.Name, "De <outra>"));
        var conflito = await RenomearAsync(navegador, url, tela, "Meu nome");
        Assert.Equal(409, conflito.Status);
        Assert.Contains("De <outra>", Erro(conflito));
        Assert.Equal(("Meu nome", "De <outra>"), (Valor(conflito, "Nome"), (await LerAsync())!.Name));

        // Outro erro no meio não esconde a mudança seguinte.
        await MudarAsync(url, s => s.SetProperty(u => u.Name, "Mais uma"));
        var deNovo = await RenomearAsync(navegador, url, conflito, "Meu nome");
        Assert.Equal(409, deNovo.Status);
        var invalido = await RenomearAsync(navegador, url, deNovo, "A");
        ErroNoCampo(invalido, "nome");
        // Quem viu o que mudou e envia de novo está decidindo.
        Assert.Equal(302, (await RenomearAsync(navegador, url, invalido, "Meu nome")).Status);
        // E pedir o que já está salvo não é conflito.
        Assert.Equal(302, (await RenomearAsync(navegador, url, tela, "Meu nome")).Status);
        Assert.Equal(1, await EventosAsync(AuditEventType.USER_UPDATED));
    }

    // ---- acessos ----

    /// <summary>As duas telas mostram e mudam a mesma coisa.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC_005_3_administrador_ve_libera_troca_o_papel_e_remove(bool peloProjeto)
    {
        var (pessoa, projeto) = (await CriarPessoaAsync(), await CriarProjetoSemAcessoAsync());
        var (url, alvo, nome) = peloProjeto ? (projeto, pessoa, "Ana Ação") : (pessoa, projeto, "Planner");
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        Assert.Contains(peloProjeto ? "Ninguém recebeu acesso ainda" : "Nenhum projeto liberado ainda", tela.Texto);
        Assert.Contains(Opcoes(tela, "alvo"), o => o.StartsWith(nome));
        Assert.Equal(["Usuário", "Administrador"], Opcoes(tela, "papel"));

        var liberado = await navegador.PreencherAsync(url, tela, Liberar(alvo));
        Assert.Equal((302, url + "?aviso=acesso"), StatusEDestino(liberado));
        Assert.Equal("USER", await PapelAsync(pessoa, projeto));
        tela = await navegador.GetAsync(liberado.Destino!);
        Assert.Contains("Acesso salvo", Aviso(tela));
        Assert.Contains("Entra como Usuário", Item(tela, nome));
        Assert.Contains($"href=\"{alvo}\"", tela.Html);
        Assert.DoesNotContain(Opcoes(tela, "alvo"), o => o.StartsWith(nome));
        Assert.Contains("Ana Ação", (await navegador.GetAsync(projeto)).Texto);
        Assert.Contains("Planner", (await navegador.GetAsync(pessoa)).Texto);

        var trocado = await navegador.PreencherAsync(url, tela, Trocar(tela, alvo, "ADMIN"));
        Assert.Equal((302, url + "?aviso=acesso"), StatusEDestino(trocado));
        Assert.Equal("ADMIN", await PapelAsync(pessoa, projeto));
        tela = await navegador.GetAsync(url);
        Assert.Equal("ADMIN", Escolhido(tela, "papel-0"));

        // Remover pede confirmação, e abrir a confirmação não remove.
        var remover = Remover(pessoa, projeto) + (peloProjeto ? "?de=projeto" : "");
        Assert.Contains($"href=\"{remover}\"", tela.Html);
        var confirmacao = await navegador.GetAsync(remover);
        Assert.Equal("ADMIN", await PapelAsync(pessoa, projeto));
        var principal = confirmacao.Texto[confirmacao.Texto.IndexOf("<main", StringComparison.Ordinal)..];
        foreach (var dito in new[] { "Ana Ação", Ana, "Planner", "Administrador" })
            Assert.InRange(principal.IndexOf(dito, StringComparison.Ordinal), 0, principal.IndexOf("<button", StringComparison.Ordinal));
        Assert.Contains($"href=\"{url}\"", confirmacao.Html); // cancelar
        var removido = await ConfirmarAsync(navegador, remover, confirmacao);
        Assert.Equal((302, url + "?aviso=removido"), StatusEDestino(removido));
        Assert.Equal("nenhum", await PapelAsync(pessoa, projeto));
        Assert.Contains("Acesso removido", Aviso(await navegador.GetAsync(removido.Destino!)));
        // Sem acesso, não há o que confirmar.
        Assert.Equal((302, url), StatusEDestino(await navegador.GetAsync(remover)));
        Assert.Equal(3, await EventosAsync(DeAcesso));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pedir_o_que_ja_esta_feito_da_a_mesma_resposta(bool peloProjeto)
    {
        var (pessoa, projeto) = (await CriarPessoaAsync(), await CriarProjetoSemAcessoAsync());
        var (url, alvo) = peloProjeto ? (projeto, pessoa) : (pessoa, projeto);
        var navegador = await EntrarComoAdminAsync();
        var vazia = await navegador.GetAsync(url);
        await LiberarNoBancoAsync(pessoa, projeto); // outra pessoa liberou antes
        Assert.Equal((302, url + "?aviso=acesso"), StatusEDestino(await navegador.PreencherAsync(url, vazia, Liberar(alvo))));

        var comAcesso = await navegador.GetAsync(url);
        var remover = Remover(pessoa, projeto) + (peloProjeto ? "?de=projeto" : "");
        var confirmacao = await navegador.GetAsync(remover);
        await TrocarNoBancoAsync(ProjectRole.ADMIN);
        Assert.Equal((302, url + "?aviso=acesso"), StatusEDestino(await navegador.PreencherAsync(url, comAcesso, Trocar(comAcesso, alvo, "ADMIN"))));
        await TirarNoBancoAsync();
        Assert.Equal((302, url + "?aviso=removido"), StatusEDestino(await ConfirmarAsync(navegador, remover, confirmacao)));
        Assert.Equal(0, await EventosAsync(DeAcesso));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dois_administradores_nao_se_sobrescrevem_em_silencio(bool peloProjeto)
    {
        var (pessoa, projeto) = (await CriarPessoaAsync(), await CriarProjetoSemAcessoAsync());
        var (url, alvo) = peloProjeto ? (projeto, pessoa) : (pessoa, projeto);
        var navegador = await EntrarComoAdminAsync();
        var vazia = await navegador.GetAsync(url);

        // Liberei como usuário, e já estava como administrador.
        await LiberarNoBancoAsync(pessoa, projeto, ProjectRole.ADMIN);
        var liberar = await navegador.PreencherAsync(url, vazia, Liberar(alvo));
        Assert.Equal(409, liberar.Status);
        Assert.Contains("já tem acesso a Planner, como Administrador", Erro(liberar));
        Assert.Equal("ADMIN", await PapelAsync(pessoa, projeto));

        // Mudei o papel, e outra pessoa já tinha mudado: a tela mostra o que vale e guarda o que escolhi.
        await TrocarNoBancoAsync(ProjectRole.USER);
        var tela = await navegador.GetAsync(url);
        await TirarNoBancoAsync();
        var semAcesso = await navegador.PreencherAsync(url, tela, Trocar(tela, alvo, "ADMIN"));
        Assert.Equal(409, semAcesso.Status);
        Assert.Contains("já não tem acesso a Planner", Erro(semAcesso));
        Assert.Equal("nenhum", await PapelAsync(pessoa, projeto));

        // Fui remover o de usuário, e virou administrador.
        await LiberarNoBancoAsync(pessoa, projeto);
        var remover = Remover(pessoa, projeto);
        var confirmacao = await navegador.GetAsync(remover);
        await TrocarNoBancoAsync(ProjectRole.ADMIN);
        var recusado = await ConfirmarAsync(navegador, remover, confirmacao);
        Assert.Equal(409, recusado.Status);
        Assert.Contains("O papel de Ana Ação em Planner mudou para Administrador", Erro(recusado));
        Assert.Equal("ADMIN", await PapelAsync(pessoa, projeto));
        // Quem viu o que mudou e envia de novo está decidindo.
        Assert.Equal(302, (await ConfirmarAsync(navegador, remover, recusado)).Status);
        Assert.Equal("nenhum", await PapelAsync(pessoa, projeto));
    }

    [Fact]
    public async Task Papel_escolhido_permanece_no_erro_e_o_visto_so_avanca_no_conflito()
    {
        var (pessoa, projeto) = (await CriarPessoaAsync(), await CriarProjetoSemAcessoAsync());
        await LiberarNoBancoAsync(pessoa, projeto);
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(pessoa);
        Ponte.Fora = rota => rota.Contains("/access/");
        var falhou = await navegador.PreencherAsync(pessoa, tela, Trocar(tela, projeto, "ADMIN"));
        Ponte.Fora = _ => false;
        Assert.Equal((503, "ADMIN"), (falhou.Status, Escolhido(falhou, "papel-0")));
        Assert.Contains(("Visto", "USER"), Trocar(falhou, projeto, ""));

        var conflito = await navegador.PreencherAsync(pessoa, tela, [("Acao", "papel"), ("Alvo", Id(projeto)), ("Papel", "ADMIN"), ("Visto", "OUTRO")]);
        Assert.Equal((409, "ADMIN"), (conflito.Status, Escolhido(conflito, "papel-0")));
        Assert.Contains(("Visto", "USER"), Trocar(conflito, projeto, ""));
        Assert.Contains("Entra como Usuário", Item(conflito, "Planner"));
        Assert.Equal("USER", await PapelAsync(pessoa, projeto));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alvo_ou_papel_invalido_e_erro_no_campo(bool peloProjeto)
    {
        var (pessoa, projeto) = (await CriarPessoaAsync(), await CriarProjetoSemAcessoAsync());
        var (url, alvo) = peloProjeto ? (projeto, pessoa) : (pessoa, projeto);
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        foreach (var invalido in new[] { "", "abc", Guid.NewGuid().ToString() })
        {
            var recusado = await navegador.PreencherAsync(url, tela, ("Acao", "liberar"), ("Alvo", invalido), ("Papel", "ADMIN"));
            Assert.Equal(422, recusado.Status);
            ErroNoCampo(recusado, "alvo");
            Assert.Equal("ADMIN", Escolhido(recusado, "papel"));
        }

        var semPapel = await navegador.PreencherAsync(url, tela, Liberar(alvo, "DONO"));
        ErroNoCampo(semPapel, "papel");
        Assert.Equal(Id(alvo), Escolhido(semPapel, "alvo"));
        Assert.Equal("nenhum", await PapelAsync(pessoa, projeto));
    }

    [Fact]
    public async Task Acessos_contam_projeto_suspenso_e_quem_administra_o_portal()
    {
        var suspenso = await CriarProjetoSemAcessoAsync("parado", "Parado", "https://parado.exemplo.test", ativo: false);
        var projeto = await CriarProjetoSemAcessoAsync();
        var pessoa = await CriarPessoaAsync(ajuste: Administradora);
        await LiberarNoBancoAsync(pessoa, suspenso);
        var navegador = await EntrarComoAdminAsync();
        var ficha = await navegador.GetAsync(pessoa);
        Assert.Contains("Suspenso", Item(ficha, "Parado"));
        Assert.Contains("entra em todos os projetos ativos", ficha.Texto);
        Assert.Contains("Administra o portal", Item(await navegador.GetAsync(suspenso), "Ana Ação"));

        // Com tudo liberado, não sobra formulário.
        await LiberarNoBancoAsync(pessoa, projeto);
        ficha = await navegador.GetAsync(pessoa);
        Assert.Contains("Todos os projetos já estão liberados", ficha.Texto);
        Assert.DoesNotContain("value=\"liberar\"", ficha.Html);
        await ContarAsync(db => db.ProjectAccesses.ExecuteDeleteAsync());
        await ContarAsync(db => db.Projects.ExecuteDeleteAsync());
        Assert.Contains("Nenhum projeto cadastrado ainda", (await navegador.GetAsync(pessoa)).Texto);
    }

    /// <summary>O papel de quem administra o portal fica guardado e não muda nada: nenhuma tela diz que a pessoa entra ou deixa de entrar por ele.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Papel_de_quem_administra_o_portal_fica_guardado_sem_efeito(bool peloProjeto, bool suspensa)
    {
        const string semEfeito = "não tem efeito enquanto";
        var (pessoa, projeto) = (await CriarPessoaAsync(ajuste: u =>
        {
            Administradora(u);
            u.Status = suspensa ? UserStatus.SUSPENDED : u.Status;
        }), await CriarProjetoSemAcessoAsync());
        var (url, alvo, nome) = peloProjeto ? (projeto, pessoa, "Ana Ação") : (pessoa, projeto, "Planner");
        var navegador = await EntrarComoAdminAsync();
        var liberado = await navegador.PreencherAsync(url, await navegador.GetAsync(url), Liberar(alvo));
        var tela = await navegador.GetAsync(liberado.Destino!);
        Assert.Contains(semEfeito, Aviso(tela));
        Assert.DoesNotContain("em até um minuto", Aviso(tela));
        Assert.DoesNotContain("entra em", Aviso(tela)); // suspensa, ou sem senha criada, não entra
        Assert.Contains("Papel guardado: Usuário", Item(tela, nome));
        Assert.Contains(semEfeito, Item(tela, nome));
        Assert.DoesNotContain("Entra como", Item(tela, nome));
        Assert.Contains(semEfeito, Aviso(await navegador.GetAsync((await navegador.PreencherAsync(url, tela, Trocar(tela, alvo, "ADMIN"))).Destino!)));

        var remover = Remover(pessoa, projeto) + (peloProjeto ? "?de=projeto" : "");
        var confirmacao = await navegador.GetAsync(remover);
        Assert.Contains("não depende deste acesso", confirmacao.Texto);
        Assert.DoesNotContain("continua entrando", confirmacao.Texto);
        Assert.Contains("Administrador", confirmacao.Texto);
        Assert.DoesNotContain("deixa de entrar", confirmacao.Texto);
        Assert.DoesNotContain("Hoje entra como", confirmacao.Texto);
        var removido = Aviso(await navegador.GetAsync((await ConfirmarAsync(navegador, remover, confirmacao)).Destino!));
        Assert.Contains("não depende de acesso liberado", removido);
        Assert.DoesNotContain("continua entrando", removido);
        Assert.DoesNotContain("para de valer", removido);
        Assert.Equal("nenhum", await PapelAsync(pessoa, projeto));
    }

    /// <summary>A regra está nos dois lados: se só a do Identity mudar, o erro do e-mail volta a aparecer como senha errada.</summary>
    [Fact]
    public void E_mail_novo_tem_a_mesma_regra_no_portal_e_no_Identity()
    {
        var noPortal = typeof(AuthGateway.Pages.AccessPageModel).GetMethod("IsNewEmail", BindingFlags.NonPublic | BindingFlags.Static)!;
        for (var c = 0; c <= 0xFFFF; c++)
        {
            var email = $"a{(char)c}a@example.test";
            var recusa = Record.Exception(() => CredentialFormat.ValidateNewEmail(email));
            Assert.True(recusa is null or ApiErrorException, $"U+{c:X4}");
            Assert.True(recusa == null == (bool)noPortal.Invoke(null, [email])!, $"U+{c:X4}");
        }
    }

    /// <summary>O acesso fica guardado, mas não abre nada enquanto a conta ou o projeto não puder: o texto vale em qualquer situação.</summary>
    [Theory]
    [InlineData("conta suspensa")]
    [InlineData("conta sem senha")]
    [InlineData("projeto suspenso")]
    public async Task Acesso_salvo_nao_promete_entrada_a_quem_nao_entra(string caso)
    {
        var pessoa = await CriarPessoaAsync(ajuste: u =>
        {
            if (caso == "conta suspensa")
                u.Status = UserStatus.SUSPENDED;
            else if (caso == "conta sem senha")
                Convidada(u);
        });
        var projeto = await CriarProjetoSemAcessoAsync(ativo: caso != "projeto suspenso");
        var navegador = await EntrarComoAdminAsync();
        var liberado = await navegador.PreencherAsync(pessoa, await navegador.GetAsync(pessoa), Liberar(projeto));
        Assert.Contains("Se a pessoa já consegue entrar no portal e o projeto está ativo, ele vale em até um minuto", Aviso(await navegador.GetAsync(liberado.Destino!)));
        var confirmacao = await navegador.GetAsync(Remover(pessoa, projeto));
        Assert.Contains("perde o acesso", confirmacao.Texto);
        Assert.DoesNotContain("deixa de entrar", confirmacao.Texto);
        Assert.DoesNotContain("Hoje entra", confirmacao.Texto);
    }

    /// <summary>A primeira mudança valeu e a resposta se perdeu: a tela não culpa outra pessoa pelo que esta fez.</summary>
    [Fact]
    public async Task Resposta_perdida_e_outro_valor_depois_nao_culpa_outra_pessoa()
    {
        var (pessoa, projeto, _) = await MontarAsync();
        var navegador = await EntrarComoAdminAsync();
        var ficha = await navegador.GetAsync(pessoa);
        Ponte.Depois = rota => rota == $"{Api}/{Id(pessoa)}" ? throw new HttpRequestException("caiu") : Task.CompletedTask;
        var perdido = await RenomearAsync(navegador, pessoa, ficha, "Ana Dois");
        Ponte.Depois = _ => Task.CompletedTask;
        Assert.Equal((503, "Ana Dois"), (perdido.Status, (await LerAsync())!.Name));
        var nome = await RenomearAsync(navegador, pessoa, perdido, "Ana Três");
        Assert.Equal(409, nome.Status);
        Assert.Contains("mudou para “Ana Dois”", Erro(nome));
        Assert.DoesNotContain("Outra pessoa", Erro(nome));

        await TrocarNoBancoAsync(ProjectRole.ADMIN);
        Assert.DoesNotContain("Outra pessoa", Erro(await navegador.PreencherAsync(pessoa, ficha, Trocar(ficha, projeto, "USER"))));
        await TirarNoBancoAsync();
        Assert.DoesNotContain("Outra pessoa", Erro(await navegador.PreencherAsync(pessoa, ficha, Trocar(ficha, projeto, "ADMIN"))));
    }

    [Fact]
    public async Task Conta_excluida_no_meio_nao_muda_nada()
    {
        var (pessoa, projeto) = (await CriarPessoaAsync(), await CriarProjetoSemAcessoAsync());
        var navegador = await EntrarComoAdminAsync();
        Task Excluir() => MudarAsync(pessoa, s => s.SetProperty(u => u.Status, UserStatus.DELETED).SetProperty(u => u.DeletedAt, Relogio.GetUtcNow()).SetProperty(u => u.StatusBeforeDelete, UserStatus.ACTIVE));
        Task Restaurar() => MudarAsync(pessoa, s => s.SetProperty(u => u.Status, UserStatus.ACTIVE).SetProperty(u => u.DeletedAt, (DateTimeOffset?)null).SetProperty(u => u.StatusBeforeDelete, (UserStatus?)null));
        foreach (var (url, alvo, status) in new[] { (pessoa, projeto, 404), (projeto, pessoa, 409) })
        {
            var tela = await navegador.GetAsync(url);
            // Entre a leitura das listas e a gravação.
            Ponte.Depois = rota => rota == (url == pessoa ? ApiProjetos : Api) ? Excluir() : Task.CompletedTask;
            var recusado = await navegador.PreencherAsync(url, tela, Liberar(alvo));
            Ponte.Depois = _ => Task.CompletedTask;
            Assert.Equal((status, url), (recusado.Status, url));
            if (status == 409)
                Assert.Contains("acabou de ser excluída", Erro(recusado));
            // E antes do envio.
            Assert.Equal(url == pessoa ? 404 : 422, (await navegador.PreencherAsync(url, tela, Liberar(alvo))).Status);
            await Restaurar();
        }

        Assert.Equal("nenhum", await PapelAsync(pessoa, projeto));
    }

    // ---- reenviar o convite ----

    [Fact]
    public async Task AC_005_2_reenviar_convite_manda_outro_codigo()
    {
        var pessoa = await CriarPessoaAsync(ajuste: Convidada);
        var navegador = await EntrarComoAdminAsync();
        var ficha = await navegador.GetAsync(pessoa);
        Assert.DoesNotContain("name=\"Senha\"", ficha.Html);
        var enviado = await navegador.PreencherAsync(pessoa, ficha, ("Acao", "convite"));
        Assert.Equal((302, pessoa + "?aviso=convite"), StatusEDestino(enviado));
        Assert.Contains("Convite enviado", Aviso(await navegador.GetAsync(enviado.Destino!)));
        await Correio.CodigoAsync(Ana);
        // A tela aberta de novo é outro pedido; a mesma, não.
        Assert.Equal(302, (await navegador.PreencherAsync(pessoa, ficha, ("Acao", "convite"))).Status);
        Assert.Equal(1, await EventosAsync(AuditEventType.INVITE_SENT));
        Assert.Equal(302, (await navegador.PreencherAsync(pessoa, await navegador.GetAsync(pessoa), ("Acao", "convite"))).Status);
        Assert.Equal(2, await EventosAsync(AuditEventType.INVITE_SENT));
    }

    [Fact]
    public async Task Reenviar_o_convite_de_administrador_pede_a_senha_de_quem_reenvia()
    {
        var pessoa = await CriarPessoaAsync(ajuste: Administradora);
        var navegador = await EntrarComoAdminAsync();
        var ficha = await navegador.GetAsync(pessoa);
        Assert.Contains("name=\"Senha\"", ficha.Html);
        foreach (var (senha, status) in new[] { ("", 422), (SenhaErrada, 401) })
        {
            var recusado = await navegador.PreencherAsync(pessoa, ficha, ("Acao", "convite"), ("Senha", senha));
            Assert.Equal(status, recusado.Status);
            ErroNoCampo(recusado, "senha");
            Assert.Equal("", Valor(recusado, "Senha"));
        }

        Assert.Equal(0, await EventosAsync(AuditEventType.INVITE_SENT));
        Assert.Equal((302, pessoa + "?aviso=convite"), StatusEDestino(await navegador.PreencherAsync(pessoa, ficha, ("Acao", "convite"), ("Senha", Senha))));
        Assert.Equal(1, await EventosAsync(AuditEventType.INVITE_SENT));
    }

    /// <summary>O papel do alvo muda com a tela aberta, ou entre a leitura e o envio: a tela pede, ou deixa de pedir, a senha.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Papel_do_alvo_mudou_antes_de_reenviar(bool noUltimoInstante)
    {
        var pessoa = await CriarPessoaAsync(ajuste: Convidada);
        var navegador = await EntrarComoAdminAsync();
        var comum = await navegador.GetAsync(pessoa);
        async Task<Pagina> EnviarAsync(PlatformRole papel, Pagina tela, params (string, string)[] campos)
        {
            Task Mudar() => MudarAsync(pessoa, s => s.SetProperty(u => u.PlatformRole, papel));
            if (noUltimoInstante)
                Ponte.Depois = rota => rota == ApiProjetos ? Mudar() : Task.CompletedTask;
            else
                await Mudar();
            var resposta = await navegador.PreencherAsync(pessoa, tela, [("Acao", "convite"), .. campos]);
            Ponte.Depois = _ => Task.CompletedTask;
            return resposta;
        }

        var virou = await EnviarAsync(PlatformRole.PLATFORM_ADMIN, comum);
        Assert.Equal(422, virou.Status);
        ErroNoCampo(virou, "senha");
        Assert.Contains("agora é de administrador", virou.Texto);
        Assert.Equal(0, await EventosAsync(AuditEventType.INVITE_SENT));

        // Deixou de ser: a senha digitada não é mais pedida nem vai ao Identity.
        var deixou = await EnviarAsync(PlatformRole.NONE, virou, ("Senha", Senha));
        if (noUltimoInstante)
        {
            Assert.Equal(409, deixou.Status);
            Assert.Contains("deixou de ser de administrador", Erro(deixou));
            Assert.DoesNotContain("name=\"Senha\"", deixou.Html);
            deixou = await navegador.PreencherAsync(pessoa, deixou, ("Acao", "convite"));
        }

        Assert.Equal((302, pessoa + "?aviso=convite"), StatusEDestino(deixou));
        Assert.Equal(1, await EventosAsync(AuditEventType.INVITE_SENT));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Convite_que_nao_cabe_mais_e_recusado_com_o_motivo(bool noUltimoInstante)
    {
        var navegador = await EntrarComoAdminAsync();
        var i = 0;
        foreach (var (mudanca, texto) in new (Action<UpdateSettersBuilder<UserAccount>>, string)[]
        {
            (s => s.SetProperty(u => u.MustChangePassword, false).SetProperty(u => u.TemporaryPasswordExpiresAt, (DateTimeOffset?)null), "já criou a própria senha"),
            (s => s.SetProperty(u => u.Status, UserStatus.SUSPENDED), "está suspensa")
        })
        {
            var pessoa = await CriarPessoaAsync($"p{i++}@example.test", ajuste: Convidada);
            var ficha = await navegador.GetAsync(pessoa);
            if (noUltimoInstante)
                Ponte.Depois = rota => rota == ApiProjetos ? MudarAsync(pessoa, mudanca) : Task.CompletedTask;
            else
                await MudarAsync(pessoa, mudanca);
            var recusado = await navegador.PreencherAsync(pessoa, ficha, ("Acao", "convite"));
            Ponte.Depois = _ => Task.CompletedTask;
            Assert.Equal((409, texto), (recusado.Status, texto));
            Assert.Contains(texto, Erro(recusado));
            Assert.DoesNotContain("Reenviar convite", recusado.Texto);
        }

        Assert.Equal(0, await EventosAsync(AuditEventType.INVITE_SENT));
    }

    [Fact]
    public async Task Envio_de_e_mails_desligado_nao_e_o_login_fora_do_ar()
    {
        var pessoa = await CriarPessoaAsync(ajuste: Convidada);
        var navegador = await EntrarComoAdminAsync();
        var ficha = await navegador.GetAsync(pessoa);
        Ponte.Resposta = rota => rota.EndsWith("/invite")
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { code = "ERR-SYS-002" }) } : null;
        var recusado = await navegador.PreencherAsync(pessoa, ficha, ("Acao", "convite"));
        Assert.Equal(503, recusado.Status);
        Assert.Contains("não conseguiu enviar o convite", Erro(recusado));
        Assert.DoesNotContain("login está fora do ar", recusado.Texto);
    }

    // ---- quem entra ----

    private async Task<(string Pessoa, string Projeto, string[] Rotas)> MontarAsync()
    {
        var (pessoa, projeto) = (await CriarPessoaAsync(ajuste: Convidada), await CriarProjetoSemAcessoAsync());
        await LiberarNoBancoAsync(pessoa, projeto);
        return (pessoa, projeto, [Lista, Nova, pessoa, Remover(pessoa, projeto), projeto]);
    }

    [Fact]
    public async Task AC_005_4_quem_nao_administra_recebe_403_sem_saber_se_a_pessoa_existe()
    {
        var (pessoa, projeto, rotas) = await MontarAsync();
        var navegador = await EntrarComoConvidadoAsync();
        var token = Navegador.LerToken(await navegador.GetAsync("/"));
        Ponte.Pedidos.Clear();
        var textos = new HashSet<string>();
        var falsa = $"{Lista}/{Guid.NewGuid()}";
        foreach (var rota in rotas.Concat([falsa, Remover(falsa, projeto), Remover(pessoa, $"{Projetos}/{Guid.NewGuid()}"), $"{Lista}/{UserId}"]))
        {
            foreach (var campos in new[] { Campos("x@example.test"), Liberar(projeto, "ADMIN"), Liberar(pessoa, "ADMIN"), [("Acao", "convite")], [("Visto", "USER")], [("Busca", "Ana")] })
            {
                var envio = campos.ToDictionary(c => c.Item1, c => c.Item2);
                foreach (var resposta in new[]
                {
                    await navegador.GetAsync(rota), await navegador.PostAsync(rota, new(envio) { [Navegador.Token] = token }), await navegador.PostAsync(rota, envio)
                })
                {
                    if (resposta.Status == 429) // a cota de envios é de outro teste
                    {
                        navegador = navegador.Trocar(outroIp: SegundoFator.NovoIp());
                        continue;
                    }

                    Assert.Equal((403, rota), (resposta.Status, rota));
                    textos.Add(resposta.Texto);
                }
            }
        }

        var texto = Assert.Single(textos);
        Assert.DoesNotContain("Ana", texto);
        Assert.DoesNotContain(Ana, texto);
        Assert.DoesNotContain("Planner", texto);
        Assert.Equal(0, Ponte.Pedidos.Count(p => p.Rota.StartsWith(Api) || p.Rota.StartsWith(ApiProjetos)));
        Assert.Equal(("USER", 0), (await PapelAsync(pessoa, projeto), await EventosAsync(Todos)));
        Assert.DoesNotContain($"href=\"{Lista}\"", (await navegador.GetAsync("/")).Html);
    }

    [Fact]
    public async Task Pessoa_ou_projeto_que_nao_existe_e_pagina_nao_encontrada()
    {
        var (pessoa, projeto, _) = await MontarAsync();
        var navegador = await EntrarComoAdminAsync();
        var falsa = $"{Lista}/{Guid.NewGuid()}";
        foreach (var url in new[] { falsa, $"{Lista}/abc", Remover(falsa, projeto), Remover(pessoa, $"{Projetos}/{Guid.NewGuid()}") })
        {
            var tela = await navegador.GetAsync(url);
            Assert.Equal((404, url), (tela.Status, url));
            Assert.Contains("Página não encontrada", tela.Texto);
        }
    }

    [Fact]
    public async Task Sem_sessao_as_telas_de_pessoas_levam_ao_login_e_voltam_a_lista()
    {
        var (_, _, rotas) = await MontarAsync();
        await CriarComSegundoFatorAsync();
        foreach (var rota in rotas[..4])
        {
            var navegador = Abrir(SegundoFator.NovoIp());
            Assert.Equal((302, "/entrar?voltar=%2Fadmin%2Fpessoas"), StatusEDestino(await navegador.GetAsync(rota)));
            Assert.Equal((302, "/entrar?aviso=sessao-terminada&voltar=%2Fadmin%2Fpessoas"), StatusEDestino(await navegador.PostAsync(rota, [])));
        }

        var pessoa = Abrir(SegundoFator.NovoIp());
        var codigo = await SenhaCertaAsync(pessoa, Admin, Lista);
        Relogio.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((302, Lista), StatusEDestino(await pessoa.PreencherAsync(codigo, await pessoa.GetAsync(codigo), ("Codigo", Codigo(Admin)))));
    }

    /// <summary>Todo envio que muda algo, com o que cada tela manda.</summary>
    private async Task<List<(string Url, Pagina Tela, (string, string)[] Campos)>> EnviosAsync(Navegador navegador)
    {
        var (pessoa, projeto, _) = await MontarAsync();
        var outro = await CriarProjetoSemAcessoAsync("kuma", "Kuma", "https://kuma.exemplo.test");
        var (ficha, tela, remover) = (await navegador.GetAsync(pessoa), await navegador.GetAsync(projeto), Remover(pessoa, projeto));
        return
        [
            (Nova, await navegador.GetAsync(Nova), Campos("nova@example.test")),
            (pessoa, ficha, [("Nome", "Digitado"), ("Versao", Valor(ficha, "Versao"))]),
            (pessoa, ficha, Liberar(outro)),
            (pessoa, ficha, Trocar(ficha, projeto, "ADMIN")),
            (pessoa, ficha, [("Acao", "convite")]),
            (projeto, tela, Liberar($"{Lista}/{UserId}")),
            (remover, await navegador.GetAsync(remover), [("Visto", "ADMIN")])
        ];
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "/api/v1/auth/me/projects")]
    [InlineData(false, "lista")]
    [InlineData(true, null)]
    [InlineData(true, "/api/v1/auth/me/projects")]
    [InlineData(true, "lista")]
    public async Task Sessao_que_caiu_ou_perdeu_o_papel_no_meio_nao_muda_nada(bool perdeuOPapel, string? depoisDe)
    {
        var navegador = await EntrarComoAdminAsync();
        var envios = await EnviosAsync(navegador);
        Task Derrubar() => perdeuOPapel ? RebaixarAsync() : RevogarTudoAsync();
        if (depoisDe == null)
            await Derrubar();
        foreach (var (url, tela, campos) in envios)
        {
            if (url.EndsWith("/remover"))
                await TrocarNoBancoAsync(ProjectRole.ADMIN); // o que a tela dela viu
            if (perdeuOPapel && depoisDe != null)
                await ContarAsync(db => db.UserAccounts.Where(u => u.Email == Admin).ExecuteUpdateAsync(s => s.SetProperty(u => u.PlatformRole, PlatformRole.PLATFORM_ADMIN)));
            // Na criação não há lista antes: a queda é logo depois de conferir a sessão.
            var gatilho = depoisDe != "lista" ? depoisDe : url == Nova ? "/api/v1/auth/me/projects" : url.StartsWith(Projetos) ? Api : ApiProjetos;
            Ponte.Depois = rota => rota == gatilho ? Derrubar() : Task.CompletedTask;
            var resposta = await OutraAba(navegador).PreencherAsync(url, tela, campos);
            Ponte.Depois = _ => Task.CompletedTask;
            var caso = $"{url} {campos[0]}";
            if (perdeuOPapel)
                Assert.Equal((403, caso), (resposta.Status, caso));
            else
                Assert.Equal((302, "/entrar?aviso=sessao-terminada&voltar=" + Uri.EscapeDataString(url.StartsWith(Projetos) ? Projetos : Lista), caso), (resposta.Status, resposta.Destino, caso));
        }

        Assert.Equal(0, await EventosAsync(Todos));
        Assert.Equal("Ana Ação", (await LerAsync())!.Name);
    }

    // ---- Identity fora, envio repetido e proteções ----

    [Fact]
    public async Task Identity_fora_do_ar_mantem_o_digitado_e_nao_desloga()
    {
        var navegador = await EntrarComoAdminAsync();
        var envios = await EnviosAsync(navegador);
        foreach (var (url, original, campos) in envios)
        {
            await TrocarNoBancoAsync(url.EndsWith("/remover") ? ProjectRole.ADMIN : ProjectRole.USER);
            var tela = original;
            var caso = $"{url} {campos[0]}";
            foreach (var (fora, gravando) in new (Func<string, bool>, bool)[]
            {
                (_ => true, false),
                (rota => rota is Api or ApiProjetos, url == Nova), // nas listas ou, na criação, na gravação
                (rota => rota.StartsWith(Api + "/") || rota.StartsWith(ApiProjetos + "/") || (url == Nova && rota == Api), true)
            })
            {
                Ponte.Fora = fora;
                var falhou = await navegador.PreencherAsync(url, tela, campos);
                Ponte.Fora = _ => false;
                Assert.Equal((503, caso), (falhou.Status, caso));
                Assert.Contains("fora do ar", falhou.Texto);
                Assert.Contains("role=\"alert\"", falhou.Html);
                Assert.Equal((caso, gravando), (caso, falhou.Texto.Contains("pode já ter")));
                foreach (var (nome, valor) in campos.Where(c => c.Item1 is "Email" or "Nome"))
                    Assert.Equal(valor, Valor(falhou, nome));
                if (gravando && campos.Contains(("Acao", "liberar")))
                    Assert.Equal((campos[1].Item2, "USER"), (Escolhido(falhou, "alvo"), Escolhido(falhou, "papel")));
            }

            Assert.Equal((302, caso), ((await navegador.PreencherAsync(url, tela, campos)).Status, caso));
        }

        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
        foreach (var fora in new Func<string, bool>[] { _ => true, rota => rota == Api })
        {
            Ponte.Fora = fora;
            foreach (var url in new[] { Lista, envios[1].Url, envios[5].Url, envios[6].Url })
                Assert.Equal((503, url), ((await navegador.GetAsync(url)).Status, url));
        }
    }

    /// <summary>Uma resposta que esta versão não entende não vira lista pela metade.</summary>
    [Theory]
    [InlineData("""{"items":[{"id":"6f9619ff-8b86-d011-b42d-00c04fc964ff","email":"a@example.test","name":"Ana","platform_role":"NONE","status":"OUTRA","pending_password_change":false,"mfa_enabled":false,"projects":[]}],"total_pages":1}""")]
    [InlineData("""{"total_pages":1}""")]
    [InlineData("<html>")]
    public async Task Resposta_estranha_da_lista_e_fora_do_ar(string corpo)
    {
        var navegador = await EntrarComoAdminAsync();
        Ponte.Corpo = rota => rota == Api ? new StringContent(corpo) : null;
        Assert.Equal(503, (await navegador.GetAsync(Lista)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Envio_repetido_vale_uma_vez_e_da_a_mesma_resposta(bool aoMesmoTempo)
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var (url, tela, campos) in await EnviosAsync(navegador))
        {
            if (url.EndsWith("/remover"))
                await TrocarNoBancoAsync(ProjectRole.ADMIN);
            var (eventos, antes) = (await EventosAsync(Todos), Desistencias.Recebidos);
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
            var caso = $"{url} {campos[0]}";
            Assert.Equal((302, caso), ((await primeiro).Status, caso));
            Assert.Equal((await primeiro).Destino, segundo.Destino);
            Assert.Equal((eventos + (url == Nova ? 2 : 1), caso), (await EventosAsync(Todos), caso)); // criar e convidar são dois
        }
    }

    /// <summary>A mesma confirmação para outra pessoa, ou outro projeto, é outro envio, mesmo com os mesmos campos e o mesmo token.</summary>
    [Fact]
    public async Task Mesmo_envio_para_outro_alvo_nao_e_repetido()
    {
        var (pessoa, projeto, _) = await MontarAsync();
        var kuma = await CriarProjetoSemAcessoAsync("kuma", "Kuma", "https://kuma.exemplo.test");
        var bia = await CriarPessoaAsync("bia@example.test", "Bia");
        await LiberarNoBancoAsync(pessoa, kuma);
        await LiberarNoBancoAsync(bia, kuma);
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(Remover(pessoa, projeto));
        foreach (var (quem, onde) in new[] { (pessoa, projeto), (pessoa, kuma), (bia, kuma) })
        {
            Assert.Equal((302, quem + "?aviso=removido"), StatusEDestino(await ConfirmarAsync(navegador, Remover(quem, onde), tela)));
            Assert.Equal("nenhum", await PapelAsync(quem, onde));
        }
    }

    [Fact]
    public async Task Outro_subdominio_e_formulario_vencido_nao_mudam_nada()
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var (url, tela, campos) in await EnviosAsync(navegador))
        {
            var envio = campos.ToDictionary(c => c.Item1, c => c.Item2);
            foreach (var origem in new[] { "https://planner.exemplo.test", "null", null })
            {
                var alheio = await navegador.PostAsync(url, new(envio) { [Navegador.Token] = Navegador.LerToken(tela) }, origem);
                Assert.Equal((403, url), (alheio.Status, url));
                Assert.Contains("Envio recusado", alheio.Texto);
            }

            var vencido = await navegador.PostAsync(url, new(envio) { [Navegador.Token] = "lixo" });
            Assert.Equal(400, vencido.Status);
            Assert.Contains("tente de novo", vencido.Texto);
            foreach (var (nome, valor) in campos.Where(c => c.Item1 is "Email" or "Nome"))
                Assert.Equal(valor, Valor(vencido, nome));
        }

        Assert.Equal(0, await EventosAsync(Todos));
    }

    /// <summary>A tela vencida mostra o que a pessoa digitou, sem dar por visto o que mudou nesse tempo.</summary>
    [Fact]
    public async Task Formulario_vencido_nao_esconde_a_mudanca_de_outra_pessoa()
    {
        var (pessoa, projeto, _) = await MontarAsync();
        var navegador = await EntrarComoAdminAsync();
        var remover = Remover(pessoa, projeto);
        var (ficha, confirmacao) = (await navegador.GetAsync(pessoa), await navegador.GetAsync(remover));
        await TrocarNoBancoAsync(ProjectRole.ADMIN);
        await MudarAsync(pessoa, s => s.SetProperty(u => u.Name, "De outra pessoa"));
        Task<Pagina> VencerAsync(string url, params (string, string)[] campos) => navegador.PostAsync(url, campos.ToDictionary(c => c.Item1, c => c.Item2));

        var papel = await VencerAsync(pessoa, Trocar(ficha, projeto, "USER"));
        Assert.Equal((400, "USER"), (papel.Status, Escolhido(papel, "papel-0")));
        Assert.Equal(409, (await navegador.PreencherAsync(pessoa, papel, Trocar(papel, projeto, "USER"))).Status);
        var nome = await VencerAsync(pessoa, ("Nome", "Meu nome"), ("Versao", Valor(ficha, "Versao")));
        Assert.Equal(409, (await RenomearAsync(navegador, pessoa, nome, "Meu nome")).Status);
        var remocao = await VencerAsync(remover, ("Visto", Valor(confirmacao, "Visto")));
        Assert.Equal(409, (await ConfirmarAsync(navegador, remover, remocao)).Status);
        Assert.Equal(("ADMIN", "De outra pessoa"), (await PapelAsync(pessoa, projeto), (await LerAsync())!.Name));
    }

    [Fact]
    public async Task Texto_com_html_acento_e_nome_comprido_sai_como_texto()
    {
        const string html = "<script>alert('é')</script> \"João\" & Cia";
        var comprido = new string('W', 160);
        var pessoa = await CriarPessoaAsync(nome: html);
        var bia = await CriarPessoaAsync("bia@example.test", comprido);
        var projeto = await CriarProjetoSemAcessoAsync(nome: html);
        await LiberarNoBancoAsync(pessoa, projeto);
        var navegador = await EntrarComoAdminAsync();
        foreach (var url in new[] { Lista, pessoa, projeto, Remover(pessoa, projeto) })
        {
            var tela = await navegador.GetAsync(url);
            Assert.Contains(html, tela.Texto);
            Assert.DoesNotContain("<script", tela.Html);
            if (url == Lista || url == projeto) // na lista e nas opções de liberar
                Assert.Contains(comprido, tela.Html);
        }

        Assert.Equal(comprido, Valor(await navegador.GetAsync(bia), "Nome"));
    }

    [Fact]
    public async Task Nome_e_mail_e_senha_nao_vao_para_log_endereco_nem_redis()
    {
        const string bia = "bia.reservada@example.test", nome = "Beatriz Reservada", outroNome = "Beatriz Trocada";
        var navegador = await EntrarComoAdminAsync();
        var projeto = await CriarProjetoSemAcessoAsync();
        var paginas = new List<Pagina> { await ConvidarAsync(navegador, Campos(bia, nome, "administrador", SenhaErrada)) };
        Ponte.Fora = rota => rota == Api; // o aviso do gateway cita a rota
        paginas.Add(await ConvidarAsync(navegador, Campos(bia, nome, "administrador", Senha)));
        Ponte.Fora = _ => false;
        paginas.Add(await ConvidarAsync(navegador, Campos(bia, nome, "administrador", Senha)));
        var ficha = paginas[^1].Destino!.Split('?')[0];
        paginas.Add(await ConvidarAsync(navegador, Campos(bia, outroNome)));
        paginas.Add(await navegador.PreencherAsync(Lista, await navegador.GetAsync(Lista), ("Busca", nome)));
        paginas.Add(await navegador.PreencherAsync(Lista, await navegador.GetAsync(Lista), ("Busca", bia)));
        paginas.Add(await RenomearAsync(navegador, ficha, await navegador.GetAsync(ficha), outroNome));
        paginas.Add(await navegador.PreencherAsync(ficha, await navegador.GetAsync(ficha), ("Acao", "convite"), ("Senha", SenhaErrada)));
        paginas.Add(await navegador.PreencherAsync(ficha, await navegador.GetAsync(ficha), ("Acao", "convite"), ("Senha", Senha)));
        paginas.Add(await navegador.PreencherAsync(projeto, await navegador.GetAsync(projeto), Liberar(ficha)));
        paginas.Add(await navegador.GetAsync(Remover(ficha, projeto)));

        string[] pessoais = [bia, nome, outroNome], senhas = [Senha, SenhaErrada];
        LogSem([.. pessoais, .. senhas]);
        await NadaNoRedisAsync([.. pessoais, .. senhas]);
        foreach (var segredo in pessoais.Concat(senhas).SelectMany(s => new[] { s, WebUtility.UrlEncode(s), Uri.EscapeDataString(s) }))
        {
            Assert.DoesNotContain(Ponte.Enderecos, e => e.Contains(segredo, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(paginas, p => p.Destino?.Contains(segredo, StringComparison.OrdinalIgnoreCase) == true);
            // O histórico do navegador guarda o título.
            Assert.DoesNotContain(paginas, p => Regex.Match(p.Texto, "<title>.*?</title>", RegexOptions.Singleline).Value.Contains(segredo));
        }

        foreach (var senha in senhas)
            Assert.DoesNotContain(paginas, p => p.Texto.Contains(senha));
        // Nem os links das telas.
        foreach (var url in new[] { Lista, ficha, projeto, Remover(ficha, projeto) })
            Assert.DoesNotContain(Regex.Matches((await navegador.GetAsync(url)).Texto, "(?:href|action)=\"([^\"]*)\""), m => m.Value.Contains("Beatriz") || m.Value.Contains("bia"));
    }

    [Fact]
    public async Task Telas_de_pessoas_funcionam_sem_javascript_e_com_campos_rotulados()
    {
        var navegador = await EntrarComoAdminAsync();
        var (pessoa, projeto, rotas) = await MontarAsync();
        await CriarProjetoSemAcessoAsync("kuma", "Kuma", "https://kuma.exemplo.test");
        await MudarAsync(pessoa, s => s.SetProperty(u => u.PlatformRole, PlatformRole.PLATFORM_ADMIN)); // com o campo da senha
        var paginas = new List<Pagina>();
        foreach (var rota in rotas)
            paginas.Add(await navegador.GetAsync(rota));
        paginas.Add(await ConvidarAsync(navegador, Campos(papel: "administrador")));
        paginas.Add(await ConvidarAsync(navegador, Campos(Ana)));
        paginas.Add(await navegador.PreencherAsync(pessoa, paginas[2], ("Acao", "liberar"), ("Alvo", "")));
        paginas.Add(await navegador.PreencherAsync(projeto, paginas[4], ("Acao", "liberar"), ("Alvo", "")));
        paginas.Add(await navegador.PreencherAsync(pessoa, paginas[2], ("Acao", "convite"), ("Senha", "")));
        paginas.Add(await navegador.PreencherAsync(pessoa, paginas[2], ("Acao", "papel"), ("Alvo", Id(projeto)), ("Papel", "ADMIN"), ("Visto", "OUTRO")));
        foreach (var pagina in paginas)
        {
            Assert.DoesNotContain("<script", pagina.Texto);
            Assert.DoesNotContain("style=", pagina.Texto);
            Assert.Contains("no-store", pagina.Cabecalho("Cache-Control"));
            Assert.Single(Regex.Matches(pagina.Html, "<h1"));
            Assert.InRange(Regex.Count(pagina.Html, "\\sautofocus"), 0, 1);
            Assert.DoesNotMatch("tabindex=\"[1-9]", pagina.Html); // a ordem de foco é a da página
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

        // Cada linha diz de quem é o botão e o link; o erro que não é de um campo recebe o foco.
        Assert.Matches("<button type=\"submit\" class=\"segundo\" aria-describedby=\"acesso-0\">Trocar papel</button>\\s*<a href=\"[^\"]+\" aria-describedby=\"acesso-0\">Remover acesso</a>", paginas[2].Html);
        Assert.Matches("id=\"erro\" role=\"alert\" tabindex=\"-1\" autofocus", paginas[^1].Html);
        // O navegador corta em silêncio no maxlength: acima do limite do Identity, para o excesso virar erro no campo.
        Assert.Matches("<input id=\"nome\"[^>]* maxlength=\"200\"", paginas[1].Html);
    }

    [Fact]
    public async Task Avisos_da_ficha_vem_de_uma_lista_fixa()
    {
        var pessoa = await CriarPessoaAsync();
        var navegador = await EntrarComoAdminAsync();
        foreach (var texto in new[] { "Ligue+para+0800", "salvo&aviso=x", "" })
            Assert.DoesNotContain("role=\"status\"", (await navegador.GetAsync($"{pessoa}?aviso={texto}")).Html);
    }
}
