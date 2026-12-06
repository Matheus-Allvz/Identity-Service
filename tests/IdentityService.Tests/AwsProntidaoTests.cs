using Confluent.Kafka;
using IdentityService.Modules.M00Transversal.Config;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Prontidão para a AWS: Kafka TLS/SASL, DB_SSLMODE e falha clara sem o schema.</summary>
[Trait("Fase", "F00")]
[Collection("SharedContainers")]
public class AwsProntidaoTests
{
    private readonly TestcontainersFixture _fixture;

    public AwsProntidaoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    // ---- Kafka ----

    [Fact]
    public void Kafka_SemVariaveis_NaoAlteraAConfiguracao()
    {
        var cfg = new ProducerConfig { BootstrapServers = "k:9092" };
        KafkaClientSettings.Apply(cfg, Config());
        Assert.Null(cfg.SecurityProtocol);
        Assert.Null(cfg.SaslMechanism);
        Assert.Null(cfg.SaslUsername);
        Assert.Null(cfg.SaslPassword);
        Assert.Null(cfg.SslCaLocation);
    }

    [Fact]
    public void Kafka_SaslSsl_ScramSha256_MapeiaTudo()
    {
        var cfg = new ProducerConfig();
        KafkaClientSettings.Apply(cfg, Config(
            ("KAFKA_SECURITY_PROTOCOL", "sasl_ssl"),
            ("KAFKA_SASL_MECHANISM", "SCRAM-SHA-256"),
            ("KAFKA_SASL_USERNAME", "svc"),
            ("KAFKA_SASL_PASSWORD", "s3cr3t"),
            ("KAFKA_SSL_CAFILE", "/etc/portal-certs/ca.crt")));
        Assert.Equal(SecurityProtocol.SaslSsl, cfg.SecurityProtocol);
        Assert.Equal(SaslMechanism.ScramSha256, cfg.SaslMechanism);
        Assert.Equal("svc", cfg.SaslUsername);
        Assert.Equal("s3cr3t", cfg.SaslPassword);
        Assert.Equal("/etc/portal-certs/ca.crt", cfg.SslCaLocation);
    }

    [Fact]
    public void Kafka_Ssl_ComCa_SemSasl()
    {
        var cfg = new ProducerConfig();
        KafkaClientSettings.Apply(cfg, Config(("KAFKA_SECURITY_PROTOCOL", "SSL"), ("KAFKA_SSL_CAFILE", "/ca.crt")));
        Assert.Equal(SecurityProtocol.Ssl, cfg.SecurityProtocol);
        Assert.Equal("/ca.crt", cfg.SslCaLocation);
        Assert.Null(cfg.SaslMechanism);
    }

    [Theory]
    [InlineData("TLS")]
    [InlineData("sasl")]
    public void Kafka_ProtocoloInvalido_Falha(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            KafkaClientSettings.Apply(new ProducerConfig(), Config(("KAFKA_SECURITY_PROTOCOL", value))));
        Assert.Contains("KAFKA_SECURITY_PROTOCOL", ex.Message);
    }

    [Fact]
    public void Kafka_MecanismoInvalido_Falha()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => KafkaClientSettings.Apply(new ProducerConfig(), Config(
            ("KAFKA_SECURITY_PROTOCOL", "SASL_SSL"), ("KAFKA_SASL_MECHANISM", "GSSAPI"))));
        Assert.Contains("KAFKA_SASL_MECHANISM", ex.Message);
    }

    [Fact]
    public void Kafka_SaslIncompleto_FalhaSemVazarSenha()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => KafkaClientSettings.Apply(new ProducerConfig(), Config(
            ("KAFKA_SECURITY_PROTOCOL", "SASL_SSL"), ("KAFKA_SASL_MECHANISM", "PLAIN"), ("KAFKA_SASL_PASSWORD", "topsecret"))));
        Assert.Contains("KAFKA_SASL_USERNAME", ex.Message);
        Assert.DoesNotContain("topsecret", ex.Message);
    }

    [Fact]
    public void Kafka_VariaveisSaslSemProtocoloSasl_Falha()
    {
        Assert.Throws<InvalidOperationException>(() => KafkaClientSettings.Apply(new ProducerConfig(), Config(
            ("KAFKA_SECURITY_PROTOCOL", "SSL"), ("KAFKA_SASL_USERNAME", "svc"))));
        Assert.Throws<InvalidOperationException>(() => KafkaClientSettings.Apply(new ProducerConfig(), Config(
            ("KAFKA_SECURITY_PROTOCOL", "PLAINTEXT"), ("KAFKA_SSL_CAFILE", "/ca.crt"))));
    }

    [Fact]
    public void Kafka_RegistroDoModulo_FalhaCedoComConfiguracaoInvalida()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddM14Eventos(Config(("KAFKA_SECURITY_PROTOCOL", "NOPE"))));
    }

    // ---- DB_SSLMODE ----

    private static NpgsqlConnectionStringBuilder Resolve(params (string Key, string? Value)[] extra)
    {
        var all = new List<(string, string?)> { ("DB_HOST", "rds.internal"), ("DB_NAME", "db"), ("DB_USER", "u"), ("DB_PASSWORD", "p") };
        all.AddRange(extra);
        return new NpgsqlConnectionStringBuilder(EnvironmentConfigResolver.ResolvePostgresConnectionString(Config(all.ToArray()))!);
    }

    [Fact]
    public void DbSslMode_SemVariavel_MantemPadraoDoNpgsql()
    {
        Assert.Equal(new NpgsqlConnectionStringBuilder().SslMode, Resolve().SslMode);
    }

    [Theory]
    [InlineData("require", SslMode.Require)]
    [InlineData("verify-full", SslMode.VerifyFull)]
    [InlineData("verify-ca", SslMode.VerifyCA)]
    [InlineData("disable", SslMode.Disable)]
    [InlineData("Prefer", SslMode.Prefer)]
    public void DbSslMode_DbSslmode_Respeitado(string value, SslMode expected)
    {
        Assert.Equal(expected, Resolve(("DB_SSLMODE", value)).SslMode);
    }

    [Fact]
    public void DbSslMode_PgSslmode_ComoAlternativa_EDbSslmodeTemPrioridade()
    {
        Assert.Equal(SslMode.Require, Resolve(("PGSSLMODE", "require")).SslMode);
        Assert.Equal(SslMode.VerifyFull, Resolve(("PGSSLMODE", "require"), ("DB_SSLMODE", "verify-full")).SslMode);
    }

    [Fact]
    public void DbSslMode_Invalido_Falha()
    {
        var ex = Assert.Throws<FormatException>(() => Resolve(("DB_SSLMODE", "talvez")));
        Assert.Contains("DB_SSLMODE", ex.Message);
        Assert.Throws<FormatException>(() => Resolve(("DB_SSLMODE", "99")));
    }

    // ---- Schema inexistente ----

    [Fact(Timeout = 120000)]
    public async Task Schema_Inexistente_FalhaClaraSemDdl()
    {
        var admin = new NpgsqlConnectionStringBuilder(_fixture.GetConnectionString()) { Pooling = false };
        var dbName = $"schema_{Guid.NewGuid():N}";
        await ExecAsync(admin.ConnectionString, $"CREATE DATABASE {dbName};");
        var conn = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = dbName, SearchPath = "usuarios,public" }.ConnectionString;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigrator.EnsureSchemaExistsAsync(conn, "usuarios"));
        Assert.Contains("schema 'usuarios' não existe", ex.Message);
        Assert.Contains("DDL dos DBAs", ex.Message);

        // Nada criado: sem histórico e sem tabelas no public.
        Assert.Equal(0L, await ScalarAsync(conn,
            "SELECT count(*) FROM information_schema.tables WHERE table_schema IN ('public','usuarios')"));

        // Sem DB_SCHEMA nada é checado; com o schema criado, passa.
        await SchemaMigrator.EnsureSchemaExistsAsync(conn, null);
        await ExecAsync(conn, "CREATE SCHEMA usuarios;");
        await SchemaMigrator.EnsureSchemaExistsAsync(conn, "usuarios");
    }

    private static async Task ExecAsync(string connStr, string sql)
    {
        await using var c = new NpgsqlConnection(connStr);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(string connStr, string sql)
    {
        await using var c = new NpgsqlConnection(connStr);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}
