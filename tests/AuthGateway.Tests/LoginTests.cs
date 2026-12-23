using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Testcontainers.Redis;
using Xunit;

namespace AuthGateway.Tests;

[Collection("SharedContainers")]
public class LoginTests(TestcontainersFixture fixture) : GatewayTests(fixture)
{
    private const string Destino = Planner + "/semana?a=1&b=2";
    private const string Recusa = "E-mail ou senha incorretos";

    // ---- entrar e voltar ----

    [Fact]
    public async Task AC_002_1_credenciais_certas_criam_a_sessao_e_mostram_o_portal()
    {
        var navegador = Abrir();
        var login = await navegador.EntrarAsync(Email, Senha);
        Assert.Equal((302, "/"), (login.Status, login.Destino));

        var cookie = Assert.Single(login.Resposta.Headers.GetValues("Set-Cookie"), c => c.StartsWith(Navegador.Sessao)).ToLowerInvariant();
        foreach (var atributo in new[] { "domain=exemplo.test", "path=/", "secure", "httponly", "samesite=lax", "max-age=2592000" })
            Assert.Contains(atributo, cookie);

        var portal = await navegador.GetAsync("/");
        Assert.Equal(200, portal.Status);
        Assert.Contains("Pessoa Teste", portal.Html);
        Assert.Contains("Nenhum projeto liberado", portal.Html);
        Assert.Single(SessoesNoRedis());
        Assert.Equal(1, await SessoesNoIdentityAsync());
    }

    [Fact]
    public async Task AC_002_2_login_vindo_de_um_projeto_volta_ao_endereco_pedido()
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        var navegador = Abrir();
        var login = await navegador.EntrarAsync(Email, Senha, Destino);
        Assert.Equal((302, Destino), (login.Status, login.Destino));

        // Quem já entrou e abre a tela de login segue direto.
        var url = $"/entrar?voltar={Uri.EscapeDataString(Destino)}";
        Assert.Equal((302, Destino), await StatusEDestinoAsync(navegador, url));
        Assert.Equal((302, "/"), await StatusEDestinoAsync(navegador, "/entrar"));
    }

    [Theory]
    [InlineData("http://planner.exemplo.test/x")]
    [InlineData("https://mal.example/x")]
    [InlineData("https://suspenso.exemplo.test/x")]
    [InlineData("https://nao-liberado.exemplo.test/x")]
    public async Task AC_002_3_endereco_de_volta_invalido_mostra_o_portal_com_aviso(string voltar)
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        await CriarProjetoAsync("suspenso", "Suspenso", "https://suspenso.exemplo.test", ativo: false);
        await CriarProjetoAsync("nao-liberado", "Fechado", "https://nao-liberado.exemplo.test", liberado: false);

        var navegador = Abrir();
        var login = await navegador.EntrarAsync(Email, Senha, voltar);
        Assert.Equal(302, login.Status);
        Assert.StartsWith("/?", login.Destino);
        Assert.Equal((302, login.Destino), await StatusEDestinoAsync(navegador, $"/entrar?voltar={Uri.EscapeDataString(voltar)}"));

        var portal = await navegador.GetAsync(login.Destino!);
        Assert.Equal(200, portal.Status);
        Assert.Contains("Não foi possível abrir o endereço pedido", portal.Html);
        Assert.DoesNotContain(new Uri(voltar).Host == "planner.exemplo.test" ? voltar : new Uri(voltar).Host, portal.Html);
        Assert.DoesNotContain("Não foi possível abrir", (await navegador.GetAsync("/")).Html);
    }

    private static async Task<(int, string?)> StatusEDestinoAsync(Navegador navegador, string url, params (string, string)[] cabecalhos)
    {
        var pagina = await navegador.GetAsync(url, cabecalhos);
        return (pagina.Status, pagina.Destino);
    }

    [Fact]
    public async Task AC_002_4_toda_recusa_mostra_a_mesma_tela_com_o_mesmo_status()
    {
        var now = Relogio.GetUtcNow();
        await CriarContaAsync(Guid.NewGuid(), "suspensa@example.test", u => u.Status = UserStatus.SUSPENDED);
        await CriarContaAsync(Guid.NewGuid(), "travada@example.test", u => (u.Status, u.LockedUntil, u.FailedLoginAttempts) = (UserStatus.LOCKED, now.AddMinutes(10), 50));
        await CriarContaAsync(Guid.NewGuid(), "bloqueada@example.test");
        for (var i = 0; i < 5; i++)
            await Abrir("203.0.113.9").EntrarAsync("bloqueada@example.test", SenhaErrada);

        async Task<string> TelaAsync(string email, string senha)
        {
            var navegador = Abrir("203.0.113.9");
            var pagina = await navegador.EntrarAsync(email, senha);
            Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
            return $"{pagina.Status} {pagina.Html.Replace(Navegador.LerToken(pagina), "TOKEN").Replace(WebUtility.HtmlEncode(email), "EMAIL")}";
        }

        var senhaErrada = await TelaAsync(Email, SenhaErrada);
        Assert.StartsWith("401 ", senhaErrada);
        Assert.Contains(Recusa, senhaErrada);
        Assert.Contains("EMAIL", senhaErrada); // não precisa digitar de novo
        Assert.DoesNotContain(SenhaErrada, senhaErrada);

        Assert.Equal(senhaErrada, await TelaAsync("ninguem@example.test", Senha));
        Assert.Equal(senhaErrada, await TelaAsync("travada@example.test", Senha));
        Assert.Equal(senhaErrada, await TelaAsync("suspensa@example.test", Senha));
        Assert.Equal(senhaErrada, await TelaAsync("bloqueada@example.test", Senha));
        Assert.Equal(senhaErrada, await TelaAsync(Email, "curta"));
        Assert.Equal(senhaErrada, await TelaAsync(Email, new string('a', 200)));
        Assert.Equal(senhaErrada, await TelaAsync("isto-nao-e-email", Senha));
        Assert.Empty(SessoesNoRedis());
    }

    [Fact]
    public async Task Voltar_repetido_conta_como_invalido()
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        var navegador = Abrir();
        var url = $"/entrar?voltar={Uri.EscapeDataString(Destino)}&voltar={Uri.EscapeDataString(Destino)}";
        var login = await navegador.PostAsync(url, Navegador.Campos(await navegador.GetAsync(url), Email, Senha));
        Assert.Equal((302, "/?aviso=endereco"), (login.Status, login.Destino));
        Assert.Equal((302, "/?aviso=endereco"), await StatusEDestinoAsync(navegador, url));
    }

    [Fact]
    public async Task Voltar_sobrevive_ao_erro_de_senha()
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        var navegador = Abrir();
        var url = $"/entrar?voltar={Uri.EscapeDataString(Destino)}";
        var errada = await navegador.PostAsync(url, Navegador.Campos(await navegador.GetAsync(url), Email, SenhaErrada));
        Assert.Equal(401, errada.Status);

        // O formulário não tem action: o envio seguinte vai para o mesmo endereço, com o voltar.
        Assert.DoesNotContain("action=", Regex.Match(errada.Html, "<form[^>]*>").Value);
        var certa = await navegador.PostAsync(url, Navegador.Campos(errada, Email, Senha));
        Assert.Equal((302, Destino), (certa.Status, certa.Destino));
    }

    [Fact]
    public async Task Formulario_vencido_mostra_tente_de_novo()
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        var navegador = Abrir();
        var url = $"/entrar?voltar={Uri.EscapeDataString(Destino)}";
        var antigo = Navegador.Campos(await navegador.GetAsync(url), Email, Senha);
        navegador.Cookies.Clear();

        var vencido = await navegador.PostAsync(url, antigo);
        Assert.Equal(400, vencido.Status);
        Assert.Contains("ente de novo", vencido.Html);
        Assert.DoesNotContain(Recusa, vencido.Html);
        Assert.DoesNotContain("/login", string.Join(' ', Ponte.Pedidos.Select(p => p.Rota)));

        // Token ilegível, ou nenhum, dá no mesmo.
        Assert.Equal(400, (await navegador.PostAsync(url, new() { ["Email"] = Email, ["Senha"] = Senha, [Navegador.Token] = "lixo" })).Status);
        Assert.Equal(400, (await navegador.PostAsync(url, new() { ["Email"] = Email, ["Senha"] = Senha })).Status);

        var certa = await navegador.PostAsync(url, Navegador.Campos(vencido, Email, Senha));
        Assert.Equal((302, Destino), (certa.Status, certa.Destino));
    }

    // ---- o que não cria sessão ----

    [Theory]
    [InlineData("administrador sem segundo fator", "/entrar/configurar")]
    [InlineData("com segundo fator", "/entrar/codigo")]
    [InlineData("senha temporaria", "/trocar-senha")]
    public async Task Login_incompleto_nao_cria_sessao(string caso, string tela)
    {
        var now = Relogio.GetUtcNow();
        await CriarContaAsync(Guid.NewGuid(), "incompleta@example.test", u =>
        {
            if (caso == "administrador sem segundo fator") u.PlatformRole = PlatformRole.PLATFORM_ADMIN;
            if (caso == "com segundo fator") (u.TotpSecretEnc, u.MfaEnabledAt) = ([1, 2, 3], now);
            if (caso == "senha temporaria") (u.MustChangePassword, u.TemporaryPasswordExpiresAt) = (true, now.AddHours(1));
        });

        var navegador = Abrir();
        var login = await navegador.EntrarAsync("incompleta@example.test", Senha);
        Assert.Equal((302, tela), (login.Status, login.Destino));
        Assert.Equal("", login.Html);
        var seguinte = await navegador.GetAsync(tela);
        Assert.Equal(200, seguinte.Status);
        Assert.DoesNotContain(Recusa, seguinte.Html);
        Assert.DoesNotContain("mfa_token", seguinte.Html);
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());
        Assert.Equal(0, await SessoesNoIdentityAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Identity_fora_ou_lento_mostra_503_sem_culpar_a_senha(bool lento)
    {
        (Ponte.Fora, Ponte.Lenta) = (rota => rota.EndsWith("/login"), lento);
        var tela = await Abrir().EntrarAsync(Email, Senha, Destino);
        Assert.Equal(503, tela.Status);
        Assert.Contains("fora do ar", tela.Html);
        Assert.DoesNotContain(Recusa, tela.Html);
        Assert.DoesNotContain("refused", tela.Html);
        // O caminho para tentar de novo leva o endereço pedido.
        Assert.Contains($"href=\"/entrar?voltar={Uri.EscapeDataString(Destino)}\"", tela.Html);
        Assert.Empty(SessoesNoRedis());
    }

    /// <summary>A recusa da fila de senhas do Identity é a mesma tela de fora do ar, no login e nas outras telas de senha.</summary>
    [Theory]
    [InlineData("/entrar", "/login")]
    [InlineData("/redefinir", "/password-reset/confirm")]
    [InlineData("/convite", "/invite/accept")]
    [InlineData("/trocar-senha", "/change-password")]
    public async Task Fila_de_senhas_cheia_no_identity_mostra_fora_do_ar_sem_culpar_a_senha(string rota, string chamada)
    {
        Ponte.Resposta = r => !r.EndsWith(chamada) ? null : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Headers = { { "Retry-After", "5" } },
            Content = new StringContent("{\"code\":\"ERR-SYS-002\"}", System.Text.Encoding.UTF8, "application/problem+json")
        };
        var navegador = Abrir();
        var tela = await navegador.PreencherAsync(rota, await navegador.GetAsync(rota),
            ("Email", Email), ("Senha", Senha), ("Codigo", "ABCD-2345"), ("Atual", Senha), ("Nova", "OutraSegura456#"));
        Assert.Equal(1, Ponte.Chamadas(chamada));
        Assert.Equal(503, tela.Status);
        Assert.Contains("fora do ar", tela.Texto);
        Assert.DoesNotContain(Recusa, tela.Html);
        Assert.DoesNotContain("incorret", tela.Texto);
        Assert.Empty(SessoesNoRedis());
    }

    /// <summary>
    /// Os prazos de 2 s do EP-51 e de 1 s do Redis são reais, e uma máquina ocupada os estoura. Fora dos testes que os medem
    /// (<see cref="PonteDoIdentity.PrazoReal"/> ou Redis próprio), a demora não conta.
    /// </summary>
    [Fact]
    public async Task Maquina_ocupada_nao_derruba_os_testes_que_nao_medem_prazo()
    {
        var navegador = Abrir();
        Ponte.Depois = rota => rota.EndsWith("/me/projects") ? Task.Delay(2500) : Task.CompletedTask;
        Assert.Equal("/", (await navegador.EntrarAsync(Email, Senha)).Destino);
        Ponte.Depois = _ => Task.CompletedTask;
        await Redis.GetDatabase().ExecuteAsync("CLIENT", "PAUSE", "1700", "ALL");
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Projetos_fora_nao_criam_sessao_e_a_do_identity_e_encerrada(bool lento)
    {
        (Ponte.Fora, Ponte.Lenta) = (rota => rota.EndsWith("/me/projects"), lento);
        var navegador = Abrir();
        var tela = await navegador.EntrarAsync(Email, Senha);
        Assert.Equal(503, tela.Status);
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());
        Assert.Contains("/api/v1/auth/logout", Ponte.Pedidos.Select(p => p.Rota));
        Assert.Equal(0, await SessoesNoIdentityAsync());
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/me/projects")]
    public async Task Fechar_a_pagina_no_meio_do_login_nao_deixa_sessao_aberta(string momento)
    {
        // Quem já tinha uma sessão continua com ela: o cookie novo nunca chegou.
        var navegador = Abrir();
        var formulario = Navegador.Campos(await navegador.GetAsync("/entrar"), Email, Senha);
        await EnviarAsync(navegador, formulario);
        var anterior = SessoesNoRedis();
        Ponte.Pedidos.Clear();

        using var fechar = new CancellationTokenSource();
        Ponte.PrazoReal = true; // a desistência chega à chamada ao Identity
        Ponte.Fora = rota =>
        {
            if (rota.EndsWith(momento))
            {
                fechar.Cancel();
                Thread.Sleep(500); // o tempo de o gateway perceber a conexão fechada
            }

            return false;
        };
        var pedido = new HttpRequestMessage(HttpMethod.Post, "/entrar") { Content = new FormUrlEncodedContent(formulario) };
        pedido.Headers.Add("Origin", Publico);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navegador.EnviarAsync(pedido, [], fechar.Token));

        Assert.True(await EsperarAsync(async () => Ponte.Pedidos.Any(p => p.Rota.EndsWith("/logout")) && await SessoesNoIdentityAsync() == 1),
            "a sessão aberta no Identity não foi encerrada");
        Assert.Equal(anterior, SessoesNoRedis());
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
    }

    private static async Task<bool> EsperarAsync(Func<Task<bool>> condicao)
    {
        for (var i = 0; i < 50; i++)
        {
            if (await condicao())
                return true;
            await Task.Delay(100);
        }

        return false;
    }

    /// <summary>Corpo sem fim conhecido, que conta o quanto foi lido.</summary>
    private sealed class CorpoEnorme : Stream
    {
        public long Lidos { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Lidos >= 50_000_000)
                return 0;
            Array.Fill(buffer, (byte)' ', offset, count);
            Lidos += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/me/projects")]
    public async Task Resposta_ilegivel_do_identity_conta_como_fora_do_ar(string rota)
    {
        const string projetoNulo = """{"user":{"id":"7d3c5a52-6f0e-4a39-9a0e-0c1d2e3f4a5b","email":"a@exemplo.test","name":"A","platform_role":"NONE"},"projects":[null]}""";
        var enorme = new CorpoEnorme();
        var charset = new StringContent("{}");
        charset.Headers.Remove("Content-Type");
        charset.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=nao-existe");
        foreach (var corpo in new HttpContent[] { charset, new StreamContent(enorme), new StringContent("<html>"), new StringContent("null"), new ByteArrayContent([0xff, 0xfe]), new StringContent(projetoNulo) })
        {
            Ponte.Corpo = r => r.EndsWith(rota) ? corpo : null;
            var navegador = Abrir();
            var tela = await navegador.EntrarAsync(Email, Senha);
            Assert.Equal(503, tela.Status);
            Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        }

        Assert.InRange(enorme.Lidos, 1, 2_000_000);
        Assert.Empty(SessoesNoRedis());
        Assert.Equal(0, await SessoesNoIdentityAsync());
    }

    // ---- sessão ----

    [Fact]
    public async Task Cookie_plantado_com_outra_grafia_nao_toma_o_lugar_do_verdadeiro()
    {
        const string plantado = "__secure-ma_sessao=plantado";
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        var verdadeiro = $"{Navegador.Sessao}={navegador.Cookies[Navegador.Sessao]}";
        navegador.Cookies.Clear();
        foreach (var cookies in new[] { $"{plantado}; {verdadeiro}", $"{verdadeiro}; {plantado}" })
            Assert.Equal(200, (await navegador.GetAsync("/", ("Cookie", cookies))).Status);
        Assert.Equal((302, "/entrar"), await StatusEDestinoAsync(navegador, "/", ("Cookie", plantado)));
    }

    [Fact]
    public async Task Cookie_plantado_com_o_nome_exato_nao_toma_o_lugar_do_verdadeiro()
    {
        // Outro subdomínio planta a própria sessão com Path=/sair: o navegador manda antes o cookie de caminho mais longo.
        await CriarContaAsync(Guid.NewGuid(), "atacante@example.test", u => u.Name = "Atacante");
        var atacante = Abrir();
        await atacante.EntrarAsync("atacante@example.test", Senha);
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        var token = Navegador.LerToken(await navegador.GetAsync("/"));
        var cookies = $"{Navegador.Sessao}={atacante.Cookies[Navegador.Sessao]}; "
            + string.Join("; ", navegador.Cookies.OrderBy(c => c.Key == Navegador.Sessao).Select(c => $"{c.Key}={c.Value}"));
        navegador.Cookies.Clear();

        Assert.Contains("Pessoa Teste", (await navegador.GetAsync("/", ("Cookie", cookies))).Html);

        var saida = await navegador.PostAsync("/sair", new() { [Navegador.Token] = token }, cabecalhos: ("Cookie", cookies));
        Assert.Equal((302, "/entrar"), (saida.Status, saida.Destino));
        Assert.Equal((302, "/entrar"), await StatusEDestinoAsync(navegador, "/", ("Cookie", cookies)));
        Assert.Equal(200, (await atacante.GetAsync("/")).Status);
    }

    [Fact]
    public async Task Redis_guarda_so_o_hash_do_cookie()
    {
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        var cookie = navegador.Cookies[Navegador.Sessao];

        Assert.Equal("gw:sess:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cookie))), Assert.Single(SessoesNoRedis()));
        var db = Redis.GetDatabase();
        foreach (var chave in Redis.GetServers()[0].Keys())
        {
            Assert.DoesNotContain(cookie, chave.ToString());
            if (await db.KeyTypeAsync(chave) == StackExchange.Redis.RedisType.String)
                Assert.DoesNotContain(cookie, (await db.StringGetAsync(chave)).ToString());
        }
    }

    [Fact]
    public async Task Sessao_sobrevive_ao_reinicio_do_gateway()
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        var logado = Abrir();
        await logado.EntrarAsync(Email, Senha);
        var outro = Abrir();
        var formulario = Navegador.Campos(await outro.GetAsync("/entrar"), Email, Senha);

        await Gateway.DisposeAsync();
        await using var novo = SubirGateway();
        var cliente = Cliente(novo);

        var portal = await logado.Trocar(cliente).GetAsync("/");
        Assert.Equal(200, portal.Status);
        Assert.Contains("Planner", portal.Html);
        // As chaves dos formulários também ficam no Redis: a tela aberta antes continua valendo.
        Assert.Equal((302, "/"), await EnviarAsync(outro.Trocar(cliente), formulario));
    }

    private static async Task<(int, string?)> EnviarAsync(Navegador navegador, Dictionary<string, string> campos)
    {
        var pagina = await navegador.PostAsync("/entrar", campos);
        return (pagina.Status, pagina.Destino);
    }

    [Fact]
    public async Task Login_novo_troca_o_cookie_e_encerra_a_sessao_anterior()
    {
        var navegador = Abrir();
        var formulario = Navegador.Campos(await navegador.GetAsync("/entrar"), Email, Senha);
        await EnviarAsync(navegador, formulario);
        var antigo = navegador.Cookies[Navegador.Sessao];

        Assert.Equal((302, "/"), await EnviarAsync(navegador, formulario));
        Assert.NotEqual(antigo, navegador.Cookies[Navegador.Sessao]);
        Assert.Single(SessoesNoRedis());
        Assert.Equal(1, await SessoesNoIdentityAsync());
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);

        navegador.Cookies[Navegador.Sessao] = antigo;
        Assert.Equal((302, "/entrar"), await StatusEDestinoAsync(navegador, "/"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)] // o token de acesso, de 15 minutos, já venceu
    public async Task AC_002_6_sair_encerra_a_sessao_no_gateway_e_no_identity(int minutos)
    {
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        var cookie = navegador.Cookies[Navegador.Sessao];
        // O formulário sai antes: abrir o portal depois já renovaria o token.
        var token = Navegador.LerToken(await navegador.GetAsync("/"));
        Relogio.Advance(TimeSpan.FromMinutes(minutos));

        var saida = await navegador.PostAsync("/sair", new() { [Navegador.Token] = token });
        Assert.Equal((302, "/entrar"), (saida.Status, saida.Destino));
        Assert.Equal(minutos == 0 ? 0 : 1, Ponte.Chamadas("/refresh"));
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());
        Assert.Equal(0, await SessoesNoIdentityAsync());

        // O cookie guardado por alguém também não vale mais.
        navegador.Cookies[Navegador.Sessao] = cookie;
        Assert.Equal((302, "/entrar"), await StatusEDestinoAsync(navegador, "/"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC_002_6_sair_com_o_identity_fora_apaga_a_sessao_e_registra_aviso(bool lento)
    {
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        (Ponte.Fora, Ponte.Lenta) = (_ => true, lento);

        var saida = await navegador.SairAsync();
        Assert.Equal((302, "/entrar"), (saida.Status, saida.Destino));
        Assert.DoesNotContain(Navegador.Sessao, navegador.Cookies.Keys);
        Assert.Empty(SessoesNoRedis());
        Assert.Contains(Logs.Linhas, l => l.StartsWith("Warning") && l.Contains(UserId.ToString()));
    }

    [Fact]
    public async Task Sair_so_aceita_post_com_o_formulario_da_pagina()
    {
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        Assert.Equal(405, (await navegador.GetAsync("/sair")).Status);
        Assert.Equal(400, (await navegador.PostAsync("/sair", [])).Status);
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
    }

    // ---- portal ----

    [Fact]
    public async Task AC_003_1_portal_lista_so_os_projetos_ativos_liberados()
    {
        await CriarProjetoAsync("planner", "Planner <da casa>", Planner + "/hoje", "📅");
        await CriarProjetoAsync("sem-icone", "grafana", "https://grafana.exemplo.test");
        await CriarProjetoAsync("suspenso", "Suspenso", "https://suspenso.exemplo.test", ativo: false);
        await CriarProjetoAsync("fechado", "Fechado", "https://fechado.exemplo.test", liberado: false);

        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        var html = WebUtility.HtmlDecode((await navegador.GetAsync("/")).Html);
        Assert.Contains("Planner <da casa>", html);
        Assert.Contains("📅", html);
        Assert.Contains($"href=\"{Planner}/hoje\"", html);
        Assert.Contains("grafana.exemplo.test", html);
        Assert.DoesNotContain("uspenso", html);
        Assert.DoesNotContain("echado", html);
        Assert.DoesNotContain("Nenhum projeto liberado", html);
    }

    [Fact]
    public async Task Nome_do_portal_aparece_no_topo_e_no_titulo_de_cada_tela()
    {
        var navegador = Abrir();
        var telas = new[] { await navegador.GetAsync("/entrar"), await navegador.GetAsync("/nao-existe") }.ToList();
        await navegador.EntrarAsync(Email, Senha);
        telas.AddRange([await navegador.GetAsync("/"), await navegador.GetAsync("/conta")]);

        Assert.Equal(["Entrar", "Página não encontrada", "Seus projetos", "Minha conta"],
            telas.Select(t => WebUtility.HtmlDecode(t.Html.Split("<title>")[1].Split("</title>")[0]).Replace(" · Portal Allvz", "")));
        Assert.All(telas, t => Assert.Contains(" · Portal Allvz</title>", WebUtility.HtmlDecode(t.Html)));
        Assert.Contains("<p>Portal Allvz</p>", telas[0].Html);
        Assert.All(telas[2..], t => Assert.Matches("<a href=\"/\"[^>]*>Portal Allvz</a>", t.Html));
    }

    [Fact]
    public async Task Portal_vazio_do_administrador_nao_manda_pedir_acesso_a_ele_mesmo()
    {
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        Assert.Contains("Peça acesso a quem administra", (await navegador.GetAsync("/")).Html);

        await using (var db = Fixture.CreateDbContext())
        {
            db.UserAccounts.Single(u => u.Id == UserId).PlatformRole = PlatformRole.PLATFORM_ADMIN;
            await db.SaveChangesAsync();
        }

        Relogio.Advance(TimeSpan.FromMinutes(1));
        var portal = await navegador.GetAsync("/");
        Assert.Equal(200, portal.Status);
        Assert.Contains("Nenhum projeto ativo ainda.", portal.Html);
        Assert.DoesNotContain("Peça acesso", portal.Html);
    }

    [Fact]
    public async Task Papel_e_projetos_da_sessao_vem_do_EP_51_e_o_administrador_ve_todos_os_ativos()
    {
        await CriarProjetoAsync("fechado", "Fechado", "https://fechado.exemplo.test", liberado: false);
        // Administrador só entra com segundo fator: para ir direto ao papel, a pessoa é promovida entre o login e o EP-51.
        Ponte.Fora = rota =>
        {
            if (rota.EndsWith("/me/projects"))
            {
                using var db = Fixture.CreateDbContext();
                db.UserAccounts.Single(u => u.Id == UserId).PlatformRole = PlatformRole.PLATFORM_ADMIN;
                db.SaveChanges();
            }

            return false;
        };

        var navegador = Abrir();
        await navegador.EntrarAsync(Email, Senha);
        Assert.Contains("Fechado", (await navegador.GetAsync("/")).Html);
        var sessao = await new GatewaySessions(Redis, Relogio).GetAsync(navegador.Cookies[Navegador.Sessao], default);
        Assert.True(sessao!.IsAdmin);
        Assert.Equal(UserId, sessao.UserId);
        Assert.Equal("ADMIN", Assert.Single(sessao.Projects).Role);
        Assert.Equal(Relogio.GetUtcNow(), sessao.CheckedAt);
        Assert.Equal(Relogio.GetUtcNow().AddMinutes(15), sessao.AccessExpiresAt);
    }

    [Fact]
    public async Task Projeto_com_endereco_invalido_fica_fora_da_lista_sem_derrubar_os_outros()
    {
        string[] invalidos = ["\"/marca-relativa\"", "\"http://marca.exemplo.test\"", "\"javascript:alert('marca')\"", "\"https://\"", "\"\"", "null",
            // Fora do domínio do cookie: gravados pela API, que não conhece esse domínio.
            "\"https://marca.test\"", "\"https://planner.exemplo.test.marca.test\"", "\"https://planner.exemplo.test@marca.test\"", "\"https://marcaexemplo.test\""];
        var projetos = invalidos.Select((url, i) => $$"""{"slug":"ruim-{{i}}","name":"Ruim","url":{{url}},"icon":"","role":"USER"}""")
            .Append($$"""{"slug":"planner","name":"Planner","url":"{{Planner}}","icon":"","role":"USER"}""");
        var corpo = $$"""{"user":{"id":"{{UserId}}","email":"{{Email}}","name":"Pessoa Teste","platform_role":"NONE"},"projects":[{{string.Join(',', projetos)}}]}""";
        Ponte.Corpo = rota => rota.EndsWith("/me/projects") ? new StringContent(corpo) : null;

        var navegador = Abrir();
        var login = await navegador.EntrarAsync(Email, Senha, Destino);
        Assert.Equal((302, Destino), (login.Status, login.Destino));
        var portal = await navegador.GetAsync("/");
        Assert.Equal(200, portal.Status);
        Assert.Contains("Planner", portal.Html);
        Assert.DoesNotContain("Ruim", portal.Html);
        for (var i = 0; i < invalidos.Length; i++)
            Assert.Contains(Logs.Linhas, l => l.StartsWith("Warning") && l.Contains($"ruim-{i}"));
        Assert.DoesNotContain(Logs.Linhas, l => l.Contains("marca"));
    }

    [Fact]
    public async Task Sem_sessao_o_portal_leva_ao_login() => Assert.Equal((302, "/entrar"), await StatusEDestinoAsync(Abrir(), "/"));

    // ---- proteções ----

    [Theory]
    [InlineData("https://planner.exemplo.test")]
    [InlineData("http://portal.exemplo.test")]
    [InlineData("https://portal.exemplo.test.mal.example")]
    [InlineData("null")]
    [InlineData(null)]
    public async Task Post_de_outro_subdominio_e_recusado(string? origin)
    {
        var navegador = Abrir();
        var campos = Navegador.Campos(await navegador.GetAsync("/entrar"), Email, Senha);
        Assert.Equal(403, (await navegador.PostAsync("/entrar", campos, origin)).Status);
        Assert.Empty(Ponte.Pedidos);

        await navegador.PostAsync("/entrar", campos);
        var token = Navegador.LerToken(await navegador.GetAsync("/"));
        Assert.Equal(403, (await navegador.PostAsync("/sair", new() { [Navegador.Token] = token }, origin)).Status);
        Assert.Equal(200, (await navegador.GetAsync("/")).Status);
    }

    [Fact]
    public async Task Paginas_levam_os_cabecalhos_de_protecao()
    {
        var navegador = Abrir();
        var telas = new List<Pagina>
        {
            await navegador.GetAsync("/entrar"),
            await navegador.GetAsync("/nao-existe"),
            await navegador.PostAsync("/entrar", [], "null"),
            await navegador.EntrarAsync(Email, SenhaErrada),
            await navegador.EntrarAsync(Email, Senha),
            await navegador.GetAsync("/")
        };
        Assert.Equal([200, 404, 403, 401, 302, 200], telas.Select(t => t.Status));
        foreach (var tela in telas)
        {
            Assert.Equal("default-src 'none'; style-src 'self'; img-src 'self'; form-action 'self' https://exemplo.test https://*.exemplo.test; " +
                "frame-ancestors 'none'; base-uri 'none'", tela.Cabecalho("Content-Security-Policy"));
            Assert.Equal("same-origin", tela.Cabecalho("Referrer-Policy"));
            Assert.Equal("nosniff", tela.Cabecalho("X-Content-Type-Options"));
            Assert.Contains("no-store", tela.Cabecalho("Cache-Control"));
            Assert.DoesNotContain("<script", tela.Html);
            Assert.DoesNotContain("style=", tela.Html);
        }

        // O cookie do formulário é só deste endereço: outro subdomínio não consegue plantá-lo.
        var cookie = Assert.Single(telas[0].Resposta.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Host-", cookie);
        Assert.Contains("secure", cookie);
    }

    [Fact]
    public async Task Corpo_grande_demais_e_recusado_sem_detalhes()
    {
        var navegador = Abrir();
        var campos = Navegador.Campos(await navegador.GetAsync("/entrar"), Email, new string('a', 100_000));
        var tela = await navegador.PostAsync("/entrar", campos);
        Assert.Equal(413, tela.Status);
        Assert.DoesNotContain("Exception", tela.Html);
        Assert.Empty(Ponte.Pedidos);
    }

    [Fact]
    public async Task Log_nao_leva_email_senha_token_cookie_nem_voltar()
    {
        await CriarProjetoAsync("planner", "Planner", Planner);
        const string marca = "marca-do-voltar";
        var navegador = Abrir();
        await navegador.EntrarAsync(Email, SenhaErrada, Planner + "/" + marca);
        await navegador.EntrarAsync(Email, Senha, Planner + "/" + marca);
        await navegador.GetAsync("/entrar?voltar=" + Uri.EscapeDataString(Planner + "/" + marca));
        var sessao = JsonDocument.Parse((await Redis.GetDatabase().StringGetAsync(SessoesNoRedis()[0])).ToString()).RootElement;
        var segredos = new List<string>
        {
            Email, WebUtility.UrlEncode(Email), Senha, SenhaErrada, marca, sessao.GetProperty("AccessToken").GetString()!, sessao.GetProperty("RefreshToken").GetString()!
        };
        segredos.AddRange(navegador.Cookies.Values);
        segredos.Add(Navegador.LerToken(await navegador.GetAsync("/")));
        await navegador.PostAsync("/entrar?voltar=" + marca, new() { ["Email"] = Email, ["Senha"] = Senha, [Navegador.Token] = "lixo" });
        await navegador.PostAsync("/entrar?voltar=" + marca, [], "null");
        Ponte.Fora = rota => !rota.EndsWith("/login");
        await Abrir().EntrarAsync(Email, Senha, marca);
        await navegador.SairAsync();
        Ponte.Fora = _ => true;
        await Abrir().EntrarAsync(Email, Senha, marca);

        Assert.Contains(Logs.Linhas, l => l.StartsWith("Warning"));
        foreach (var segredo in segredos)
            Assert.DoesNotContain(Logs.Linhas, l => l.Contains(segredo, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Redis_fora_da_503_sem_detalhes_e_nao_deixa_sessao_aberta_no_identity()
    {
        await using var redis = new RedisBuilder("redis:7.4.6").Build();
        await redis.StartAsync();
        await using var gateway = SubirGateway(redis.GetConnectionString() + ",asyncTimeout=500,syncTimeout=500");
        var logado = Abrir(gateway: gateway);
        Assert.Equal(302, (await logado.EntrarAsync(Email, Senha)).Status);
        var novo = Abrir(gateway: gateway);
        var formulario = Navegador.Campos(await novo.GetAsync("/entrar"), Email, Senha);
        Assert.Equal(200, (await logado.GetAsync("/health")).Status);

        await redis.StopAsync();

        var telas = new[] { await logado.GetAsync("/"), await novo.PostAsync("/entrar", formulario) };
        foreach (var tela in telas)
        {
            Assert.Equal(503, tela.Status);
            Assert.Contains("fora do ar", tela.Html);
            Assert.DoesNotContain("Redis", tela.Html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Exception", tela.Html);
        }

        Assert.DoesNotContain(Navegador.Sessao, novo.Cookies.Keys);
        Assert.Equal(1, await SessoesNoIdentityAsync()); // só a de quem já tinha entrado
        Assert.Equal(503, (await logado.GetAsync("/health")).Status);
    }

    [Fact]
    public async Task Redis_fora_desde_a_subida_da_503_e_nao_derruba_o_gateway()
    {
        await using var gateway = SubirGateway("127.0.0.1:1,connectTimeout=500,asyncTimeout=500,syncTimeout=500");
        var navegador = Abrir(gateway: gateway);
        foreach (var rota in new[] { "/health", "/entrar" })
        {
            var tela = await navegador.GetAsync(rota);
            Assert.Equal(503, tela.Status);
            Assert.DoesNotContain("Exception", tela.Html);
        }
    }
}
