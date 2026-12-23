using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// NEW-13 (ADR-18 §2.6 passo 8 e §2.10, T-010): aviso de "senha alterada" depois da redefinição. A aplicação usa o
/// cliente real do Resend com o manipulador HTTP primário trocado por um falso: nenhuma chamada sai para a rede.
/// </summary>
[Trait("Fase", "NEW13")]
[Collection("SharedContainers")]
public class PasswordResetAvisoTests
{
    private const string Rota = "/api/v1/auth/password-reset/confirm";
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public PasswordResetAvisoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    // ---- dublês ----

    private sealed class FakeHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Bodies { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Throw { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (Throw)
            {
                throw new HttpRequestException("falha simulada da rede");
            }

            return new HttpResponseMessage(Status) { Content = new StringContent("{}") };
        }
    }

    private sealed class FakeMetrics : IPasswordResetMetrics
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public void Request(PasswordResetRequestResult result) => Calls.Enqueue($"requests:{result}");
        public void Email(PasswordResetEmailKind kind, PasswordResetEmailResult result) => Calls.Enqueue($"emails:{kind}:{result}");
        public void Confirm(PasswordResetConfirmResult result) => Calls.Enqueue($"confirms:{result}");
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Entries);
        public void Dispose() { }
        public string All => string.Join('\n', Entries.Select(e => e.Text));

        private sealed class CaptureLogger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
        }
    }

    private sealed record Ambiente(WebApplicationFactory<Program> Factory, HttpClient Client, FakeHandler Handler, FakeMetrics Metrics, CaptureProvider Logs) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    private Ambiente Criar()
    {
        var handler = new FakeHandler();
        var metrics = new FakeMetrics();
        var logs = new CaptureProvider();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting(PasswordResetSettings.EnabledVariable, "true");
            builder.UseSetting(PasswordResetSettings.PortalUrlVariable, "https://portal.example.test");
            builder.UseSetting(PasswordResetSettings.ApiKeyVariable, "re_teste_" + Guid.NewGuid().ToString("N"));
            builder.UseSetting(PasswordResetSettings.EmailFromVariable, $"Remetente Teste <nao-responda@{Guid.NewGuid():N}.example.test>");
            builder.UseSetting(PasswordResetSettings.LimitConfirmPerIpVariable, "1000");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ISigningKey>(_signingKey);
                services.AddSingleton<IPasswordResetMetrics>(metrics);
                services.AddHttpClient(ResendPasswordResetMailer.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            });
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        });
        return new Ambiente(factory, factory.CreateClient(), handler, metrics, logs);
    }

    // ---- dados ----

    private sealed record Conta(Guid Id, string Email, string Password, string Name);

    private static string NewPassword() => "Nova#Senha-" + Guid.NewGuid().ToString("N")[..12];

    private async Task<Conta> SeedUserAsync()
    {
        var id = Guid.NewGuid();
        var email = $"pessoa.{Guid.NewGuid():N}@example.test";
        var password = "Senha#Teste-" + Guid.NewGuid().ToString("N");
        var name = "Conta " + Guid.NewGuid().ToString("N")[..8];
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, created_at, updated_at) " +
            "VALUES (@id, @e, @h, @n, 'ACTIVE', 'NONE', 0, false, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(password));
        cmd.Parameters.AddWithValue("n", name);
        await cmd.ExecuteNonQueryAsync();
        return new Conta(id, email, password, name);
    }

    /// <summary>Planta um código como o trabalhador do EP-24 faria. Devolve <c>XXXX-XXXX</c>.</summary>
    private async Task<string> PlantCodeAsync(Conta conta)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT password_hash FROM user_account WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", conta.Id);
        var hash = (string)(await cmd.ExecuteScalarAsync())!;

        var code = PasswordResetCode.Generate();
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        await new RedisPasswordResetCodeStore(redis).StoreAsync(
            conta.Id, new PasswordResetCodes(new PasswordHasher()).Protect(code, hash), TimeSpan.FromMinutes(30));
        return PasswordResetCode.Format(code);
    }

    private static Task<HttpResponseMessage> Confirmar(HttpClient client, string email, string code, string newPassword)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Rota)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { email, code, new_password = newPassword }), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Forwarded-For", $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}");
        return client.SendAsync(request);
    }

    private static async Task Esperar(Func<bool> condicao, int ms = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (!condicao())
        {
            if (sw.ElapsedMilliseconds > ms)
            {
                Assert.Fail("condição não atingida a tempo");
            }

            await Task.Delay(50);
        }
    }

    // ---- testes ----

    [Fact(Timeout = 120000)]
    public async Task AC_011_1_RedefinicaoConcluida_AvisoParaOEmailDaContaSemNomeNemSenha()
    {
        await using var amb = Criar();
        Assert.IsType<ChannelPasswordChangedNotifier>(amb.Factory.Services.GetRequiredService<IPasswordChangedNotifier>());
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var nova = NewPassword();

        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, nova)).StatusCode);
        await Esperar(() => amb.Metrics.Calls.Contains("emails:Changed:Ok"));

        var body = Assert.Single(amb.Handler.Bodies);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal([conta.Email], root.GetProperty("to").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal("Sua senha do Portal Allvz foi alterada", root.GetProperty("subject").GetString());
        foreach (var part in new[] { root.GetProperty("subject").GetString()!, root.GetProperty("html").GetString()!, root.GetProperty("text").GetString()! })
        {
            Assert.DoesNotContain(conta.Name, part);
            Assert.DoesNotContain(nova, part);
            Assert.DoesNotContain(conta.Password, part);
            Assert.DoesNotContain(code, part);
            Assert.DoesNotContain(conta.Email, part);
            Assert.DoesNotContain("http", part, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("foi redefinida em", root.GetProperty("text").GetString());
        Assert.Contains("(horário de Brasília)", root.GetProperty("text").GetString());
        Assert.Contains("procure o administrador", root.GetProperty("text").GetString());
    }

    [Theory(Timeout = 120000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC_011_2_FalhaNoEnvioDoAviso_204MantidoELogSemOEmailCompleto(bool redeFora)
    {
        await using var amb = Criar();
        amb.Handler.Status = HttpStatusCode.InternalServerError;
        amb.Handler.Throw = redeFora;
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var nova = NewPassword();

        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, nova)).StatusCode);
        await Esperar(() => amb.Metrics.Calls.Contains("emails:Changed:Falha"));

        // Uma chamada só, sem reenvio; a senha nova vale.
        Assert.Single(amb.Handler.Bodies);
        Assert.True(new PasswordHasher().VerifyPassword(nova, await HashAsync(conta)));
        Assert.Contains(EmailMask.Mask(conta.Email), amb.Logs.All);
        Assert.DoesNotContain(conta.Email, amb.Logs.All);
        Assert.DoesNotContain(conta.Email.Split('@')[0], amb.Logs.All);
        Assert.DoesNotContain("falha simulada da rede", amb.Logs.All);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_1_RedefinicaoFalha_NenhumAviso()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        await PlantCodeAsync(conta);
        var errado = PasswordResetCode.Format(PasswordResetCode.Generate());

        Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, errado, NewPassword())).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Confirmar(amb.Client, conta.Email, errado, "fraca")).StatusCode);

        await Task.Delay(500);
        Assert.Empty(amb.Handler.Bodies);
        Assert.DoesNotContain(amb.Metrics.Calls, c => c.StartsWith("emails:Changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC_011_2_FilaCheia_DescartaSemLancarEAvisoNaoEsperaOEnvio()
    {
        var metrics = new FakeMetrics();
        var capture = new CaptureProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(capture));
        var notifier = new ChannelPasswordChangedNotifier(metrics, loggerFactory.CreateLogger<ChannelPasswordChangedNotifier>());
        var email = $"pessoa.{Guid.NewGuid():N}@example.test";

        // Sem trabalhador consumindo: os 100 primeiros entram na hora; o seguinte é descartado sem exceção.
        var sw = Stopwatch.StartNew();
        for (var i = 0; i <= ChannelPasswordChangedNotifier.Capacity; i++)
        {
            notifier.NotifyPasswordChanged(email, DateTimeOffset.UtcNow);
        }

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(["emails:Changed:Falha"], metrics.Calls);
        Assert.Contains(EmailMask.Mask(email), capture.All);
        Assert.DoesNotContain(email, capture.All);

        // O trabalhador conta o envio aceito e o recusado, e uma exceção do envio não escapa.
        var mailer = new ThrowingOnceMailer();
        var worker = new PasswordChangedNotifierWorker(notifier, mailer, metrics, NullLogger<PasswordChangedNotifierWorker>.Instance);
        await worker.ProcessAsync(new PasswordChangedWorkItem(email, DateTimeOffset.UtcNow, null));
        await worker.ProcessAsync(new PasswordChangedWorkItem(email, DateTimeOffset.UtcNow, null));
        Assert.Equal(["emails:Changed:Falha", "emails:Changed:Falha", "emails:Changed:Ok"], metrics.Calls);
    }

    private sealed class ThrowingOnceMailer : IPasswordResetMailer
    {
        private int _calls;

        public Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) == 1 ? throw new InvalidOperationException("falha simulada") : Task.FromResult(true);
    }

    private async Task<string> HashAsync(Conta conta)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT password_hash FROM user_account WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", conta.Id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
