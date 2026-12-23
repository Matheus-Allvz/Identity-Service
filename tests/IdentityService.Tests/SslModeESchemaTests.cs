using IdentityService.Modules.M00Transversal.Config;
using IdentityService.Modules.M11Esquema;
using IdentityService.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>DB_SSLMODE e falha clara quando o schema de DB_SCHEMA não existe.</summary>
[Trait("Fase", "F00")]
[Collection("SharedContainers")]
public class SslModeESchemaTests
{
    private readonly TestcontainersFixture _fixture;

    public SslModeESchemaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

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

    private static SslMode ResolveUrl(string query) => new NpgsqlConnectionStringBuilder(
        EnvironmentConfigResolver.ResolvePostgresConnectionString(Config(("DATABASE_URL", "postgres://u:p@db.example.test:5432/db" + query)))!).SslMode;

    [Theory]
    [InlineData("?sslmode=verify-full", SslMode.VerifyFull)]
    [InlineData("?application_name=x&sslmode=verify-ca", SslMode.VerifyCA)]
    [InlineData("?sslmode=Require", SslMode.Require)]
    [InlineData("?sslmode=", SslMode.Prefer)] // vazia vale como ausente, igual a DB_SSLMODE
    public void DatabaseUrl_Sslmode_AceitaOsNomesDoLibpq(string query, SslMode expected) => Assert.Equal(expected, ResolveUrl(query));

    [Theory]
    [InlineData("?sslmode=talvez")]
    [InlineData("?sslmode=99")]
    public void DatabaseUrl_SslmodeInvalido_FalhaSemMostrarASenha(string query)
    {
        var ex = Assert.Throws<FormatException>(() => ResolveUrl(query));
        Assert.Contains("DATABASE_URL", ex.Message);
        Assert.DoesNotContain("u:p@", ex.Message);
    }

    [Theory]
    [InlineData("?sslrootcert=/ca.pem")]
    [InlineData("?sslmode=require&options=-csearch_path%3Doutro")]
    [InlineData("?ssl%20mode=require")]
    [InlineData("?require")]
    public void DatabaseUrl_ParametroDesconhecido_FalhaSemMostrarASenha(string query)
    {
        var ex = Assert.Throws<FormatException>(() => ResolveUrl(query));
        Assert.Contains("DATABASE_URL", ex.Message);
        Assert.Contains("sslmode", ex.Message);
        Assert.DoesNotContain("u:p@", ex.Message);
        Assert.DoesNotContain(query, ex.Message);
    }

    [Fact]
    public void DatabaseUrl_ApplicationName_ChegaAConexao() => Assert.Equal("portal", new NpgsqlConnectionStringBuilder(
        EnvironmentConfigResolver.ResolvePostgresConnectionString(Config(("DATABASE_URL", "postgres://u:p@db.example.test/db?application_name=portal")))!).ApplicationName);

    // ---- nome de DB_SCHEMA ----

    [Theory]
    [InlineData("Usuarios")] // o banco procuraria "usuarios"
    [InlineData("meu-schema")]
    [InlineData("1schema")]
    [InlineData("a b")]
    [InlineData("a,b")]
    [InlineData("usuários")]
    [InlineData("\"usuarios\"")]
    [InlineData("usuarios\npublic")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234")] // 64: o banco corta em 63
    public void DbSchema_QueOBancoNaoUsariaIgual_Falha(string schema)
    {
        foreach (var origem in new[] { ("DB_HOST", "db.example.test"), ("DATABASE_URL", "postgres://u:p@db.example.test/db") })
        {
            var ex = Assert.Throws<FormatException>(() => EnvironmentConfigResolver.ResolvePostgresConnectionString(Config(origem, ("DB_SCHEMA", schema))));
            Assert.Contains("DB_SCHEMA", ex.Message);
        }
    }

    [Theory]
    [InlineData("usuarios")]
    [InlineData("_identidade_2")]
    [InlineData(" usuarios ")] // aparado, como as outras variáveis
    [InlineData("a23456789012345678901234567890123456789012345678901234567890123")]
    public void DbSchema_Simples_Vale(string schema) => Assert.Equal($"{schema.Trim()},public", Resolve(("DB_SCHEMA", schema)).SearchPath);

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
        Assert.Contains("crie o schema antes de subir", ex.Message);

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
