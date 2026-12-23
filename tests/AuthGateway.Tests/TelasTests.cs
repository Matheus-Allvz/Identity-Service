using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>O que os testes das telas têm em comum: contas, aparelhos com o relógio do teste e leitura das páginas.</summary>
public abstract class TelasTests(TestcontainersFixture fixture) : GatewayTests(fixture)
{
    protected const string Admin = "admin@example.test";
    protected const string Pendente = "__Host-ma_entrada";
    protected const string SenhaNova = "OutraSegura456#";

    private readonly Dictionary<string, (byte[] Chave, long Ultimo)> _aparelhos = [];

    protected Task CriarAdminAsync(string email = Admin) => CriarContaAsync(Guid.NewGuid(), email, u => u.PlatformRole = PlatformRole.PLATFORM_ADMIN);

    protected Task CriarTemporariaAsync(string email) => CriarContaAsync(Guid.NewGuid(), email,
        u => (u.MustChangePassword, u.TemporaryPasswordExpiresAt) = (true, Relogio.GetUtcNow().AddHours(1)));

    /// <summary>Senha certa numa conta que ainda deve um passo: devolve o endereço da tela seguinte.</summary>
    protected static async Task<string> SenhaCertaAsync(Navegador navegador, string email, string? voltar = null)
    {
        var login = await navegador.EntrarAsync(email, Senha, voltar);
        Assert.Equal(302, login.Status);
        Assert.StartsWith("/entrar/", login.Destino);
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        return login.Destino!;
    }

    /// <summary>O próximo código do aparelho, no relógio do teste; um passo não vale duas vezes.</summary>
    protected string Codigo(string email)
    {
        var (chave, ultimo) = _aparelhos[email];
        var passo = SegundoFator.ProximoPasso(Relogio.GetUtcNow(), stopped: true, ultimo);
        _aparelhos[email] = (chave, passo);
        return Totp.Compute(chave, passo);
    }

    /// <summary>O aparelho passa a ser o do QR desta tela.</summary>
    protected void LerAparelho(string email, Pagina tela) => _aparelhos[email] = (SegundoFator.FromBase32(Chave(tela).Replace(" ", "")), 0);

    protected static string Chave(Pagina tela) => Regex.Match(tela.Html, "<code id=\"chave\">([A-Z2-7 ]+)</code>").Groups[1].Value;

    protected static string[] Recuperacao(Pagina tela) =>
        Regex.Matches(tela.Html, "<code>([0-9A-Z]{4}(?:-[0-9A-Z]{4}){3})</code>").Select(m => m.Groups[1].Value).ToArray();

    /// <summary>Da senha à tela do cadastro, com o aparelho já lido.</summary>
    protected async Task<(string Url, Pagina Tela)> AbrirCadastroAsync(Navegador navegador, string email = Admin, string? voltar = null)
    {
        var url = await SenhaCertaAsync(navegador, email, voltar);
        Assert.StartsWith("/entrar/configurar", url);
        var tela = await navegador.GetAsync(url);
        Assert.Equal(200, tela.Status);
        LerAparelho(email, tela);
        return (url, tela);
    }

    /// <summary>Administrador com o aparelho cadastrado e a sessão aberta. Devolve os códigos de recuperação.</summary>
    protected async Task<string[]> CadastrarAsync(Navegador navegador, string email = Admin)
    {
        var (url, tela) = await AbrirCadastroAsync(navegador, email);
        var pronto = await navegador.PreencherAsync(url, tela, ("Codigo", Codigo(email)));
        Assert.Equal(200, pronto.Status);
        return Recuperacao(pronto);
    }

    /// <summary>Conta com segundo fator, já fora da sessão em que o cadastrou.</summary>
    protected async Task<string[]> CriarComSegundoFatorAsync(string email = Admin)
    {
        await CriarAdminAsync(email);
        var navegador = Abrir(SegundoFator.NovoIp());
        var codigos = await CadastrarAsync(navegador, email);
        Assert.Equal((302, "/entrar"), StatusEDestino(await navegador.SairAsync()));
        Ponte.Pedidos.Clear();
        return codigos;
    }

    protected async Task<Navegador> EntrarComoAdminAsync(string? ip = null)
    {
        await CriarAdminAsync();
        var navegador = Abrir(ip ?? SegundoFator.NovoIp());
        await CadastrarAsync(navegador);
        Ponte.Pedidos.Clear();
        return navegador;
    }

    protected async Task<Navegador> EntrarComoConvidadoAsync()
    {
        var navegador = Abrir(SegundoFator.NovoIp());
        Assert.Equal((302, "/"), StatusEDestino(await navegador.EntrarAsync(Email, Senha)));
        return navegador;
    }

    protected static string Valor(Pagina tela, string nome) =>
        WebUtility.HtmlDecode(Regex.Match(Assert.Single(Regex.Matches(tela.Html, $"<input[^>]* name=\"{nome}\"[^>]*>")).Value, " value=\"([^\"]*)\"").Groups[1].Value);

    protected Task<int> RebaixarAsync() => ContarAsync(db => db.UserAccounts.Where(u => u.Email == Admin)
        .ExecuteUpdateAsync(s => s.SetProperty(u => u.PlatformRole, PlatformRole.NONE)));

    protected static string Aviso(Pagina tela) => WebUtility.HtmlDecode(Regex.Match(tela.Html, "role=\"status\"[^>]*>([^<]*)<").Groups[1].Value);

    protected static void ErroNoCampo(Pagina tela, string campo)
    {
        Assert.Contains("role=\"alert\"", tela.Texto);
        Assert.Contains("<title>Erro", tela.Texto);
        var comErro = Assert.Single(Regex.Matches(tela.Texto, "<(?:input|select)[^>]*aria-invalid=\"true\"[^>]*>")).Value;
        Assert.Contains($" id=\"{campo}\"", comErro);
        Assert.Contains("autofocus", comErro);
        Assert.Single(Regex.Matches(tela.Texto, "\\sautofocus"));
    }

    protected Task RevogarTudoAsync() => ContarAsync(db => db.RefreshTokens.ExecuteUpdateAsync(
        s => s.SetProperty(r => r.Status, RefreshTokenStatus.REVOKED).SetProperty(r => r.RevokedAt, Relogio.GetUtcNow())));

    protected async Task<int> ContarAsync(Func<IdentityDbContext, Task<int>> consulta)
    {
        await using var db = Fixture.CreateDbContext();
        return await consulta(db);
    }

    /// <summary>O mesmo navegador em outra aba, para dois pedidos ao mesmo tempo.</summary>
    protected Navegador OutraAba(Navegador navegador, string ip = "198.51.100.20") => new(Cliente(Gateway), ip) { Cookies = new(navegador.Cookies) };

    protected static (int, string?) StatusEDestino(Pagina pagina) => (pagina.Status, pagina.Destino);

    /// <param name="jaTinhaSaido">
    /// O login já não estava na memória: a resposta não mexe no cookie, que pode ser de um login novo de outra aba. O antigo
    /// não vale nada e some do navegador em 5 minutos.
    /// </param>
    protected static void VoltaAoLogin(Navegador navegador, Pagina pagina, string aviso, string? voltar = null, bool jaTinhaSaido = false)
    {
        Assert.Equal((302, $"/entrar?aviso={aviso}" + (voltar == null ? "" : "&voltar=" + Uri.EscapeDataString(voltar))), StatusEDestino(pagina));
        if (jaTinhaSaido)
            Assert.DoesNotContain(Pendente, pagina.Cabecalho("Set-Cookie"));
        else
            Assert.DoesNotContain(Pendente, navegador.Cookies.Keys);
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
    }

    protected async Task<bool> EsperarAsync(Func<Task<bool>> condicao)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await condicao())
                return true;
            await Task.Delay(20);
        }

        return false;
    }

    protected string Token(string campo, string rota) =>
        JsonDocument.Parse(Ponte.Respostas.Last(r => r.Rota.EndsWith(rota)).Corpo).RootElement.GetProperty(campo).GetString()!;

    protected async Task NadaNoRedisAsync(string[] segredos)
    {
        var db = Redis.GetDatabase();
        foreach (var chave in Redis.GetServers()[0].Keys())
        {
            var valor = await db.KeyTypeAsync(chave) == StackExchange.Redis.RedisType.String ? (await db.StringGetAsync(chave)).ToString() : "";
            foreach (var segredo in segredos)
                Assert.DoesNotContain(segredo, $"{chave} {valor}");
        }
    }

    /// <summary>Nada disto no log, nem do jeito que vai em um endereço.</summary>
    protected void LogSem(IEnumerable<string> segredos)
    {
        foreach (var segredo in segredos.SelectMany(s => new[] { s, WebUtility.UrlEncode(s) }))
        {
            // Seis dígitos podem aparecer por acaso dentro de um identificador.
            var procurado = new Regex($"(?<![0-9a-f]){Regex.Escape(segredo)}(?![0-9a-f])", RegexOptions.IgnoreCase);
            Assert.DoesNotContain(Logs.Linhas, l => segredo.Length == 6 ? procurado.IsMatch(l) : l.Contains(segredo, StringComparison.OrdinalIgnoreCase));
        }
    }
}
