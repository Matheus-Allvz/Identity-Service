using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>
/// O gateway atende em HTTP por uma porta local, como atrás do Caddy, e fala com o Identity de verdade, em processo, com
/// Postgres e Redis em contêiner.
/// </summary>
public abstract class GatewayTests(TestcontainersFixture fixture) : IAsyncLifetime
{
    protected const string Publico = "https://portal.exemplo.test";
    protected const string Email = "pessoa@example.test";
    protected const string Senha = "PasswordSegura123!";
    protected const string SenhaErrada = "SenhaErrada123!";
    protected const string Planner = "https://planner.exemplo.test";
    protected static readonly string Hash = new PasswordHasher().HashPassword(Senha);

    protected TestTimeProvider Relogio { get; } = new();
    protected Registro Logs { get; } = new();
    protected PonteDoIdentity Ponte { get; } = new();
    protected Desistencias Desistencias { get; } = new();
    protected Pausa Pausa { get; } = new();
    protected Correio Correio { get; } = new();
    protected Guid UserId { get; } = Guid.NewGuid();
    protected TestcontainersFixture Fixture => fixture;
    protected ConnectionMultiplexer Redis { get; private set; } = null!;
    protected WebApplicationFactory<Program> Gateway { get; private set; } = null!;
    protected WebApplicationFactory<global::Program> Identity { get; private set; } = null!;

    public virtual async Task InitializeAsync()
    {
        await fixture.CleanDatabaseAsync();
        Redis = await ConnectionMultiplexer.ConnectAsync(fixture.GetRedisConnectionString() + ",allowAdmin=true,syncTimeout=60000,asyncTimeout=60000");
        await Redis.GetServers()[0].FlushDatabaseAsync();

        Identity = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.UseSetting(PasswordResetSettings.EnabledVariable, "true");
            builder.UseSetting(PasswordResetSettings.ApiKeyVariable, "re_teste_" + Guid.NewGuid().ToString("N"));
            builder.UseSetting(PasswordResetSettings.EmailFromVariable, "Remetente Teste <nao-responda@example.test>");
            builder.UseSetting(PasswordResetSettings.PortalUrlVariable, "https://portal.exemplo.test");
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<IPasswordResetMailer>(Correio);
                s.AddSingleton<ISigningKey>(new TestSigningKey());
                s.AddSingleton<TimeProvider>(Relogio);
            });
        });
        Ponte.InnerHandler = Identity.Server.CreateHandler();
        Gateway = SubirGateway();
        await CriarContaAsync(UserId, Email);
    }

    public virtual async Task DisposeAsync()
    {
        await Gateway.DisposeAsync();
        await Identity.DisposeAsync();
        await Redis.DisposeAsync();
    }

    protected WebApplicationFactory<Program> SubirGateway(string? redis = null, string trustedProxy = "127.0.0.1/32", IPAddress? escuta = null)
    {
        var gateway = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("IDENTITY_URL", "http://identity.interno");
            builder.UseSetting("REDIS_CONNECTION_STRING", redis ?? fixture.GetRedisConnectionString());
            builder.UseSetting("PUBLIC_URL", Publico);
            builder.UseSetting("COOKIE_DOMAIN", "exemplo.test");
            builder.UseSetting("TRUSTED_PROXY", trustedProxy);
            // O pior caso para o que não pode ir ao log.
            builder.UseSetting("Logging:LogLevel:Default", "Trace");
            builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Trace");
            builder.ConfigureLogging(l => l.ClearProviders().AddProvider(Logs));
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<TimeProvider>(Relogio);
                s.AddSingleton<IStartupFilter>(Desistencias);
                s.AddSingleton<IGatewaySessions>(p => new SessoesComPausa(ActivatorUtilities.CreateInstance<GatewaySessions>(p), Pausa));
                s.AddHttpClient(nameof(IIdentityClient)).ConfigurePrimaryHttpMessageHandler(() => Ponte);
                s.AddTransient<IIdentityClient>(p => ActivatorUtilities.CreateInstance<IdentityClient>(p,
                    new ClienteSemPressa(p.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IIdentityClient)), Ponte)));
                if (redis == null)
                {
                    // O prazo de 1 s do gateway só vale nos testes que trazem o próprio Redis.
                    s.AddSingleton<IConnectionMultiplexer>(Redis);
                    s.AddDataProtection().PersistKeysToStackExchangeRedis(Redis, "gw:dataprotection");
                }
            });
        });
        gateway.UseKestrel(o => o.Listen(escuta ?? IPAddress.Loopback, 0));
        gateway.StartServer();
        return gateway;
    }

    protected Navegador Abrir(string ip = "198.51.100.20", WebApplicationFactory<Program>? gateway = null) =>
        new(Cliente(gateway ?? Gateway), ip);

    protected static HttpClient Cliente(WebApplicationFactory<Program> gateway) =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            RequestHeaderEncodingSelector = (_, _) => System.Text.Encoding.UTF8 // o navegador manda os bytes que o cookie tiver
        })
        {
            BaseAddress = new Uri(gateway.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().Replace("[::]", "127.0.0.1"))
        };

    protected async Task CriarContaAsync(Guid id, string email, Action<UserAccount>? ajuste = null)
    {
        var now = Relogio.GetUtcNow();
        var conta = new UserAccount { Id = id, Email = email, PasswordHash = Hash, Name = "Pessoa Teste", CreatedAt = now, UpdatedAt = now };
        ajuste?.Invoke(conta);
        await using var db = fixture.CreateDbContext();
        db.UserAccounts.Add(conta);
        await db.SaveChangesAsync();
    }

    protected async Task CriarProjetoAsync(string slug, string nome, string url, string icone = "", bool liberado = true, bool ativo = true)
    {
        var now = Relogio.GetUtcNow();
        var projeto = new Project
        {
            Id = Guid.NewGuid(), Slug = slug, Name = nome, Url = url, Icon = icone, CreatedAt = now, UpdatedAt = now,
            Status = ativo ? ProjectStatus.ACTIVE : ProjectStatus.SUSPENDED
        };
        await using var db = fixture.CreateDbContext();
        db.Projects.Add(projeto);
        if (liberado)
            db.ProjectAccesses.Add(new ProjectAccess { UserId = UserId, ProjectId = projeto.Id, Role = ProjectRole.USER, CreatedAt = now, CreatedBy = UserId });
        await db.SaveChangesAsync();
    }

    /// <summary>Sessões abertas no Identity.</summary>
    protected async Task<long> SessoesNoIdentityAsync()
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(DISTINCT family_id) FROM refresh_token WHERE status = 'ACTIVE'", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    protected string[] SessoesNoRedis() =>
        Redis.GetServers()[0].Keys(pattern: "gw:sess:*").Select(k => k.ToString()).ToArray();
}

/// <summary>Uma resposta já lida.</summary>
public sealed record Pagina(int Status, string? Destino, string Html, HttpResponseMessage Resposta)
{
    /// <summary>O HTML com os acentos no lugar dos códigos deles.</summary>
    public string Texto => WebUtility.HtmlDecode(Html);

    public string Cabecalho(string nome) =>
        Resposta.Headers.TryGetValues(nome, out var valores) ? string.Join(", ", valores) : "";
}

/// <summary>
/// O navegador atrás do Caddy: guarda os cookies, manda o <c>Origin</c> nos envios e chega ao gateway com o <c>X-Real-IP</c>.
/// </summary>
public sealed partial class Navegador(HttpClient http, string ip)
{
    public const string Sessao = "__Secure-ma_sessao";
    public const string Token = "__RequestVerificationToken";

    public Dictionary<string, string> Cookies { get; init; } = [];
    private readonly Dictionary<string, TimeSpan> _prazos = [];

    /// <summary>O tempo passa também no navegador, que apaga o cookie vencido.</summary>
    public void Envelhecer(TimeSpan tempo)
    {
        foreach (var nome in _prazos.Keys.ToList())
        {
            if ((_prazos[nome] -= tempo) <= TimeSpan.Zero && _prazos.Remove(nome))
                Cookies.Remove(nome);
        }
    }

    [GeneratedRegex("max-age=(\\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex PrazoRegex();

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenRegex();

    /// <summary>O mesmo navegador diante de um gateway que reiniciou, ou visto de outro IP.</summary>
    public Navegador Trocar(HttpClient? outro = null, string? outroIp = null) => new(outro ?? http, outroIp ?? ip) { Cookies = Cookies };

    public Task<Pagina> GetAsync(string url, params (string Nome, string Valor)[] cabecalhos) =>
        EnviarAsync(new HttpRequestMessage(HttpMethod.Get, url), cabecalhos);

    public Task<Pagina> PostAsync(string url, Dictionary<string, string> campos, string? origin = "https://portal.exemplo.test",
        params (string Nome, string Valor)[] cabecalhos)
    {
        var pedido = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(campos) };
        if (origin != null)
            pedido.Headers.Add("Origin", origin);
        return EnviarAsync(pedido, cabecalhos);
    }

    /// <summary>Abre a tela de login e envia o formulário dela.</summary>
    public async Task<Pagina> EntrarAsync(string email, string senha, string? voltar = null, params (string Nome, string Valor)[] cabecalhos)
    {
        var url = voltar == null ? "/entrar" : $"/entrar?voltar={Uri.EscapeDataString(voltar)}";
        var tela = await GetAsync(url, cabecalhos);
        Assert.Equal(200, tela.Status);
        return await PostAsync(url, Campos(tela, email, senha), cabecalhos: cabecalhos);
    }

    /// <summary>Envia um formulário da tela para o endereço dela, com estes campos.</summary>
    public Task<Pagina> PreencherAsync(string url, Pagina tela, params (string Nome, string Valor)[] campos) =>
        PostAsync(url, campos.Append((Nome: Token, Valor: LerToken(tela))).ToDictionary(c => c.Nome, c => c.Valor));

    public static Dictionary<string, string> Campos(Pagina tela, string email, string senha) =>
        new() { ["Email"] = email, ["Senha"] = senha, [Token] = LerToken(tela) };

    public static string LerToken(Pagina tela)
    {
        var token = TokenRegex().Match(tela.Html);
        Assert.True(token.Success, "a tela não tem formulário");
        return token.Groups[1].Value;
    }

    public async Task<Pagina> SairAsync() =>
        await PostAsync("/sair", new() { [Token] = LerToken(await GetAsync("/")) });

    public async Task<Pagina> EnviarAsync(HttpRequestMessage pedido, (string Nome, string Valor)[] cabecalhos, CancellationToken ct = default)
    {
        if (ip != "")
            pedido.Headers.TryAddWithoutValidation("X-Real-IP", ip);
        foreach (var (nome, valor) in cabecalhos)
            pedido.Headers.TryAddWithoutValidation(nome, valor);
        if (Cookies.Count > 0)
            pedido.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}")));

        var resposta = await http.SendAsync(pedido, ct);
        if (resposta.Headers.TryGetValues("Set-Cookie", out var novos))
        {
            foreach (var novo in novos)
            {
                var par = novo.Split(';')[0].Split('=', 2);
                _prazos.Remove(par[0]);
                if (PrazoRegex().Match(novo) is { Success: true } prazo)
                    _prazos[par[0]] = TimeSpan.FromSeconds(int.Parse(prazo.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
                if (novo.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))
                    Cookies.Remove(par[0]);
                else
                    Cookies[par[0]] = par[1];
            }
        }

        return new Pagina((int)resposta.StatusCode, resposta.Headers.Location?.OriginalString, await resposta.Content.ReadAsStringAsync(), resposta);
    }
}

/// <summary>O caminho entre o gateway e o Identity: anota os pedidos e, se o teste mandar, responde ou falha no lugar dele.</summary>
public sealed class PonteDoIdentity : DelegatingHandler
{
    public ConcurrentQueue<(string Rota, string[] ForwardedFor)> Pedidos { get; } = new();

    /// <summary>Cada endereço pedido, com a parte depois do <c>?</c>.</summary>
    public ConcurrentQueue<string> Enderecos { get; } = new();

    /// <summary>Rota que não responde: cai na hora ou, com <see cref="Lenta"/>, só quando o gateway desiste.</summary>
    public Func<string, bool> Fora { get; set; } = _ => false;
    public bool Lenta { get; set; }

    /// <summary>
    /// Os prazos do gateway, e a desistência de quem fecha a página, valem. Sem isto, só com <see cref="Lenta"/>: uma máquina
    /// ocupada passa dos 2 s do EP-51 e derruba teste que não é de prazo.
    /// </summary>
    public bool PrazoReal { get; set; }

    /// <summary>Resposta dada no lugar da do Identity; nulo, segue para ele.</summary>
    public Func<string, HttpContent?> Corpo { get; set; } = _ => null;

    /// <summary>O mesmo, com o status à escolha do teste.</summary>
    public Func<string, HttpResponseMessage?> Resposta { get; set; } = _ => null;

    /// <summary>O que o Identity respondeu, por rota.</summary>
    public ConcurrentQueue<(string Rota, string Corpo)> Respostas { get; } = new();

    /// <summary>O identificador com que o Identity tratou cada pedido.</summary>
    public ConcurrentQueue<string> Correlacoes { get; } = new();

    /// <summary>Roda com a resposta do Identity já pronta e ainda não entregue ao gateway.</summary>
    public Func<string, Task> Depois { get; set; } = _ => Task.CompletedTask;

    public int Chamadas(string rota) => Pedidos.Count(p => p.Rota.EndsWith(rota));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var rota = request.RequestUri!.AbsolutePath;
        Pedidos.Enqueue((rota, request.Headers.TryGetValues("X-Forwarded-For", out var ips) ? ips.ToArray() : []));
        Enderecos.Enqueue(request.RequestUri.PathAndQuery);
        if (Corpo(rota) is { } corpo)
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = corpo };
        if (Resposta(rota) is { } resposta)
            return resposta;
        if (!Fora(rota))
        {
            var real = await base.SendAsync(request, cancellationToken);
            await real.Content.LoadIntoBufferAsync(cancellationToken);
            Correlacoes.Enqueue(real.Headers.GetValues("X-Correlation-Id").Single());
            Respostas.Enqueue((rota, await real.Content.ReadAsStringAsync(cancellationToken)));
            await Depois(rota);
            cancellationToken.ThrowIfCancellationRequested(); // quem desistiu não recebe
            return real;
        }

        if (Lenta)
            await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
        throw new HttpRequestException("Connection refused");
    }
}

/// <summary>Espera a resposta da ponte sem o prazo do gateway, salvo se o teste o mede. O corpo volta já lido.</summary>
public sealed class ClienteSemPressa(HttpClient real, PonteDoIdentity ponte) : HttpClient
{
    public override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        real.SendAsync(request, ponte.Lenta || ponte.PrazoReal ? cancellationToken : CancellationToken.None);
}

/// <summary>Os e-mails que o Identity mandaria: endereço e código. Nada sai do processo.</summary>
public sealed partial class Correio : IPasswordResetMailer
{
    public ConcurrentQueue<(string Email, string Codigo)> Enviados { get; } = new();

    [GeneratedRegex("[0-9A-Z]{4}-[0-9A-Z]{4}")]
    private static partial Regex CodigoRegex();

    public Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default)
    {
        Enviados.Enqueue((email, code));
        return Task.FromResult(true);
    }

    public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public Task<bool> SendMessageAsync(
        MailMessageKind kind, string email, PasswordResetEmailContent content, CancellationToken cancellationToken = default) =>
        SendCodeAsync(email, CodigoRegex().Match(content.Text).Value, cancellationToken);

    /// <summary>O último código mandado ao endereço. O envio é em segundo plano.</summary>
    public async Task<string> CodigoAsync(string email)
    {
        for (var i = 0; i < 500; i++)
        {
            if (Enviados.LastOrDefault(e => e.Email == email).Codigo is { } codigo)
                return codigo;
            await Task.Delay(20);
        }

        Assert.Fail("o e-mail não foi enviado");
        return "";
    }
}

/// <summary>O que o teste faz esperar entre a leitura da sessão no Redis e o uso dela.</summary>
public sealed class Pausa
{
    public Func<Task> DepoisDeLer { get; set; } = () => Task.CompletedTask;
    public Action AntesDeCriar { get; set; } = () => { };
}

public sealed class SessoesComPausa(IGatewaySessions reais, Pausa pausa) : IGatewaySessions
{
    public async Task<GatewaySession?> GetAsync(string cookie, CancellationToken ct)
    {
        var sessao = await reais.GetAsync(cookie, ct);
        await pausa.DepoisDeLer();
        return sessao;
    }

    public Task<string> CreateAsync(GatewaySession s, CancellationToken ct)
    {
        pausa.AntesDeCriar();
        return reais.CreateAsync(s, ct);
    }

    public Task<bool> SaveAsync(string cookie, GatewaySession s, CancellationToken ct) => reais.SaveAsync(cookie, s, ct);
    public Task DeleteAsync(string cookie, CancellationToken ct) => reais.DeleteAsync(cookie, ct);
}

/// <summary>Conta os pedidos cujo cliente fechou a conexão, quando o gateway percebe.</summary>
public sealed class Desistencias : IStartupFilter
{
    private int _total;
    private int _recebidos;
    public int Total => Volatile.Read(ref _total);

    /// <summary>Todos os pedidos que chegaram ao gateway.</summary>
    public int Recebidos => Volatile.Read(ref _recebidos);

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, seguinte) =>
        {
            Interlocked.Increment(ref _recebidos);
            context.RequestAborted.Register(() => Interlocked.Increment(ref _total));
            return seguinte(context);
        });
        next(app);
    };
}

/// <summary>Tudo o que o gateway registra, em qualquer nível.</summary>
public sealed class Registro : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Linhas { get; } = new();
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        Linhas.Enqueue($"escopo: {state}");
        return null;
    }

    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Linhas.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
}
