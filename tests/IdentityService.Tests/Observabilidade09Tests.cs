using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-09: /metrics, IDs X-Ray, traceparent nos eventos e logs JSON (CA-NEW09.1 a .17).</summary>
[Trait("Fase", "NEW09")]
[Collection("SharedContainers")]
public class Observabilidade09Tests
{
    private static readonly Regex Traceparent = new("^00-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}$", RegexOptions.Compiled);
    private const string Hash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    public Observabilidade09Tests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplicationFactory<Program> CreateFactory(params (string Key, string Value)[] settings) =>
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
        });

    private static async Task<string> MetricsAsync(HttpClient client)
    {
        var response = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_1_SemInterruptor_MetricsNaoExiste()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/rota-que-nao-existe")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/.well-known/jwks.json")).StatusCode);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_2_ComInterruptor_RespondeFormatoPrometheusSemToken()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"));
        var response = await factory.CreateClient().GetAsync("/metrics");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain; version=0.0.4; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.True(response.Headers.CacheControl!.NoStore);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_3_Jwks_GeraContadorComEtiquetasDoGuia()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"));
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/.well-known/jwks.json")).StatusCode);

        var body = await MetricsAsync(client);
        var match = Regex.Match(body,
            "^http_requests_total\\{service=\"usuarios-service\",method=\"GET\",path=\"/\\.well-known/jwks\\.json\",status_code=\"200\"\\} (\\d+)",
            RegexOptions.Multiline);
        Assert.True(match.Success, body);
        Assert.True(int.Parse(match.Groups[1].Value) >= 1);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_4_UuidsDiferentes_GeramUmaSerieComOTemplate()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"));
        var client = factory.CreateClient();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await client.PostAsync($"/api/v1/tenants/{a:D}/members", new StringContent("{}", Encoding.UTF8, "application/json"));
        await client.PostAsync($"/api/v1/tenants/{b:D}/members", new StringContent("{}", Encoding.UTF8, "application/json"));

        var body = await MetricsAsync(client);
        var series = body.Split('\n')
            .Where(l => l.StartsWith("http_requests_total{") && l.Contains("method=\"POST\"") && l.Contains("/members"))
            .ToArray();
        Assert.Single(series);
        Assert.Contains("path=\"/api/v1/tenants/{tenant_id}/members\"", series[0]);
        Assert.DoesNotContain(a.ToString("D"), body);
        Assert.DoesNotContain(b.ToString("D"), body);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_5_RotaInexistente_UsaUnmatchedSemSerieNovaPorCaminho()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"));
        var client = factory.CreateClient();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/nao/existe/{id1:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/outra/{id2:D}")).StatusCode);

        var body = await MetricsAsync(client);
        Assert.Contains("path=\"unmatched\"", body);
        Assert.DoesNotContain("nao/existe", body);
        Assert.DoesNotContain("outra", body);
        Assert.DoesNotContain(id1.ToString("D"), body);
        // /metrics e /health não são contados.
        Assert.DoesNotContain("path=\"/metrics\"", body);
        Assert.DoesNotContain("path=\"/health", body);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_6_Histograma_TemEtiquetasDoGuia()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"));
        var client = factory.CreateClient();
        await client.GetAsync("/.well-known/jwks.json");
        await client.GetAsync("/health");

        var body = await MetricsAsync(client);
        Assert.Contains("# TYPE http_request_duration_seconds histogram", body);
        Assert.Matches(
            "http_request_duration_seconds_bucket\\{service=\"usuarios-service\",method=\"GET\",path=\"/\\.well-known/jwks\\.json\",le=\"[^\"]+\"\\}",
            body);
        Assert.Matches(
            "http_request_duration_seconds_count\\{service=\"usuarios-service\",method=\"GET\",path=\"/\\.well-known/jwks\\.json\"\\}",
            body);
        Assert.DoesNotContain("path=\"/health", body);

        // ADR-14: o meter do serviço aparece como identity_*; sem coletores padrão de processo.
        Assert.Contains("# TYPE identity_jwks_requests_total counter", body);
        Assert.DoesNotContain("process_cpu_seconds_total", body);
        Assert.DoesNotContain("dotnet_", body);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_7_Metricas_NaoTemDadoPessoalNemIdentificadores()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"));
        var client = factory.CreateClient();
        const string email = "metricas.sigiloso@example.test";
        var userId = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(_fixture.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                $"INSERT INTO user_account (id, email, password_hash, name, created_at, updated_at) VALUES ('{userId}', '{email}', '{Hash}', 'Nome Sigiloso', now(), now())", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        var login = await client.PostAsync("/api/v1/auth/login",
            new StringContent(JsonSerializer.Serialize(new { email, password = "senha-errada-123" }), Encoding.UTF8, "application/json"));
        Assert.NotEqual(HttpStatusCode.OK, login.StatusCode);
        const string fakeToken = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ4In0.assinatura-falsa-xyz";
        var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fakeToken);
        await client.SendAsync(me);

        var body = await MetricsAsync(client);
        Assert.DoesNotContain(email, body);
        Assert.DoesNotContain("sigiloso", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(userId.ToString("D"), body);
        Assert.DoesNotContain("eyJ", body);
        Assert.DoesNotContain("assinatura-falsa", body);
        Assert.DoesNotMatch("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", body);
    }

    [Theory]
    [InlineData("METRICS_ENABLED", "abc")]
    [InlineData("LOG_FORMAT", "xml")]
    public void CA_NEW09_8_ValorInvalido_ImpedeASubida(string key, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddObservability(config));
        Assert.Contains(key, ex.Message);
    }

    [Fact]
    public void CA_NEW09_8b_ValorInvalido_FactoryNaoSobe()
    {
        using var factory = CreateFactory(("METRICS_ENABLED", "abc"));
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("METRICS_ENABLED", ex.ToString());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("false", false)]
    [InlineData("TRUE", true)]
    public void CA_NEW09_8c_Interruptor_Valores(string? raw, bool expected)
    {
        var values = new Dictionary<string, string?>();
        if (raw is not null)
        {
            values["METRICS_ENABLED"] = raw;
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.Equal(expected, ObservabilitySettings.IsMetricsEnabled(config));
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_9_ServiceNameOtel_ContinuaIdentityService()
    {
        await using var factory = CreateFactory(
            ("METRICS_ENABLED", "true"), ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1"));
        _ = factory.CreateClient();

        var provider = factory.Services.GetRequiredService<TracerProvider>();
        var serviceName = provider.GetResource().Attributes.Single(a => a.Key == "service.name").Value;
        Assert.Equal("identity-service", serviceName);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_9b_ServiceNameOtel_RespeitaOtelServiceName()
    {
        await using var factory = CreateFactory(
            ("OTEL_SERVICE_NAME", "meu-servico"), ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1"));
        _ = factory.CreateClient();

        var provider = factory.Services.GetRequiredService<TracerProvider>();
        Assert.Equal("meu-servico", provider.GetResource().Attributes.Single(a => a.Key == "service.name").Value);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_9c_EtiquetaService_SegueOtelServiceNameComPadraoUsuariosService()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"), ("OTEL_SERVICE_NAME", "meu-servico"));
        var client = factory.CreateClient();
        await client.GetAsync("/.well-known/jwks.json");
        var body = await MetricsAsync(client);
        Assert.Contains("service=\"meu-servico\"", body);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_10_Deriva_MetricsMapeadaMasForaDoOpenApi()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"));
        var client = factory.CreateClient();

        var mapped = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText)
            .ToArray();
        Assert.Contains("/metrics", mapped);

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi.json"));
        Assert.False(doc.RootElement.GetProperty("paths").TryGetProperty("/metrics", out _));
    }

    // ---- traceparent nos eventos ----

    // Pedido HTTP real: um filtro de inicialização de teste enfileira um evento dentro do pipeline, onde o hosting
    // do ASP.NET Core cria o Activity do pedido (e herda o traceparent de entrada).
    private sealed class EnqueueStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path != "/__test/enqueue")
                {
                    await nextMiddleware(context);
                    return;
                }

                var outbox = context.RequestServices.GetRequiredService<IdentityService.Modules.M14Eventos.Interface.IEventOutbox>();
                var db = context.RequestServices.GetRequiredService<IdentityService.Modules.M11Esquema.Persistence.IdentityDbContext>();
                var id = outbox.EnqueueUserCreated(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
                await db.SaveChangesAsync();
                await context.Response.WriteAsync(id.ToString("D"));
            });
            next(app);
        };
    }

    private async Task<Dictionary<string, string>> EnqueueViaHttpAsync(string? incomingTraceparent, params (string Key, string Value)[] settings)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        await using var factory = CreateFactory(settings).WithWebHostBuilder(b =>
            b.ConfigureTestServices(services => services.AddTransient<IStartupFilter, EnqueueStartupFilter>()));
        var request = new HttpRequestMessage(HttpMethod.Get, "/__test/enqueue");
        if (incomingTraceparent is not null)
        {
            request.Headers.Add("traceparent", incomingTraceparent);
        }

        var response = await factory.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = Guid.Parse(await response.Content.ReadAsStringAsync());

        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        return JsonSerializer.Deserialize<Dictionary<string, string>>((await db.OutboxMessages.FindAsync(id))!.Headers)!;
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_11_ComOtlpETraceAtivo_EventoLevaTraceparentDoPedido()
    {
        const string incoming = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        var headers = await EnqueueViaHttpAsync(incoming, ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1"));

        Assert.Matches(Traceparent, headers["traceparent"]);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", headers["traceparent"].Split('-')[1]); // trace-id do pedido
        Assert.True(headers.ContainsKey("context_jws"));
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_12_SemOtlp_PedidoHttpRealComTraceparent_EventoSaiSemTraceparent()
    {
        // O hosting cria o Activity do pedido e herda o traceparent de entrada, mas sem OTLP nada muda no evento.
        var headers = await EnqueueViaHttpAsync("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        Assert.False(headers.ContainsKey("traceparent"));
        foreach (var key in new[] { "event_id", "initiator_user_id", "acting_scope", "correlation_id", "context_jws" })
        {
            Assert.True(headers.ContainsKey(key), key);
        }

        // Também sem traceparent de entrada.
        Assert.False((await EnqueueViaHttpAsync(null)).ContainsKey("traceparent"));
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_12b_OutboxDireto_ComActivityMasSemOtlp_NaoGravaTraceparent()
    {
        using var source = new ActivitySource("Teste.NEW09.Direto");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Teste.NEW09.Direto",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("pedido");
        Assert.NotNull(activity);

        var authContext = new AuthContext { BypassTenantFilter = true, UserId = Guid.NewGuid() };
        foreach (var (otlp, expectHeader) in new[] { (false, false), (true, true) })
        {
            await using var db = _fixture.CreateDbContext(authContext);
            var outbox = new EventOutbox(db, authContext, _signingKey, _timeProvider, new TelemetryState(otlp));
            var id = outbox.EnqueueUserCreated(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
            var headers = JsonSerializer.Deserialize<Dictionary<string, string>>((await db.OutboxMessages.FindAsync(id))!.Headers)!;
            Assert.Equal(expectHeader, headers.ContainsKey("traceparent"));
        }
    }

    // ---- logs JSON ----

    private static async Task<List<string>> RunCapturingConsoleAsync(Func<Task> action)
    {
        var original = Console.Out;
        var capture = new StringWriter();
        Console.SetOut(capture);
        try
        {
            await action();
        }
        finally
        {
            Console.SetOut(original);
        }

        return capture.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    [Fact(Timeout = 90000)]
    public async Task CA_NEW09_13_14_LogJson_LinhasValidasComCorrelationIdESemDadoPessoal()
    {
        const string email = "logjson.sigiloso@example.test";
        const string password = "SenhaErrada#Log123";
        var correlationId = Guid.NewGuid().ToString("D");
        var fakeToken = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ4In0.assinatura-log-xyz";

        var lines = await RunCapturingConsoleAsync(async () =>
        {
            await using var factory = CreateFactory(("LOG_FORMAT", "json"));
            var client = factory.CreateClient();
            var login = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json")
            };
            login.Headers.Add("X-Correlation-Id", correlationId);
            await client.SendAsync(login);

            var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
            me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fakeToken);
            me.Headers.Add("X-Correlation-Id", correlationId);
            var response = await client.SendAsync(me);
            Assert.Equal(correlationId, response.Headers.GetValues("X-Correlation-Id").Single());
        });

        Assert.NotEmpty(lines);
        Assert.True(lines.All(l => l.StartsWith('{')), string.Join(Environment.NewLine, lines.Where(l => !l.StartsWith('{')).Take(5)));
        var parsed = new List<JsonElement>();
        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line); // CA-NEW09.13: toda linha é JSON válido (falha mostra a linha)
            var root = doc.RootElement.Clone();
            foreach (var field in new[] { "timestamp", "level", "message" })
            {
                Assert.True(root.TryGetProperty(field, out _), $"{field}: {line}");
            }

            parsed.Add(root);
        }

        foreach (var p in parsed)
        {
            var level = p.GetProperty("level").GetString();
            Assert.Equal(level!.ToUpperInvariant(), level);
            Assert.Contains(level, new[] { "TRACE", "DEBUG", "INFO", "WARN", "ERROR", "CRITICAL" });
            Assert.True(DateTimeOffset.TryParse(p.GetProperty("timestamp").GetString(), out _));
            Assert.Equal("usuarios-service", p.GetProperty("service").GetString());
        }

        Assert.Contains(parsed, p => p.TryGetProperty("correlationId", out var c) && c.GetString() == correlationId);

        var everything = string.Join('\n', lines);
        Assert.DoesNotContain(email, everything);
        Assert.DoesNotContain(password, everything);
        Assert.DoesNotContain("eyJ", everything);
        Assert.DoesNotContain("assinatura-log", everything);
    }

    [Fact(Timeout = 90000)]
    public async Task CA_NEW09_15_SemLogFormat_LogsContinuamEmTexto()
    {
        var lines = await RunCapturingConsoleAsync(async () =>
        {
            await using var factory = CreateFactory();
            var client = factory.CreateClient();
            var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
            me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token.invalido.x");
            await client.SendAsync(me);
        });

        Assert.NotEmpty(lines);
        Assert.DoesNotContain(lines, l => l.StartsWith('{'));
        Assert.Contains(lines, l => Regex.IsMatch(l, "^(info|warn|fail|crit|dbug|trce):"));
    }

    // ---- IDs X-Ray e resiliência ----

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_16_ComOtlp_IdsDeTraceTemCarimboDoXRay()
    {
        await using var factory = CreateFactory(("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1"));
        _ = factory.CreateClient();

        using var source = new ActivitySource("Teste.NEW09.XRay");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Teste.NEW09.XRay",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        Activity.Current = null;
        using var activity = source.StartActivity("raiz");
        Assert.NotNull(activity);
        var seconds = Convert.ToInt64(activity.TraceId.ToString()[..8], 16);
        Assert.InRange(seconds, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_NEW09_17_ColetorForaDoAr_NaoAlteraRespostaNemGravacaoDoEvento()
    {
        await using var factory = CreateFactory(("METRICS_ENABLED", "true"), ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1"));
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/.well-known/jwks.json")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/metrics")).StatusCode);

        var headers = await EnqueueViaHttpAsync(
            "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            ("METRICS_ENABLED", "true"), ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1"));
        Assert.Matches(Traceparent, headers["traceparent"]);
    }
}
