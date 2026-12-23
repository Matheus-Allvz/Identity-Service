using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M01Login;
using IdentityService.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Feature 007 (T-002): o serviço sobe e autentica só com PostgreSQL e Redis.</summary>
[Collection("SharedContainers")]
public class PessoalSemKafkaTests(TestcontainersFixture fixture)
{
    [Fact(Timeout = 120000)]
    [Trait("Category", "e2e")]
    public async Task AC_001_1_sobe_e_autentica_sem_variavel_kafka()
    {
        const string email = "sem.kafka@exemplo.test";
        var password = "Senha#Admin-" + Guid.NewGuid().ToString("N");
        var database = $"identity_pessoal_{Guid.NewGuid():N}";
        await using (var master = new NpgsqlConnection(fixture.GetConnectionString()))
        {
            await master.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", master);
            await create.ExecuteNonQueryAsync();
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        listener.Stop();

        // Processo real fora de Development e Testing: é onde as variáveis obrigatórias são exigidas.
        using var rsa = RSA.Create(2048);
        var psi = new ProcessStartInfo("dotnet", $"\"{typeof(Program).Assembly.Location}\"")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        foreach (var name in psi.Environment.Keys.Where(k => k.StartsWith("KAFKA_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            psi.Environment.Remove(name);
        }

        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["ASPNETCORE_URLS"] = url;
        psi.Environment["DB_CONNECTION_STRING"] =
            new NpgsqlConnectionStringBuilder(fixture.GetConnectionString()) { Database = database }.ConnectionString;
        psi.Environment["REDIS_CONNECTION_STRING"] = fixture.GetRedisConnectionString();
        psi.Environment["JWT_RSA_PRIVATE_KEY_PEM"] = rsa.ExportPkcs8PrivateKeyPem();
        psi.Environment[PlatformAdminBootstrapSettings.EmailVariable] = email;
        psi.Environment[PlatformAdminBootstrapSettings.PasswordHashVariable] = new PasswordHasher().HashPassword(password);

        using var owned = OwnedProcess.Start(psi);
        var process = owned.Process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        using var client = new HttpClient { BaseAddress = new Uri(url) };
        var deadline = DateTime.UtcNow.AddSeconds(90);
        HttpResponseMessage? response = null;
        while (response is null && DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                Assert.Fail($"o serviço encerrou na subida (código {process.ExitCode}): {await stdout}{await stderr}");
            }

            try
            {
                response = await client.PostAsync("/api/v1/auth/login",
                    new StringContent(JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"));
            }
            catch (HttpRequestException)
            {
                await Task.Delay(250);
            }
        }

        Assert.NotNull(response);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SegundoFator.CompletarAsync(client, response, email)).StatusCode);
    }

    [Fact]
    [Trait("Category", "unit")]
    public void AC_001_2_projeto_nao_referencia_confluent_kafka()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "IdentityService.slnx")))
        {
            directory = directory.Parent ?? throw new InvalidOperationException("raiz do repositório não encontrada");
        }

        var project = File.ReadAllText(Path.Combine(directory.FullName, "src", "IdentityService", "IdentityService.csproj"));

        Assert.DoesNotContain("Confluent.Kafka", project, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(typeof(Program).Assembly.GetReferencedAssemblies(),
            a => a.Name!.Contains("Kafka", StringComparison.OrdinalIgnoreCase));
    }
}
