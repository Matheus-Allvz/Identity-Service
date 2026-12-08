using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Config;
using IdentityService.Modules.M11Esquema;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Achados do QA E2E: A-02 (migração concorrente), A-03 (chave JWT inválida) e A-09 (timeout do banco).</summary>
[Trait("Fase", "QA")]
[Collection("SharedContainers")]
public class QaRobustezTests
{
    // Ambiente "de verdade" (não Development nem Testing), onde a chave é obrigatória e validada.
    private const string RealEnvironment = "Prod" + "uction";

    private readonly TestcontainersFixture _fixture;

    public QaRobustezTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private async Task<string> CreateDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_qa_{Guid.NewGuid():N}";
        await using (var c = new NpgsqlConnection(master))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", c);
            await cmd.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
    }

    // ---- A-02 ----

    [Fact(Timeout = 180000)]
    public async Task A02_SubidasSimultaneasEmBaseVazia_TodasSobemSemErro()
    {
        for (var round = 0; round < 3; round++)
        {
            var connStr = await CreateDatabaseAsync();
            var start = new TaskCompletionSource();
            var runs = Enumerable.Range(0, 3).Select(async _ =>
            {
                await start.Task;
                await SchemaMigrator.MigrateAsync(connStr);
            }).ToArray();
            start.SetResult();

            await Task.WhenAll(runs); // sem 42P07 em nenhuma

            await using var c = new NpgsqlConnection(connStr);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM \"__EFMigrationsHistory\"", c);
            // Cada migração entra uma única vez no histórico, seja qual for o total de migrações do assembly.
            var expected = typeof(IdentityService.Modules.M11Esquema.Persistence.IdentityDbContext).Assembly.GetTypes()
                .Count(t => !t.IsAbstract && t.IsSubclassOf(typeof(Microsoft.EntityFrameworkCore.Migrations.Migration)));
            Assert.Equal((long)expected, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
    }

    [Fact(Timeout = 120000)]
    public async Task A02_CaminhoSoLeitura_NaoTomaOLock()
    {
        var connStr = await CreateDatabaseAsync();
        await SchemaMigrator.MigrateAsync(connStr);

        // Com o lock de migração preso por outra conexão, o caminho sem pendência (e o AUTO_MIGRATE=false) segue.
        await using var holder = new NpgsqlConnection(connStr);
        await holder.OpenAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", holder))
        {
            hold.Parameters.AddWithValue("k", 0x1D3A71_0C0A11E5);
            await hold.ExecuteNonQueryAsync();
        }

        await SchemaMigrator.MigrateAsync(connStr).WaitAsync(TimeSpan.FromSeconds(20));
        await SchemaMigrator.MigrateAsync(connStr, autoMigrate: false).WaitAsync(TimeSpan.FromSeconds(20));
    }

    // ---- A-03 ----

    private static IHostEnvironment Env(string name) => new FakeEnvironment(name);

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "IdentityService";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static string RsaPem(int bits)
    {
        using var rsa = RSA.Create(bits);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    [Fact]
    public void A03_ChaveInvalida_ForaDeDevelopment_FalhaComMensagemSemExporAChave()
    {
        var garbage = "-----BEGIN PRIVATE KEY-----\nTUlJQ2RnSUJBREFOQmdrcWhraUc5dzBCQVFFRkFBU0N=\n-----END PRIVATE KEY-----";
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new SigningKeyProvider(Config(("JWT_RSA_PRIVATE_KEY_PEM", garbage)), Env(RealEnvironment)));
        Assert.Contains("JWT_RSA_PRIVATE_KEY_PEM", ex.Message);
        Assert.DoesNotContain("TUlJQ2Rn", ex.Message);
        Assert.Null(ex.InnerException);

        using var ec = ECDsa.Create();
        var notRsa = Assert.Throws<InvalidOperationException>(() =>
            new SigningKeyProvider(Config(("JWT_RSA_PRIVATE_KEY_PEM", ec.ExportPkcs8PrivateKeyPem())), Env(RealEnvironment)));
        Assert.Contains("RSA", notRsa.Message);

        var small = RsaPem(1024);
        var tooSmall = Assert.Throws<InvalidOperationException>(() =>
            new SigningKeyProvider(Config(("JWT_RSA_PRIVATE_KEY_PEM", small)), Env(RealEnvironment)));
        Assert.Contains("1024", tooSmall.Message);
        Assert.Contains("2048", tooSmall.Message);
        Assert.DoesNotContain("BEGIN", tooSmall.Message);
    }

    [Fact]
    public void A03_ChaveValida_EDevelopmentTestes_ContinuamIguais()
    {
        var provider = new SigningKeyProvider(Config(("JWT_RSA_PRIVATE_KEY_PEM", RsaPem(2048))), Env(RealEnvironment));
        Assert.NotEmpty(provider.Modulus);

        // Development e Testing mantêm o comportamento (chave pequena aceita, sem PEM gera uma).
        Assert.NotEmpty(new SigningKeyProvider(Config(("JWT_RSA_PRIVATE_KEY_PEM", RsaPem(1024))), Env("Development")).Modulus);
        Assert.NotEmpty(new SigningKeyProvider(Config(), Env("Testing")).Modulus);
        Assert.Throws<InvalidOperationException>(() => new SigningKeyProvider(Config(), Env(RealEnvironment)));
    }

    [Fact(Timeout = 90000)]
    public async Task A03_Processo_ComPemInvalida_EncerraNaSubidaComCodigo1()
    {
        var dll = typeof(Program).Assembly.Location;
        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = RealEnvironment;
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        psi.Environment["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        psi.Environment["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        psi.Environment["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        psi.Environment["JWT_RSA_PRIVATE_KEY_PEM"] = "SEGREDO-NAO-E-UMA-CHAVE-PEM";

        using var owned = OwnedProcess.Start(psi);
        var process = owned.Process;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(60000), "o processo deveria encerrar na subida");

        Assert.Equal(1, process.ExitCode);
        var output = await stderr + await stdout;
        Assert.Contains("Chave de assinatura inválida", output);
        Assert.DoesNotContain("SEGREDO-NAO-E-UMA-CHAVE-PEM", output);
    }

    [Fact(Timeout = 90000)]
    public async Task A03_Processo_ComPemInvalidaELogFormatJson_FalhaSaiComoLinhaJson()
    {
        var dll = typeof(Program).Assembly.Location;
        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = RealEnvironment;
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        psi.Environment["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        psi.Environment["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        psi.Environment["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        psi.Environment["JWT_RSA_PRIVATE_KEY_PEM"] = "SEGREDO-NAO-E-UMA-CHAVE-PEM";
        psi.Environment["LOG_FORMAT"] = "json";

        using var owned = OwnedProcess.Start(psi);
        var process = owned.Process;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(60000), "o processo deveria encerrar na subida");
        Assert.Equal(1, process.ExitCode);

        var errorOutput = (await stderr).Trim();
        await stdout;
        Assert.DoesNotContain("SEGREDO-NAO-E-UMA-CHAVE-PEM", errorOutput);
        var line = errorOutput.Split((char)10, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
        using var doc = System.Text.Json.JsonDocument.Parse(line);
        Assert.Equal("CRITICAL", doc.RootElement.GetProperty("level").GetString());
        Assert.Contains("Chave de assinatura inválida", doc.RootElement.GetProperty("message").GetString());
    }

    // ---- A-09 ----

    [Fact]
    public void A09_Timeouts_PadraoBaixoEConfiguravel()
    {
        var baseValues = new[] { ("DB_HOST", (string?)"rds.internal"), ("DB_NAME", "db"), ("DB_USER", "u"), ("DB_PASSWORD", "p") };

        var def = new NpgsqlConnectionStringBuilder(EnvironmentConfigResolver.ResolveRuntimePostgresConnectionString(Config(baseValues))!);
        Assert.Equal(5, def.Timeout);
        Assert.Equal(10, def.CommandTimeout);

        var custom = new NpgsqlConnectionStringBuilder(EnvironmentConfigResolver.ResolveRuntimePostgresConnectionString(
            Config(baseValues.Concat([("DB_CONNECT_TIMEOUT_SECONDS", (string?)"3"), ("DB_COMMAND_TIMEOUT_SECONDS", "20")]).ToArray()))!);
        Assert.Equal(3, custom.Timeout);
        Assert.Equal(20, custom.CommandTimeout);

        // O que já está escrito na connection string prevalece.
        var explicitCs = new NpgsqlConnectionStringBuilder(EnvironmentConfigResolver.ResolveRuntimePostgresConnectionString(
            Config(("DB_CONNECTION_STRING", "Host=h;Database=d;Timeout=30;Command Timeout=45")))!);
        Assert.Equal(30, explicitCs.Timeout);
        Assert.Equal(45, explicitCs.CommandTimeout);

        // Sem banco configurado, nada a fazer.
        Assert.Null(EnvironmentConfigResolver.ResolveRuntimePostgresConnectionString(Config()));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("601")]
    [InlineData("abc")]
    public void A09_TimeoutInvalido_ImpedeASubida(string value)
    {
        Assert.Throws<FormatException>(() => EnvironmentConfigResolver.ResolveRuntimePostgresConnectionString(
            Config(("DB_CONNECTION_STRING", "Host=h;Database=d"), ("DB_CONNECT_TIMEOUT_SECONDS", value))));
    }

    [Fact(Timeout = 90000)]
    public async Task A09_BancoInacessivel_LoginResponde503RapidoComErrSys002()
    {
        // 10.255.255.1 não responde: sem timeout curto o login esperaria dezenas de segundos.
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", "Host=10.255.255.1;Port=5432;Database=x;Username=x;Password=x");
            builder.UseSetting("DB_CONNECT_TIMEOUT_SECONDS", "2");
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
        });
        var client = factory.CreateClient();

        var stopwatch = Stopwatch.StartNew();
        var response = await client.PostAsync("/api/v1/auth/login",
            new StringContent("{\"email\":\"a@example.test\",\"password\":\"Senha#12345678\"}", Encoding.UTF8, "application/json"));
        stopwatch.Stop();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("ERR-SYS-002", await response.Content.ReadAsStringAsync());
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"levou {stopwatch.Elapsed.TotalSeconds:F1} s");
    }
}
