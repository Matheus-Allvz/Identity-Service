using System.Net;
using System.Text.RegularExpressions;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>Os logins que merecem atenção, na ficha da pessoa (REQ-005). As regras estão em <see cref="LoginHighlightsTests"/>.</summary>
[Collection("SharedContainers")]
public class AdminDestaquesTests(TestcontainersFixture fixture) : PessoasTests(fixture)
{
    private const string Ip = "198.51.100.61", Outro = "198.51.100.62";

    /// <summary>A seção da ficha, com os espaços juntos.</summary>
    private static string Secao(Pagina ficha) => Regex.Replace(WebUtility.HtmlDecode(
        Assert.Single(Regex.Matches(ficha.Html, "<section aria-labelledby=\"titulo-logins\">.*?</section>", RegexOptions.Singleline)).Value), "(?:<[^>]+>|\\s)+", " ");

    private static int Quantos(Pagina ficha) => Regex.Count(Regex.Match(ficha.Html, "<section aria-labelledby=\"titulo-logins\">.*?</section>", RegexOptions.Singleline).Value, "<li>");

    private async Task GravarAsync(params (AuditEventType Tipo, string Motivo, string Ip, TimeSpan Atras)[] eventos)
    {
        await using var db = Fixture.CreateDbContext();
        db.AuthAuditLogs.AddRange(eventos.Select(e => new AuthAuditLog
        {
            Id = Guid.NewGuid(), EventType = e.Tipo, UserId = UserId, IpAddress = e.Ip, CorrelationId = Guid.NewGuid(),
            Metadata = e.Motivo == "" ? "{}" : $"{{\"reason\":\"{e.Motivo}\"}}", CreatedAt = Relogio.GetUtcNow() - e.Atras
        }));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Login_que_parou_no_segundo_fator_aparece_depois_de_5_minutos()
    {
        var navegador = await EntrarComoAdminAsync();
        await CriarComSegundoFatorAsync("outra@example.test");
        var ficha = $"{Lista}/{(await LerAsync("outra@example.test"))!.Id}";
        // O login do cadastro foi completo: não aparece nunca.
        Relogio.Advance(TimeSpan.FromHours(1));
        Assert.Contains("Nenhum nos últimos 30 dias", Secao(await navegador.GetAsync(ficha)));

        var parou = Relogio.GetUtcNow();
        await SenhaCertaAsync(Abrir(Ip), "outra@example.test");
        Assert.Contains("Nenhum nos últimos 30 dias", Secao(await navegador.GetAsync(ficha))); // ainda pode concluir
        Relogio.Advance(TimeSpan.FromSeconds(301));
        var tela = await navegador.GetAsync(ficha);
        Assert.Equal(1, Quantos(tela));
        var secao = Secao(tela);
        Assert.Contains("Senha certa, sem o código do segundo fator", secao);
        Assert.Contains(Ip, secao);
        Assert.Contains(parou.ToOffset(TimeSpan.FromHours(-3)).ToString("dd/MM/yyyy 'às' HH:mm"), secao);
        Assert.Contains("Se não foi a pessoa, alguém sabe a senha dela", secao);

        // Senha errada não é destaque, e o login completo do mesmo lugar cobre o que parou.
        await Abrir(Outro).EntrarAsync("outra@example.test", SenhaErrada);
        Relogio.Advance(TimeSpan.FromMinutes(1));
        var dela = Abrir(Outro);
        var url = await SenhaCertaAsync(dela, "outra@example.test");
        Assert.Equal(302, (await dela.PreencherAsync(url, await dela.GetAsync(url), ("Codigo", Codigo("outra@example.test")))).Status);
        Relogio.Advance(TimeSpan.FromMinutes(6));
        tela = await navegador.GetAsync(ficha);
        Assert.Equal(1, Quantos(tela));
        Assert.DoesNotContain(Outro, Secao(tela));
    }

    [Fact]
    public async Task Senha_certa_em_conta_suspensa_e_senha_temporaria_aparecem()
    {
        var navegador = await EntrarComoAdminAsync();
        await CriarContaAsync(Guid.NewGuid(), "suspensa@example.test", u => u.Status = UserStatus.SUSPENDED);
        await CriarTemporariaAsync("temporaria@example.test");
        await CriarContaAsync(Guid.NewGuid(), "vencida@example.test", u => (u.MustChangePassword, u.TemporaryPasswordExpiresAt) = (true, u.CreatedAt.AddSeconds(-1)));
        foreach (var (email, texto) in new[]
        {
            ("suspensa@example.test", "Senha certa, com a conta suspensa"), ("temporaria@example.test", "Entrou com a senha temporária e não criou a definitiva"),
            ("vencida@example.test", "Senha temporária vencida")
        })
        {
            var ficha = $"{Lista}/{(await LerAsync(email))!.Id}";
            await Abrir(Ip).EntrarAsync(email, SenhaErrada);
            Assert.Contains("Nenhum", Secao(await navegador.GetAsync(ficha)));
            await Abrir(Ip).EntrarAsync(email, Senha);
            var tela = await navegador.GetAsync(ficha);
            Assert.Equal((email, 1), (email, Quantos(tela)));
            Assert.Contains(texto, Secao(tela));
            Assert.Contains(Ip, Secao(tela));
        }

        // Criou a definitiva: era a pessoa.
        var dela = Abrir(Ip);
        Relogio.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(302, (await dela.PreencherAsync("/trocar-senha", await dela.GetAsync("/trocar-senha"), ("Email", "temporaria@example.test"), ("Atual", Senha), ("Nova", SenhaNova))).Status);
        Assert.Contains("Nenhum", Secao(await navegador.GetAsync($"{Lista}/{(await LerAsync("temporaria@example.test"))!.Id}")));
    }

    /// <summary>Aceitar o convite grava outro registro, que a ficha também precisa pedir.</summary>
    [Fact]
    public async Task Senha_criada_pelo_convite_apaga_o_destaque_da_temporaria()
    {
        var navegador = await EntrarComoAdminAsync();
        await GravarAsync((AuditEventType.LOGIN_FAILED, "temporary_password", Ip, TimeSpan.FromHours(2)));
        Assert.Equal(1, Quantos(await navegador.GetAsync($"{Lista}/{UserId}")));
        await GravarAsync((AuditEventType.INVITE_ACCEPTED, "", Ip, TimeSpan.FromHours(1)));
        Assert.Contains("Nenhum nos últimos 30 dias", Secao(await navegador.GetAsync($"{Lista}/{UserId}")));
    }

    /// <summary>Quem sabe a senha e parou no código não some da ficha mandando senhas erradas, que qualquer um manda.</summary>
    [Fact]
    public async Task Senha_errada_em_volume_nao_esconde_quem_parou_no_segundo_fator()
    {
        var navegador = await EntrarComoAdminAsync();
        await GravarAsync([(AuditEventType.LOGIN_MFA_REQUIRED, "", Ip, TimeSpan.FromHours(2)),
            .. Enumerable.Range(0, 1001).Select(i => (AuditEventType.LOGIN_FAILED, "", Outro, TimeSpan.FromSeconds(i)))]);
        var tela = await navegador.GetAsync($"{Lista}/{UserId}");
        Assert.Equal(1, Quantos(tela));
        Assert.Contains("Senha certa, sem o código do segundo fator", Secao(tela));
        Assert.Contains(Ip, Secao(tela));
        Assert.Contains("ficaram de fora", Secao(tela));
    }

    /// <summary>A senha definitiva foi criada, mas o registro dela ficou de fora da leitura: a ficha não afirma o contrário.</summary>
    [Fact]
    public async Task Leitura_incompleta_nao_diz_que_a_senha_temporaria_ficou_sem_troca()
    {
        var navegador = await EntrarComoAdminAsync();
        await GravarAsync([(AuditEventType.LOGIN_FAILED, "temporary_password", Ip, TimeSpan.FromDays(29)),
            (AuditEventType.PASSWORD_CHANGED, "", Ip, TimeSpan.FromDays(29) - TimeSpan.FromMinutes(1)),
            .. Enumerable.Range(0, 1001).Select(i => (AuditEventType.LOGIN_SUCCESS, "", Outro, TimeSpan.FromSeconds(i)))]);
        var ficha = $"{Lista}/{UserId}";
        var tela = await navegador.GetAsync(ficha);
        Assert.Equal(0, Quantos(tela));
        Assert.Contains("ficaram de fora", Secao(tela));

        // A leitura para no registro de 999 s atrás. No mesmo segundo dele, a troca também pode ter ficado de fora.
        await GravarAsync((AuditEventType.LOGIN_FAILED, "temporary_password", Ip, TimeSpan.FromSeconds(999)));
        Assert.Equal(0, Quantos(await navegador.GetAsync(ficha)));

        // Daí em diante, nada falta; e os outros destaques não dependem de um registro mais novo.
        await GravarAsync((AuditEventType.LOGIN_FAILED, "temporary_password", Ip, TimeSpan.FromSeconds(998)), (AuditEventType.LOGIN_FAILED, "account_suspended", Ip, TimeSpan.FromDays(28)));
        tela = await navegador.GetAsync(ficha);
        Assert.Equal(2, Quantos(tela));
        Assert.Contains("não criou a definitiva", Secao(tela));
        Assert.Contains("com a conta suspensa", Secao(tela));
    }

    [Fact]
    public async Task Destaques_vao_ate_30_dias_e_dizem_quando_a_busca_nao_foi_completa()
    {
        var navegador = await EntrarComoAdminAsync();
        await GravarAsync((AuditEventType.LOGIN_FAILED, "account_suspended", Ip, TimeSpan.FromDays(29)), (AuditEventType.LOGIN_FAILED, "account_suspended", Outro, TimeSpan.FromDays(31)));
        var ficha = $"{Lista}/{UserId}";
        var tela = await navegador.GetAsync(ficha);
        Assert.Equal(1, Quantos(tela));
        Assert.DoesNotContain(Outro, Secao(tela));

        // Mais de uma página: o antigo ainda aparece.
        await GravarAsync([.. Enumerable.Range(0, 150).Select(i => (AuditEventType.LOGIN_SUCCESS, "", Outro, TimeSpan.FromMinutes(i)))]);
        tela = await navegador.GetAsync(ficha);
        Assert.Equal(1, Quantos(tela));
        Assert.DoesNotContain("ficaram de fora", Secao(tela));

        // Mais senhas erradas do que a leitura delas alcança: a tela não diz que não houve nada.
        await GravarAsync([.. Enumerable.Range(0, 1000).Select(i => (AuditEventType.LOGIN_FAILED, "", Outro, TimeSpan.FromMinutes(i)))]);
        tela = await navegador.GetAsync(ficha);
        Assert.Equal(0, Quantos(tela));
        Assert.Contains("ficaram de fora", Secao(tela));
        Assert.DoesNotContain("Nenhum nos últimos 30 dias", Secao(tela));
    }

    /// <summary>O histórico do Identity traz também o que a pessoa fez em outras contas.</summary>
    [Fact]
    public async Task Evento_de_outra_conta_nao_aparece_na_ficha_de_quem_agiu()
    {
        var navegador = await EntrarComoAdminAsync();
        await CriarContaAsync(Guid.NewGuid(), "outra@example.test");
        var outra = (await LerAsync("outra@example.test"))!.Id;
        await using (var db = Fixture.CreateDbContext())
        {
            db.AuthAuditLogs.Add(new()
            {
                Id = Guid.NewGuid(), EventType = AuditEventType.LOGIN_FAILED, UserId = outra, ActorUserId = UserId, IpAddress = Ip,
                CorrelationId = Guid.NewGuid(), Metadata = "{\"reason\":\"account_suspended\"}", CreatedAt = Relogio.GetUtcNow().AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, Quantos(await navegador.GetAsync($"{Lista}/{outra}")));
        Assert.Contains("Nenhum nos últimos 30 dias", Secao(await navegador.GetAsync($"{Lista}/{UserId}")));
    }

    [Fact]
    public async Task Auditoria_fora_do_ar_nao_derruba_a_ficha_nem_diz_que_nao_houve_nada()
    {
        var navegador = await EntrarComoAdminAsync();
        var ficha = $"{Lista}/{UserId}";
        Ponte.Fora = rota => rota.EndsWith("/audit-events");
        var tela = await navegador.GetAsync(ficha);
        Assert.Equal(200, tela.Status);
        Assert.Contains("Não deu para conferir", Secao(tela));
        Assert.DoesNotContain("Nenhum", Secao(tela));
        Assert.Contains("Salvar nome", tela.Texto);
        // Ninguém age pelo que a tela não mostrou: salvar segue funcionando, e sem consultar a auditoria.
        Ponte.Pedidos.Clear();
        Assert.Equal(302, (await navegador.PreencherAsync(ficha, tela, ("Versao", Valor(tela, "Versao")), ("Nome", "Pessoa Dois"))).Status);
        Assert.Equal(0, Ponte.Chamadas("/audit-events"));
        Ponte.Fora = _ => false;
        // Metade da conferência não é conferência.
        for (var falha = 0; falha < 2; falha++)
        {
            var pedidos = 0;
            Ponte.Resposta = rota => rota.EndsWith("/audit-events") && pedidos++ == falha ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            Assert.Contains("Não deu para conferir", Secao(await navegador.GetAsync(ficha)));
        }

        Ponte.Resposta = _ => null;
        // Depois de um erro, a seção continua na tela.
        Assert.Contains("Nenhum", Secao(await navegador.PreencherAsync(ficha, tela, ("Nome", ""), ("Versao", ""))));
    }

    [Fact]
    public async Task Ip_do_destaque_nao_vai_para_log_nem_endereco()
    {
        var navegador = await EntrarComoAdminAsync();
        await GravarAsync((AuditEventType.LOGIN_FAILED, "account_suspended", Ip, TimeSpan.FromDays(1)));
        var tela = await navegador.GetAsync($"{Lista}/{UserId}");
        Assert.Contains(Ip, Secao(tela));
        Assert.DoesNotContain(Regex.Matches(tela.Texto, "(?:href|action)=\"([^\"]*)\""), m => m.Value.Contains(Ip));
        Ponte.Fora = rota => rota.EndsWith("/audit-events");
        await navegador.GetAsync($"{Lista}/{UserId}");
        LogSem([Ip]);
        Assert.DoesNotContain(Ponte.Enderecos, e => e.Contains(Ip));
    }
}
