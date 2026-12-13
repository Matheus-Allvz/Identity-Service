using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Gestão de usuários, T-019 (C12, ADR-24): EV-07 <c>usuario_atualizado</c> atrás de <c>USUARIO_EVENT_ENABLED</c>.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M14EventoUsuarioAtualizadoTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M14EventoUsuarioAtualizadoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private static IConfiguration Config(string? value) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            value == null ? [] : new Dictionary<string, string?> { [UsuarioEventSettings.EnabledVariable] = value }).Build();

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("1", true)]
    public void Interruptor_AusenteOuVazioDesligado_AceitaTrueFalse10(string? raw, bool esperado)
    {
        Assert.Equal(esperado, UsuarioEventSettings.Resolve(Config(raw)).Enabled);
    }

    [Fact]
    public void Interruptor_ValorInvalido_FalhaCitandoSoONome()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => UsuarioEventSettings.Resolve(Config("talvez-segredo")));
        Assert.Contains(UsuarioEventSettings.EnabledVariable, ex.Message);
        Assert.DoesNotContain("talvez-segredo", ex.Message);
    }

    private async Task<Guid> SeedAsync(string status, string role = "NONE")
    {
        var id = Guid.NewGuid();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, " +
            "must_change_password, created_at, updated_at) VALUES (@id, @e, @h, 'Nome Pessoal Teste', @s, @r, 0, false, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", $"evento.{id:N}@example.test");
        cmd.Parameters.AddWithValue("h", new IdentityService.Modules.M01Login.PasswordHasher().HashPassword("Senha#Teste-123456"));
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("r", role);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<List<(string Topic, string Key, string Payload)>> OutboxAsync(Guid userId)
    {
        var rows = new List<(string, string, string)>();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT topic, partition_key, payload::text FROM outbox_message WHERE topic = 'usuario_atualizado' AND partition_key = @k", c);
        cmd.Parameters.AddWithValue("k", userId.ToString("D"));
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        return rows;
    }

    private WebApplicationFactory<Program> Criar(string? enabled) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            if (enabled != null)
            {
                builder.UseSetting(UsuarioEventSettings.EnabledVariable, enabled);
            }

            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(_signingKey));
        });

    private string AdminToken(Guid userId)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(userId, Guid.NewGuid(), PlatformRole.PLATFORM_ADMIN, ViewMode.NONE,
            null, null, [], null, [], [], null)).AccessToken;
    }

    private async Task<HttpStatusCode> ExcluirAsync(WebApplicationFactory<Program> factory, Guid admin, Guid alvo)
    {
        var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/users/{alvo:D}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken(admin));
        return (await factory.CreateClient().SendAsync(req)).StatusCode;
    }

    // ---- AC-005.8: só com o interruptor ligado ----

    [Theory(Timeout = 120000)]
    [InlineData(null)]
    [InlineData("false")]
    public async Task AC_005_8_InterruptorDesligado_ExclusaoNaoGravaNada(string? enabled)
    {
        var admin = await SeedAsync("ACTIVE", "PLATFORM_ADMIN");
        var alvo = await SeedAsync("ACTIVE");
        await using var factory = Criar(enabled);

        Assert.Equal(HttpStatusCode.NoContent, await ExcluirAsync(factory, admin, alvo));

        Assert.Empty(await OutboxAsync(alvo));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_8_InterruptorLigado_ExclusaoGravaDeletedSemDadoPessoal()
    {
        var admin = await SeedAsync("ACTIVE", "PLATFORM_ADMIN");
        var alvo = await SeedAsync("ACTIVE");
        await using var factory = Criar("true");

        Assert.Equal(HttpStatusCode.NoContent, await ExcluirAsync(factory, admin, alvo));

        var linhas = await OutboxAsync(alvo);
        var linha = Assert.Single(linhas);
        using var doc = JsonDocument.Parse(linha.Payload);
        var root = doc.RootElement;
        Assert.Equal("usuario_atualizado", root.GetProperty("eventType").GetString());
        Assert.Equal(alvo.ToString("D"), root.GetProperty("user_id").GetString());
        Assert.Equal("DELETED", root.GetProperty("status").GetString());
        Assert.Equal(1, root.GetProperty("schema_version").GetInt32());
        Assert.Equal("DELETED", root.GetProperty("payload").GetProperty("change").GetString());
        Assert.DoesNotContain("example.test", linha.Payload);
        Assert.DoesNotContain("Nome Pessoal", linha.Payload);
    }

    // ---- AC-005.14: no RESTORED, status é o restaurado (ADR-26) ----

    [Theory(Timeout = 120000)]
    [InlineData("SUSPENDED")]
    [InlineData("ACTIVE")]
    public async Task AC_005_14_Restored_TrazOStatusRestauradoEPayloadSemCampoPessoal(string restaurado)
    {
        var alvo = await SeedAsync(restaurado);
        var auth = new AuthContext { BypassTenantFilter = true, UserId = Guid.NewGuid() };
        await using var db = _fixture.CreateDbContext(auth);
        var outbox = new EventOutbox(db, auth, _signingKey, TimeProvider.System,
            usuarioEvent: new UsuarioEventSettings(true));

        Assert.NotNull(outbox.EnqueueUserUpdated(alvo, restaurado, "RESTORED"));
        await db.SaveChangesAsync();

        var linha = Assert.Single(await OutboxAsync(alvo));
        using var doc = JsonDocument.Parse(linha.Payload);
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("RESTORED", payload.GetProperty("change").GetString());
        Assert.Equal(restaurado, payload.GetProperty("status").GetString());
        var campos = payload.EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.DoesNotContain("email", campos);
        Assert.DoesNotContain("name", campos);
        Assert.DoesNotContain("password", campos);
    }

    [Fact]
    public async Task EnqueueUserUpdated_Desligado_DevolveNullENaoAdicionaLinha()
    {
        var auth = new AuthContext { BypassTenantFilter = true, UserId = Guid.NewGuid() };
        await using var db = _fixture.CreateDbContext(auth);
        var outbox = new EventOutbox(db, auth, _signingKey, TimeProvider.System);

        Assert.Null(outbox.EnqueueUserUpdated(Guid.NewGuid(), "ACTIVE", "RESTORED"));
        Assert.Empty(db.ChangeTracker.Entries<IdentityService.Modules.M11Esquema.Persistence.Entities.OutboxMessage>());
    }
}
