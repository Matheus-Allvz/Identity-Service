using System.Net;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M03Contexto;
using IdentityService.Modules.M06Impersonation;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-08: gerador de senha temporária e TTL (T-004). Os testes de troca de senha entram nas tarefas seguintes.</summary>
[Trait("Fase", "NEW08")]
[Collection("SharedContainers")]
public class M01TrocaSenhaTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    public M01TrocaSenhaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplication CreateTestApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);

        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM01Login();
        builder.Services.AddM02Refresh();
        builder.Services.AddM03Contexto();
        builder.Services.AddM06Impersonation();
        builder.Services.AddM07Chaves();
        builder.Services.AddM08Acessos();
        builder.Services.AddM09Logout();
        builder.Services.AddM11Esquema(builder.Configuration);
        builder.Services.AddM13Isolamento();
        builder.Services.AddM14Eventos(builder.Configuration);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM02Refresh();
        app.MapM03Contexto();
        app.MapM06Impersonation();
        app.MapM07Chaves();
        app.MapM09Logout();
        return app;
    }

    /// <summary>Cria a conta com troca pendente pela IF-02.2, em transação própria do teste (sem o EP-15).</summary>
    private static async Task<(Guid UserId, string Email, string Password)> CreatePendingAccountAsync(WebApplication app, string email)
    {
        using var scope = app.Services.CreateScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<IUserAccountProvisioner>();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var created = provisioner.CreateUserAccount(email, "Pessoa Cadastrada", "TEMPORARY_PASSWORD");
        await db.SaveChangesAsync();
        return (created.UserId, email, created.TemporaryPassword);
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string password) =>
        client.PostAsync("/api/v1/auth/login",
            new StringContent(JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"));

    private static async Task<string> CodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(int Attempts, string Status)> StateAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        var u = await db.UserAccounts.AsNoTracking().SingleAsync(x => x.Id == userId);
        return (u.FailedLoginAttempts, u.Status.ToString());
    }

    private async Task AssertNoSessionAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        Assert.False(await db.RefreshTokens.AnyAsync(t => t.UserId == userId), "nenhuma família/token deve ser criada");
        Assert.False(await db.AuthAuditLogs.AnyAsync(l => l.UserId == userId && l.EventType == AuditEventType.LOGIN_SUCCESS));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_10_Login_SenhaTemporariaValida403Err011_Vencida401()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, password) = await CreatePendingAccountAsync(app, "pendente@example.test");

        // Dentro da validade: 403 ERR-AUTH-011, contador zerado, sem token.
        await ExecAsync($"UPDATE user_account SET failed_login_attempts = 2 WHERE id = '{userId}'");
        var valid = await LoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.Forbidden, valid.StatusCode);
        Assert.Equal("ERR-AUTH-011", await CodeAsync(valid));
        Assert.Equal("application/problem+json", valid.Content.Headers.ContentType?.MediaType);
        Assert.Equal((0, "ACTIVE"), await StateAsync(userId));
        await AssertNoSessionAsync(userId);

        // Vencida: 401 ERR-AUTH-001, contador NÃO incrementado.
        await ExecAsync($"UPDATE user_account SET failed_login_attempts = 2 WHERE id = '{userId}'");
        _timeProvider.Advance(TimeSpan.FromHours(72) + TimeSpan.FromSeconds(1));
        var expired = await LoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal("ERR-AUTH-001", await CodeAsync(expired));
        Assert.Equal((2, "ACTIVE"), await StateAsync(userId));
        await AssertNoSessionAsync(userId);

        // Senha errada em conta pendente segue a rotina normal (contador incrementa).
        var wrong = await LoginAsync(client, email, "SenhaErrada123!xyz");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal((3, "ACTIVE"), await StateAsync(userId));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_10b_Login_ContaLockedOuSuspensaComTrocaPendente_ErroDoEstado()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, password) = await CreatePendingAccountAsync(app, "estado@example.test");

        // LOCKED dentro do prazo: 401 ERR-AUTH-001, mesmo com a senha certa.
        await ExecAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_timeProvider.GetUtcNow().AddMinutes(10):O}' WHERE id = '{userId}'");
        var locked = await LoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal("ERR-AUTH-001", await CodeAsync(locked));

        // SUSPENDED com senha certa: 403 ERR-AUTH-004 (vem antes da troca pendente).
        await ExecAsync($"UPDATE user_account SET status = 'SUSPENDED', failed_login_attempts = 0, locked_until = NULL WHERE id = '{userId}'");
        var suspended = await LoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
        Assert.Equal("ERR-AUTH-004", await CodeAsync(suspended));
        await AssertNoSessionAsync(userId);
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Login_ContaSemTrocaPendente_ComportamentoInalterado()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var userId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.UserAccounts.Add(new UserAccount
            {
                Id = userId,
                Email = "normal@example.test",
                PasswordHash = new PasswordHasher().HashPassword("PasswordSegura123!"),
                Name = "Conta Normal",
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        await using var app = CreateTestApp();
        await app.StartAsync();
        var response = await LoginAsync(app.GetTestClient(), "normal@example.test", "PasswordSegura123!");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("access_token").GetString()));
        await using var check = _fixture.CreateDbContext();
        Assert.True(await check.RefreshTokens.AnyAsync(t => t.UserId == userId));
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_LoginFailed_MetadataContinuaVazio()
    {
        await _fixture.CleanDatabaseAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, password) = await CreatePendingAccountAsync(app, "meta@example.test");

        await LoginAsync(client, email, "SenhaErrada123!xyz"); // senha errada
        await LoginAsync(client, email, password);              // temporária válida (403)
        _timeProvider.Advance(TimeSpan.FromHours(73));
        await LoginAsync(client, email, password);              // temporária vencida (401)

        await using var db = _fixture.CreateDbContext();
        var failed = await db.AuthAuditLogs.AsNoTracking()
            .Where(l => l.UserId == userId && l.EventType == AuditEventType.LOGIN_FAILED).ToListAsync();
        Assert.Equal(3, failed.Count);
        Assert.All(failed, l => Assert.Equal("{}", l.Metadata));
    }

    private static IConfiguration Config(string? ttl)
    {
        var values = new Dictionary<string, string?>();
        if (ttl != null)
        {
            values[TemporaryPasswordTtl.VariableName] = ttl;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void NEW08_GeradorSenhaTemporaria_CumprePoliticaEVaria()
    {
        var generator = new TemporaryPasswordGenerator([new RandomTemporaryPasswordStrategy()]);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < 1000; i++)
        {
            var p = generator.Generate("TEMPORARY_PASSWORD");

            Assert.Equal(20, p.Length);
            Assert.InRange(p.Length, 12, 128);
            Assert.Contains(p, char.IsUpper);
            Assert.Contains(p, char.IsLower);
            Assert.Contains(p, char.IsDigit);
            Assert.Contains(p, c => !char.IsLetterOrDigit(c));
            Assert.DoesNotContain(p, c => "\"'\\ 0O1lI".Contains(c));
            Assert.True(seen.Add(p), "senha repetida");
        }

        Assert.Throws<ArgumentException>(() => generator.Generate("EMAIL_INVITE"));
        Assert.Throws<ArgumentException>(() => generator.Generate(null!));
    }

    [Fact]
    public void NEW08_TtlSenhaTemporaria_PadraoOverrideEValorInvalido()
    {
        Assert.Equal(TimeSpan.FromHours(72), TemporaryPasswordTtl.Resolve(Config(null)).Value);
        Assert.Equal(TimeSpan.FromHours(24), TemporaryPasswordTtl.Resolve(Config("24")).Value);
        Assert.Equal(TimeSpan.FromHours(1), TemporaryPasswordTtl.Resolve(Config("1")).Value);
        Assert.Equal(TimeSpan.FromHours(168), TemporaryPasswordTtl.Resolve(Config("168")).Value);

        // Inválido: a aplicação não sobe (o registro do módulo falha já na configuração).
        foreach (var bad in new[] { "0", "169", "abc", "", " ", "-5", "2.5", "24h" })
        {
            Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddM01Login(Config(bad)));
        }

        // O valor configurado chega ao serviço registrado.
        var services = new ServiceCollection();
        services.AddSingleton(Config("24"));
        services.AddM01Login();
        using var provider = services.BuildServiceProvider();
        Assert.Equal(TimeSpan.FromHours(24), provider.GetRequiredService<TemporaryPasswordTtl>().Value);
    }
}
