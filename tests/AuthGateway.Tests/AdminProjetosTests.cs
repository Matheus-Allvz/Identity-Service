using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>O painel de projetos, <c>/admin/projetos</c> (REQ-005).</summary>
[Collection("SharedContainers")]
public class AdminProjetosTests(TestcontainersFixture fixture) : TelasTests(fixture)
{
    private const string Lista = "/admin/projetos", Novo = "/admin/projetos/novo";
    private const string Api = "/api/v1/projects";

    // ---- apoio ----

    private async Task<Navegador> EntrarComoAdminAsync(string? ip = null)
    {
        await CriarAdminAsync();
        var navegador = Abrir(ip ?? SegundoFator.NovoIp());
        await CadastrarAsync(navegador);
        Ponte.Pedidos.Clear();
        return navegador;
    }

    private async Task<Navegador> EntrarComoConvidadoAsync()
    {
        var navegador = Abrir(SegundoFator.NovoIp());
        Assert.Equal((302, "/"), StatusEDestino(await navegador.EntrarAsync(Email, Senha)));
        return navegador;
    }

    private static (string, string)[] Campos(string? slug = "planner", string nome = "Planner", string endereco = Planner, string icone = "", string ordem = "0") =>
        [.. slug == null ? Array.Empty<(string, string)>() : [("Slug", slug)], ("Nome", nome), ("Endereco", endereco), ("Icone", icone), ("Ordem", ordem)];

    private static async Task<Pagina> CriarAsync(Navegador navegador, params (string, string)[] campos)
    {
        var tela = await navegador.GetAsync(Novo);
        Assert.Equal(200, tela.Status);
        return await navegador.PreencherAsync(Novo, tela, campos);
    }

    /// <summary>Salva a edição com a versão que esta tela mostra, como faz o navegador.</summary>
    private static Task<Pagina> SalvarAsync(Navegador navegador, string url, Pagina tela, params (string, string)[] campos) =>
        navegador.PreencherAsync(url, tela, [.. campos, ("Versao", Valor(tela, "Versao"))]);

    private static string Valor(Pagina tela, string nome) =>
        WebUtility.HtmlDecode(Regex.Match(Assert.Single(Regex.Matches(tela.Html, $"<input[^>]* name=\"{nome}\"[^>]*>")).Value, " value=\"([^\"]*)\"").Groups[1].Value);

    private async Task<Project> LerAsync(string slug = "planner")
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Projects.AsNoTracking().SingleAsync(p => p.Slug == slug);
    }

    private async Task<string> CriarNoBancoAsync(string slug = "planner", string nome = "Planner", string endereco = Planner, bool ativo = true)
    {
        await CriarProjetoAsync(slug, nome, endereco, ativo: ativo);
        return $"{Lista}/{(await LerAsync(slug)).Id}";
    }

    private Task<int> MudarAsync(Action<UpdateSettersBuilder<Project>> mudanca) =>
        ContarAsync(db => db.Projects.ExecuteUpdateAsync(mudanca));

    private Task<int> RebaixarAsync() => ContarAsync(db => db.UserAccounts.Where(u => u.Email == Admin)
        .ExecuteUpdateAsync(s => s.SetProperty(u => u.PlatformRole, PlatformRole.NONE)));

    private Task<int> ProjetosAsync() => ContarAsync(db => db.Projects.CountAsync());

    private Task<int> EventosAsync() => ContarAsync(db => db.AuthAuditLogs.CountAsync(e =>
        e.EventType == AuditEventType.PROJECT_CREATED || e.EventType == AuditEventType.PROJECT_UPDATED || e.EventType == AuditEventType.PROJECT_STATUS_CHANGED));

    private static string Aviso(Pagina tela) => WebUtility.HtmlDecode(Regex.Match(tela.Html, "role=\"status\"[^>]*>([^<]*)<").Groups[1].Value);

    private static string Trecho(Pagina tela) =>
        WebUtility.HtmlDecode(Regex.Match(tela.Html, "<pre[^>]*><code>(.*?)</code></pre>", RegexOptions.Singleline).Groups[1].Value);

    // ---- criar, editar, suspender e reativar ----

    [Fact]
    public async Task AC_005_1_administrador_cria_edita_suspende_e_reativa_pelo_painel()
    {
        var navegador = await EntrarComoAdminAsync();
        Assert.Contains("Nenhum projeto", (await navegador.GetAsync(Lista)).Texto);

        var criado = await CriarAsync(navegador, Campos(" planner ", " Agenda & Ação ", $" {Planner}/início?a=1 ", "📅", "2"));
        var salvo = await LerAsync();
        var url = $"{Lista}/{salvo.Id}";
        Assert.Equal((302, url + "?aviso=criado"), StatusEDestino(criado));
        Assert.Equal(("Agenda & Ação", $"{Planner}/início?a=1", "📅", 2, ProjectStatus.ACTIVE), (salvo.Name, salvo.Url, salvo.Icon, salvo.SortOrder, salvo.Status));
        Assert.Contains("Projeto criado", Aviso(await navegador.GetAsync(criado.Destino!)));

        var lista = await navegador.GetAsync(Lista);
        Assert.Contains("Agenda & Ação", lista.Texto);
        Assert.Contains($"href=\"{url}\"", lista.Html);
        Assert.DoesNotContain("Suspenso", lista.Texto);

        // A tela mostra o que está salvo, e só o que mudou vai ao Identity.
        var tela = await navegador.GetAsync(url);
        Assert.Equal(("Agenda & Ação", $"{Planner}/início?a=1", "📅", "2"), (Valor(tela, "Nome"), Valor(tela, "Endereco"), Valor(tela, "Icone"), Valor(tela, "Ordem")));
        Assert.Contains("planner", tela.Texto);
        Assert.DoesNotContain("name=\"Slug\"", tela.Html);
        var editado = await SalvarAsync(navegador, url, tela, Campos(null, "Planner", $"{Planner}/início?a=1", "", ""));
        Assert.Equal((302, url + "?aviso=salvo"), StatusEDestino(editado));
        Assert.Contains("salvas", Aviso(await navegador.GetAsync(editado.Destino!)));
        salvo = await LerAsync();
        Assert.Equal(("Planner", $"{Planner}/início?a=1", "", 0), (salvo.Name, salvo.Url, salvo.Icon, salvo.SortOrder));
        Assert.Equal("""{"fields": ["name", "icon", "sort_order"]}""", await MetadadosAsync(AuditEventType.PROJECT_UPDATED));

        // Suspender tira de todos: só depois da confirmação.
        Assert.Contains($"href=\"{url}/suspender\"", (await navegador.GetAsync(url)).Html);
        var confirmacao = await navegador.GetAsync(url + "/suspender");
        Assert.Equal(200, confirmacao.Status);
        Assert.Equal(ProjectStatus.ACTIVE, (await LerAsync()).Status);
        var principal = confirmacao.Texto[confirmacao.Texto.IndexOf("<main", StringComparison.Ordinal)..];
        Assert.Contains("Planner", principal);
        Assert.InRange(principal.IndexOf("ninguém", StringComparison.Ordinal), 0, principal.IndexOf("<button", StringComparison.Ordinal));
        var suspenso = await navegador.PreencherAsync(url + "/suspender", confirmacao);
        Assert.Equal((302, url + "?aviso=suspenso"), StatusEDestino(suspenso));
        Assert.Equal(ProjectStatus.SUSPENDED, (await LerAsync()).Status);
        Relogio.Advance(TimeSpan.FromSeconds(60)); // o prazo que o aviso promete
        Assert.DoesNotContain("href=\"" + Planner, (await navegador.GetAsync("/")).Html);
        Assert.Contains("Suspenso", (await navegador.GetAsync(Lista)).Texto);
        // Já suspenso, não há o que confirmar.
        Assert.Equal((302, url), StatusEDestino(await navegador.GetAsync(url + "/suspender")));

        // Reativar não pede confirmação.
        tela = await navegador.GetAsync(suspenso.Destino!);
        Assert.Contains("suspenso", Aviso(tela));
        Assert.DoesNotContain("/suspender\"", tela.Html);
        var reativado = await navegador.PreencherAsync(url, tela, ("Acao", "reativar"));
        Assert.Equal((302, url + "?aviso=reativado"), StatusEDestino(reativado));
        Assert.Equal(ProjectStatus.ACTIVE, (await LerAsync()).Status);
        Relogio.Advance(TimeSpan.FromSeconds(60));
        Assert.Contains("href=\"" + Planner, (await navegador.GetAsync("/")).Html);
    }

    private async Task<string> MetadadosAsync(AuditEventType tipo)
    {
        await using var db = Fixture.CreateDbContext();
        return JsonDocument.Parse((await db.AuthAuditLogs.AsNoTracking().SingleAsync(e => e.EventType == tipo)).Metadata!).RootElement.GetRawText();
    }

    [Fact]
    public async Task Projeto_suspenso_continua_no_painel_e_pode_ser_editado()
    {
        var url = await CriarNoBancoAsync(ativo: false);
        var navegador = await EntrarComoAdminAsync();
        Assert.Contains("Planner", (await navegador.GetAsync(Lista)).Texto);
        var tela = await navegador.GetAsync(url);
        // O próprio domínio não conta como repetido.
        Assert.Equal(302, (await SalvarAsync(navegador, url, tela, Campos(null, "Outro nome", Planner + "/novo"))).Status);
        var salvo = await LerAsync();
        Assert.Equal(("Outro nome", Planner + "/novo", ProjectStatus.SUSPENDED), (salvo.Name, salvo.Url, salvo.Status));
    }

    [Fact]
    public async Task Projeto_que_nao_existe_e_pagina_nao_encontrada()
    {
        var navegador = await EntrarComoAdminAsync();
        foreach (var url in new[] { $"{Lista}/{Guid.NewGuid()}", $"{Lista}/{Guid.NewGuid()}/suspender", $"{Lista}/abc" })
        {
            var tela = await navegador.GetAsync(url);
            Assert.Equal(404, tela.Status);
            Assert.Contains("Página não encontrada", tela.Texto);
        }
    }

    // ---- quem entra ----

    [Fact]
    public async Task AC_005_4_quem_nao_administra_recebe_403_sem_saber_se_o_projeto_existe()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoConvidadoAsync();
        var token = Navegador.LerToken(await navegador.GetAsync("/"));
        Ponte.Pedidos.Clear();
        var textos = new HashSet<string>();
        foreach (var rota in new[] { Lista, Novo, url, url + "/suspender", $"{Lista}/{Guid.NewGuid()}", $"{Lista}/{Guid.NewGuid()}/suspender" })
        {
            var campos = Campos("invasor", "Invasor", Planner + "/x").Append(("Acao", "reativar")).ToDictionary(c => c.Item1, c => c.Item2);
            foreach (var resposta in new[]
            {
                await navegador.GetAsync(rota),
                await navegador.PostAsync(rota, new(campos) { [Navegador.Token] = token }),
                await navegador.PostAsync(rota, campos), // sem o token do formulário
            })
            {
                Assert.Equal((403, rota), (resposta.Status, rota));
                textos.Add(resposta.Texto);
            }
        }

        // Uma resposta só, que não cita nada do projeto; e nada foi pedido ao Identity além de conferir a sessão.
        var texto = Assert.Single(textos);
        Assert.Contains("administra o portal", texto);
        Assert.Contains("href=\"/\"", texto);
        Assert.DoesNotContain("Planner", texto);
        Assert.Equal(0, Ponte.Pedidos.Count(p => p.Rota.StartsWith(Api)));
        Assert.Equal(("Planner", ProjectStatus.ACTIVE), ((await LerAsync()).Name, (await LerAsync()).Status));
        Assert.Equal(1, await ProjetosAsync());
    }

    [Fact]
    public async Task AC_005_4_o_identity_recusa_a_chamada_que_nao_passa_pela_tela()
    {
        await CriarNoBancoAsync();
        var navegador = await EntrarComoConvidadoAsync();
        var token = Token("access_token", "/auth/login");
        using var api = Identity.CreateClient();
        api.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var id = (await LerAsync()).Id;
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync(Api)).StatusCode);
        foreach (var (metodo, rota) in new[] { (HttpMethod.Post, Api), (HttpMethod.Patch, $"{Api}/{id}") })
        {
            var recusa = await api.SendAsync(new HttpRequestMessage(metodo, rota) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
            Assert.Equal(HttpStatusCode.Forbidden, recusa.StatusCode);
        }

        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
    }

    [Fact]
    public async Task Link_do_painel_so_aparece_para_administrador()
    {
        var link = $"href=\"{Lista}\"";
        var convidado = await EntrarComoConvidadoAsync();
        Assert.DoesNotContain(link, (await convidado.GetAsync("/")).Html);
        Assert.DoesNotContain(link, (await convidado.GetAsync("/conta")).Html);
        var admin = await EntrarComoAdminAsync();
        Assert.Contains(link, (await admin.GetAsync("/")).Html);
        Assert.Contains(link, (await admin.GetAsync("/conta")).Html);
        Assert.Matches("<a href=\"/admin/projetos\" aria-current=\"page\">", (await admin.GetAsync(Lista)).Html);
    }

    [Fact]
    public async Task Sem_sessao_o_painel_leva_ao_login_e_volta_a_lista()
    {
        var url = await CriarNoBancoAsync();
        await CriarComSegundoFatorAsync();
        foreach (var rota in new[] { Lista, Novo, url, url + "/suspender" })
        {
            var navegador = Abrir(SegundoFator.NovoIp());
            Assert.Equal((302, "/entrar?voltar=%2Fadmin%2Fprojetos"), StatusEDestino(await navegador.GetAsync(rota)));
            Assert.Equal((302, "/entrar?aviso=sessao-terminada&voltar=%2Fadmin%2Fprojetos"), StatusEDestino(await navegador.PostAsync(rota, [])));
        }

        var pessoa = Abrir(SegundoFator.NovoIp());
        var codigo = await SenhaCertaAsync(pessoa, Admin, Lista);
        Relogio.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((302, Lista), StatusEDestino(await pessoa.PreencherAsync(codigo, await pessoa.GetAsync(codigo), ("Codigo", Codigo(Admin)))));
    }

    /// <summary>A sessão cai, ou a pessoa deixa de ser administradora, antes do envio, depois de conferida ou logo antes da gravação.</summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "/api/v1/auth/me/projects")]
    [InlineData(false, Api)]
    [InlineData(true, null)]
    [InlineData(true, "/api/v1/auth/me/projects")]
    [InlineData(true, Api)]
    public async Task Sessao_que_caiu_ou_perdeu_o_papel_no_meio_nao_muda_nada(bool perdeuOPapel, string? depoisDe)
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var telas = new List<(string Url, Pagina Tela, (string, string)[] Campos)>
        {
            (Novo, await navegador.GetAsync(Novo), Campos("outro", "Outro", "https://outro.exemplo.test")),
            (url, await navegador.GetAsync(url), Campos(null, "Trocado")),
            (url + "/suspender", await navegador.GetAsync(url + "/suspender"), [])
        };
        Task Derrubar() => perdeuOPapel ? RebaixarAsync() : RevogarTudoAsync();
        if (depoisDe == null)
            await Derrubar();
        foreach (var (rota, tela, campos) in telas)
        {
            if (perdeuOPapel && depoisDe != null) // a volta anterior já o tirou
                await ContarAsync(db => db.UserAccounts.Where(u => u.Email == Admin).ExecuteUpdateAsync(s => s.SetProperty(u => u.PlatformRole, PlatformRole.PLATFORM_ADMIN)));
            Ponte.Depois = chamada => chamada == depoisDe ? Derrubar() : Task.CompletedTask;
            var aba = OutraAba(navegador);
            var resposta = await SalvarOuEnviarAsync(aba, rota, tela, campos);
            Ponte.Depois = _ => Task.CompletedTask;
            if (perdeuOPapel)
                Assert.Equal((403, rota), (resposta.Status, rota));
            else
                Assert.Equal((302, "/entrar?aviso=sessao-terminada&voltar=%2Fadmin%2Fprojetos"), StatusEDestino(resposta));
        }

        Assert.Equal((1, 0), (await ProjetosAsync(), await EventosAsync()));
        Assert.Equal(("Planner", ProjectStatus.ACTIVE), ((await LerAsync()).Name, (await LerAsync()).Status));
    }

    private static Task<Pagina> SalvarOuEnviarAsync(Navegador navegador, string rota, Pagina tela, (string, string)[] campos) =>
        tela.Html.Contains("name=\"Versao\"") ? SalvarAsync(navegador, rota, tela, campos) : navegador.PreencherAsync(rota, tela, campos);

    // ---- erros no campo ----

    [Theory]
    [InlineData("Slug", "Com Espaço")]
    [InlineData("Slug", "")]
    [InlineData("Slug", "a\nimport x")]
    [InlineData("Slug", "monitoramento-dos-servicos-da-vps-pessoal")] // 41
    [InlineData("Nome", "a")]
    [InlineData("Nome", "")]
    [InlineData("Nome", "Plan\u200bner")]
    [InlineData("Endereco", "http://planner.exemplo.test")]
    [InlineData("Endereco", "https://planner.exemplo.test/#a")]
    [InlineData("Endereco", "https://u:p@planner.exemplo.test")]
    [InlineData("Endereco", "planner.exemplo.test")]
    [InlineData("Endereco", "")]
    [InlineData("Endereco", "javascript:alert(1)")]
    [InlineData("Icone", "a\u200b")]
    [InlineData("Ordem", "abc")]
    [InlineData("Ordem", "1.5")]
    [InlineData("Ordem", "3000000000")]
    public async Task Erro_aparece_ao_lado_do_campo_e_o_digitado_permanece(string campo, string valor)
    {
        var url = await CriarNoBancoAsync("existente", "Existente", "https://existente.exemplo.test");
        var navegador = await EntrarComoAdminAsync();
        foreach (var rota in campo == "Slug" ? [Novo] : new[] { Novo, url })
        {
            var campos = Campos(rota == Novo ? "novo-projeto" : null, "Nome digitado", "https://digitado.exemplo.test/a", "zz", "77")
                .Select(c => c.Item1 == campo ? (campo, valor) : c).ToArray();
            var recusado = await SalvarOuEnviarAsync(navegador, rota, await navegador.GetAsync(rota), campos);
            Assert.InRange(recusado.Status, 400, 422);
            ErroNoCampo(recusado, campo.ToLowerInvariant());
            foreach (var (nome, digitado) in campos)
                Assert.Equal((nome, digitado.Replace("\n", "")), (nome, Valor(recusado, nome).Replace("\n", "")));
            Assert.Contains("<title>Erro", recusado.Texto);

            // Corrigido na própria tela, passa.
            var certos = campos.Select(c => c.Item1 == campo ? (campo, campo switch
            {
                "Slug" => "corrigido", "Nome" => "Corrigido", "Endereco" => "https://corrigido.exemplo.test", "Icone" => "", _ => "5"
            }) : c).ToArray();
            Assert.Equal(302, (await SalvarOuEnviarAsync(navegador, rota, recusado, certos)).Status);
            await ContarAsync(db => db.Projects.Where(p => p.Slug != "existente").ExecuteDeleteAsync());
        }
    }

    /// <summary>O campo vem do Identity, no <c>field</c>; o que a tela não conhece vira erro geral.</summary>
    [Theory]
    [InlineData("slug", "slug")]
    [InlineData("name", "nome")]
    [InlineData("url", "endereco")]
    [InlineData("icon", "icone")]
    [InlineData("sort_order", "ordem")]
    [InlineData("<b>outro</b>", null)]
    [InlineData(null, null)]
    public async Task Campo_do_erro_vem_do_identity(string? field, string? id)
    {
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(Novo);
        var pedidos = 0;
        Ponte.Resposta = rota => rota == Api && pedidos++ > 0 // o primeiro é a lista
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { code = "ERR-VAL-001", field }) }
            : null;
        var recusado = await navegador.PreencherAsync(Novo, tela, Campos());
        Assert.Equal(422, recusado.Status);
        if (id != null)
        {
            ErroNoCampo(recusado, id);
            return;
        }

        Assert.Matches("<p class=\"erro\" id=\"erro\" role=\"alert\"[^>]*>[^<]+</p>", recusado.Texto);
        Assert.DoesNotContain("aria-invalid", recusado.Html);
        Assert.DoesNotContain("outro", recusado.Texto);
        Assert.Equal("Planner", Valor(recusado, "Nome"));
    }

    [Fact]
    public async Task Slug_ou_endereco_repetido_diz_o_campo()
    {
        var url = await CriarNoBancoAsync(ativo: false); // suspenso também conta
        await CriarNoBancoAsync("kuma", "Kuma <Status>", "https://kuma.exemplo.test/painel");
        var navegador = await EntrarComoAdminAsync();

        var slug = await CriarAsync(navegador, Campos(endereco: "https://outro.exemplo.test"));
        Assert.Equal(409, slug.Status);
        ErroNoCampo(slug, "slug");
        Assert.Equal("https://outro.exemplo.test", Valor(slug, "Endereco"));

        foreach (var repetido in new[] { "https://kuma.exemplo.test/painel", "https://KUMA.exemplo.test:443/painel", "https://kuma.exemplo.test/outra-parte" })
        {
            var criar = await CriarAsync(navegador, Campos("outro", endereco: repetido));
            Assert.Equal(409, criar.Status);
            ErroNoCampo(criar, "endereco");
            Assert.Contains("Kuma <Status>", criar.Texto);
            Assert.DoesNotContain("<Status>", criar.Html);
            Assert.Equal(repetido, Valor(criar, "Endereco"));
            var editar = await SalvarAsync(navegador, url, await navegador.GetAsync(url), Campos(null, endereco: repetido));
            Assert.Equal(409, editar.Status);
            ErroNoCampo(editar, "endereco");
        }

        Assert.Equal((2, 0), (await ProjetosAsync(), await EventosAsync()));
    }

    /// <summary>Com a sessão de um administrador, o portal levaria todos a um site de fora; e lá o login não funciona.</summary>
    [Theory]
    [InlineData("https://mal.test")]
    [InlineData("https://planner.exemplo.test.mal.test")]
    [InlineData("https://malexemplo.test")]
    [InlineData("https://mal.test/https://planner.exemplo.test")]
    [InlineData("https://planner.exemplo.test@mal.test")]
    [InlineData("https://mal.test\\@planner.exemplo.test")]
    [InlineData("https://portal.exemplo.test/sair")]
    [InlineData("https://PORTAL.exemplo.test:8443")]
    [InlineData("https://[::1]")]
    public async Task Endereco_fora_do_dominio_ou_do_proprio_portal_e_recusado(string endereco)
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var criar = await CriarAsync(navegador, Campos("outro", endereco: endereco));
        Assert.Equal(422, criar.Status);
        ErroNoCampo(criar, "endereco");
        ErroNoCampo(await SalvarAsync(navegador, url, await navegador.GetAsync(url), Campos(null, endereco: endereco)), "endereco");
        Assert.Equal((1, Planner), (await ProjetosAsync(), (await LerAsync()).Url));
    }

    [Fact]
    public async Task Projeto_antigo_fora_do_dominio_abre_sem_trecho_e_aceita_outras_mudancas()
    {
        var url = await CriarNoBancoAsync(endereco: "https://fora.test");
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        Assert.DoesNotContain("<pre", tela.Html);
        Assert.Contains("não serve para o login", tela.Texto);
        Assert.Equal(302, (await SalvarAsync(navegador, url, tela, Campos(null, "Novo nome", "https://fora.test"))).Status);
        Assert.Equal("Novo nome", (await LerAsync()).Name);
    }

    // ---- outra pessoa no meio, Identity fora e envio repetido ----

    [Fact]
    public async Task Projeto_alterado_por_outra_pessoa_nao_e_sobrescrito_sem_aviso()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        await MudarAsync(s => s.SetProperty(p => p.Name, "Nome <de> outra").SetProperty(p => p.SortOrder, 9));

        var recusado = await SalvarAsync(navegador, url, tela, Campos(null, "Meu nome"));
        Assert.Equal(409, recusado.Status);
        Assert.Contains("role=\"alert\"", recusado.Html);
        Assert.Contains("Outra pessoa", recusado.Texto);
        Assert.Contains("Nome <de> outra", recusado.Texto); // o que está salvo agora
        Assert.DoesNotContain("<de>", recusado.Html);
        Assert.Equal("Meu nome", Valor(recusado, "Nome"));
        Assert.Equal(("Nome <de> outra", 9), ((await LerAsync()).Name, (await LerAsync()).SortOrder));

        // Outro erro no meio não esconde a mudança seguinte.
        await MudarAsync(s => s.SetProperty(p => p.Icon, "x"));
        var invalido = await SalvarAsync(navegador, url, recusado, Campos(null, "Meu nome", ordem: "abc"));
        ErroNoCampo(invalido, "ordem");
        var deNovo = await SalvarAsync(navegador, url, invalido, Campos(null, "Meu nome"));
        Assert.Equal(409, deNovo.Status);

        // Quem viu o que mudou e envia de novo está decidindo.
        Assert.Equal((302, url + "?aviso=salvo"), StatusEDestino(await SalvarAsync(navegador, url, deNovo, Campos(null, "Meu nome"))));
        var salvo = await LerAsync();
        Assert.Equal(("Meu nome", 0, ""), (salvo.Name, salvo.SortOrder, salvo.Icon));
    }

    [Fact]
    public async Task Suspensao_por_outra_pessoa_nao_atrapalha_a_edicao_nem_e_desfeita_por_ela()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var (tela, confirmacao) = (await navegador.GetAsync(url), await navegador.GetAsync(url + "/suspender"));
        await MudarAsync(s => s.SetProperty(p => p.Status, ProjectStatus.SUSPENDED));
        // E outro campo, mudado entre a conferência e a gravação: só o que a pessoa mudou vai ao Identity.
        Ponte.Depois = rota => rota == Api ? MudarAsync(s => s.SetProperty(p => p.SortOrder, 9)) : Task.CompletedTask;
        Assert.Equal(302, (await SalvarAsync(navegador, url, tela, Campos(null, "Meu nome"))).Status);
        Ponte.Depois = _ => Task.CompletedTask;
        var salvo = await LerAsync();
        Assert.Equal(("Meu nome", 9, ProjectStatus.SUSPENDED), (salvo.Name, salvo.SortOrder, salvo.Status));
        Assert.Equal((302, url + "?aviso=suspenso"), StatusEDestino(await navegador.PreencherAsync(url + "/suspender", confirmacao)));
        Assert.Equal(1, await EventosAsync()); // só a edição
    }

    [Fact]
    public async Task Identity_fora_do_ar_mantem_o_digitado_e_nao_desloga()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        foreach (var (rota, campos) in new[] { (Novo, Campos("outro", "Digitado", "https://outro.exemplo.test")), (url, Campos(null, "Digitado")), (url + "/suspender", []) })
        {
            var tela = await navegador.GetAsync(rota);
            foreach (var (fora, gravando) in new (Func<string, bool>, bool)[]
            {
                (_ => true, false), // desde a conferência da sessão
                (r => r == Api && Ponte.Chamadas(Api) == 1, false), // na lista de projetos
                (r => rota == Novo ? r == Api && Ponte.Chamadas(Api) == 2 : r.StartsWith(Api + "/"), true) // na gravação
            })
            {
                Ponte.Pedidos.Clear();
                Ponte.Fora = fora;
                var falhou = await SalvarOuEnviarAsync(navegador, rota, tela, campos);
                Ponte.Fora = _ => false;
                Assert.Equal((503, rota), (falhou.Status, rota));
                Assert.Contains("fora do ar", falhou.Texto);
                Assert.Contains("role=\"alert\"", falhou.Html);
                Assert.Equal((rota, gravando), (rota, falhou.Texto.Contains("pode já ter valido")));
                foreach (var (nome, valor) in campos)
                    Assert.Equal(valor, Valor(falhou, nome));
                tela = falhou; // a própria tela do erro serve para tentar de novo
            }

            Assert.Equal(302, (await SalvarOuEnviarAsync(navegador, rota, tela, campos)).Status);
        }

        Ponte.Fora = _ => true;
        foreach (var rota in new[] { Lista, Novo, url })
            Assert.Equal((503, rota), ((await navegador.GetAsync(rota)).Status, rota));
        Ponte.Fora = r => r == Api;
        foreach (var rota in new[] { Lista, url, url + "/suspender" })
            Assert.Equal((503, rota), ((await navegador.GetAsync(rota)).Status, rota));
    }

    /// <summary>O Identity recusa a lista, mas ainda diz que a sessão é de administrador: um erro só, sem perguntar sem parar.</summary>
    [Fact]
    public async Task Lista_recusada_com_a_sessao_de_pe_e_fora_do_ar()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        foreach (var rota in new[] { Lista, url })
        {
            Ponte.Pedidos.Clear();
            Ponte.Resposta = r => r == Api && Ponte.Chamadas(Api) <= 5 ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;
            var tela = await navegador.GetAsync(rota);
            Ponte.Resposta = _ => null;
            Assert.Equal((503, 1), (tela.Status, Ponte.Chamadas(Api)));
        }
    }

    [Fact]
    public async Task Resposta_perdida_ao_salvar_nao_vira_conflito_no_envio_seguinte()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        Ponte.Depois = rota => rota.StartsWith(Api + "/") ? throw new HttpRequestException("caiu") : Task.CompletedTask;
        var perdido = await SalvarAsync(navegador, url, tela, Campos(null, "Meu nome"));
        Ponte.Depois = _ => Task.CompletedTask;
        Assert.Equal(503, perdido.Status);
        Assert.Equal("Meu nome", (await LerAsync()).Name);
        Assert.Equal((302, url + "?aviso=salvo"), StatusEDestino(await SalvarAsync(navegador, url, perdido, Campos(null, "Meu nome"))));
        Assert.Equal(1, await EventosAsync());
    }

    /// <summary>O projeto nasceu, e só a resposta se perdeu: dizer que o identificador é de outro projeto seria falso.</summary>
    [Fact]
    public async Task Resposta_perdida_ao_criar_nao_vira_conflito_no_envio_seguinte()
    {
        var navegador = await EntrarComoAdminAsync();
        var campos = Campos(" planner ", " Agenda & Ação ", $" {Planner}/início ", "📅", "2");
        var gravando = 0;
        Ponte.Depois = rota => rota == Api && ++gravando == 2 ? throw new HttpRequestException("caiu") : Task.CompletedTask; // o primeiro é a lista
        var perdido = await CriarAsync(navegador, campos);
        Ponte.Depois = _ => Task.CompletedTask;
        Assert.Equal((503, 1), (perdido.Status, await ProjetosAsync()));

        // Com qualquer dado diferente, é outro projeto.
        foreach (var (campo, valor) in new[] { ("Nome", "Outro"), ("Endereco", Planner), ("Icone", ""), ("Ordem", "3") })
        {
            var outro = await navegador.PreencherAsync(Novo, perdido, [.. campos.Select(c => c.Item1 == campo ? (campo, valor) : c)]);
            Assert.Equal((409, campo), (outro.Status, campo));
            ErroNoCampo(outro, "slug");
        }

        Assert.Equal((302, $"{Lista}/{(await LerAsync()).Id}?aviso=criado"), StatusEDestino(await navegador.PreencherAsync(Novo, perdido, campos)));
        Assert.Equal((1, 1), (await ProjetosAsync(), await EventosAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Envio_repetido_vale_uma_vez_e_da_a_mesma_resposta(bool aoMesmoTempo)
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var esperado = 0;
        foreach (var (rota, campos) in new[]
        {
            (Novo, Campos("outro", "Outro", "https://outro.exemplo.test")), (url, Campos(null, "Trocado")), (url + "/suspender", []), (url, [("Acao", "reativar")])
        })
        {
            var tela = await navegador.GetAsync(rota);
            var antes = Desistencias.Recebidos;
            Ponte.Depois = async _ =>
            {
                if (aoMesmoTempo)
                    Assert.True(await EsperarAsync(() => Task.FromResult(Desistencias.Recebidos >= antes + 2)));
            };
            var primeiro = SalvarOuReativarAsync(OutraAba(navegador), rota, tela, campos);
            if (!aoMesmoTempo)
                await primeiro;
            var segundo = await SalvarOuReativarAsync(OutraAba(navegador), rota, tela, campos);
            Ponte.Depois = _ => Task.CompletedTask;
            Assert.Equal((302, rota), ((await primeiro).Status, rota));
            Assert.StartsWith(Lista + "/", segundo.Destino);
            Assert.Equal((await primeiro).Destino, segundo.Destino);
            Assert.Equal(++esperado, await EventosAsync());
        }

        Assert.Equal(2, await ProjetosAsync());
    }

    private static Task<Pagina> SalvarOuReativarAsync(Navegador navegador, string rota, Pagina tela, (string, string)[] campos) =>
        campos is [("Acao", _)] ? navegador.PreencherAsync(rota, tela, campos) : SalvarOuEnviarAsync(navegador, rota, tela, campos);

    /// <summary>O mesmo formulário em outro projeto é outro envio, mesmo com os mesmos campos e o mesmo token.</summary>
    [Fact]
    public async Task Mesmo_envio_em_outro_projeto_nao_e_repetido()
    {
        var (um, outro) = (await CriarNoBancoAsync(), await CriarNoBancoAsync("kuma", "Kuma", "https://kuma.exemplo.test"));
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(um + "/suspender");
        foreach (var url in new[] { um, outro })
            Assert.Equal((302, url + "?aviso=suspenso"), StatusEDestino(await navegador.PreencherAsync(url + "/suspender", tela)));
        Assert.Equal(ProjectStatus.SUSPENDED, (await LerAsync("kuma")).Status);
    }

    [Fact]
    public async Task Envio_repetido_de_quem_deixou_de_administrar_recebe_403()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url + "/suspender");
        Assert.Equal(302, (await navegador.PreencherAsync(url + "/suspender", tela)).Status);
        await RebaixarAsync();
        Assert.Equal(403, (await navegador.PreencherAsync(url + "/suspender", tela)).Status);
    }

    // ---- proteções ----

    [Fact]
    public async Task Outro_subdominio_e_formulario_vencido_nao_mudam_nada()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        foreach (var (rota, campos) in new[] { (Novo, Campos("outro", "Digitado", "https://outro.exemplo.test")), (url, Campos(null, "Digitado")), (url + "/suspender", []), (url, [("Acao", "reativar")]) })
        {
            var tela = await navegador.GetAsync(rota);
            var envio = campos.Append(("Versao", rota == url ? Valor(tela, "Versao") : "")).ToDictionary(c => c.Item1, c => c.Item2);
            foreach (var origem in new[] { "https://planner.exemplo.test", "null", null })
            {
                var alheio = await navegador.PostAsync(rota, new(envio) { [Navegador.Token] = Navegador.LerToken(tela) }, origem);
                Assert.Equal(403, alheio.Status);
                Assert.Contains("Envio recusado", alheio.Texto);
            }

            var vencido = await navegador.PostAsync(rota, new(envio) { [Navegador.Token] = "lixo" });
            Assert.Equal(400, vencido.Status);
            Assert.Contains("tente de novo", vencido.Texto);
            foreach (var (nome, valor) in campos.Where(c => c.Item1 != "Acao"))
                Assert.Equal(valor, Valor(vencido, nome));
            if (campos is [("Acao", _)])
                Assert.Equal("Planner", Valor(vencido, "Nome"));
        }

        Assert.Equal((1, 0), (await ProjetosAsync(), await EventosAsync()));
    }

    /// <summary>A tela vencida mostra o que a pessoa digitou, sem dar por visto o que mudou nesse tempo.</summary>
    [Fact]
    public async Task Formulario_vencido_nao_esconde_a_mudanca_de_outra_pessoa()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        await MudarAsync(s => s.SetProperty(p => p.Name, "De outra pessoa"));
        var vencido = await navegador.PostAsync(url, Campos(null, "Meu").Append(("Versao", Valor(tela, "Versao"))).ToDictionary(c => c.Item1, c => c.Item2));
        Assert.Equal(400, vencido.Status);
        Assert.Equal(409, (await SalvarAsync(navegador, url, vencido, Campos(null, "Meu"))).Status);
        Assert.Equal("De outra pessoa", (await LerAsync()).Name);
    }

    [Fact]
    public async Task Texto_com_html_e_acento_sai_como_texto()
    {
        const string nome = "<script>alert('é')</script> \"João\" & Cia";
        var navegador = await EntrarComoAdminAsync();
        var destino = (await CriarAsync(navegador, Campos(nome: nome, icone: "\"><b>ç"))).Destino!;
        var recusado = await CriarAsync(navegador, Campos("<i>", nome, Planner + "/x"));
        var url = destino.Split('?')[0];
        foreach (var tela in new[] { await navegador.GetAsync(destino), await navegador.GetAsync(Lista), await navegador.GetAsync(url + "/suspender"), recusado, await navegador.GetAsync("/") })
        {
            Assert.Contains(nome, tela.Texto);
            Assert.DoesNotContain("<script", tela.Html);
            Assert.DoesNotContain("<b>", tela.Html);
            Assert.DoesNotContain("<i>", tela.Html);
        }

        Assert.Equal(nome, (await LerAsync()).Name);
    }

    [Fact]
    public async Task Administrar_nao_tranca_o_login_nem_o_login_tranca_a_administracao()
    {
        var ip = SegundoFator.NovoIp();
        var navegador = await EntrarComoAdminAsync(ip); // dois envios do login já contados
        for (var i = 0; i < 60; i++)
            Assert.NotEqual(429, (await navegador.PostAsync(i % 2 == 0 ? Novo : "/Admin/Projetos/Novo/", [])).Status);
        var barrado = await navegador.PostAsync(Novo, []);
        Assert.Equal(429, barrado.Status);
        Assert.Contains("Muitas tentativas", barrado.Texto);

        // O login da mesma origem segue com os 18 que faltavam, e esgotá-los não gasta o painel de outra pessoa.
        for (var i = 0; i < 18; i++)
            Assert.Equal(400, (await Abrir(ip).PostAsync("/entrar", [])).Status);
        Assert.Equal(429, (await Abrir(ip).PostAsync("/entrar", [])).Status);
    }

    [Fact]
    public async Task Login_esgotado_nao_impede_de_administrar_da_mesma_origem()
    {
        var ip = SegundoFator.NovoIp();
        var navegador = await EntrarComoAdminAsync(ip);
        for (var i = 0; i < 18; i++)
            Assert.Equal(400, (await Abrir(ip).PostAsync("/entrar", [])).Status);
        Assert.Equal(429, (await Abrir(ip).PostAsync("/entrar", [])).Status);
        // A sessão de administrador não dá mais tentativas de login.
        Assert.Equal(429, (await navegador.PostAsync("/entrar", [])).Status);
        Assert.Equal(302, (await CriarAsync(navegador, Campos())).Status);
    }

    /// <summary>A cota maior é de quem administra: senão, cinco redes sem conta nenhuma gastariam os 300 envios de todos.</summary>
    [Fact]
    public async Task Quem_nao_administra_gasta_em_admin_a_cota_do_login()
    {
        var (convidado, ip) = (await EntrarComoConvidadoAsync(), SegundoFator.NovoIp());
        convidado = convidado.Trocar(outroIp: ip);
        for (var i = 0; i < 20; i++)
            Assert.NotEqual(429, (await (i % 2 == 0 ? convidado : Abrir(ip)).PostAsync(Novo, [])).Status);
        Assert.Equal(429, (await Abrir(ip).PostAsync(Lista, [])).Status);
        Assert.Equal(429, (await convidado.PostAsync("/entrar", [])).Status);
    }

    [Fact]
    public async Task Envios_de_admin_contam_no_total_de_300()
    {
        var navegador = await EntrarComoAdminAsync(); // dois envios
        for (var i = 0; i < 298; i++)
            Assert.NotEqual(429, (await navegador.Trocar(outroIp: $"198.51.100.{100 + i / 60}").PostAsync(Novo, [])).Status);
        Assert.Equal(429, (await Abrir("192.0.2.200").PostAsync("/entrar", [])).Status);
    }

    // ---- o trecho do Caddy ----

    [Fact]
    public async Task Trecho_de_caddy_usa_o_slug()
    {
        var url = await CriarNoBancoAsync("meu-planner", endereco: "https://Planner.exemplo.test/app?a=1");
        var navegador = await EntrarComoAdminAsync();
        var tela = await navegador.GetAsync(url);
        const string esperado = """
            planner.exemplo.test {
            	import cloudflare
            	import login meu-planner
            	reverse_proxy 127.0.0.1:PORTA {
            		header_up Cookie "(^|;\s*)__Secure-ma_sessao=[^;]*" ""
            		header_up Cookie "^;\s*" ""
            	}
            }
            """;
        Assert.Equal(esperado.ReplaceLineEndings("\n"), Trecho(tela));
        Assert.Contains("PORTA", tela.Texto[..tela.Texto.IndexOf("<pre", StringComparison.Ordinal)]); // o que trocar, dito antes

        // O trecho é do que está salvo, não do que acabou de ser digitado e recusado.
        var recusado = await SalvarAsync(navegador, url, tela, Campos(null, "a", "https://outro.exemplo.test"));
        ErroNoCampo(recusado, "nome");
        Assert.Equal(Trecho(tela), Trecho(recusado));
    }

    [Theory]
    [InlineData("planner", "https://planner.exemplo.test:8443/x", "planner.exemplo.test:8443 {")]
    [InlineData("planner", "https://exemplo.test", "exemplo.test {")]
    [InlineData("planner", "https://ação.exemplo.test", "xn--ao-siap.exemplo.test {")]
    [InlineData("planner", "https://a_b.exemplo.test", null)]
    [InlineData("planner\n}\nmal.test {", "https://planner.exemplo.test", null)]
    [InlineData("planner {$HOME}", "https://planner.exemplo.test", null)]
    [InlineData("planner\n", "https://planner.exemplo.test", null)]
    [InlineData("", "https://planner.exemplo.test", null)]
    [InlineData("planner", "https://mal.test", null)]
    [InlineData("planner", "https://portal.exemplo.test", null)]
    [InlineData("planner", "http://planner.exemplo.test", null)]
    [InlineData("planner", "https://*.exemplo.test", null)]
    [InlineData("planner", "https://{$X}.exemplo.test", null)]
    [InlineData("planner", "https://a,b.exemplo.test", null)]
    [InlineData("planner", "https://a b.exemplo.test", null)]
    [InlineData("planner", "", null)]
    public void Trecho_de_caddy_so_sai_de_valores_validados(string slug, string endereco, string? primeiraLinha)
    {
        var trecho = CaddySite.Snippet(slug, endereco, Gateway.Services.GetRequiredService<GatewaySettings>());
        Assert.Equal(primeiraLinha, trecho?.Split('\n')[0]);
        Assert.Equal(trecho == null ? null : 8, trecho?.Split('\n').Length);
    }

    // ---- sem JavaScript, leitor de tela e avisos ----

    [Fact]
    public async Task Telas_do_painel_funcionam_sem_javascript_e_com_campos_rotulados()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        var editar = await navegador.GetAsync(url);
        var paginas = new List<Pagina>
        {
            await navegador.GetAsync(Lista), await navegador.GetAsync(Novo), editar, await navegador.GetAsync(url + "/suspender"),
            await CriarAsync(navegador, Campos("X")), await SalvarAsync(navegador, url, editar, Campos(null, "a"))
        };
        await MudarAsync(s => s.SetProperty(p => p.Name, "De outra pessoa"));
        paginas.Add(await SalvarAsync(navegador, url, editar, Campos(null, "Meu")));
        foreach (var pagina in paginas)
        {
            Assert.DoesNotContain("<script", pagina.Texto);
            Assert.DoesNotContain("style=", pagina.Texto);
            Assert.StartsWith("default-src 'none'; style-src 'self'; img-src 'self'; ", pagina.Cabecalho("Content-Security-Policy"));
            Assert.Contains("frame-ancestors 'none'", pagina.Cabecalho("Content-Security-Policy"));
            Assert.Contains("no-store", pagina.Cabecalho("Cache-Control"));
            Assert.Single(Regex.Matches(pagina.Html, "<h1"));
            Assert.InRange(Regex.Count(pagina.Html, "\\sautofocus"), 0, 1);
            Assert.DoesNotMatch("tabindex=\"[1-9]", pagina.Html); // a ordem de foco é a da página
            foreach (Match campo in Regex.Matches(pagina.Html, "<input(?![^>]*type=\"hidden\")[^>]*>"))
            {
                Assert.Contains($"<label for=\"{Regex.Match(campo.Value, " id=\"([^\"]+)\"").Groups[1].Value}\">", pagina.Html);
                Assert.Contains("autocomplete=\"off\"", campo.Value);
            }

            foreach (var id in Regex.Matches(pagina.Html, "aria-(?:describedby|labelledby)=\"([^\"]*)\"").SelectMany(m => m.Groups[1].Value.Split(' ')))
                Assert.Single(Regex.Matches(pagina.Html, $" id=\"{id}\""));
        }

        // O teclado alcança o trecho, que rola para o lado, e só os campos obrigatórios são exigidos.
        Assert.Matches("<pre[^>]* tabindex=\"0\"", editar.Html);
        Assert.Equal(["nome", "slug", "endereco"], Regex.Matches(paginas[1].Html, "<input[^>]* required").Select(m => Regex.Match(m.Value, " id=\"([^\"]+)\"").Groups[1].Value));
        // O navegador corta em silêncio no maxlength: acima do limite do Identity, para o excesso virar erro no campo.
        foreach (var (id, limite) in new[] { ("nome", 160), ("slug", 40), ("endereco", 2048), ("icone", 64), ("ordem", 11) })
            Assert.InRange(int.Parse(Regex.Match(paginas[1].Html, $"<input id=\"{id}\"[^>]* maxlength=\"(\\d+)\"").Groups[1].Value), limite + 1, 4096);
        // Salvar por cima do que outra pessoa mudou: o aviso recebe o foco e vem antes do formulário.
        Assert.Matches("id=\"erro\" role=\"alert\" tabindex=\"-1\" autofocus", paginas[^1].Html);
    }

    [Fact]
    public async Task Avisos_do_painel_vem_de_uma_lista_fixa()
    {
        var url = await CriarNoBancoAsync();
        var navegador = await EntrarComoAdminAsync();
        foreach (var texto in new[] { "Ligue+para+0800", "criado&aviso=x", "" })
        {
            var tela = await navegador.GetAsync($"{url}?aviso={texto}");
            Assert.DoesNotContain("role=\"status\"", tela.Html);
            Assert.DoesNotContain("0800", tela.Texto);
        }
    }
}
