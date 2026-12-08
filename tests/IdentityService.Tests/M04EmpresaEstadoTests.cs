using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M14Eventos;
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

/// <summary>NEW-12 (ADR-17 §2): interruptores do EV-06 (T-002, tronco), sem infraestrutura.</summary>
[Trait("Fase", "NEW12")]
public class M04EmpresaEstadoSettingsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private const string E = EmpresaEventSettings.EnabledVariable;
    private const string L = EmpresaEventSettings.InitialLoadVariable;

    [Fact]
    public void T002_Interruptores_AusenteOuVazioDesliga_TrueFalseUmZeroAceitos()
    {
        foreach (var raw in new string?[] { null, "", "   ", "false", "FALSE", "0" })
        {
            var settings = EmpresaEventSettings.Resolve(Config((E, raw), (L, raw)));
            Assert.False(settings.Enabled);
            Assert.False(settings.InitialLoadRequested);
        }

        foreach (var raw in new[] { "true", "True", "1" })
        {
            var settings = EmpresaEventSettings.Resolve(Config((E, raw), (L, raw)));
            Assert.True(settings.Enabled);
            Assert.True(settings.InitialLoad);
            Assert.False(settings.InitialLoadIgnored);
        }

        // Valor fora da lista: falha citando só o nome, nunca o valor.
        foreach (var variable in new[] { E, L })
        {
            foreach (var raw in new[] { "talvez", "yes", "2", "on" })
            {
                var ex = Assert.Throws<InvalidOperationException>(() => EmpresaEventSettings.Resolve(Config((variable, raw))));
                Assert.Contains(variable, ex.Message);
                Assert.DoesNotContain(raw, ex.Message);
            }
        }
    }

    [Fact]
    public void T002_CargaInicial_SoValeComAPublicacaoLigada()
    {
        var semPublicacao = EmpresaEventSettings.Resolve(Config((L, "true")));
        Assert.False(semPublicacao.InitialLoad);
        Assert.True(semPublicacao.InitialLoadIgnored);

        var comPublicacao = EmpresaEventSettings.Resolve(Config((E, "1"), (L, "1")));
        Assert.True(comPublicacao.InitialLoad);
        Assert.False(comPublicacao.InitialLoadIgnored);

        var soPublicacao = EmpresaEventSettings.Resolve(Config((E, "true")));
        Assert.False(soPublicacao.InitialLoad);
        Assert.False(soPublicacao.InitialLoadIgnored);
    }
}

/// <summary>NEW-12 (T-002, tronco): subida real com os interruptores.</summary>
[Trait("Fase", "NEW12")]
[Collection("SharedContainers")]
public class M04EmpresaEstadoStartupTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M04EmpresaEstadoStartupTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Entries);
        public void Dispose() { }

        private sealed class CaptureLogger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    private WebApplicationFactory<Program> CreateFactory(CaptureProvider capture, params (string Key, string Value)[] settings) =>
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
            builder.ConfigureLogging(logging => logging.AddProvider(capture));
        });

    private async Task<string> EmpresaAtualizadaCountAsync()
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'", c);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    [Fact(Timeout = 120000)]
    public async Task T002_CargaSemPublicacao_AvisaENadaRoda_SemEv06Gravado()
    {
        // Carga pedida sem a publicação ligada: sobe, um aviso com os nomes das variáveis, nada roda.
        var capture = new CaptureProvider();
        await using (var factory = CreateFactory(capture, (EmpresaEventSettings.InitialLoadVariable, "true")))
        {
            Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/.well-known/jwks.json")).StatusCode);
            var settings = factory.Services.GetRequiredService<EmpresaEventSettings>();
            Assert.False(settings.InitialLoad);
        }

        var aviso = Assert.Single(capture.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains(EmpresaEventSettings.InitialLoadVariable));
        Assert.Contains(EmpresaEventSettings.EnabledVariable, aviso.Text);

        // Com os dois ligados: sem aviso, e nenhum EV-06 é gravado nesta etapa (a gravação é da T-004).
        var ligados = new CaptureProvider();
        await using (var factory = CreateFactory(ligados, (EmpresaEventSettings.EnabledVariable, "true"), (EmpresaEventSettings.InitialLoadVariable, "true")))
        {
            Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/.well-known/jwks.json")).StatusCode);
            Assert.True(factory.Services.GetRequiredService<EmpresaEventSettings>().InitialLoad);
        }

        Assert.DoesNotContain(ligados.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains(EmpresaEventSettings.InitialLoadVariable));
        Assert.Equal("0", await EmpresaAtualizadaCountAsync());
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
        psi.Environment["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        foreach (var (key, value) in settings)
        {
            psi.Environment[key] = value;
        }

        using var owned = OwnedProcess.Start(psi);
        var process = owned.Process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60000), "a subida deveria encerrar com o interruptor inválido");
        return (process.ExitCode, await stdout + await stderr);
    }

    [Fact(Timeout = 240000)]
    public async Task AC_005_3_InterruptorInvalido_FalhaASubidaSemOValor()
    {
        (string Variable, string Value)[] cases =
        [
            (EmpresaEventSettings.EnabledVariable, "valor-sigiloso-do-interruptor"),
            (EmpresaEventSettings.EnabledVariable, "yes"),
            (EmpresaEventSettings.InitialLoadVariable, "carga-sigilosa")
        ];

        foreach (var (variable, value) in cases)
        {
            var (exitCode, output) = await RunServiceAsync((variable, value));
            Assert.NotEqual(0, exitCode);
            Assert.Contains(variable, output);
            Assert.DoesNotContain(value, output);
        }
    }
}
