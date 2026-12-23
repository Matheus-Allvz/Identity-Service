using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-13 (ADR-18 §2.1, §2.2 e §2.5): EP-24, pedido do código (T-006). Envio sempre por dublê, nunca o Resend.</summary>
[Trait("Fase", "NEW13")]
[Collection("SharedContainers")]
public class PasswordResetPedidoTests
{
    private const string Rota = "/api/v1/auth/password-reset/request";
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public PasswordResetPedidoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    // ---- dublês ----

    private sealed class FakeMailer : IPasswordResetMailer
    {
        public ConcurrentQueue<(string Email, string Code)> Sent { get; } = new();
        public int Calls;
        public Func<Task>? Before { get; set; }
        public bool Throw { get; set; }
        public bool Accept { get; set; } = true;

        public async Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            if (Before != null)
            {
                await Before();
            }

            if (Throw)
            {
                throw new HttpRequestException("falha simulada do provedor");
            }

            Sent.Enqueue((email, code));
            return Accept;
        }

        public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        // T-026 (C6): os outros tipos chegam já montados pelo modelo.
        public ConcurrentQueue<(MailMessageKind Kind, string Email, PasswordResetEmailContent Content)> Messages { get; } = new();

        public Task<bool> SendMessageAsync(
            MailMessageKind kind, string email, PasswordResetEmailContent content, CancellationToken cancellationToken = default)
        {
            Messages.Enqueue((kind, email, content));
            return Task.FromResult(Accept);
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
                => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    private sealed record Ambiente(WebApplicationFactory<Program> Factory, HttpClient Client, FakeMailer Mailer, FakeMetrics Metrics, CaptureProvider Logs) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    private static readonly (string, string)[] Ligada =
    [
        (PasswordResetSettings.EnabledVariable, "true"),
        (PasswordResetSettings.PortalUrlVariable, "https://portal.example.test"),
        (PasswordResetSettings.ApiKeyVariable, "re_teste_" + Guid.NewGuid().ToString("N")),
        (PasswordResetSettings.EmailFromVariable, "Remetente Teste <nao-responda@example.test>"),
        // O IP do TestServer é o mesmo em todos os pedidos e o global é compartilhado: tetos altos nos testes.
        (PasswordResetSettings.LimitPerIpVariable, "1000"),
        (PasswordResetSettings.LimitGlobalVariable, "100000")
    ];

    private Ambiente Criar(IEnumerable<(string Key, string Value)>? settings = null, Action<IServiceCollection>? extra = null)
    {
        var mailer = new FakeMailer();
        var metrics = new FakeMetrics();
        var logs = new CaptureProvider();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            foreach (var (key, value) in settings ?? Ligada)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ISigningKey>(_signingKey);
                services.AddSingleton<IPasswordResetMailer>(mailer);
                services.AddSingleton<IPasswordResetMetrics>(metrics);
                extra?.Invoke(services);
            });
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        });
        return new Ambiente(factory, factory.CreateClient(), mailer, metrics, logs);
    }

    // ---- dados ----

    private static string NewEmail(string prefixo = "pessoa") => $"{prefixo}.{Guid.NewGuid():N}@example.test";

    private async Task<(Guid Id, string Email, string Hash)> SeedUserAsync(string status = "ACTIVE", bool mustChange = false)
    {
        var id = Guid.NewGuid();
        var email = NewEmail();
        var hash = new PasswordHasher().HashPassword("Senha#Teste-" + Guid.NewGuid().ToString("N"));
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, locked_until, must_change_password, temporary_password_expires_at, created_at, updated_at) " +
            "VALUES (@id, @e, @h, 'Conta Teste', @s, 'NONE', 0, @lu, @m, @tp, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", hash);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("lu", status == "LOCKED" ? DateTimeOffset.UtcNow.AddMinutes(15) : DBNull.Value);
        cmd.Parameters.AddWithValue("m", mustChange);
        cmd.Parameters.AddWithValue("tp", mustChange ? DateTimeOffset.UtcNow.AddHours(72) : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return (id, email, hash);
    }

    private async Task<long> AuditCountAsync()
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM auth_audit_log", c);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<bool> CodeExistsAsync(Guid userId)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        return await redis.GetDatabase().KeyExistsAsync(RedisPasswordResetCodeStore.CodeKey(userId));
    }

    // ---- utilitários ----

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Pedir(HttpClient client, string email, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Rota) { Content = Json(new { email }) };
        if (bearer != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return client.SendAsync(request);
    }

    // Status, corpo e cabeçalhos, sem o X-Correlation-Id (que é novo a cada pedido por desenho).
    private static async Task<string> Assinatura(HttpResponseMessage response)
    {
        var headers = response.Headers.Concat(response.Content.Headers)
            .Where(h => !h.Key.Equals("X-Correlation-Id", StringComparison.OrdinalIgnoreCase))
            .OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
            .Select(h => $"{h.Key}={string.Join(",", h.Value)}");
        return $"{(int)response.StatusCode}|{await response.Content.ReadAsStringAsync()}|{string.Join(";", headers)}";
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

    // Fila FIFO com um só consumidor: quando a sentinela chega ao dublê, os pedidos anteriores já foram processados.
    private async Task Sentinela(Ambiente amb)
    {
        var (_, email, _) = await SeedUserAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await Pedir(amb.Client, email)).StatusCode);
        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == email));
    }

    private const string CorpoFixo = "{\"message\":\"Se o e-mail estiver cadastrado, enviaremos um código.\"}";

    // ---- testes ----

    [Fact(Timeout = 120000)]
    public async Task AC_001_1_ContaElegivel_202ComCorpoFixo()
    {
        await using var amb = Criar();
        var (_, email, _) = await SeedUserAsync();

        var response = await Pedir(amb.Client, email);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(CorpoFixo, await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains("Retry-After"));
        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == email));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_2_EmailSemConta_MesmoStatusCorpoECabecalhos()
    {
        await using var amb = Criar();
        var (_, existente, _) = await SeedUserAsync();
        var semConta = NewEmail("sem.conta");

        var a = await Assinatura(await Pedir(amb.Client, existente));
        var b = await Assinatura(await Pedir(amb.Client, semConta));

        Assert.Equal(a, b);
        await Sentinela(amb);
        Assert.DoesNotContain(amb.Mailer.Sent, s => s.Email == semConta);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_3_ContaInelegivel_MesmoStatusCorpoECabecalhos()
    {
        await using var amb = Criar();
        var (_, existente, _) = await SeedUserAsync();
        var (_, suspensa, _) = await SeedUserAsync("SUSPENDED");
        var (_, pendente, _) = await SeedUserAsync(mustChange: true);

        var referencia = await Assinatura(await Pedir(amb.Client, existente));
        Assert.Equal(referencia, await Assinatura(await Pedir(amb.Client, suspensa)));
        Assert.Equal(referencia, await Assinatura(await Pedir(amb.Client, pendente)));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_4_EmailMalformado_422ErrVal003SemEnviar()
    {
        await using var amb = Criar();
        foreach (var invalido in new[] { "isto-nao-e-email", "a@b", "sem arroba.example.test" })
        {
            var response = await Pedir(amb.Client, invalido);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Contains("ERR-VAL-003", await response.Content.ReadAsStringAsync());
        }

        await Sentinela(amb);
        Assert.Single(amb.Mailer.Sent);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_5_CampoDesconhecidoOuSemEmail_400SemConsultar()
    {
        await using var amb = Criar();
        var (id, email, _) = await SeedUserAsync();
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());

        foreach (var corpo in new[] { $"{{\"email\":\"{email}\",\"extra\":\"x\"}}", "{}", "[]", "{\"email\":1}", "", "nao-e-json" })
        {
            var response = await amb.Client.PostAsync(Rota, new StringContent(corpo, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("ERR-VAL-001", await response.Content.ReadAsStringAsync());
        }

        // Nada contado nem processado: o limite do e-mail não andou e não há código.
        Assert.False(await redis.GetDatabase().KeyExistsAsync(RedisPasswordResetLimiter.EmailKey(email)));
        await Sentinela(amb);
        Assert.False(await CodeExistsAsync(id));
        Assert.Equal(1, amb.Mailer.Calls);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_6_MaiusculasEEspacos_MesmoEmailNormalizado()
    {
        await using var amb = Criar();
        var (id, email, _) = await SeedUserAsync();

        await Pedir(amb.Client, "  " + email.ToUpperInvariant() + " ");

        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == email));
        Assert.True(await CodeExistsAsync(id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_7_RespostaNaoEsperaOEnvio()
    {
        await using var amb = Criar();
        amb.Mailer.Before = () => Task.Delay(3000);
        var (_, email, _) = await SeedUserAsync();

        var sw = Stopwatch.StartNew();
        var response = await Pedir(amb.Client, email);
        sw.Stop();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"a resposta levou {sw.ElapsedMilliseconds} ms (o envio leva 3000 ms)");
        Assert.Empty(amb.Mailer.Sent); // o envio ainda não terminou quando a resposta saiu
        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == email));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_8_AuthorizationIgnorado()
    {
        await using var amb = Criar();
        var (_, email, _) = await SeedUserAsync();

        var semToken = await Assinatura(await Pedir(amb.Client, NewEmail()));
        var tokenInvalido = await Pedir(amb.Client, email, bearer: "token-invalido-qualquer");

        Assert.Equal(semToken, await Assinatura(tokenInvalido));
        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == email));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_1_ContaAtiva_RecebeOCodigoGuardadoNoRedis()
    {
        await using var amb = Criar();
        var (id, email, hash) = await SeedUserAsync();

        await Pedir(amb.Client, email);
        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == email));

        var enviado = amb.Mailer.Sent.Single(s => s.Email == email).Code;
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$", enviado);
        Assert.True(PasswordResetCode.TryNormalize(enviado, out var normalizado));

        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        var store = new RedisPasswordResetCodeStore(redis);
        var stored = await store.ReadAsync(id);
        Assert.NotNull(stored);
        Assert.True(new PasswordResetCodes(new PasswordHasher()).Matches(stored!, normalizado, hash));
        Assert.Contains("requests:Enviado", amb.Metrics.Calls);
        Assert.Contains("emails:Code:Ok", amb.Metrics.Calls);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_2_ContaSuspensa_SemCodigoNemEnvio()
    {
        await using var amb = Criar();
        var (id, email, _) = await SeedUserAsync("SUSPENDED");

        await Pedir(amb.Client, email);
        await Sentinela(amb);

        Assert.DoesNotContain(amb.Mailer.Sent, s => s.Email == email);
        Assert.False(await CodeExistsAsync(id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_3_TrocaPendente_SemCodigoNemEnvio()
    {
        await using var amb = Criar();
        var (id, email, _) = await SeedUserAsync(mustChange: true);

        await Pedir(amb.Client, email);
        await Sentinela(amb);

        Assert.DoesNotContain(amb.Mailer.Sent, s => s.Email == email);
        Assert.False(await CodeExistsAsync(id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_4_ContaBloqueada_RecebeOCodigo()
    {
        await using var amb = Criar();
        var (id, email, _) = await SeedUserAsync("LOCKED");

        await Pedir(amb.Client, email);

        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == email));
        Assert.True(await CodeExistsAsync(id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_5_Inelegivel_LogComMotivoCodificadoSemEmailESemAuditoria()
    {
        await using var amb = Criar();
        var (suspensaId, suspensa, _) = await SeedUserAsync("SUSPENDED");
        var (pendenteId, pendente, _) = await SeedUserAsync(mustChange: true);
        var auditoriaAntes = await AuditCountAsync();

        await Pedir(amb.Client, suspensa);
        await Pedir(amb.Client, pendente);
        await Sentinela(amb);

        Assert.Contains(amb.Logs.Entries, e => e.Text.Contains(suspensaId.ToString()) && e.Text.Contains("ineligible:suspended") && e.Text.Contains("correlation_id"));
        Assert.Contains(amb.Logs.Entries, e => e.Text.Contains(pendenteId.ToString()) && e.Text.Contains("ineligible:pending_change"));
        Assert.DoesNotContain(suspensa, amb.Logs.All);
        Assert.DoesNotContain(pendente, amb.Logs.All);
        Assert.Equal(2, amb.Metrics.Calls.Count(c => c == "requests:Inelegivel"));
        Assert.Equal(auditoriaAntes, await AuditCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_1_ContaConhecida_SemAuditoria_LogComUserIdResultadoECorrelacao()
    {
        await using var amb = Criar();
        var (id, email, _) = await SeedUserAsync();
        var auditoriaAntes = await AuditCountAsync();

        var response = await Pedir(amb.Client, email);
        var correlacao = response.Headers.GetValues("X-Correlation-Id").Single();
        await Esperar(() => amb.Mailer.Sent.Any(s => s.Email == email));

        Assert.Contains(amb.Logs.Entries, e => e.Text.Contains(id.ToString()) && e.Text.Contains("sent") && e.Text.Contains(correlacao));
        Assert.DoesNotContain(email, amb.Logs.All);
        Assert.DoesNotContain(amb.Mailer.Sent.Single().Code, amb.Logs.All); // nunca o código
        Assert.Contains("requests:Enviado", amb.Metrics.Calls);
        Assert.Equal(auditoriaAntes, await AuditCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_5_EmailSemConta_NadaNaAuditoria()
    {
        await using var amb = Criar();
        var semConta = NewEmail("sem.conta");
        var auditoriaAntes = await AuditCountAsync();

        await Pedir(amb.Client, semConta);
        await Sentinela(amb);

        Assert.Equal(auditoriaAntes, await AuditCountAsync());
        Assert.DoesNotContain(semConta, amb.Logs.All);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_1_InterruptorDesligado_202SemEnfileirar()
    {
        foreach (var settings in new[] { Array.Empty<(string, string)>(), new[] { (PasswordResetSettings.EnabledVariable, "false") } })
        {
            await using var amb = Criar(settings);
            var (id, email, _) = await SeedUserAsync();

            var response = await Pedir(amb.Client, email);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(CorpoFixo, await response.Content.ReadAsStringAsync());
            await Task.Delay(1000);
            Assert.Equal(0, amb.Mailer.Calls);
            Assert.False(await CodeExistsAsync(id));
            Assert.Contains("requests:Desligado", amb.Metrics.Calls);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_2_LigadaSemChaveOuRemetente_202SemEnviarEAvisoSemValor()
    {
        var chave = "re_teste_sigiloso_" + Guid.NewGuid().ToString("N");
        foreach (var settings in new[]
                 {
                     new[] { (PasswordResetSettings.EnabledVariable, "true"), (PasswordResetSettings.PortalUrlVariable, "https://portal.example.test"), (PasswordResetSettings.ApiKeyVariable, chave) },
                     new[] { (PasswordResetSettings.EnabledVariable, "true"), (PasswordResetSettings.PortalUrlVariable, "https://portal.example.test"), (PasswordResetSettings.EmailFromVariable, "Remetente Teste <nao-responda@example.test>") }
                 })
        {
            await using var amb = Criar(settings);
            var (id, email, _) = await SeedUserAsync();

            var response = await Pedir(amb.Client, email);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(CorpoFixo, await response.Content.ReadAsStringAsync());
            await Task.Delay(1000);
            Assert.Equal(0, amb.Mailer.Calls);
            Assert.False(await CodeExistsAsync(id));
            Assert.Contains(amb.Logs.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("Recuperação de senha ligada sem configuração de e-mail"));
            Assert.DoesNotContain(chave, amb.Logs.All);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_007_5_FalhaDoProvedor_RespostaIgualAoSucesso()
    {
        await using var amb = Criar();
        amb.Mailer.Throw = true;
        var (_, email, _) = await SeedUserAsync();
        var (_, outro, _) = await SeedUserAsync();

        var comFalha = await Assinatura(await Pedir(amb.Client, email));
        await Esperar(() => amb.Mailer.Calls >= 1);
        amb.Mailer.Throw = false;
        var semFalha = await Assinatura(await Pedir(amb.Client, outro));

        Assert.Equal(semFalha, comFalha);
        Assert.Contains("emails:Code:Falha", amb.Metrics.Calls);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_007_6_FalhaDoEnvio_LogComEmailMascarado()
    {
        await using var amb = Criar();
        var (_, email, _) = await SeedUserAsync();
        var (_, recusado, _) = await SeedUserAsync();

        amb.Mailer.Throw = true;
        await Pedir(amb.Client, email);
        await Esperar(() => amb.Logs.Entries.Any(e => e.Text.Contains("envio do código") && e.Text.Contains("falhou")));
        amb.Mailer.Throw = false;
        amb.Mailer.Accept = false;
        await Pedir(amb.Client, recusado);
        await Esperar(() => amb.Logs.Entries.Any(e => e.Text.Contains("não foi aceito")));

        var mascarado = EmailMask.Mask(email);
        Assert.Matches(@"^p\*\*\*@e\*\*\*\.test$", mascarado);
        Assert.Contains(amb.Logs.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains(mascarado));
        Assert.DoesNotContain(email, amb.Logs.All);
        Assert.DoesNotContain(recusado, amb.Logs.All);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_007_7_UmaChamadaPorPedido_SemReenvio()
    {
        await using var amb = Criar();
        amb.Mailer.Throw = true;
        var (_, email, _) = await SeedUserAsync();

        await Pedir(amb.Client, email);
        await Esperar(() => amb.Mailer.Calls >= 1);
        amb.Mailer.Throw = false;
        await Sentinela(amb);

        // Uma chamada para o pedido que falhou e uma para a sentinela: nenhum reenvio automático.
        Assert.Equal(2, amb.Mailer.Calls);
    }

    [Fact(Timeout = 120000)]
    public async Task T006_LimiteEstourado_202SemEnfileirar()
    {
        await using var amb = Criar();
        var (id, email, _) = await SeedUserAsync();

        for (var i = 0; i < 3; i++)
        {
            await Pedir(amb.Client, email);
        }

        await Esperar(() => amb.Mailer.Calls >= 3);
        var assinatura = await Assinatura(await Pedir(amb.Client, NewEmail("referencia")));
        var limitado = await Pedir(amb.Client, email); // 4.º pedido do mesmo e-mail na hora

        Assert.Equal(assinatura, await Assinatura(limitado));
        await Sentinela(amb);
        Assert.Equal(3, amb.Mailer.Sent.Count(s => s.Email == email));
        Assert.Contains("requests:Limitado", amb.Metrics.Calls);
    }

    [Fact(Timeout = 120000)]
    public async Task T006_RedisForaNoLimite_202SemEnfileirar()
    {
        var semRedis = ConnectionMultiplexer.Connect("127.0.0.1:1,abortConnect=false,connectTimeout=300,syncTimeout=300,asyncTimeout=300");
        await using var amb = Criar(extra: services => services.AddSingleton<IPasswordResetLimiter>(sp =>
            new RedisPasswordResetLimiter(semRedis, sp.GetRequiredService<PasswordResetSettings>(), sp.GetRequiredService<ILogger<RedisPasswordResetLimiter>>())));
        var (id, email, _) = await SeedUserAsync();

        var response = await Pedir(amb.Client, email);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(CorpoFixo, await response.Content.ReadAsStringAsync());
        await Task.Delay(1000);
        Assert.Equal(0, amb.Mailer.Calls);
        Assert.False(await CodeExistsAsync(id));
        Assert.Contains("requests:Limitado", amb.Metrics.Calls);
        await semRedis.DisposeAsync();
    }

    [Fact(Timeout = 120000)]
    public async Task T006_FilaCheia_DescartaERegistraLog()
    {
        await using var amb = Criar();
        var liberar = new TaskCompletionSource();
        var entrou = new TaskCompletionSource();
        amb.Mailer.Before = async () =>
        {
            entrou.TrySetResult();
            await liberar.Task;
        };

        // O trabalhador pega o primeiro e fica preso no envio; a fila enche com 100 e o 102.º é descartado.
        var (_, primeiro, _) = await SeedUserAsync();
        await Pedir(amb.Client, primeiro);
        await entrou.Task.WaitAsync(TimeSpan.FromSeconds(15));

        for (var i = 0; i < PasswordResetQueue.Capacity; i++)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await Pedir(amb.Client, NewEmail("fila"))).StatusCode);
        }

        var descartado = NewEmail("descartado");
        var response = await Pedir(amb.Client, descartado);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(CorpoFixo, await response.Content.ReadAsStringAsync());
        Assert.Contains(amb.Logs.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("fila cheia") && e.Text.Contains(EmailMask.Mask(descartado)));
        Assert.DoesNotContain(descartado, amb.Logs.All);
        liberar.SetResult();
    }

    // ---- T-026 (C6): tipo de mensagem na fila e modelos ----

    private static string Codigo() => "K7Q2-" + Random.Shared.Next(1000, 9999).ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact(Timeout = 120000)]
    public async Task T026_CadaTipo_ChegaAoDubleComOSeuModelo_EResetSegueIgual()
    {
        await using var amb = Criar();
        var (convite, troca, aviso) = (NewEmail("convite"), NewEmail("troca"), NewEmail("antigo"));
        var (codigoConvite, codigoTroca) = (Codigo(), Codigo());
        var trocadoEm = new DateTimeOffset(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);

        using (var scope = amb.Factory.Services.CreateScope())
        {
            var mail = scope.ServiceProvider.GetRequiredService<ITransactionalMail>();
            Assert.True(mail.SendingEnabled);
            mail.EnqueueCodeOrFail(MailMessageKind.InviteCode, convite, codigoConvite, TimeSpan.FromHours(72));
            mail.EnqueueCodeOrFail(MailMessageKind.EmailChangeCode, troca, codigoTroca, TimeSpan.FromMinutes(30));
            Assert.True(mail.TryEnqueueEmailChangedNotice(aviso, trocadoEm));
        }

        // RESET_CODE pela rota de sempre: continua no SendCodeAsync, sem passar pelos modelos novos.
        await Sentinela(amb);
        await Esperar(() => amb.Mailer.Messages.Count == 3);

        var porTipo = amb.Mailer.Messages.ToDictionary(m => m.Kind);
        Assert.Equal(3, porTipo.Count);

        var c = porTipo[MailMessageKind.InviteCode];
        Assert.Equal(convite, c.Email);
        Assert.Equal("Seu convite para o Portal Allvz", c.Content.Subject);
        Assert.Contains(codigoConvite, c.Content.Text);
        Assert.Contains(codigoConvite, c.Content.Html);
        Assert.Contains("vale por 72 horas", c.Content.Text);

        var t = porTipo[MailMessageKind.EmailChangeCode];
        Assert.Equal(troca, t.Email);
        Assert.Equal("Seu código para confirmar o novo e-mail no Portal Allvz", t.Content.Subject);
        Assert.Contains(codigoTroca, t.Content.Text);
        Assert.Contains("vale por 30 minutos", t.Content.Html);

        var a = porTipo[MailMessageKind.EmailChangedNotice];
        Assert.Equal(aviso, a.Email);
        Assert.Equal("O e-mail da sua conta no Portal Allvz foi alterado", a.Content.Subject);
        Assert.Contains("13/12/2026 às 12:00 (horário de Brasília)", a.Content.Text);

        Assert.DoesNotContain(amb.Mailer.Sent, s => s.Email == convite || s.Email == troca || s.Email == aviso);
        Assert.Contains("emails:InviteCode:Ok", amb.Metrics.Calls);
        Assert.Contains("emails:EmailChangeCode:Ok", amb.Metrics.Calls);
        Assert.Contains("emails:EmailChangedNotice:Ok", amb.Metrics.Calls);
    }

    [Fact(Timeout = 120000)]
    public async Task T026_FilaCheiaOuEnvioDesligado_503ErrSys002_EAvisoSoRegistra()
    {
        await using var amb = Criar();
        var liberar = new TaskCompletionSource();
        var entrou = new TaskCompletionSource();
        amb.Mailer.Before = async () =>
        {
            entrou.TrySetResult();
            await liberar.Task;
        };

        // O trabalhador fica preso no primeiro pedido de reset; a fila enche com 100 convites.
        var (_, primeiro, _) = await SeedUserAsync();
        await Pedir(amb.Client, primeiro);
        await entrou.Task.WaitAsync(TimeSpan.FromSeconds(15));

        using (var scope = amb.Factory.Services.CreateScope())
        {
            var mail = scope.ServiceProvider.GetRequiredService<ITransactionalMail>();
            for (var i = 0; i < PasswordResetQueue.Capacity; i++)
            {
                mail.EnqueueCodeOrFail(MailMessageKind.InviteCode, NewEmail("fila"), Codigo(), TimeSpan.FromHours(72));
            }

            var recusado = NewEmail("recusado");
            var ex = Assert.Throws<ApiErrorException>(() =>
                mail.EnqueueCodeOrFail(MailMessageKind.EmailChangeCode, recusado, Codigo(), TimeSpan.FromMinutes(30)));
            Assert.Equal("ERR-SYS-002", ex.Code);
            Assert.Contains(amb.Logs.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("fila cheia") && e.Text.Contains(EmailMask.Mask(recusado)));
            Assert.DoesNotContain(recusado, amb.Logs.All);

            // Aviso ao endereço antigo: melhor esforço, não lança.
            Assert.False(mail.TryEnqueueEmailChangedNotice(NewEmail("antigo"), DateTimeOffset.UtcNow));
            Assert.Contains("emails:EmailChangeCode:Falha", amb.Metrics.Calls);
            Assert.Contains("emails:EmailChangedNotice:Falha", amb.Metrics.Calls);
        }

        liberar.SetResult();

        // Envio desligado (interruptor falso, ou ligado sem chave/remetente): 503 sem enfileirar.
        foreach (var config in new[]
                 {
                     new Dictionary<string, string?> { [PasswordResetSettings.EnabledVariable] = "false" },
                     new Dictionary<string, string?> { [PasswordResetSettings.EnabledVariable] = "true", [PasswordResetSettings.PortalUrlVariable] = "https://portal.example.test" }
                 })
        {
            var settings = PasswordResetSettings.Resolve(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
            var queue = new PasswordResetQueue();
            var desligado = new TransactionalMail(queue, settings, new FakeMetrics(), new AuthContext(), NullLogger<TransactionalMail>.Instance);
            Assert.False(desligado.SendingEnabled);
            var ex = Assert.Throws<ApiErrorException>(() =>
                desligado.EnqueueCodeOrFail(MailMessageKind.InviteCode, NewEmail(), Codigo(), TimeSpan.FromHours(72)));
            Assert.Equal("ERR-SYS-002", ex.Code);
            Assert.False(desligado.TryEnqueueEmailChangedNotice(NewEmail(), DateTimeOffset.UtcNow));
            Assert.False(queue.Reader.TryRead(out _));
        }
    }
}
