using System.Net;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Gestão de usuários, T-032: origem da sessão (<c>refresh_token.origin_ip</c> = IP do login, premissa Q-2), REQ-012.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M02OrigemSessaoTests
{
    private const string Password = "Senha#Origem-2026";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M02OrigemSessaoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplicationFactory<Program> Criar() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(_signingKey));
        });

    private async Task<(Guid Id, string Email)> SeedAsync()
    {
        var id = Guid.NewGuid();
        var email = $"origem.{id:N}@example.test";
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, " +
            "must_change_password, created_at, updated_at) VALUES (@id, @e, @h, 'Conta Teste', 'ACTIVE', 'NONE', 0, false, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(Password));
        await cmd.ExecuteNonQueryAsync();
        return (id, email);
    }

    private async Task<List<(string Status, string? OriginIp)>> FamilyAsync(Guid userId)
    {
        var rows = new List<(string, string?)>();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT status::text, origin_ip FROM refresh_token WHERE user_id = @id ORDER BY created_at, id", c);
        cmd.Parameters.AddWithValue("id", userId);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));
        }

        return rows;
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object body, string ip)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Forwarded-For", ip);
        var response = await client.SendAsync(req);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"esperado 200, veio {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    // Login novo grava o IP do pedido na família; o refresh, vindo de outro IP, copia a origem do login.
    [Fact(Timeout = 120000)]
    public async Task LoginGravaOriginIp_RefreshMantemOrigemDoLogin()
    {
        var conta = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();

        var login = await PostAsync(client, "/api/v1/auth/login", new { email = conta.Email, password = Password }, "203.0.113.7");
        var (status, origin) = Assert.Single(await FamilyAsync(conta.Id));
        Assert.Equal("ACTIVE", status);
        Assert.Equal("203.0.113.7", origin);

        await PostAsync(client, "/api/v1/auth/refresh", new { refresh_token = login.GetProperty("refresh_token").GetString() }, "198.51.100.9");
        var familia = await FamilyAsync(conta.Id);
        Assert.Equal(2, familia.Count);
        Assert.Equal(("CONSUMED", "203.0.113.7"), familia[0]);
        Assert.Equal(("ACTIVE", "203.0.113.7"), familia[1]);
    }
}
