using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// NEW-13 (ADR-18 §2.6): EP-25, redefinição com o código (T-007). O código é plantado no Redis pelo próprio armazenamento
/// (o mesmo hash Argon2id e o mesmo fp do trabalhador), e o envio é sempre dublê. Cada pedido usa um IP gerado
/// (X-Forwarded-For), para o limite por IP de um teste não atingir os outros.
/// </summary>
[Trait("Fase", "NEW13")]
[Collection("SharedContainers")]
public class PasswordResetConfirmaTests
{
    private const string Rota = "/api/v1/auth/password-reset/confirm";
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public PasswordResetConfirmaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    // ---- dublês ----

    private sealed class FakeNotifier : IPasswordChangedNotifier
    {
        public ConcurrentQueue<string> Emails { get; } = new();
        public bool Throw { get; set; }

        public void NotifyPasswordChanged(string email, DateTimeOffset changedAt)
        {
            if (Throw)
            {
                throw new InvalidOperationException("falha simulada do aviso");
            }

            Emails.Enqueue(email);
        }
    }

    private sealed class FakeMetrics : IPasswordResetMetrics
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public void Request(PasswordResetRequestResult result) => Calls.Enqueue($"requests:{result}");
        public void Email(PasswordResetEmailKind kind, PasswordResetEmailResult result) => Calls.Enqueue($"emails:{kind}:{result}");
        public void Confirm(PasswordResetConfirmResult result) => Calls.Enqueue($"confirms:{result}");
    }

    /// <summary>Denylist real que falha ao bloquear o usuário: simula queda no meio da transação.</summary>
    private sealed class FailingDenylist(IDenylist inner) : IDenylist
    {
        public Task RevokeJtiAsync(string jti, long exp, CancellationToken cancellationToken = default) => inner.RevokeJtiAsync(jti, exp, cancellationToken);
        public Task<bool> IsJtiRevokedAsync(string jti, CancellationToken cancellationToken = default) => inner.IsJtiRevokedAsync(jti, cancellationToken);
        public Task<long> BlockUserAsync(Guid userId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("denylist fora");
        public Task BlockTenantAsync(Guid tenantId, CancellationToken cancellationToken = default) => inner.BlockTenantAsync(tenantId, cancellationToken);
        public Task UnblockTenantAsync(Guid tenantId, CancellationToken cancellationToken = default) => inner.UnblockTenantAsync(tenantId, cancellationToken);
        public Task<long?> GetUserRevokedAtAsync(Guid userId, CancellationToken cancellationToken = default) => inner.GetUserRevokedAtAsync(userId, cancellationToken);
        public Task<IReadOnlySet<Guid>> GetBlockedTenantsAsync(IReadOnlyList<Guid> tenantIds, CancellationToken cancellationToken = default) => inner.GetBlockedTenantsAsync(tenantIds, cancellationToken);
    }

    private sealed record Ambiente(WebApplicationFactory<Program> Factory, HttpClient Client, FakeNotifier Notifier, FakeMetrics Metrics) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    private static readonly (string, string)[] Ligada =
    [
        (PasswordResetSettings.EnabledVariable, "true"),
        (PasswordResetSettings.ApiKeyVariable, "re_teste_" + Guid.NewGuid().ToString("N")),
        (PasswordResetSettings.EmailFromVariable, "Remetente Teste <nao-responda@example.test>"),
        (PasswordResetSettings.LimitConfirmPerIpVariable, "1000")
    ];

    private Ambiente Criar(IEnumerable<(string Key, string Value)>? settings = null, Action<IServiceCollection>? extra = null)
    {
        var notifier = new FakeNotifier();
        var metrics = new FakeMetrics();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            foreach (var (key, value) in settings ?? Ligada)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ISigningKey>(_signingKey);
                services.AddSingleton<IPasswordResetMailer>(new NoopPasswordResetMailer());
                services.AddSingleton<IPasswordChangedNotifier>(notifier);
                services.AddSingleton<IPasswordResetMetrics>(metrics);
                extra?.Invoke(services);
            });
        });
        return new Ambiente(factory, factory.CreateClient(), notifier, metrics);
    }

    // ---- dados ----

    private sealed record Conta(Guid Id, string Email, string Password, string Name);

    private static string NewPassword() => "Nova#Senha-" + Guid.NewGuid().ToString("N")[..12];

    private async Task<Conta> SeedUserAsync(string status = "ACTIVE", bool mustChange = false, int failedAttempts = 0)
    {
        var id = Guid.NewGuid();
        var email = $"pessoa.{Guid.NewGuid():N}@example.test";
        var password = "Senha#Teste-" + Guid.NewGuid().ToString("N");
        var name = "Conta " + Guid.NewGuid().ToString("N")[..8];
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, locked_until, must_change_password, temporary_password_expires_at, created_at, updated_at) " +
            "VALUES (@id, @e, @h, @n, @s, 'PLATFORM_ADMIN', @f, @lu, @m, @tp, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", new PasswordHasher().HashPassword(password));
        cmd.Parameters.AddWithValue("n", name);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("f", failedAttempts);
        cmd.Parameters.AddWithValue("lu", status == "LOCKED" ? DateTimeOffset.UtcNow.AddMinutes(15) : DBNull.Value);
        cmd.Parameters.AddWithValue("m", mustChange);
        cmd.Parameters.AddWithValue("tp", mustChange ? DateTimeOffset.UtcNow.AddHours(72) : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return new Conta(id, email, password, name);
    }

    /// <summary>Planta um código como o trabalhador faria (hash Argon2id e fp da senha atual). Devolve <c>XXXX-XXXX</c>.</summary>
    private async Task<string> PlantCodeAsync(Conta conta, TimeSpan? ttl = null)
    {
        var hash = await ScalarAsync<string>("SELECT password_hash FROM user_account WHERE id = @id", conta.Id);
        var code = PasswordResetCode.Generate();
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        var store = new RedisPasswordResetCodeStore(redis);
        await store.StoreAsync(conta.Id, new PasswordResetCodes(new PasswordHasher()).Protect(code, hash), ttl ?? TimeSpan.FromMinutes(30));
        return PasswordResetCode.Format(code);
    }

    private async Task<T> ScalarAsync<T>(string sql, Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task ExecAsync(string sql, Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<List<(string Type, string Metadata)>> AuditAsync(Guid userId)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT event_type::text, metadata::text FROM auth_audit_log WHERE user_id = @id ORDER BY created_at", c);
        cmd.Parameters.AddWithValue("id", userId);
        var rows = new List<(string, string)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        return rows;
    }

    private async Task<long> AuditCountAsync()
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM auth_audit_log", c);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<bool> PasswordIsAsync(Conta conta, string password) =>
        new PasswordHasher().VerifyPassword(password, await ScalarAsync<string>("SELECT password_hash FROM user_account WHERE id = @id", conta.Id));

    private async Task<RedisValue> RedisGetAsync(string key)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        return await redis.GetDatabase().StringGetAsync(key);
    }

    private Task<bool> CodeExistsAsync(Guid userId) =>
        RedisGetAsync(RedisPasswordResetCodeStore.CodeKey(userId)).ContinueWith(t => t.Result.HasValue);

    // ---- utilitários ----

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static string NewIp() => $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}";

    private static Task<HttpResponseMessage> Confirmar(HttpClient client, object body, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Rota) { Content = Json(body) };
        request.Headers.Add("X-Forwarded-For", ip ?? NewIp());
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> Confirmar(HttpClient client, string email, string code, string newPassword, string? ip = null) =>
        Confirmar(client, new { email, code, new_password = newPassword }, ip);

    private static async Task<string> ErrorCode(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    // Status e corpo, sem os campos que mudam a cada pedido por desenho.
    private static async Task<string> Assinatura(HttpResponseMessage response)
    {
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        foreach (var key in node.Select(p => p.Key).Where(k => k.Contains("correlation") || k is "instance" or "trace_id" or "traceId").ToList())
        {
            node.Remove(key);
        }

        return $"{(int)response.StatusCode}|{node.ToJsonString()}";
    }

    private static async Task<(string Access, string Refresh)> LoginAsync(HttpClient client, string email, string password)
    {
        var login = await client.PostAsync("/api/v1/auth/login", Json(new { email, password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("access_token").GetString()!, doc.RootElement.GetProperty("refresh_token").GetString()!);
    }

    // ---- testes ----

    [Fact(Timeout = 120000)]
    public async Task AC_005_1_CodigoValido_204GravaOHashNovoEAvisaDepoisDoCommit()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var nova = NewPassword();

        // Hífen, espaço e minúsculas são aceitos (normalização da T-004).
        var response = await Confirmar(amb.Client, conta.Email.ToUpperInvariant(), " " + code.ToLowerInvariant() + " ", nova);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.True(await PasswordIsAsync(conta, nova));
        Assert.False(await CodeExistsAsync(conta.Id));
        Assert.Equal([conta.Email], amb.Notifier.Emails);
        Assert.Contains("confirms:Sucesso", amb.Metrics.Calls);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_SenhaForaDaPolitica_422SemConsumirNemContar()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);

        foreach (var fraca in new[] { "curta1!A", "semdigito#Senhaaaa", "SEMMINUSCULA#1234", "semmaiuscula#1234", "SemEspecial12345" })
        {
            var response = await Confirmar(amb.Client, conta.Email, code, fraca);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal("ERR-VAL-003", await ErrorCode(response));
        }

        Assert.True(await CodeExistsAsync(conta.Id));
        Assert.Equal("0", (string?)await RedisGetAsync(RedisPasswordResetCodeStore.AttemptsKey(conta.Id)));
        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);
    }

    [Fact(Timeout = 180000)]
    public async Task AC_005_3_SeisCausasDeFalha_MesmoStatusEMesmoCorpo()
    {
        await using var amb = Criar();
        var assinaturas = new List<string>();

        // 1) código errado
        var errado = await SeedUserAsync();
        var codeErrado = await PlantCodeAsync(errado);
        var outro = PasswordResetCode.Format(PasswordResetCode.Generate());
        Assert.NotEqual(codeErrado, outro);
        assinaturas.Add(await Assinatura(await Confirmar(amb.Client, errado.Email, outro, NewPassword())));

        // 2) código inexistente (nunca pedido)
        var semCodigo = await SeedUserAsync();
        assinaturas.Add(await Assinatura(await Confirmar(amb.Client, semCodigo.Email, outro, NewPassword())));

        // 3) código vencido
        var vencido = await SeedUserAsync();
        var codeVencido = await PlantCodeAsync(vencido, TimeSpan.FromMilliseconds(200));
        await Task.Delay(600);
        assinaturas.Add(await Assinatura(await Confirmar(amb.Client, vencido.Email, codeVencido, NewPassword())));

        // 4) código esgotado (5 erros e depois o certo)
        var esgotado = await SeedUserAsync();
        var codeEsgotado = await PlantCodeAsync(esgotado);
        for (var i = 0; i < 5; i++)
        {
            await Confirmar(amb.Client, esgotado.Email, outro, NewPassword());
        }

        assinaturas.Add(await Assinatura(await Confirmar(amb.Client, esgotado.Email, codeEsgotado, NewPassword())));

        // 5) código já usado
        var usado = await SeedUserAsync();
        var codeUsado = await PlantCodeAsync(usado);
        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, usado.Email, codeUsado, NewPassword())).StatusCode);
        assinaturas.Add(await Assinatura(await Confirmar(amb.Client, usado.Email, codeUsado, NewPassword())));

        // 6) conta que deixou de ser elegível (troca pendente) e conta inexistente
        var inelegivel = await SeedUserAsync();
        var codeInelegivel = await PlantCodeAsync(inelegivel);
        await ExecAsync("UPDATE user_account SET must_change_password = true, temporary_password_expires_at = now() + interval '1 day' WHERE id = @id", inelegivel.Id);
        assinaturas.Add(await Assinatura(await Confirmar(amb.Client, inelegivel.Email, codeInelegivel, NewPassword())));
        assinaturas.Add(await Assinatura(await Confirmar(amb.Client, $"ninguem.{Guid.NewGuid():N}@example.test", outro, NewPassword())));

        Assert.All(assinaturas, a => Assert.StartsWith("401|", a));
        Assert.Single(assinaturas.Distinct());
        Assert.Contains("ERR-AUTH-001", assinaturas[0]);
        Assert.False(await PasswordIsAsync(inelegivel, NewPassword()));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_4_Conclusao_RevogaAsSessoesDeRefresh()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var (_, refresh) = await LoginAsync(amb.Client, conta.Email, conta.Password);
        var code = await PlantCodeAsync(conta);

        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);

        var refreshed = await amb.Client.PostAsync("/api/v1/auth/refresh", Json(new { refresh_token = refresh }));
        Assert.Equal(HttpStatusCode.Unauthorized, refreshed.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM refresh_token WHERE user_id = @id AND status = 'ACTIVE'", conta.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_5_Conclusao_TokenDeAcessoAntigoRecusadoPelaDenylist()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var (access, _) = await LoginAsync(amb.Client, conta.Email, conta.Password);

        var antes = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        antes.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        Assert.Equal(HttpStatusCode.OK, (await amb.Client.SendAsync(antes)).StatusCode);

        var code = await PlantCodeAsync(conta);
        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);

        Assert.True((await RedisGetAsync($"denylist:user:{conta.Id:D}")).HasValue);
        var depois = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        depois.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        var response = await amb.Client.SendAsync(depois);
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ERR-AUTH-004", await ErrorCode(response));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_6_Conclusao_SenhaAntigaFalhaENovaAutentica()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var nova = NewPassword();

        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, nova)).StatusCode);

        var antiga = await amb.Client.PostAsync("/api/v1/auth/login", Json(new { email = conta.Email, password = conta.Password }));
        Assert.Equal(HttpStatusCode.Unauthorized, antiga.StatusCode);
        await LoginAsync(amb.Client, conta.Email, nova);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_7_Conclusao_ZeraOContadorDeFalhasDeLogin()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync(failedAttempts: 3);
        var code = await PlantCodeAsync(conta);

        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);
        Assert.Equal(0, await ScalarAsync<int>("SELECT failed_login_attempts FROM user_account WHERE id = @id", conta.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_8_ContaLocked_VoltaAActiveSemPrazoDeBloqueio()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync(status: "LOCKED", failedAttempts: 5);
        var code = await PlantCodeAsync(conta);

        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);
        Assert.Equal("ACTIVE", await ScalarAsync<string>("SELECT status::text FROM user_account WHERE id = @id", conta.Id));
        Assert.True(await ScalarAsync<bool>("SELECT locked_until IS NULL FROM user_account WHERE id = @id", conta.Id));
        Assert.Equal(0, await ScalarAsync<int>("SELECT failed_login_attempts FROM user_account WHERE id = @id", conta.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_9_SenhaIgualAAtual_422SemConsumirOCodigo()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);

        var response = await Confirmar(amb.Client, conta.Email, code, conta.Password);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("ERR-VAL-003", await ErrorCode(response));
        Assert.True(await CodeExistsAsync(conta.Id));
        Assert.True(await PasswordIsAsync(conta, conta.Password));

        // O mesmo código continua valendo para uma senha diferente.
        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_10_SuspensaDepoisDoPedido_401SemTrocarASenha()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        await ExecAsync("UPDATE user_account SET status = 'SUSPENDED' WHERE id = @id", conta.Id);
        var nova = NewPassword();

        var response = await Confirmar(amb.Client, conta.Email, code, nova);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(response));
        Assert.True(await PasswordIsAsync(conta, conta.Password));
        Assert.Empty(amb.Notifier.Emails);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_11_CorpoComCampoDesconhecidoOuAusente_400SemConsultarOCodigo()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var nova = NewPassword();

        foreach (var body in new object[]
                 {
                     new { email = conta.Email, code },
                     new { email = conta.Email, new_password = nova },
                     new { code, new_password = nova },
                     new { email = conta.Email, code, new_password = nova, extra = "x" },
                     new { email = conta.Email, code = 1234, new_password = nova }
                 })
        {
            var response = await Confirmar(amb.Client, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("ERR-VAL-001", await ErrorCode(response));
        }

        Assert.Equal("0", (string?)await RedisGetAsync(RedisPasswordResetCodeStore.AttemptsKey(conta.Id)));
        Assert.True(await CodeExistsAsync(conta.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_12_FalhaNoMeioDaTransacao_NadaMuda()
    {
        await using var amb = Criar(extra: services =>
        {
            var real = services.Single(d => d.ServiceType == typeof(IDenylist));
            services.Remove(real);
            services.Add(new ServiceDescriptor(typeof(IDenylist),
                sp => new FailingDenylist((IDenylist)ActivatorUtilities.CreateInstance(sp, real.ImplementationType!)), real.Lifetime));
        });
        var conta = await SeedUserAsync();
        var (_, refresh) = await LoginAsync(amb.Client, conta.Email, conta.Password);
        var code = await PlantCodeAsync(conta);

        var response = await Confirmar(amb.Client, conta.Email, code, NewPassword());

        Assert.NotEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(await PasswordIsAsync(conta, conta.Password));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM refresh_token WHERE user_id = @id AND status = 'ACTIVE'", conta.Id));
        Assert.DoesNotContain(await AuditAsync(conta.Id), r => r.Type == "PASSWORD_CHANGED");
        Assert.Empty(amb.Notifier.Emails);
        var refreshed = await amb.Client.PostAsync("/api/v1/auth/refresh", Json(new { refresh_token = refresh }));
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_7_LimitePorIpDaRedefinicao_401SemProcessarOCodigo()
    {
        await using var amb = Criar(
        [
            (PasswordResetSettings.EnabledVariable, "true"),
            (PasswordResetSettings.LimitConfirmPerIpVariable, "2")
        ]);
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var ip = NewIp();
        var errado = PasswordResetCode.Format(PasswordResetCode.Generate());

        Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, errado, NewPassword(), ip)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, errado, NewPassword(), ip)).StatusCode);

        // Terceira do mesmo IP, agora com o código certo: barrada antes de tocar o código.
        var barrada = await Confirmar(amb.Client, conta.Email, code, NewPassword(), ip);
        Assert.Equal(HttpStatusCode.Unauthorized, barrada.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(barrada));
        Assert.Equal("2", (string?)await RedisGetAsync(RedisPasswordResetCodeStore.AttemptsKey(conta.Id)));
        Assert.True(await PasswordIsAsync(conta, conta.Password));

        // Outro IP segue livre e o código ainda vale.
        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_9_QuintoPalpiteErrado_InvalidaOCodigoMesmoTrocandoDeIp()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var errado = PasswordResetCode.Format(PasswordResetCode.Generate());

        for (var i = 1; i <= 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, errado, NewPassword(), NewIp())).StatusCode);
            Assert.Equal(i < 5, await CodeExistsAsync(conta.Id));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, code, NewPassword(), NewIp())).StatusCode);
        Assert.True(await PasswordIsAsync(conta, conta.Password));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_3_DuasRequisicoesSimultaneas_SoUmaVence()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);

        var respostas = await Task.WhenAll(
            Confirmar(amb.Client, conta.Email, code, NewPassword()),
            Confirmar(amb.Client, conta.Email, code, NewPassword()));

        Assert.Equal(
            [HttpStatusCode.NoContent, HttpStatusCode.Unauthorized],
            respostas.Select(r => r.StatusCode).OrderBy(s => (int)s).ToArray());
        Assert.Single(await AuditAsync(conta.Id), r => r.Type == "PASSWORD_CHANGED");
        Assert.Single(amb.Notifier.Emails);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_2_Conclusao_PasswordChangedComOriginReset()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);

        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);

        var row = Assert.Single(await AuditAsync(conta.Id));
        Assert.Equal("PASSWORD_CHANGED", row.Type);
        using var metadata = JsonDocument.Parse(row.Metadata);
        Assert.Equal("{\"origin\":\"reset\"}", JsonSerializer.Serialize(metadata.RootElement));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_3_CodigoRejeitado_LoginFailedSoComContaConhecidaSemSomarAoBloqueio()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync(failedAttempts: 2);
        await PlantCodeAsync(conta);
        var errado = PasswordResetCode.Format(PasswordResetCode.Generate());

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, errado, NewPassword())).StatusCode);
        }

        var rows = await AuditAsync(conta.Id);
        Assert.Equal(5, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal("LOGIN_FAILED", r.Type);
            using var metadata = JsonDocument.Parse(r.Metadata);
            Assert.Equal("{\"origin\":\"reset\"}", JsonSerializer.Serialize(metadata.RootElement));
        });
        Assert.Equal(2, await ScalarAsync<int>("SELECT failed_login_attempts FROM user_account WHERE id = @id", conta.Id));
        Assert.Equal("ACTIVE", await ScalarAsync<string>("SELECT status::text FROM user_account WHERE id = @id", conta.Id));
        Assert.True(await ScalarAsync<bool>("SELECT locked_until IS NULL FROM user_account WHERE id = @id", conta.Id));

        // Sem conta: nenhuma linha.
        var antes = await AuditCountAsync();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Confirmar(amb.Client, $"ninguem.{Guid.NewGuid():N}@example.test", errado, NewPassword())).StatusCode);
        Assert.Equal(antes, await AuditCountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_4_MetadataSemEmailNomeSenhaCodigoNemIp()
    {
        await using var amb = Criar();
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var errado = PasswordResetCode.Format(PasswordResetCode.Generate());
        var nova = NewPassword();
        var ip = NewIp();

        await Confirmar(amb.Client, conta.Email, errado, NewPassword(), ip);
        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, nova, ip)).StatusCode);

        var rows = await AuditAsync(conta.Id);
        Assert.Equal(["LOGIN_FAILED", "PASSWORD_CHANGED"], rows.Select(r => r.Type).ToArray());
        foreach (var (_, metadata) in rows)
        {
            foreach (var proibido in new[] { conta.Email, conta.Email.Split('@')[0], conta.Name, conta.Password, nova, code, code.Replace("-", ""), errado, ip })
            {
                Assert.DoesNotContain(proibido, metadata, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_3_Desligada_401ENadaMuda()
    {
        await using var amb = Criar([(PasswordResetSettings.EnabledVariable, "false")]);
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);

        var response = await Confirmar(amb.Client, conta.Email, code, NewPassword());
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCode(response));
        Assert.True(await CodeExistsAsync(conta.Id));
        Assert.Equal("0", (string?)await RedisGetAsync(RedisPasswordResetCodeStore.AttemptsKey(conta.Id)));
        Assert.True(await PasswordIsAsync(conta, conta.Password));
        Assert.Empty(await AuditAsync(conta.Id));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_008_6_Desligada_LoginERefreshComoHoje()
    {
        await using var amb = Criar([(PasswordResetSettings.EnabledVariable, "false")]);
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Confirmar(amb.Client, conta.Email, code, NewPassword())).StatusCode);
        var (_, refresh) = await LoginAsync(amb.Client, conta.Email, conta.Password);
        Assert.Equal(HttpStatusCode.OK, (await amb.Client.PostAsync("/api/v1/auth/refresh", Json(new { refresh_token = refresh }))).StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_011_2_FalhaDoAviso_NaoAfetaO204()
    {
        await using var amb = Criar();
        amb.Notifier.Throw = true;
        var conta = await SeedUserAsync();
        var code = await PlantCodeAsync(conta);
        var nova = NewPassword();

        Assert.Equal(HttpStatusCode.NoContent, (await Confirmar(amb.Client, conta.Email, code, nova)).StatusCode);
        Assert.True(await PasswordIsAsync(conta, nova));
    }
}
