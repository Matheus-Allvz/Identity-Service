using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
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

/// <summary>NEW-13 (ADR-18 §2.8): configuração da recuperação de senha (T-002, tronco), sem infraestrutura.</summary>
[Trait("Fase", "NEW13")]
public class PasswordResetSettingsTests
{
    private const string Portal = "https://portal.example.test";

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    [Fact]
    public void T002_TudoAusente_DesligadoComOsPadroesDoAdr()
    {
        var settings = PasswordResetSettings.Resolve(Config());

        Assert.False(settings.Enabled);
        Assert.Null(settings.ApiKey);
        Assert.Null(settings.EmailFrom);
        Assert.False(settings.MailConfigured);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.CodeTtl);
        Assert.Equal(5, settings.MaxAttempts);
        Assert.Equal(3, settings.LimitPerEmail);
        Assert.Equal(10, settings.LimitPerIp);
        Assert.Equal(20, settings.LimitConfirmPerIp);
        Assert.Equal(200, settings.LimitGlobal);
        Assert.Equal([PasswordResetSettings.ApiKeyVariable, PasswordResetSettings.EmailFromVariable], settings.MissingMailVariables);
    }

    [Fact]
    public void T002_Numeros_DentroDaFaixaAceitos_ForaFalhaSoComONome()
    {
        foreach (var (variable, (_, min, max)) in PasswordResetSettings.Numbers)
        {
            Assert.NotNull(PasswordResetSettings.Resolve(Config((variable, min.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
            Assert.NotNull(PasswordResetSettings.Resolve(Config((variable, max.ToString(System.Globalization.CultureInfo.InvariantCulture)))));

            foreach (var raw in new[] { (min - 1).ToString(System.Globalization.CultureInfo.InvariantCulture), (max + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "abc", "1.5", "-3", " 7" })
            {
                var ex = Assert.Throws<InvalidOperationException>(() => PasswordResetSettings.Resolve(Config((variable, raw))));
                Assert.Contains(variable, ex.Message);
                Assert.DoesNotContain("abc", ex.Message);
            }
        }

        Assert.Equal(TimeSpan.FromMinutes(120), PasswordResetSettings.Resolve(Config((PasswordResetSettings.CodeTtlVariable, "120"))).CodeTtl);
    }

    [Fact]
    public void T002_Interruptor_TrueFalseUmZero_OutroValorFalhaSemOValor()
    {
        foreach (var raw in new string?[] { null, "", "  ", "false", "0" })
        {
            Assert.False(PasswordResetSettings.Resolve(Config((PasswordResetSettings.EnabledVariable, raw))).Enabled);
        }

        foreach (var raw in new[] { "true", "TRUE", "1" })
        {
            Assert.True(PasswordResetSettings.Resolve(Config((PasswordResetSettings.EnabledVariable, raw), (PasswordResetSettings.PortalUrlVariable, Portal))).Enabled);
        }

        foreach (var raw in new[] { "talvez", "yes", "on", "2" })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => PasswordResetSettings.Resolve(Config((PasswordResetSettings.EnabledVariable, raw))));
            Assert.Contains(PasswordResetSettings.EnabledVariable, ex.Message);
            Assert.DoesNotContain(raw, ex.Message);
        }
    }

    // ---- T-014d: endereço do portal ----

    [Theory]
    [InlineData("https://portal.example.test", "https://portal.example.test/convite")]
    [InlineData(" https://PORTAL.example.test/ ", "https://portal.example.test/convite")]
    [InlineData("https://portal.example.test:8443", "https://portal.example.test:8443/convite")]
    [InlineData("http://localhost:8100", "http://localhost:8100/convite")]
    public void T014d_EnderecoDoPortal_ViraODaTelaDeConvite(string portal, string invite)
    {
        foreach (var enabled in new[] { "true", "false" })
            Assert.Equal(invite, PasswordResetSettings.Resolve(Config(
                (PasswordResetSettings.EnabledVariable, enabled), (PasswordResetSettings.PortalUrlVariable, portal))).InviteUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void T014d_EnderecoDoPortalAusente_SoFalhaComOEnvioLigado(string? portal)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PasswordResetSettings.Resolve(Config(
            (PasswordResetSettings.EnabledVariable, "true"), (PasswordResetSettings.PortalUrlVariable, portal))));
        Assert.Contains("PORTAL_URL", ex.Message);
        Assert.Null(PasswordResetSettings.Resolve(Config((PasswordResetSettings.PortalUrlVariable, portal))).InviteUrl);
    }

    [Theory]
    [InlineData("portal.sigiloso.test")]
    [InlineData("/convite")]
    [InlineData("http://portal.sigiloso.test")]
    [InlineData("http://127.0.0.1:8100")]
    [InlineData("http://localhost.sigiloso.test")]
    [InlineData("ftp://portal.sigiloso.test")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://")]
    [InlineData("https://usuario:senha@portal.sigiloso.test")]
    [InlineData("https://@portal.sigiloso.test")]
    [InlineData("https://:@portal.sigiloso.test")]
    [InlineData("https://portal.sigiloso.test/?a=1")]
    [InlineData("https://portal.sigiloso.test/?")]
    [InlineData("https://portal.sigiloso.test/#x")]
    [InlineData("https://portal.sigiloso.test/convite")]
    public void T014d_EnderecoDoPortalInvalido_FalhaMesmoComOEnvioDesligadoSemOValor(string portal)
    {
        foreach (var enabled in new[] { "true", "false" })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => PasswordResetSettings.Resolve(Config(
                (PasswordResetSettings.EnabledVariable, enabled), (PasswordResetSettings.PortalUrlVariable, portal))));
            Assert.Contains("PORTAL_URL", ex.Message);
            Assert.DoesNotContain("sigiloso", ex.Message);
        }
    }

    [Fact]
    public async Task AC_007_4_ChaveERemetente_SoPorConfiguracao_ChaveNuncaNoTexto()
    {
        var key = "re_teste_" + Guid.NewGuid().ToString("N");
        const string from = "Remetente Teste <nao-responda@example.test>";
        var settings = PasswordResetSettings.Resolve(Config(
            (PasswordResetSettings.EnabledVariable, "true"), (PasswordResetSettings.PortalUrlVariable, Portal),
            (PasswordResetSettings.ApiKeyVariable, key), (PasswordResetSettings.EmailFromVariable, from)));

        Assert.Equal(key, settings.ApiKey);
        Assert.Equal(from, settings.EmailFrom);
        Assert.True(settings.MailConfigured);
        Assert.Empty(settings.MissingMailVariables);
        Assert.DoesNotContain(key, settings.ToString());
        Assert.DoesNotContain("example.test", settings.ToString());

        // As implementações padrão são inertes: não enviam nada.
        Assert.False(await new NoopPasswordResetMailer().SendCodeAsync("a@example.test", "ABCD-1234"));
    }
}

/// <summary>NEW-13 (T-002, tronco): subida real com a configuração da recuperação de senha.</summary>
[Trait("Fase", "NEW13")]
[Collection("SharedContainers")]
public class PasswordResetConfigTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public PasswordResetConfigTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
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

    private WebApplicationFactory<Program> CreateFactory(string connectionString, CaptureProvider? capture, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", connectionString);
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services => services.AddSingleton<ISigningKey>(_signingKey));
            if (capture != null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(capture));
            }
        });

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<string> NewDatabaseAsync()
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
        return cs;
    }

    // Conta da plataforma (sem tenant) com senha conhecida, gerada no teste.
    private static async Task<(string Email, string Password)> SeedUserAsync(string cs)
    {
        var email = $"conta.{Guid.NewGuid():N}@example.test";
        var password = "Senha#Teste-" + Guid.NewGuid().ToString("N");
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, created_at, updated_at) " +
            "VALUES (gen_random_uuid(), @e, @h, 'Conta Teste', 'ACTIVE', 'PLATFORM_ADMIN', 0, false, now(), now())", c);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(password));
        await cmd.ExecuteNonQueryAsync();
        return (email, password);
    }

    // Login, refresh, EP-16 e logout, com o status e o código de erro de cada um.
    private static async Task<string> FluxoAtualAsync(HttpClient client, string email, string password)
    {
        var results = new List<string>();

        var wrong = await client.PostAsync("/api/v1/auth/login", Json(new { email, password = password + "x" }));
        results.Add($"login-errado:{(int)wrong.StatusCode}");

        var login = await SegundoFator.EntrarAsync(client, email, password);
        results.Add($"login:{(int)login.StatusCode}");
        using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var refreshToken = loginDoc.RootElement.GetProperty("refresh_token").GetString()!;

        var refresh = await client.PostAsync("/api/v1/auth/refresh", Json(new { refresh_token = refreshToken }));
        results.Add($"refresh:{(int)refresh.StatusCode}");
        using var refreshDoc = JsonDocument.Parse(await refresh.Content.ReadAsStringAsync());
        var accessToken = refreshDoc.RootElement.GetProperty("access_token").GetString()!;

        // EP-16 numa conta sem troca pendente: 401, como hoje.
        var change = await client.PostAsync("/api/v1/auth/change-password",
            Json(new { email, current_password = password, new_password = "Outra#Senha-" + Guid.NewGuid().ToString("N") }));
        results.Add($"ep16:{(int)change.StatusCode}");

        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout") { Content = Json(new { }) };
        logoutRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var logout = await client.SendAsync(logoutRequest);
        results.Add($"logout:{(int)logout.StatusCode}");

        // EP-24 (T-006) desligado: 202 com o corpo fixo, sem enviar nada.
        var request = await client.PostAsync("/api/v1/auth/password-reset/request", Json(new { email }));
        results.Add($"ep24:{(int)request.StatusCode}");

        return string.Join(",", results);
    }

    [Fact(Timeout = 180000)]
    public async Task AC_008_6_FuncionalidadeDesligada_LoginEp16RefreshELogoutComoHoje()
    {
        const string expected = "login-errado:401,login:200,refresh:200,ep16:401,logout:204,ep24:202";

        // Tudo ausente (padrão) e desligado explicitamente: as rotas atuais respondem igual.
        foreach (var settings in new[]
                 {
                     Array.Empty<(string, string)>(),
                     new[] { (PasswordResetSettings.EnabledVariable, "false") }
                 })
        {
            var cs = await NewDatabaseAsync();
            var (email, password) = await SeedUserAsync(cs);
            await using var factory = CreateFactory(cs, null, settings);
            var client = factory.CreateClient();

            Assert.Equal(expected, await FluxoAtualAsync(client, email, password));
            Assert.False(factory.Services.GetRequiredService<PasswordResetSettings>().Enabled);
            Assert.IsType<NoopPasswordResetMailer>(factory.Services.GetRequiredService<IPasswordResetMailer>());
            Assert.IsType<NoopPasswordChangedNotifier>(factory.Services.GetRequiredService<IPasswordChangedNotifier>());
            Assert.IsType<TelemetryPasswordResetMetrics>(factory.Services.GetRequiredService<IPasswordResetMetrics>());
        }
    }

    [Fact(Timeout = 120000)]
    public async Task T002_LigadaSemRemetente_AvisaSemAChaveNoLogDeSubida()
    {
        var key = "re_teste_sigiloso_" + Guid.NewGuid().ToString("N");
        var capture = new CaptureProvider();
        await using (var factory = CreateFactory(_fixture.GetConnectionString(), capture,
                         (PasswordResetSettings.EnabledVariable, "true"), (PasswordResetSettings.PortalUrlVariable, "https://portal.example.test"),
                         (PasswordResetSettings.ApiKeyVariable, key)))
        {
            Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/.well-known/jwks.json")).StatusCode);
        }

        var aviso = Assert.Single(capture.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("Recuperação de senha"));
        Assert.Contains(PasswordResetSettings.EmailFromVariable, aviso.Text);
        Assert.DoesNotContain(PasswordResetSettings.ApiKeyVariable, aviso.Text); // a chave está presente; só o que falta é citado
        Assert.DoesNotContain(key, capture.All);
    }

    private async Task<(int ExitCode, string Output)> RunServiceAsync(params (string Key, string Value)[] settings)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{typeof(Program).Assembly.Location}\"")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Prod" + "uction";
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        psi.Environment["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        psi.Environment["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        foreach (var (key, value) in settings)
        {
            psi.Environment[key] = value;
        }

        using var owned = OwnedProcess.Start(psi);
        var process = owned.Process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60000), "a subida deveria encerrar com a configuração inválida");
        return (process.ExitCode, await stdout + await stderr);
    }

    [Fact(Timeout = 240000)]
    public async Task AC_008_4_InterruptorInvalido_FalhaASubidaSemOValor()
    {
        var key = "re_teste_sigiloso_" + Guid.NewGuid().ToString("N");
        (string Variable, string Value)[] cases =
        [
            (PasswordResetSettings.EnabledVariable, "valor-sigiloso-do-interruptor"),
            (PasswordResetSettings.EnabledVariable, "yes"),
            (PasswordResetSettings.CodeTtlVariable, "999"),
            (PasswordResetSettings.PortalUrlVariable, "http://portal.sigiloso.test"),
            (PasswordResetSettings.LimitGlobalVariable, "limite-sigiloso")
        ];

        foreach (var (variable, value) in cases)
        {
            // A chave presente em todas as subidas: nunca pode aparecer na saída.
            var (exitCode, output) = await RunServiceAsync((PasswordResetSettings.ApiKeyVariable, key), (variable, value));
            Assert.NotEqual(0, exitCode);
            Assert.Contains(variable, output);
            Assert.DoesNotContain(value, output);
            Assert.DoesNotContain(key, output);
        }

        // T-014d: envio ligado sem o endereço do portal.
        var (code, semPortal) = await RunServiceAsync((PasswordResetSettings.ApiKeyVariable, key), (PasswordResetSettings.EnabledVariable, "true"));
        Assert.NotEqual(0, code);
        Assert.Contains("PORTAL_URL", semPortal);
        Assert.DoesNotContain(key, semPortal);
    }
}
