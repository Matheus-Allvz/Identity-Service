using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// T-014a, rodada 2 (ADR-27 §2.4): mexer na credencial de outro administrador (senha temporária, segundo fator e e-mail) pede a
/// senha de quem faz. Na conta comum ela não é pedida, e mandá-la dá 400.
/// </summary>
[Collection("SharedContainers")]
public sealed class PessoalCredencialDeAdministradorTests(TestcontainersFixture fixture) : IAsyncLifetime
{
    private const string Temporaria = "POST temporary-password", SegundoFatorDele = "DELETE mfa", Email = "POST email-change";
    private const string Senha = "SenhaDoAdmin#Teste-2026", SenhaErrada = "SenhaErrada#123";
    private static readonly string Hash = new PasswordHasher().HashPassword(Senha);

    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly FakeMail _mail = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    private sealed class FakeMail : ITransactionalMail
    {
        public bool SendingEnabled => true;
        public ConcurrentQueue<string> Sent { get; } = new();
        public void EnqueueCodeOrFail(MailMessageKind kind, string email, string formattedCode, TimeSpan validity) => Sent.Enqueue(email);
        public bool TryEnqueueEmailChangedNotice(string oldEmail, DateTimeOffset changedAt) => true;
    }

    public async Task InitializeAsync()
    {
        await fixture.CleanDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(_signingKey);
                s.AddSingleton<ITransactionalMail>(_mail);
            });
        });
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private async Task<string> SqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
    }

    /// <summary>Conta com segundo fator, sessão aberta e, por padrão, senha ainda por definir: as três ações têm o que fazer.</summary>
    private async Task<Guid> CriarAsync(string papel, string status = "ACTIVE", bool pendente = true)
    {
        var id = Guid.NewGuid();
        await SqlAsync(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, must_change_password, temporary_password_expires_at, " +
            "totp_secret_enc, mfa_enabled_at, deleted_at, status_before_delete, created_at, updated_at) VALUES " +
            $"('{id}', 'cred.{id:N}@example.test', '{Hash}', 'Conta Teste', '{status}', '{papel}', {pendente}, {(pendente ? "now() + interval '1 day'" : "NULL")}, " +
            $"'\\x01', now(), {(status == "DELETED" ? "now(), 'ACTIVE'" : "NULL, NULL")}, now(), now())");
        fixture.OpenSession(id);
        return id;
    }

    /// <summary>Quem age: administrador com a senha definida; o token abre a sessão dele.</summary>
    private async Task<(Guid Id, string Token)> AgenteAsync()
    {
        var id = await CriarAsync("PLATFORM_ADMIN", pendente: false);
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        return (id, issuer.Issue(new AccessTokenClaims(Sub: id, FamilyId: fixture.OpenSession(id), PlatformRole: PlatformRole.PLATFORM_ADMIN)).AccessToken);
    }

    private async Task<string> AgirAsync(string acao, string token, Guid alvo, object? senha = null, string? ip = null)
    {
        var body = new Dictionary<string, object>();
        if (acao == Email) body["new_email"] = $"novo.{Guid.NewGuid():N}@example.test";
        if (senha != null) body["current_password"] = senha;
        var parts = acao.Split(' ');
        var request = new HttpRequestMessage(new HttpMethod(parts[0]), $"/api/v1/users/{alvo}/{parts[1]}");
        if (acao != SegundoFatorDele || senha != null) // sem senha, zerar o segundo fator continua sem corpo
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Forwarded-For", ip ?? SegundoFator.NovoIp());
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode) return $"{(int)response.StatusCode}";
        var problem = JsonSerializer.Deserialize<JsonElement>(text);
        return $"{(int)response.StatusCode} {problem.GetProperty("code").GetString()} {problem.GetProperty("detail").GetString()}";
    }

    /// <summary>A conta, as sessões e os eventos dela, os envios e o que o Redis guarda dela.</summary>
    private async Task<string> EstadoAsync(Guid id)
    {
        var redis = _factory.Services.GetRequiredService<IConnectionMultiplexer>();
        var keys = redis.GetServer(redis.GetEndPoints()[0]).Keys(pattern: $"*{id}*").Select(k => k.ToString()).Order();
        return await SqlAsync($"SELECT to_jsonb(u)::text || (SELECT count(*) FROM refresh_token WHERE user_id = u.id AND status = 'ACTIVE') || " +
            $"(SELECT count(*) FROM auth_audit_log WHERE user_id = u.id) FROM user_account u WHERE id = '{id}'") + string.Join(',', keys) + _mail.Sent.Count;
    }

    private static string Sucesso(string acao) => acao switch { Temporaria => "200", SegundoFatorDele => "204", _ => "202" };

    private static string Lugar(string acao) => acao switch { Temporaria => "temporary_password", SegundoFatorDele => "mfa_reset", _ => "email_change" };

    // Sem a senha, 400; fora da política, 422; errada, 401. Igual para o alvo ativo, já com senha definida, suspenso ou excluído,
    // que com a senha certa respondem cada um de um jeito. Nada muda no alvo nem sai, e a sessão de quem age continua.
    [Theory(Timeout = 120000)]
    [InlineData(Temporaria)]
    [InlineData(SegundoFatorDele)]
    [InlineData(Email)]
    public async Task T014a_SemASenhaCerta_NadaMudaENadaSeSabeDoOutroAdministrador(string acao)
    {
        var (id, token) = await AgenteAsync();
        var alvos = new[]
        {
            await CriarAsync("PLATFORM_ADMIN"), await CriarAsync("PLATFORM_ADMIN", pendente: false),
            await CriarAsync("PLATFORM_ADMIN", "SUSPENDED"), await CriarAsync("PLATFORM_ADMIN", "DELETED")
        };

        foreach (var alvo in alvos)
        {
            var antes = await EstadoAsync(alvo);
            Assert.Equal("400 ERR-VAL-001 Pedido inválido ou malformado", await AgirAsync(acao, token, alvo));
            Assert.Equal("400 ERR-VAL-001 Pedido inválido ou malformado", await AgirAsync(acao, token, alvo, 1));
            Assert.StartsWith("422 ERR-VAL-003 ", await AgirAsync(acao, token, alvo, "curta"));
            Assert.Equal("401 ERR-AUTH-001 Credenciais inválidas", await AgirAsync(acao, token, alvo, SenhaErrada));
            Assert.Equal(antes, await EstadoAsync(alvo));
        }

        Assert.Equal("4:ACTIVE", await SqlAsync($"SELECT failed_login_attempts || ':' || status FROM user_account WHERE id = '{id}'"));
        Assert.Equal("4", await SqlAsync($"SELECT count(*) FROM auth_audit_log WHERE event_type = 'LOGIN_FAILED' AND user_id = '{id}' AND metadata ->> 'origin' = '{Lugar(acao)}'"));

        Assert.StartsWith("404 ERR-CTX-008 ", await AgirAsync(acao, token, alvos[3], Senha));
        Assert.Equal(Sucesso(acao), await AgirAsync(acao, token, alvos[0], Senha));
    }

    // A 5.ª senha errada bloqueia a origem, que então recusa a certa; de outra origem ela vale.
    [Theory(Timeout = 120000)]
    [InlineData(Temporaria)]
    [InlineData(SegundoFatorDele)]
    [InlineData(Email)]
    public async Task T014a_SenhaErradaContaNaOrigem(string acao)
    {
        const string atacante = "203.0.113.7";
        var (_, token) = await AgenteAsync();
        var alvo = await CriarAsync("PLATFORM_ADMIN");
        var antes = await EstadoAsync(alvo);

        for (var i = 0; i < 5; i++)
            Assert.StartsWith("401 ERR-AUTH-001 ", await AgirAsync(acao, token, alvo, SenhaErrada, atacante));
        Assert.StartsWith("401 ERR-AUTH-001 ", await AgirAsync(acao, token, alvo, Senha, atacante));

        Assert.Equal(antes, await EstadoAsync(alvo));
        Assert.Equal(Sucesso(acao), await AgirAsync(acao, token, alvo, Senha, "198.51.100.20"));
        Assert.NotEqual(antes, await EstadoAsync(alvo));
    }

    // Rodada 3: as rotas que zeram a contagem recusam a própria conta. Se não, quem só tem a sessão erraria 4 vezes, zeraria e
    // repetiria, sem nunca bloquear a origem.
    [Theory(Timeout = 120000)]
    [InlineData("POST", "unlock", null)]
    [InlineData("PATCH", "status", """{"status":"ACTIVE","reason":"motivo do teste"}""")]
    [InlineData("PATCH", "status", """{"status":"SUSPENDED","reason":"motivo do teste"}""")]
    public async Task T014a_ZerarAPropriaContagem_409_EAOrigemTerminaBloqueada(string metodo, string rota, string? corpo)
    {
        const string atacante = "203.0.113.7";
        var (id, token) = await AgenteAsync();
        await AgenteAsync(); // outro administrador ativo: a recusa é por ser a própria conta, não por ser o último
        var alvo = await CriarAsync("PLATFORM_ADMIN");
        var codigosErrados = _factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        await codigosErrados.StringSetAsync($"mfa:wrong:{id}", 7, TimeSpan.FromHours(1));

        for (var i = 1; i <= 8; i++)
        {
            Assert.StartsWith("401 ERR-AUTH-001 ", await AgirAsync(Temporaria, token, alvo, SenhaErrada, atacante));
            if (i % 4 != 0) continue;
            var request = new HttpRequestMessage(new HttpMethod(metodo), $"/api/v1/users/{id}/{rota}");
            if (corpo != null) request.Content = new StringContent(corpo, Encoding.UTF8, "application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("ERR-CTX-009", await response.Content.ReadAsStringAsync());
        }

        Assert.StartsWith("401 ERR-AUTH-001 ", await AgirAsync(Temporaria, token, alvo, Senha, atacante));
        Assert.Equal("5:ACTIVE", await SqlAsync($"SELECT failed_login_attempts || ':' || status FROM user_account WHERE id = '{id}'"));
        Assert.Equal("7", (string?)await codigosErrados.StringGetAsync($"mfa:wrong:{id}"));
        Assert.Equal("0", await SqlAsync("SELECT count(*) FROM auth_audit_log WHERE event_type IN ('USER_UNLOCKED', 'USER_STATUS_CHANGED')"));

        // A sessão continua, e de outra origem a senha certa vale.
        Assert.Equal("200", await AgirAsync(Temporaria, token, alvo, Senha, "198.51.100.20"));
    }

    [Theory(Timeout = 120000)]
    [InlineData(Temporaria)]
    [InlineData(SegundoFatorDele)]
    [InlineData(Email)]
    public async Task T014a_ContaComum_SegueSemSenha_E400ComEla(string acao)
    {
        var (id, token) = await AgenteAsync();
        var alvo = await CriarAsync("NONE");
        var antes = await EstadoAsync(alvo);

        Assert.StartsWith("400 ERR-VAL-001 ", await AgirAsync(acao, token, alvo, Senha));
        Assert.Equal(antes, await EstadoAsync(alvo));

        Assert.Equal(Sucesso(acao), await AgirAsync(acao, token, alvo));
        Assert.Equal("0", await SqlAsync($"SELECT failed_login_attempts FROM user_account WHERE id = '{id}'"));
    }
}
