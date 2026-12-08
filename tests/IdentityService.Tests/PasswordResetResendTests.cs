using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M11Esquema;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// NEW-13 (ADR-18 §2.7, T-008): cliente do Resend contra um <see cref="HttpMessageHandler"/> falso. Nenhum teste chama
/// a rede real; a chave, o remetente e os e-mails são gerados no teste.
/// </summary>
[Trait("Fase", "NEW13")]
public class PasswordResetResendTests
{
    private const string Code = "7KQ2-M9XD";

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public ConcurrentQueue<(HttpRequestMessage Request, string Body)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Enqueue((request, body));
            return await respond(request, cancellationToken);
        }

        public static FakeHandler Status(HttpStatusCode status) =>
            new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{\"id\":\"x\"}") }));
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        private static readonly AsyncLocal<ImmutableStack> Scopes = new();
        public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Entries);
        public void Dispose() { }
        public string All => string.Join('\n', Entries.Select(e => e.Text));

        private sealed record ImmutableStack(object State, ImmutableStack? Next);

        private sealed class CaptureLogger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                var previous = Scopes.Value;
                Scopes.Value = new ImmutableStack(state, previous);
                return new Pop(previous);
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var scopes = new List<string>();
                for (var s = Scopes.Value; s != null; s = s.Next)
                {
                    if (s.State is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        scopes.AddRange(pairs.Select(p => $"{p.Key}={p.Value}"));
                    }
                }

                entries.Enqueue((logLevel, formatter(state, exception) + " [" + string.Join(";", scopes) + "]" + (exception is null ? "" : " " + exception)));
            }

            private sealed class Pop(ImmutableStack? previous) : IDisposable
            {
                public void Dispose() => Scopes.Value = previous!;
            }
        }
    }

    private static string NewKey() => "re_teste_" + Guid.NewGuid().ToString("N");
    private static string NewFrom() => $"Remetente Teste <nao-responda@{Guid.NewGuid():N}.example.test>";
    private static string NewEmail() => $"pessoa.{Guid.NewGuid():N}@dominio-{Guid.NewGuid():N}.example.test";

    private static PasswordResetSettings Settings(string? key, string? from) =>
        PasswordResetSettings.Resolve(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PasswordResetSettings.EnabledVariable] = "true",
            [PasswordResetSettings.ApiKeyVariable] = key,
            [PasswordResetSettings.EmailFromVariable] = from
        }).Build());

    /// <summary>A mesma registração da aplicação, trocando só o manipulador primário pelo falso.</summary>
    private static (IPasswordResetMailer Mailer, ServiceProvider Provider) Build(
        PasswordResetSettings settings, FakeHandler handler, CaptureProvider capture, TimeSpan? timeout = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton(settings);
        services.AddM01PasswordResetMail(settings);
        var client = services.AddHttpClient(ResendPasswordResetMailer.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        if (timeout is { } t)
        {
            client.ConfigureHttpClient(c => c.Timeout = t);
        }

        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IPasswordResetMailer>(), provider);
    }

    private static void AssertNoSecrets(string text, string key, string email)
    {
        Assert.DoesNotContain(key, text);
        Assert.DoesNotContain(email, text);
        Assert.DoesNotContain(email.Split('@')[0], text);
        Assert.DoesNotContain(Code, text);
    }

    [Fact]
    public async Task AC_007_1_UmaChamadaComDestinatarioRemetenteEAutorizacao()
    {
        var (key, from, email) = (NewKey(), NewFrom(), NewEmail());
        var handler = FakeHandler.Status(HttpStatusCode.OK);
        var capture = new CaptureProvider();
        var (mailer, provider) = Build(Settings(key, from), handler, capture);
        using var owner = provider;

        Assert.IsType<ResendPasswordResetMailer>(mailer);
        Assert.True(await mailer.SendCodeAsync(email, Code));

        var (request, body) = Assert.Single(handler.Calls);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri("https://api.resend.com/emails"), request.RequestUri);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(key, request.Headers.Authorization?.Parameter);
        Assert.True(Guid.TryParse(Assert.Single(request.Headers.GetValues("Idempotency-Key")), out _));

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal(from, root.GetProperty("from").GetString());
        Assert.Equal([email], root.GetProperty("to").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal("Seu código para redefinir a senha do Portal B2B", root.GetProperty("subject").GetString());
        Assert.Contains(Code, root.GetProperty("html").GetString());
        Assert.Contains(Code, root.GetProperty("text").GetString());
        Assert.Contains("vale por 30 minutos", root.GetProperty("text").GetString());

        // O aviso usa o mesmo cliente, com o modelo de "senha alterada" e outra chave de idempotência.
        Assert.True(await mailer.SendPasswordChangedAsync(email, DateTimeOffset.UtcNow));
        Assert.Equal(2, handler.Calls.Count);
        var changed = handler.Calls.Last();
        Assert.Contains("\"subject\":\"Sua senha do Portal B2B foi alterada\"", changed.Body);
        Assert.NotEqual(request.Headers.GetValues("Idempotency-Key").Single(), changed.Request.Headers.GetValues("Idempotency-Key").Single());

        AssertNoSecrets(capture.All, key, email);
    }

    [Fact]
    public async Task AC_007_4_ChaveNuncaNoLog_ClienteComBaseETempoDoAdr()
    {
        var (key, email) = (NewKey(), NewEmail());
        var capture = new CaptureProvider();
        var (mailer, provider) = Build(Settings(key, NewFrom()), FakeHandler.Status(HttpStatusCode.Unauthorized), capture);
        using var owner = provider;

        Assert.False(await mailer.SendCodeAsync(email, Code));

        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ResendPasswordResetMailer.HttpClientName);
        Assert.Equal(new Uri("https://api.resend.com/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(5), client.Timeout);
        AssertNoSecrets(capture.All, key, email);
        Assert.NotEmpty(capture.Entries);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task AC_007_5_StatusDeErro_FalhouSemExcecaoESemSegundaChamada(HttpStatusCode status)
    {
        var handler = FakeHandler.Status(status);
        var (mailer, provider) = Build(Settings(NewKey(), NewFrom()), handler, new CaptureProvider());
        using var owner = provider;

        Assert.False(await mailer.SendCodeAsync(NewEmail(), Code));
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task AC_007_5_FalhaDeRedeEErroInesperado_FalhouSemExcecao()
    {
        foreach (var handler in new[]
                 {
                     new FakeHandler((_, _) => throw new HttpRequestException("conexão recusada")),
                     new FakeHandler((_, _) => throw new InvalidOperationException("inesperado"))
                 })
        {
            var capture = new CaptureProvider();
            var (mailer, provider) = Build(Settings(NewKey(), NewFrom()), handler, capture);
            using var owner = provider;

            Assert.False(await mailer.SendCodeAsync(NewEmail(), Code));
            Assert.False(await mailer.SendPasswordChangedAsync(NewEmail(), DateTimeOffset.UtcNow));
            Assert.Equal(2, handler.Calls.Count);
            Assert.DoesNotContain("conexão recusada", capture.All);
        }

        // Código fora do formato também não lança (o modelo recusa e o cliente não chama o provedor).
        var noCall = FakeHandler.Status(HttpStatusCode.OK);
        var (m, p) = Build(Settings(NewKey(), NewFrom()), noCall, new CaptureProvider());
        using (p)
        {
            Assert.False(await m.SendCodeAsync(NewEmail(), "invalido"));
            Assert.Empty(noCall.Calls);
        }
    }

    [Fact]
    public async Task AC_007_6_Falha_LogComEmailMascaradoStatusECorrelationId()
    {
        var (key, email) = (NewKey(), NewEmail());
        var capture = new CaptureProvider();
        var (mailer, provider) = Build(Settings(key, NewFrom()), FakeHandler.Status(HttpStatusCode.InternalServerError), capture);
        using var owner = provider;
        var correlationId = Guid.NewGuid().ToString("D");

        // O trabalhador (T-006) abre o escopo com o correlation_id, como o middleware faz na requisição.
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Teste");
        using (logger.BeginScope(new Dictionary<string, object?> { ["correlation_id"] = correlationId }))
        {
            Assert.False(await mailer.SendCodeAsync(email, Code));
        }

        var entry = Assert.Single(capture.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(EmailMask.Mask(email), entry.Text);
        Assert.Contains("p***@d***.test", entry.Text);
        Assert.Contains("status 500", entry.Text);
        Assert.Contains("correlation_id=" + correlationId, entry.Text);
        AssertNoSecrets(capture.All, key, email);
    }

    [Theory]
    [InlineData("joao@dominio.dev", "j***@d***.dev")]
    [InlineData("a@b.c", "a***@b***.c")]
    [InlineData("x.y+z@sub.empresa.com.br", "x***@s***.br")]
    [InlineData("semdominio@localhost", "s***@l***")]
    [InlineData("sem-arroba", "***")]
    [InlineData("@dominio.dev", "***")]
    [InlineData("usuario@", "***")]
    [InlineData("", "***")]
    [InlineData(null, "***")]
    public void AC_007_6_Mascara_NuncaOEmailCompleto(string? email, string expected)
    {
        Assert.Equal(expected, EmailMask.Mask(email));
    }

    [Fact(Timeout = 30000)]
    public async Task AC_007_7_ProvedorDemora_EstouroDoTempoSemReenvio()
    {
        // A aplicação usa 5 s (conferido no AC_007_4_); aqui o tempo é encurtado para o teste não esperar.
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var capture = new CaptureProvider();
        var (mailer, provider) = Build(Settings(NewKey(), NewFrom()), handler, capture, TimeSpan.FromMilliseconds(200));
        using var owner = provider;

        var started = DateTime.UtcNow;
        Assert.False(await mailer.SendCodeAsync(NewEmail(), Code));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Single(handler.Calls);
        Assert.Contains("status tempo", capture.All);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AC_008_2_SemChaveOuRemetente_NaoChamaEAvisaSemValores(bool withKey, bool withFrom)
    {
        var (key, from, email) = (NewKey(), NewFrom(), NewEmail());
        var handler = FakeHandler.Status(HttpStatusCode.OK);
        var capture = new CaptureProvider();
        var (mailer, provider) = Build(Settings(withKey ? key : null, withFrom ? from : null), handler, capture);
        using var owner = provider;

        Assert.False(await mailer.SendCodeAsync(email, Code));
        Assert.False(await mailer.SendPasswordChangedAsync(email, DateTimeOffset.UtcNow));
        Assert.Empty(handler.Calls);

        var warnings = capture.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Text).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w =>
        {
            Assert.Contains(withKey ? PasswordResetSettings.EmailFromVariable : PasswordResetSettings.ApiKeyVariable, w);
            Assert.Contains(EmailMask.Mask(email), w);
        });
        AssertNoSecrets(capture.All, key, email);
        Assert.DoesNotContain(from, capture.All);
    }
}

/// <summary>NEW-13 (T-008): a aplicação real registra o cliente do Resend no lugar do dublê inerte.</summary>
[Trait("Fase", "NEW13")]
[Collection("SharedContainers")]
public class PasswordResetResendRegistroTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public PasswordResetResendRegistroTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void AC_008_6_Desligada_NaoRegistraOCliente()
    {
        var services = new ServiceCollection();
        services.AddM01PasswordResetMail(PasswordResetSettings.Resolve(new ConfigurationBuilder().Build()));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IPasswordResetMailer));
    }

    [Fact(Timeout = 180000)]
    public async Task AC_007_1_Aplicacao_LigadaResolveOClienteDoResendComBaseETempoDoAdr()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_pwreset_{Guid.NewGuid():N}";
        await using (var c = new NpgsqlConnection(master))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", c);
            await cmd.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(master) { Database = name, Pooling = false }.ConnectionString;
        await SchemaMigrator.MigrateAsync(cs);

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", cs);
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.UseSetting(PasswordResetSettings.EnabledVariable, "true");
            builder.ConfigureTestServices(services => services.AddSingleton<ISigningKey>(_signingKey));
        });

        Assert.IsType<ResendPasswordResetMailer>(factory.Services.GetRequiredService<IPasswordResetMailer>());
        var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ResendPasswordResetMailer.HttpClientName);
        Assert.Equal(new Uri("https://api.resend.com/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(5), client.Timeout);

        // Ligada sem chave nem remetente: o envio recusa sem tocar a rede.
        Assert.False(await factory.Services.GetRequiredService<IPasswordResetMailer>().SendCodeAsync("a@example.test", "7KQ2-M9XD"));
    }
}
