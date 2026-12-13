using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-006: a C1 nos fluxos de autenticação do M01 (pontos 1 a 7 do inventário da RFC-001, TDD §7).
/// Cada teste grava um usuário <c>DELETED</c> direto no banco (com <c>deleted_at</c> e <c>status_before_delete</c>,
/// como os checks exigem) e confere a resposta e que a conta continua <c>DELETED</c>, com o contador intacto.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01ContaExcluidaAutenticacaoTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M01ContaExcluidaAutenticacaoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    // ---- dublês ----

    private sealed class FakeMailer : IPasswordResetMailer
    {
        public ConcurrentQueue<string> Sent { get; } = new();

        public Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken)
        {
            Sent.Enqueue(email);
            return Task.FromResult(true);
        }

        public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Entries);
        public void Dispose() { }

        private sealed class CaptureLogger(ConcurrentQueue<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(formatter(state, exception));
        }
    }

    /// <summary>Hasher real que executa um gancho antes de gerar o hash novo (simula exclusão no meio da confirmação).</summary>
    private sealed class HookedPasswordHasher : IPasswordHasher
    {
        private readonly PasswordHasher _inner = new();
        public Action? OnHash { get; set; }

        public string HashPassword(string password)
        {
            OnHash?.Invoke();
            return _inner.HashPassword(password);
        }

        public bool VerifyPassword(string password, string hash) => _inner.VerifyPassword(password, hash);
        public void VerifyPasswordDummy(string password) => _inner.VerifyPasswordDummy(password);
    }

    private sealed record Ambiente(WebApplicationFactory<Program> Factory, HttpClient Client, FakeMailer Mailer, CaptureProvider Logs, HookedPasswordHasher Hasher) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    private Ambiente Criar()
    {
        var mailer = new FakeMailer();
        var logs = new CaptureProvider();
        var hasher = new HookedPasswordHasher();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.UseSetting(PasswordResetSettings.EnabledVariable, "true");
            builder.UseSetting(PasswordResetSettings.ApiKeyVariable, "re_teste_" + Guid.NewGuid().ToString("N"));
            builder.UseSetting(PasswordResetSettings.EmailFromVariable, "Remetente Teste <nao-responda@example.test>");
            builder.UseSetting(PasswordResetSettings.LimitPerIpVariable, "1000");
            builder.UseSetting(PasswordResetSettings.LimitGlobalVariable, "100000");
            builder.UseSetting(PasswordResetSettings.LimitConfirmPerIpVariable, "1000");

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ISigningKey>(_signingKey);
                services.AddSingleton<IPasswordResetMailer>(mailer);
                services.RemoveAll<IPasswordHasher>();
                services.AddSingleton<IPasswordHasher>(hasher);
            });
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        });
        return new Ambiente(factory, factory.CreateClient(), mailer, logs, hasher);
    }

    // ---- dados ----

    private sealed record Conta(Guid Id, string Email, string Password);

    private static string NewEmail() => $"excluida.{Guid.NewGuid():N}@example.test";

    private async Task<Conta> SeedAsync(string status, int failedAttempts = 0, bool mustChange = false, string platformRole = "NONE")
    {
        var id = Guid.NewGuid();
        var email = NewEmail();
        var password = "Senha#Teste-" + Guid.NewGuid().ToString("N")[..12];
        var deleted = status == "DELETED";
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, " +
            "temporary_password_expires_at, deleted_at, status_before_delete, created_at, updated_at) " +
            "VALUES (@id, @e, @h, 'Conta Excluída', @s, @r, @f, @m, @tp, @da, @sb, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(password));
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("r", platformRole);
        cmd.Parameters.AddWithValue("f", failedAttempts);
        cmd.Parameters.AddWithValue("m", mustChange);
        cmd.Parameters.AddWithValue("tp", mustChange ? DateTimeOffset.UtcNow.AddHours(72) : DBNull.Value);
        cmd.Parameters.AddWithValue("da", deleted ? DateTimeOffset.UtcNow.AddMinutes(-5) : DBNull.Value);
        cmd.Parameters.AddWithValue("sb", deleted ? "ACTIVE" : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return new Conta(id, email, password);
    }

    private sealed record Estado(string Status, int FailedAttempts, string Hash, bool HasLockedUntil, bool HasDeletedAt);

    private async Task<Estado> EstadoAsync(Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT status, failed_login_attempts, password_hash, locked_until IS NOT NULL, deleted_at IS NOT NULL FROM user_account WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new Estado(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4));
    }

    private static void ContinuaExcluida(Estado estado, int failedAttempts, string hash)
    {
        Assert.Equal("DELETED", estado.Status);
        Assert.Equal(failedAttempts, estado.FailedAttempts);
        Assert.Equal(hash, estado.Hash);
        Assert.False(estado.HasLockedUntil);
        Assert.True(estado.HasDeletedAt);
    }

    private async Task<List<string>> AuditTypesAsync(Guid userId)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT event_type::text FROM auth_audit_log WHERE user_id = @id ORDER BY created_at", c);
        cmd.Parameters.AddWithValue("id", userId);
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private async Task<bool> CodeExistsAsync(Guid userId)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        return await redis.GetDatabase().KeyExistsAsync(RedisPasswordResetCodeStore.CodeKey(userId));
    }

    private async Task<string> PlantCodeAsync(Conta conta)
    {
        var hash = (await EstadoAsync(conta.Id)).Hash;
        var code = PasswordResetCode.Generate();
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        await new RedisPasswordResetCodeStore(redis).StoreAsync(conta.Id, new PasswordResetCodes(new PasswordHasher()).Protect(code, hash), TimeSpan.FromMinutes(30));
        return PasswordResetCode.Format(code);
    }

    // ---- utilitários ----

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Login(HttpClient client, string email, string password) =>
        client.PostAsync("/api/v1/auth/login", Json(new { email, password }));

    private static Task<HttpResponseMessage> Trocar(HttpClient client, string email, string current, string next) =>
        client.PostAsync("/api/v1/auth/change-password", Json(new { email, current_password = current, new_password = next }));

    private static Task<HttpResponseMessage> PedirReset(HttpClient client, string email) =>
        client.PostAsync("/api/v1/auth/password-reset/request", Json(new { email }));

    private static Task<HttpResponseMessage> ConfirmarReset(HttpClient client, string email, string code, string newPassword) =>
        client.PostAsync("/api/v1/auth/password-reset/confirm", Json(new { email, code, new_password = newPassword }));

    // Status e corpo, sem os campos que mudam a cada pedido por desenho (correlação, instância, rastreio).
    private static async Task<string> Assinatura(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (JsonNode.Parse(text) is JsonObject node)
        {
            foreach (var key in node.Select(p => p.Key).Where(k => k.Contains("correlation") || k is "instance" or "trace_id" or "traceId").ToList())
            {
                node.Remove(key);
            }

            text = node.ToJsonString();
        }

        return $"{(int)response.StatusCode}|{text}";
    }

    private static async Task<string> ErrorCode(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private static async Task Esperar(Func<bool> condicao, int ms = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (!condicao())
        {
            if (sw.ElapsedMilliseconds > ms)
            {
                Assert.Fail("condição não atingida a tempo");
            }

            await Task.Delay(50);
        }
    }

    // Fila FIFO com um só consumidor: quando a sentinela chega ao dublê, os pedidos anteriores já foram processados.
    private async Task Sentinela(Ambiente amb)
    {
        var ativa = await SeedAsync("ACTIVE");
        Assert.Equal(HttpStatusCode.Accepted, (await PedirReset(amb.Client, ativa.Email)).StatusCode);
        await Esperar(() => amb.Mailer.Sent.Contains(ativa.Email));
    }

    // ---- AC-005.4: login ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_4_Login_SenhaCerta_RespondeIgualAInexistenteEContinuaExcluida()
    {
        await using var amb = Criar();
        var conta = await SeedAsync("DELETED", failedAttempts: 2);
        var antes = await EstadoAsync(conta.Id);

        var excluida = await Login(amb.Client, conta.Email, conta.Password);
        var inexistente = await Login(amb.Client, NewEmail(), conta.Password);

        Assert.Equal(HttpStatusCode.Unauthorized, excluida.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(excluida));
        Assert.Equal(await Assinatura(inexistente), await Assinatura(excluida));
        // Senha certa não zera o contador (o caminho de sucesso nunca roda).
        ContinuaExcluida(await EstadoAsync(conta.Id), 2, antes.Hash);
        Assert.Equal(["LOGIN_FAILED"], await AuditTypesAsync(conta.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_4_Login_SenhaErrada_SemContadorENuncaViraLocked()
    {
        await using var amb = Criar();
        // 4 falhas: se o contador rodasse, a próxima gravaria LOCKED por cima de DELETED (o check recusaria com 500).
        var conta = await SeedAsync("DELETED", failedAttempts: 4);
        var antes = await EstadoAsync(conta.Id);
        var inexistente = await Login(amb.Client, NewEmail(), "Senha#Errada-123");

        for (var i = 0; i < 6; i++)
        {
            var response = await Login(amb.Client, conta.Email, "Senha#Errada-123");
            Assert.Equal(await Assinatura(inexistente), await Assinatura(response));
        }

        ContinuaExcluida(await EstadoAsync(conta.Id), 4, antes.Hash);
        var auditoria = await AuditTypesAsync(conta.Id);
        Assert.Equal(6, auditoria.Count);
        Assert.All(auditoria, t => Assert.Equal("LOGIN_FAILED", t));
    }

    /// <summary>
    /// Destravamento por prazo (RN-31): uma conta que estava <c>LOCKED</c> e foi excluída. O banco não deixa
    /// <c>DELETED</c> com <c>locked_until</c> (<c>ck_user_account_locked_until</c>), e o bloco de <c>LOCKED</c> trata
    /// <c>locked_until</c> nulo como prazo vencido: se a checagem de <c>DELETED</c> viesse depois dele, a conta seria
    /// destravada (<c>ACTIVE</c>, contador zerado) e a senha certa entraria.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task AC_005_4_Login_DestravamentoPorPrazo_ContaExcluidaNaoEDestravada()
    {
        await using var amb = Criar();
        // Contador no limite do bloqueio: a conta estava LOCKED quando foi excluída.
        var conta = await SeedAsync("DELETED", failedAttempts: 5);
        var antes = await EstadoAsync(conta.Id);
        var inexistente = await Login(amb.Client, NewEmail(), conta.Password);

        var senhaErrada = await Login(amb.Client, conta.Email, "Senha#Errada-123");
        Assert.Equal(HttpStatusCode.Unauthorized, senhaErrada.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(senhaErrada));
        ContinuaExcluida(await EstadoAsync(conta.Id), 5, antes.Hash);

        var senhaCerta = await Login(amb.Client, conta.Email, conta.Password);
        Assert.Equal(HttpStatusCode.Unauthorized, senhaCerta.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(senhaCerta));
        Assert.Equal(await Assinatura(inexistente), await Assinatura(senhaCerta));

        ContinuaExcluida(await EstadoAsync(conta.Id), 5, antes.Hash);
        Assert.Equal(["LOGIN_FAILED", "LOGIN_FAILED"], await AuditTypesAsync(conta.Id));
    }

    // ---- AC-005.4 + RT-6: troca de senha ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_4_TrocaDeSenha_SenhaCertaComTrocaPendente_RespondeIgualAInexistente()
    {
        await using var amb = Criar();
        var conta = await SeedAsync("DELETED", failedAttempts: 1, mustChange: true);
        var antes = await EstadoAsync(conta.Id);
        const string nova = "NovaSenhaForte456#";

        var excluida = await Trocar(amb.Client, conta.Email, conta.Password, nova);
        var inexistente = await Trocar(amb.Client, NewEmail(), conta.Password, nova);

        Assert.Equal(HttpStatusCode.Unauthorized, excluida.StatusCode);
        Assert.Equal(await Assinatura(inexistente), await Assinatura(excluida));
        ContinuaExcluida(await EstadoAsync(conta.Id), 1, antes.Hash);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_4_TrocaDeSenha_SenhaErrada_SemContadorEContinuaExcluida()
    {
        await using var amb = Criar();
        var conta = await SeedAsync("DELETED", failedAttempts: 4, mustChange: true);
        var antes = await EstadoAsync(conta.Id);

        for (var i = 0; i < 3; i++)
        {
            var response = await Trocar(amb.Client, conta.Email, "Senha#Errada-123", "NovaSenhaForte456#");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("ERR-AUTH-001", await ErrorCode(response));
        }

        ContinuaExcluida(await EstadoAsync(conta.Id), 4, antes.Hash);
    }

    // ---- RT-6: reemissão de senha temporária ----

    [Fact(Timeout = 120000)]
    public async Task RT_6_Reemissao_ContaDaPlataformaExcluida_404ComoInexistente()
    {
        await using var amb = Criar();
        var admin = await SeedAsync("ACTIVE", platformRole: "PLATFORM_ADMIN");
        var conta = await SeedAsync("DELETED", mustChange: true, platformRole: "SUPPORT_AGENT");
        var antes = await EstadoAsync(conta.Id);

        var token = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: admin.Id, FamilyId: Guid.NewGuid(), PlatformRole: PlatformRole.PLATFORM_ADMIN, ViewMode: ViewMode.NONE,
            GroupId: null, TenantId: null, AllowedTenants: [], ActiveScope: null, Roles: [], Permissions: [], Act: null)).AccessToken;
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/platform/users/{conta.Id:D}/temporary-password") { Content = Json(new { }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await amb.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCode(response));
        ContinuaExcluida(await EstadoAsync(conta.Id), 0, antes.Hash);
        Assert.DoesNotContain("TEMP_PASSWORD_REISSUED", await AuditTypesAsync(conta.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task RT_6_Reemissao_ClassificacaoDaRecusa_ExcluidaENotFoundSemGravar()
    {
        await using var amb = Criar();
        var excluida = await SeedAsync("DELETED", mustChange: true);
        var suspensa = await SeedAsync("SUSPENDED", mustChange: true);
        var antes = await EstadoAsync(excluida.Id);

        using var scope = amb.Factory.Services.CreateScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<IUserAccountProvisioner>();

        var resultado = await provisioner.ReissueTemporaryPasswordAsync(excluida.Id);
        Assert.Equal(ReissueOutcome.NotFound, resultado.Outcome);
        Assert.Null(resultado.TemporaryPassword);
        ContinuaExcluida(await EstadoAsync(excluida.Id), 0, antes.Hash);

        // A classificação da suspensa continua a de antes.
        Assert.Equal(ReissueOutcome.Suspended, (await provisioner.ReissueTemporaryPasswordAsync(suspensa.Id)).Outcome);
    }

    // ---- AC-005.11: esqueci-senha ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_11_PedidoDeReset_ContaExcluida_MesmaRespostaENadaEnviado()
    {
        await using var amb = Criar();
        var conta = await SeedAsync("DELETED");
        var antes = await EstadoAsync(conta.Id);

        var excluida = await PedirReset(amb.Client, conta.Email);
        var inexistente = await PedirReset(amb.Client, NewEmail());
        await Sentinela(amb);

        Assert.Equal(HttpStatusCode.Accepted, excluida.StatusCode);
        Assert.Equal(await Assinatura(inexistente), await Assinatura(excluida));
        Assert.DoesNotContain(conta.Email, amb.Mailer.Sent);
        Assert.False(await CodeExistsAsync(conta.Id));
        Assert.Contains(amb.Logs.Entries, e => e.Contains(conta.Id.ToString()) && e.Contains("ineligible:deleted"));
        ContinuaExcluida(await EstadoAsync(conta.Id), 0, antes.Hash);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_11_ConfirmacaoDeReset_ContaExcluidaComCodigo_RecusadaSemAlterarALinha()
    {
        await using var amb = Criar();
        var conta = await SeedAsync("DELETED", failedAttempts: 3);
        var antes = await EstadoAsync(conta.Id);
        var code = await PlantCodeAsync(conta);

        var response = await ConfirmarReset(amb.Client, conta.Email, code, "Nova#Senha-" + Guid.NewGuid().ToString("N")[..12]);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(response));
        ContinuaExcluida(await EstadoAsync(conta.Id), 3, antes.Hash);
        Assert.DoesNotContain("PASSWORD_CHANGED", await AuditTypesAsync(conta.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_11_ConfirmacaoDeReset_ExcluidaNoMeioDoCaminho_GravacaoCondicionalNaoAlteraALinha()
    {
        await using var amb = Criar();
        var conta = await SeedAsync("ACTIVE", failedAttempts: 1);
        var hashLido = (await EstadoAsync(conta.Id)).Hash;
        var code = await PlantCodeAsync(conta);

        // A leitura vê ACTIVE; a conta é excluída antes do ExecuteUpdate (gancho no hash da senha nova).
        amb.Hasher.OnHash = () =>
        {
            amb.Hasher.OnHash = null;
            using var c = new NpgsqlConnection(_fixture.GetConnectionString());
            c.Open();
            using var cmd = new NpgsqlCommand(
                "UPDATE user_account SET status = 'DELETED', deleted_at = now(), status_before_delete = 'ACTIVE' WHERE id = @id", c);
            cmd.Parameters.AddWithValue("id", conta.Id);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        };

        var response = await ConfirmarReset(amb.Client, conta.Email, code, "Nova#Senha-" + Guid.NewGuid().ToString("N")[..12]);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(response));
        ContinuaExcluida(await EstadoAsync(conta.Id), 1, hashLido);
        Assert.DoesNotContain("PASSWORD_CHANGED", await AuditTypesAsync(conta.Id));
    }
}
