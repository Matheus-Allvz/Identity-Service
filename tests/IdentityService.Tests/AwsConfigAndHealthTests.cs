using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Config;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

public class AwsConfigAndHealthTests
{
    private static IConfiguration BuildConfig(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void ResolvePostgres_Prioritizes_DbConnectionString()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DB_CONNECTION_STRING"] = "Host=direct;Database=db1",
            ["DB_HOST"] = "ignored-host",
            ["DATABASE_URL"] = "postgres://u:p@ignored:5432/db"
        });

        var result = EnvironmentConfigResolver.ResolvePostgresConnectionString(config);
        Assert.Equal("Host=direct;Database=db1", result);
    }

    [Fact]
    public void ResolvePostgres_BuildsFromDbHost_WithDefaultPortAndSchema()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DB_HOST"] = "rds.internal",
            ["DB_NAME"] = "portal_b2b",
            ["DB_USER"] = "app_user",
            ["DB_PASSWORD"] = "s3cr3t",
            ["DB_SCHEMA"] = "usuarios"
        });

        var result = EnvironmentConfigResolver.ResolvePostgresConnectionString(config);
        Assert.NotNull(result);

        var csb = new NpgsqlConnectionStringBuilder(result);
        Assert.Equal("rds.internal", csb.Host);
        Assert.Equal(5432, csb.Port);
        Assert.Equal("portal_b2b", csb.Database);
        Assert.Equal("app_user", csb.Username);
        Assert.Equal("s3cr3t", csb.Password);
        Assert.Equal("usuarios,public", csb.SearchPath);
    }

    [Fact]
    public void ResolvePostgres_BuildsFromDbHost_WithCustomPortAndNoSchema()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DB_HOST"] = "pg.local",
            ["DB_PORT"] = "5433",
            ["DB_NAME"] = "identity",
            ["DB_USER"] = "identity",
            ["DB_PASSWORD"] = "pwd"
        });

        var result = EnvironmentConfigResolver.ResolvePostgresConnectionString(config);
        Assert.NotNull(result);

        var csb = new NpgsqlConnectionStringBuilder(result);
        Assert.Equal("pg.local", csb.Host);
        Assert.Equal(5433, csb.Port);
        Assert.Null(csb.SearchPath);
    }

    [Theory]
    [InlineData("postgres://user1:pass%40123@db.aws.internal:5432/b2b?sslmode=Require", "usuarios", "db.aws.internal", 5432, "b2b", "user1", "pass@123", "usuarios,public", SslMode.Require)]
    [InlineData("postgresql://admin:secret@db.host/appdb", null, "db.host", 5432, "appdb", "admin", "secret", null, SslMode.Prefer)]
    public void ResolvePostgres_ParsesDatabaseUrl(
        string url,
        string? schema,
        string expectedHost,
        int expectedPort,
        string expectedDb,
        string expectedUser,
        string expectedPass,
        string? expectedSearchPath,
        SslMode expectedSslMode)
    {
        var values = new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = url
        };
        if (schema != null)
        {
            values["DB_SCHEMA"] = schema;
        }

        var config = BuildConfig(values);
        var result = EnvironmentConfigResolver.ResolvePostgresConnectionString(config);
        Assert.NotNull(result);

        var csb = new NpgsqlConnectionStringBuilder(result);
        Assert.Equal(expectedHost, csb.Host);
        Assert.Equal(expectedPort, csb.Port);
        Assert.Equal(expectedDb, csb.Database);
        Assert.Equal(expectedUser, csb.Username);
        Assert.Equal(expectedPass, csb.Password);
        Assert.Equal(expectedSearchPath, csb.SearchPath);
        if (url.Contains("sslmode=", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal(expectedSslMode, csb.SslMode);
        }
    }

    [Fact]
    public void ResolvePostgres_ReturnsNull_WhenUnconfigured()
    {
        var config = BuildConfig(new Dictionary<string, string?>());
        Assert.Null(EnvironmentConfigResolver.ResolvePostgresConnectionString(config));
    }

    [Fact]
    public void ResolveRedis_Prioritizes_RedisConnectionString()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["REDIS_CONNECTION_STRING"] = "direct-redis:6379",
            ["REDIS_HOST"] = "ignored-host",
            ["REDIS_URL"] = "redis://ignored:6379"
        });

        Assert.Equal("direct-redis:6379", EnvironmentConfigResolver.ResolveRedisConnectionString(config));
    }

    [Fact]
    public void ResolveRedis_BuildsFromRedisHost_WithAndWithoutPassword()
    {
        var withoutPassword = BuildConfig(new Dictionary<string, string?>
        {
            ["REDIS_HOST"] = "redis.internal"
        });
        Assert.Equal("redis.internal:6379", EnvironmentConfigResolver.ResolveRedisConnectionString(withoutPassword));

        var withPassword = BuildConfig(new Dictionary<string, string?>
        {
            ["REDIS_HOST"] = "redis.internal",
            ["REDIS_PORT"] = "6380",
            ["REDIS_PASSWORD"] = "my-secret"
        });
        Assert.Equal("redis.internal:6380,password=my-secret", EnvironmentConfigResolver.ResolveRedisConnectionString(withPassword));
    }

    [Theory]
    [InlineData("redis://cache.internal:6379", "cache.internal:6379")]
    [InlineData("redis://:s3cr3t@cache.internal:6380", "cache.internal:6380,password=s3cr3t")]
    [InlineData("rediss://default:tok%401@elasticache.aws:6379", "elasticache.aws:6379,user=default,password=tok@1,ssl=true")]
    public void ResolveRedis_ParsesRedisUrl(string url, string expected)
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["REDIS_URL"] = url
        });

        Assert.Equal(expected, EnvironmentConfigResolver.ResolveRedisConnectionString(config));
    }

    [Fact]
    public void TryGetListenPort_PortTemPrioridadeSobreHttpPortsDaImagem_UrlsExplicitaPrevalece()
    {
        var portOnly = BuildConfig(new Dictionary<string, string?> { ["PORT"] = "8101" });
        Assert.True(EnvironmentConfigResolver.TryGetListenPort(portOnly, out var port));
        Assert.Equal(8101, port);

        var withUrls = BuildConfig(new Dictionary<string, string?>
        {
            ["PORT"] = "8101",
            ["ASPNETCORE_URLS"] = "http://+:8080"
        });
        Assert.False(EnvironmentConfigResolver.TryGetListenPort(withUrls, out _));

        var withHttpPorts = BuildConfig(new Dictionary<string, string?>
        {
            ["PORT"] = "8101",
            ["ASPNETCORE_HTTP_PORTS"] = "8080"
        });
        // C-029: a imagem aspnet traz ASPNETCORE_HTTP_PORTS=8080; PORT (AWS: 8101) tem prioridade.
        Assert.True(EnvironmentConfigResolver.TryGetListenPort(withHttpPorts, out var imagePort));
        Assert.Equal(8101, imagePort);

        // Sem PORT, nada muda: vale a porta da imagem (8080 no compose e na VPS).
        var imageOnly = BuildConfig(new Dictionary<string, string?> { ["ASPNETCORE_HTTP_PORTS"] = "8080" });
        Assert.False(EnvironmentConfigResolver.TryGetListenPort(imageOnly, out _));

        var invalidPort = BuildConfig(new Dictionary<string, string?> { ["PORT"] = "abc" });
        Assert.False(EnvironmentConfigResolver.TryGetListenPort(invalidPort, out _));
    }

    [Fact]
    public void SigningKeyProvider_NormalizesEscapedNewlinesInPem()
    {
        using var rsa = RSA.Create(2048);
        var rawPem = rsa.ExportPkcs8PrivateKeyPem();
        var escapedPem = rawPem.Replace("\r\n", "\n").Replace("\n", "\\n");

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["JWT_KEY_ID"] = "aws-key-1",
            ["JWT_RSA_PRIVATE_KEY_PEM"] = escapedPem
        });

        var env = new StubHostEnvironment { EnvironmentName = Environments.Production };
        var provider = new SigningKeyProvider(config, env);

        Assert.Equal("aws-key-1", provider.KeyId);
        Assert.False(string.IsNullOrWhiteSpace(provider.Modulus));
        Assert.False(string.IsNullOrWhiteSpace(provider.Exponent));
    }

    [Fact]
    public async Task HealthEndpoint_Returns200Up()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("DB_CONNECTION_STRING", "");
                builder.UseSetting("REDIS_HOST", "localhost");
            });

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("UP", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact(Timeout = 60000)]
    public async Task HealthReady_DependenciaFora_RespondeSoOEstado_EODetalheVaiParaOLog()
    {
        const string dbPassword = "senha-do-banco-de-teste";
        const string redisPassword = "senha-do-redis-de-teste";
        var logs = new CaptureProvider();
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("DB_CONNECTION_STRING", $"Host=127.0.0.1;Port=1;Database=x;Username=u;Password={dbPassword};Timeout=2");
                builder.UseSetting("REDIS_CONNECTION_STRING", $"127.0.0.1:1,password={redisPassword},connectTimeout=500");
                builder.ConfigureLogging(l => l.AddProvider(logs));
            });

        var response = await factory.CreateClient().GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("""{"status":"DOWN","checks":{"database":"DOWN","redis":"DOWN"}}""", await response.Content.ReadAsStringAsync());
        Assert.Contains(logs.Lines, l => l.Contains("database indisponível ("));
        Assert.Contains(logs.Lines, l => l.Contains("redis indisponível (Redis"));
        Assert.DoesNotContain(logs.Lines, l => l.Contains(dbPassword) || l.Contains(redisPassword));
    }

    private sealed class CaptureProvider : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");
        public void Dispose() { }
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "IdentityService";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
