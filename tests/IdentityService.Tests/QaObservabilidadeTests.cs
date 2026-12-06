using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Achados do QA E2E: A-04 (nomes e tipos das métricas), A-05 (subida em JSON) e A-06 (ruído do EF).</summary>
[Trait("Fase", "NEW09")]
[Collection("SharedContainers")]
public class QaObservabilidadeTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public QaObservabilidadeTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, Entries);
        public void Dispose() { }

        private sealed class CaptureLogger(string category, ConcurrentQueue<(string, LogLevel)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((category, logLevel));
        }
    }

    private WebApplicationFactory<Program> CreateFactory(CaptureProvider? capture, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services => services.AddSingleton<ISigningKey>(_signingKey));
            if (capture is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(capture));
            }
        });

    [Fact(Timeout = 60000)]
    public async Task A04_Metricas_NomeETipoExatosNoTextoExposto()
    {
        await using var factory = CreateFactory(null, ("METRICS_ENABLED", "true"));
        var client = factory.CreateClient();
        await client.GetAsync("/.well-known/jwks.json");
        await client.PostAsync("/api/v1/auth/login", new StringContent("{}", Encoding.UTF8, "text/plain")); // 415 -> identity.problems

        var body = await (await client.GetAsync("/metrics")).Content.ReadAsStringAsync();

        Assert.Contains("# TYPE http_requests_total counter", body);
        Assert.Matches("http_requests_total\\{service=\"[^\"]+\",method=\"GET\",path=\"/\\.well-known/jwks\\.json\",status_code=\"200\"\\} \\d+", body);
        Assert.Contains("# TYPE http_request_duration_seconds histogram", body);

        // Contadores identity.*: counter com _total, sem o prefixo do meter e sem virar gauge.
        Assert.Contains("# TYPE identity_jwks_requests_total counter", body);
        Assert.Matches("(?m)^identity_jwks_requests_total \\d+", body);
        Assert.Contains("# TYPE identity_problems_total counter", body);
        Assert.Matches("identity_problems_total\\{code=\"ERR-REQ-004\",status=\"415\"\\} \\d+", body);
        Assert.DoesNotContain("identityservice_", body);
        Assert.DoesNotMatch("# TYPE identity_\\w+ gauge", body);
    }

    [Theory]
    [InlineData("identity.tokens.issued", "identity_tokens_issued_total")]
    [InlineData("identity.denylist.hits", "identity_denylist_hits_total")]
    [InlineData("identity.outbox.failures", "identity_outbox_failures_total")]
    [InlineData("identity.x_total", "identity_x_total")]
    public void A04_NomePrometheus_DoContadorDoNew07(string instrument, string expected)
    {
        Assert.Equal(expected, PrometheusMeterBridge.PrometheusName(instrument));
    }

    [Fact]
    public void A05_FalhaDeSubida_ComLogFormatJson_SaiComoLinhaJson()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["LOG_FORMAT"] = "json" }).Build();
        var original = Console.Error;
        var capture = new StringWriter();
        Console.SetError(capture);
        try
        {
            StartupLog.Fatal(config, "IdentityService.Startup", "Falha ao executar migrações: schema 'usuarios' não existe");
        }
        finally
        {
            Console.SetError(original);
        }

        using var doc = System.Text.Json.JsonDocument.Parse(capture.ToString().Trim());
        Assert.Equal("CRITICAL", doc.RootElement.GetProperty("level").GetString());
        Assert.Contains("schema 'usuarios'", doc.RootElement.GetProperty("message").GetString());
        Assert.True(doc.RootElement.TryGetProperty("timestamp", out _));

        // Sem LOG_FORMAT: texto, como sempre.
        Console.SetError(capture = new StringWriter());
        try
        {
            StartupLog.Fatal(new ConfigurationBuilder().Build(), "x", "mensagem simples");
        }
        finally
        {
            Console.SetError(original);
        }

        Assert.Equal("mensagem simples", capture.ToString().Trim());
    }

    [Fact(Timeout = 60000)]
    public async Task A05_LogsDoKafka_PassamPeloILogger()
    {
        // Broker inacessível: o librdkafka reporta a falha, que agora entra no ILogger (e portanto no JSON).
        var capture = new CaptureProvider();
        await using var factory = CreateFactory(capture, ("KAFKA_BOOTSTRAP_SERVERS", "127.0.0.1:1"), ("LOG_FORMAT", "json"));
        _ = factory.CreateClient();

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && !capture.Entries.Any(e => e.Category == "Confluent.Kafka"))
        {
            await Task.Delay(250);
        }

        Assert.Contains(capture.Entries, e => e.Category == "Confluent.Kafka");
    }

    [Fact(Timeout = 60000)]
    public async Task A06_ComandosDoEf_FicamEmWarningPorPadrao_EAjustaveisPorConfiguracao()
    {
        var quiet = new CaptureProvider();
        await using (var factory = CreateFactory(quiet))
        {
            var client = factory.CreateClient();
            await client.GetAsync("/health/ready"); // usa o banco
            await Task.Delay(2500); // vários ciclos de polling da outbox (500 ms)
        }

        Assert.DoesNotContain(quiet.Entries, e =>
            e.Category == "Microsoft.EntityFrameworkCore.Database.Command" && e.Level < LogLevel.Warning);
        Assert.DoesNotContain(quiet.Entries, e =>
            e.Category.EndsWith("OutboxPublisherWorker") && e.Level < LogLevel.Warning);

        // Ajustável: a configuração Logging:LogLevel prevalece sobre o padrão.
        var verbose = new CaptureProvider();
        await using (var factory = CreateFactory(verbose,
            ("Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command", "Information")))
        {
            var client = factory.CreateClient();
            await client.GetAsync("/health/ready");
            await Task.Delay(1500);
        }

        Assert.Contains(verbose.Entries, e =>
            e.Category == "Microsoft.EntityFrameworkCore.Database.Command" && e.Level == LogLevel.Information);
    }
}
