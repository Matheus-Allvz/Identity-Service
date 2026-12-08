using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// NEW-13 (T-011, ADR-18 §2.11): métricas da recuperação de senha, pelos pontos de chamada reais (EP-24, trabalhador e
/// EP-25) e pela implementação real de <see cref="IPasswordResetMetrics"/>. Envio sempre por dublê, nunca o Resend.
/// O medidor é estático e compartilhado: as asserções são sobre o que o gravador viu durante o teste (deltas).
/// </summary>
[Trait("Fase", "NEW13")]
[Collection("SharedContainers")]
public class PasswordResetMetricasTests
{
    private const string Requests = "identity.password_reset.requests";
    private const string Emails = "identity.password_reset.emails";
    private const string Confirms = "identity.password_reset.confirms";
    private const string RotaPedido = "/api/v1/auth/password-reset/request";
    private const string RotaConfirma = "/api/v1/auth/password-reset/confirm";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public PasswordResetMetricasTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    // ---- dublês ----

    private sealed class MetricRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Name, Dictionary<string, string> Tags)> _measurements = new();

        public MetricRecorder()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == IdentityTelemetry.MeterName && instrument.Name.StartsWith("identity.password_reset.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
                _measurements.Enqueue((instrument.Name, tags.ToArray().ToDictionary(t => t.Key, t => Convert.ToString(t.Value) ?? ""))));
            _listener.Start();
        }

        public IReadOnlyList<(string Name, Dictionary<string, string> Tags)> All => _measurements.ToArray();

        public int Count(string name, params (string Key, string Value)[] tags) =>
            _measurements.Count(m => m.Name == name && tags.All(t => m.Tags.TryGetValue(t.Key, out var v) && v == t.Value));

        public void Dispose() => _listener.Dispose();
    }

    private sealed class FakeMailer : IPasswordResetMailer
    {
        public ConcurrentQueue<(string Email, string Code)> Sent { get; } = new();
        public bool Accept { get; set; } = true;

        public Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue((email, code));
            return Task.FromResult(Accept);
        }

        public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Entries);
        public void Dispose() { }
        public string All => string.Join('\n', Entries);

        private sealed class CaptureLogger(ConcurrentQueue<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue(formatter(state, exception) + (exception?.ToString() ?? ""));
        }
    }

    private sealed record Ambiente(WebApplicationFactory<Program> Factory, HttpClient Client, FakeMailer Mailer, CaptureProvider Logs) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    private static (string, string)[] Ligada(params (string, string)[] extra) =>
    [
        (PasswordResetSettings.EnabledVariable, "true"),
        (PasswordResetSettings.ApiKeyVariable, "re_teste_" + Guid.NewGuid().ToString("N")),
        (PasswordResetSettings.EmailFromVariable, "Remetente Teste <nao-responda@example.test>"),
        (PasswordResetSettings.LimitPerIpVariable, "1000"),
        (PasswordResetSettings.LimitConfirmPerIpVariable, "1000"),
        (PasswordResetSettings.LimitGlobalVariable, "100000"),
        ("METRICS_ENABLED", "true"),
        .. extra
    ];

    private Ambiente Criar(params (string, string)[] settings)
    {
        var mailer = new FakeMailer();
        var logs = new CaptureProvider();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            // A implementação de métricas NÃO é trocada: o teste usa a real, registrada pelo módulo.
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ISigningKey>(_signingKey);
                services.AddSingleton<IPasswordResetMailer>(mailer);
            });
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        });
        return new Ambiente(factory, factory.CreateClient(), mailer, logs);
    }

    // ---- dados ----

    private sealed record Conta(Guid Id, string Email, string Password);

    private async Task<Conta> SeedUserAsync(string status = "ACTIVE", bool mustChange = false)
    {
        var id = Guid.NewGuid();
        var email = $"pessoa.{Guid.NewGuid():N}@example.test";
        var password = "Senha#Teste-" + Guid.NewGuid().ToString("N");
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, locked_until, must_change_password, temporary_password_expires_at, created_at, updated_at) " +
            "VALUES (@id, @e, @h, 'Conta Teste', @s, 'PLATFORM_ADMIN', 0, NULL, @m, @tp, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(password));
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("m", mustChange);
        cmd.Parameters.AddWithValue("tp", mustChange ? DateTimeOffset.UtcNow.AddHours(72) : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return new Conta(id, email, password);
    }

    // Planta um código como o trabalhador faria. Devolve XXXX-XXXX.
    private async Task<string> PlantCodeAsync(Conta conta)
    {
        string hash;
        await using (var c = new NpgsqlConnection(_fixture.GetConnectionString()))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT password_hash FROM user_account WHERE id = @id", c);
            cmd.Parameters.AddWithValue("id", conta.Id);
            hash = (string)(await cmd.ExecuteScalarAsync())!;
        }

        var code = PasswordResetCode.Generate();
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        await new RedisPasswordResetCodeStore(redis).StoreAsync(conta.Id, new PasswordResetCodes(new PasswordHasher()).Protect(code, hash), TimeSpan.FromMinutes(30));
        return PasswordResetCode.Format(code);
    }

    // ---- utilitários ----

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Pedir(HttpClient client, string email) =>
        client.PostAsync(RotaPedido, Json(new { email }));

    private static Task<HttpResponseMessage> Confirmar(HttpClient client, string email, string code, string newPassword)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, RotaConfirma) { Content = Json(new { email, code, new_password = newPassword }) };
        request.Headers.Add("X-Forwarded-For", $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}");
        return client.SendAsync(request);
    }

    private static string NewPassword() => "Nova#Senha-" + Guid.NewGuid().ToString("N")[..12];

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

    private static async Task<string> MetricsTextAsync(HttpClient client)
    {
        var response = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    // ---- testes ----

    [Fact(Timeout = 180000)]
    public async Task AC_009_1_Pedido_IncrementaOContadorComOResultadoCerto()
    {
        using var recorder = new MetricRecorder();

        // desligado: funcionalidade desligada responde igual e conta "desligado" (a métrica também é registrada desligada).
        await using (var desligada = Criar(("METRICS_ENABLED", "true")))
        {
            Assert.Equal(HttpStatusCode.Accepted, (await Pedir(desligada.Client, $"x.{Guid.NewGuid():N}@example.test")).StatusCode);
        }

        Assert.Equal(1, recorder.Count(Requests, ("result", "desligado")));

        await using var amb = Criar(Ligada((PasswordResetSettings.LimitPerEmailVariable, "1")));

        // enviado: conta elegível.
        var elegivel = await SeedUserAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await Pedir(amb.Client, elegivel.Email)).StatusCode);
        await Esperar(() => recorder.Count(Requests, ("result", "enviado")) == 1);

        // inelegivel: conta suspensa e conta com troca de senha pendente (e a ausência de conta não é contada como pedido real).
        var suspensa = await SeedUserAsync("SUSPENDED");
        var pendente = await SeedUserAsync(mustChange: true);
        await Pedir(amb.Client, suspensa.Email);
        await Pedir(amb.Client, pendente.Email);
        await Esperar(() => recorder.Count(Requests, ("result", "inelegivel")) == 2);

        // limitado: o segundo pedido do mesmo e-mail (teto de 1 por e-mail) é limitado.
        var outra = await SeedUserAsync();
        await Pedir(amb.Client, outra.Email);
        await Esperar(() => recorder.Count(Requests, ("result", "enviado")) == 2);
        await Pedir(amb.Client, outra.Email);
        await Esperar(() => recorder.Count(Requests, ("result", "limitado")) == 1);

        Assert.Equal(2, recorder.Count(Requests, ("result", "enviado")));
        Assert.Equal(2, recorder.Count(Requests, ("result", "inelegivel")));
        Assert.Equal(1, recorder.Count(Requests, ("result", "limitado")));
        Assert.Equal(1, recorder.Count(Requests, ("result", "desligado")));
    }

    [Fact(Timeout = 180000)]
    public async Task AC_009_2_Envio_ContaOkOuFalhaPorTipo()
    {
        using var recorder = new MetricRecorder();
        await using var amb = Criar(Ligada());

        var a = await SeedUserAsync();
        await Pedir(amb.Client, a.Email);
        await Esperar(() => recorder.Count(Emails, ("kind", "code"), ("result", "ok")) == 1);

        amb.Mailer.Accept = false;
        var b = await SeedUserAsync();
        await Pedir(amb.Client, b.Email);
        await Esperar(() => recorder.Count(Emails, ("kind", "code"), ("result", "falha")) == 1);

        // O aviso de senha alterada (kind=changed) é contado pela mesma implementação real; o ponto de chamada é do
        // notificador da trilha B (T-010), conferido na integração das trilhas.
        var metrics = amb.Factory.Services.GetRequiredService<IPasswordResetMetrics>();
        Assert.IsType<TelemetryPasswordResetMetrics>(metrics);
        metrics.Email(PasswordResetEmailKind.Changed, PasswordResetEmailResult.Ok);
        metrics.Email(PasswordResetEmailKind.Changed, PasswordResetEmailResult.Falha);

        Assert.Equal(1, recorder.Count(Emails, ("kind", "code"), ("result", "ok")));
        Assert.Equal(1, recorder.Count(Emails, ("kind", "code"), ("result", "falha")));
        Assert.Equal(1, recorder.Count(Emails, ("kind", "changed"), ("result", "ok")));
        Assert.Equal(1, recorder.Count(Emails, ("kind", "changed"), ("result", "falha")));
    }

    [Fact(Timeout = 180000)]
    public async Task AC_009_3_Redefinicao_SucessoOuInvalidoSemDistinguirVencidoDeUsado()
    {
        using var recorder = new MetricRecorder();
        await using var amb = Criar(Ligada());

        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);

        // Código errado: invalido.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, "ZZZZ-ZZZZ", NewPassword())).StatusCode);
        Assert.Equal(1, recorder.Count(Confirms, ("result", "invalido")));

        // Código certo: sucesso.
        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);
        Assert.Equal(1, recorder.Count(Confirms, ("result", "sucesso")));

        // Código já usado: também invalido, sem etiqueta própria para "usado" nem "vencido".
        Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);
        Assert.Equal(2, recorder.Count(Confirms, ("result", "invalido")));
        Assert.Equal(1, recorder.Count(Confirms, ("result", "sucesso")));
        Assert.All(recorder.All.Where(m => m.Name == Confirms), m => Assert.Equal(["result"], m.Tags.Keys));
    }

    [Fact(Timeout = 180000)]
    public async Task AC_009_4_MetricasELog_SemEmailCompletoCodigoNemSenha()
    {
        await using var amb = Criar(Ligada());
        var conta = await SeedUserAsync();

        Assert.Equal(HttpStatusCode.Accepted, (await Pedir(amb.Client, conta.Email)).StatusCode);
        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == conta.Email));
        var code = amb.Mailer.Sent.Single(s => s.Email == conta.Email).Code;

        var novaSenha = NewPassword();
        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, novaSenha)).StatusCode);
        // Uma tentativa inválida também passa pelo log e pela métrica.
        await Confirmar(amb.Client, conta.Email, "ZZZZ-ZZZZ", NewPassword());

        var texto = await MetricsTextAsync(amb.Client);
        Assert.Contains("identity_password_reset_requests_total", texto);
        Assert.Contains("identity_password_reset_confirms_total", texto);

        var logs = amb.Logs.All;
        foreach (var segredo in new[] { conta.Email, code, code.Replace("-", ""), novaSenha, conta.Password })
        {
            Assert.DoesNotContain(segredo, texto, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(segredo, logs, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact(Timeout = 180000)]
    public async Task AC_009_5_Etiquetas_CardinalidadeFixaSemEmailUserIdNemIp()
    {
        using var recorder = new MetricRecorder();
        await using var amb = Criar(Ligada((PasswordResetSettings.LimitPerEmailVariable, "1")));

        var conta = await SeedUserAsync();
        var suspensa = await SeedUserAsync("SUSPENDED");
        await Pedir(amb.Client, conta.Email);
        await Esperar(() => recorder.Count(Emails, ("kind", "code"), ("result", "ok")) == 1);
        var code = amb.Mailer.Sent.Single(s => s.Email == conta.Email).Code;
        await Pedir(amb.Client, conta.Email); // limitado
        await Pedir(amb.Client, suspensa.Email); // inelegivel
        await Confirmar(amb.Client, conta.Email, code, NewPassword()); // sucesso
        await Confirmar(amb.Client, conta.Email, "ZZZZ-ZZZZ", NewPassword()); // invalido
        await Esperar(() => recorder.Count(Requests, ("result", "limitado")) == 1 && recorder.Count(Requests, ("result", "inelegivel")) == 1);

        var permitidas = new Dictionary<string, (string[] Chaves, string[] Valores)>
        {
            [Requests] = (["result"], ["enviado", "inelegivel", "limitado", "desligado"]),
            [Emails] = (["kind", "result"], ["code", "changed", "ok", "falha"]),
            [Confirms] = (["result"], ["sucesso", "invalido"])
        };
        var medidas = recorder.All;
        Assert.NotEmpty(medidas);
        foreach (var (name, tags) in medidas)
        {
            var regra = permitidas[name];
            Assert.Equal(regra.Chaves.Order(), tags.Keys.Order());
            Assert.All(tags.Values, v => Assert.Contains(v, regra.Valores));
        }

        // O texto publicado em /metrics também só leva os rótulos fixos.
        var texto = await MetricsTextAsync(amb.Client);
        var linhas = texto.Split('\n').Where(l => l.StartsWith("identity_password_reset_", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(linhas);
        Assert.All(linhas, l =>
        {
            Assert.DoesNotContain("@", l);
            Assert.DoesNotContain(conta.Id.ToString(), l);
            Assert.DoesNotContain("user_id", l);
            Assert.DoesNotContain("ip=", l);
        });
    }
}
