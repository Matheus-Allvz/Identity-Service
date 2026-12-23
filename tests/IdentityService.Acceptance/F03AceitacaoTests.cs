using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using Xunit;

namespace IdentityService.Acceptance;

[Trait("Fase", "F03")]
public sealed class F03AceitacaoTests : IClassFixture<F03AceitacaoTests.F03Fixture>, IAsyncLifetime
{
    private readonly F03Fixture _fixture;

    public F03AceitacaoTests(F03Fixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await _fixture.ResetDatabaseAndRedisAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    #region CA-10.1

    [Fact(Timeout = 60000)]
    [Trait("Critico", "sim")]
    public async Task CA_10_1_SuspensaoPorPlatformAdmin()
    {
        var adminId = Guid.Parse("0192e2c0-0000-7000-8000-000000000001");
        var targetUserId = Guid.Parse("0192e2c0-0001-7000-8000-000000000001");
        var familyId = Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");
        await _fixture.InsertUserAccountAsync(targetUserId, "alvo01@example.test", "Utilizador Teste 01", "ACTIVE", "NONE");

        var refreshHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await _fixture.InsertRefreshTokenAsync(Guid.NewGuid(), familyId, targetUserId, refreshHash, "ACTIVE");

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "SUSPENDED",
            reason = "12345"
        };

        var response = await client.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", payload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.Equal(targetUserId.ToString("D"), root.GetProperty("user_id").GetString());
        Assert.Equal("SUSPENDED", root.GetProperty("status").GetString());
        Assert.Equal(["status", "updated_at", "user_id"], root.EnumerateObject().Select(x => x.Name).Order());

        var user = await _fixture.GetUserAsync(targetUserId);
        Assert.NotNull(user);
        Assert.Equal("SUSPENDED", user.Status);

        var familyActiveCount = await _fixture.GetActiveRefreshTokensForUserAsync(targetUserId);
        Assert.Equal(0, familyActiveCount);

        var denylistVal = await _fixture.GetRedisStringAsync($"denylist:user:{targetUserId:D}");
        Assert.NotNull(denylistVal);

        var auditCount = await _fixture.GetAuditCountAsync("USER_STATUS_CHANGED", userId: targetUserId);
        Assert.True(auditCount >= 1);
    }

    [Fact(Timeout = 60000)]
    [Trait("Critico", "sim")]
    public async Task CA_10_1_Borda_SuspensaoPorPlatformAdmin()
    {
        var adminId = Guid.Parse("0192e2c0-0000-7000-8000-000000000001");
        var targetUserId = Guid.Parse("0192e2c0-0001-7000-8000-000000000002");

        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");
        await _fixture.InsertUserAccountAsync(targetUserId, "alvo02@example.test", "Utilizador Teste 02", "ACTIVE", "NONE");

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        string reason255 = new string('x', 255);
        var payload = new
        {
            status = "SUSPENDED",
            reason = reason255
        };

        var response = await client.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", payload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("SUSPENDED", doc.RootElement.GetProperty("status").GetString());
    }

    #endregion

    #region CA-10.3

    [Theory(Timeout = 60000)]
    [InlineData("proprio_usuario")]
    [InlineData("outro_usuario")]
    public async Task CA_10_3_ContaComumNaoAlteraStatus(string tipo)
    {
        var callerId = Guid.NewGuid();
        var targetUserId = tipo == "proprio_usuario" ? callerId : Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(callerId, "comum@example.test", "Utilizador Teste 04", "ACTIVE", "NONE");
        if (tipo == "outro_usuario")
        {
            await _fixture.InsertUserAccountAsync(targetUserId, "alvo@example.test", "Utilizador Teste 07", "ACTIVE", "NONE");
        }

        var token = _fixture.CunharToken(sub: callerId, platformRole: "NONE");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "SUSPENDED",
            reason = "Tentativa de conta comum"
        };

        var response = await client.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", payload);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ERR-CTX-007", doc.RootElement.GetProperty("code").GetString());
    }

    #endregion

    #region CA-10.4

    [Theory(Timeout = 60000)]
    [InlineData("PLATFORM_ADMIN", HttpStatusCode.NotFound, "ERR-CTX-008")]
    [InlineData("NONE", HttpStatusCode.Forbidden, "ERR-CTX-007")]
    public async Task CA_10_4_AlvoInexistenteDevolve404Ou403(string ator, HttpStatusCode statusEsperado, string erroEsperado)
    {
        var callerId = Guid.NewGuid();
        var inexistenteUserId = Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(callerId, "caller@example.test", "Utilizador Teste 10", "ACTIVE", ator);

        var token = _fixture.CunharToken(sub: callerId, platformRole: ator);

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "SUSPENDED",
            reason = "Alvo Inexistente"
        };

        var response = await client.PatchAsJsonAsync($"/api/v1/users/{inexistenteUserId:D}/status", payload);
        Assert.Equal(statusEsperado, response.StatusCode);

        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(erroEsperado, doc.RootElement.GetProperty("code").GetString());
    }

    [Fact(Timeout = 60000)]
    public async Task CA_10_4_Borda_AlvoInexistenteDevolve404Ou403()
    {
        var adminId = Guid.NewGuid();
        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "SUSPENDED",
            reason = "Uuid Invalido"
        };

        var response = await client.PatchAsJsonAsync("/api/v1/users/uuid-invalido-formato/status", payload);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ERR-VAL-001", doc.RootElement.GetProperty("code").GetString());
    }

    #endregion

    #region CA-10.5

    [Fact(Timeout = 60000)]
    [Trait("Critico", "sim")]
    public async Task CA_10_5_RepeticaoDeSuspendedReexecutaEfeitos()
    {
        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var familyId = Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");
        await _fixture.InsertUserAccountAsync(targetUserId, "alvojapedido@example.test", "Utilizador Teste 11", "SUSPENDED", "NONE");

        var refreshHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        await _fixture.InsertRefreshTokenAsync(Guid.NewGuid(), familyId, targetUserId, refreshHash, "ACTIVE");

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "SUSPENDED",
            reason = "Repetir"
        };

        var response = await client.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", payload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("SUSPENDED", doc.RootElement.GetProperty("status").GetString());

        var activeRefreshCount = await _fixture.GetActiveRefreshTokensForUserAsync(targetUserId);
        Assert.Equal(0, activeRefreshCount);

        var denylistVal = await _fixture.GetRedisStringAsync($"denylist:user:{targetUserId:D}");
        Assert.NotNull(denylistVal);

        var auditCount = await _fixture.GetAuditCountAsync("USER_STATUS_CHANGED", userId: targetUserId);
        Assert.True(auditCount >= 1);
    }

    [Fact(Timeout = 60000)]
    [Trait("Critico", "sim")]
    public async Task CA_10_5_Borda_RepeticaoDeSuspendedReexecutaEfeitos()
    {
        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");
        await _fixture.InsertUserAccountAsync(targetUserId, "alvoconc@example.test", "Utilizador Teste 12", "ACTIVE", "NONE");

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        for (int rep = 0; rep < 20; rep++)
        {
            using var barrier = new Barrier(2);
            var tasks = new Task<HttpResponseMessage>[2];

            for (int i = 0; i < 2; i++)
            {
                tasks[i] = Task.Run(async () =>
                {
                    using var c = _fixture.CreateHttpClient();
                    c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    var p = new
                    {
                        status = "SUSPENDED",
                        reason = "Concorrente"
                    };
                    barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                    return await c.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", p);
                });
            }

            var responses = await Task.WhenAll(tasks);
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        }
    }

    #endregion

    #region CA-13.1

    [Fact(Timeout = 60000)]
    public async Task CA_13_1_ReativacaoPorPlatformAdminDesbloqueiaLocked()
    {
        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");
        await _fixture.InsertUserAccountAsync(targetUserId, "alvolocked@example.test", "Utilizador Teste 13", "LOCKED", "NONE", failedAttempts: 5, lockedUntil: DateTimeOffset.UtcNow.AddMinutes(15));

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "ACTIVE",
            reason = "Reativa"
        };

        var response = await client.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", payload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.Equal("ACTIVE", root.GetProperty("status").GetString());
        Assert.NotNull(root.GetProperty("updated_at").GetString());

        var user = await _fixture.GetUserAsync(targetUserId);
        Assert.NotNull(user);
        Assert.Equal("ACTIVE", user.Status);
        Assert.Equal(0, user.FailedLoginAttempts);
        Assert.Null(user.LockedUntil);

        var auditCount = await _fixture.GetAuditCountAsync("USER_STATUS_CHANGED", userId: targetUserId);
        Assert.True(auditCount >= 1);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_13_1_Borda_ReativacaoPorPlatformAdminDesbloqueiaLocked()
    {
        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");
        await _fixture.InsertUserAccountAsync(targetUserId, "alvojaativo@example.test", "Utilizador Teste 14", "ACTIVE", "NONE");

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            status = "ACTIVE",
            reason = "Reativa Novamente"
        };

        var response = await client.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", payload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ACTIVE", doc.RootElement.GetProperty("status").GetString());
    }

    #endregion

    #region CA-13.3

    [Theory(Timeout = 60000)]
    [InlineData("{\"status\":\"ACTIVE\",\"reason\":\"Reativa\"}", HttpStatusCode.OK, "Nenhum")]
    [InlineData("{\"status\":\"LOCKED\",\"reason\":\"Bloqueio\"}", HttpStatusCode.BadRequest, "ERR-VAL-001")]
    [InlineData("{\"status\":\"ACTIVE\",\"reason\":\"1234\"}", HttpStatusCode.BadRequest, "ERR-VAL-001")]
    public async Task CA_13_3_ValidacaoDeCorpoMalformadoERepeticao(string corpo, HttpStatusCode statusEsperado, string erroEsperado)
    {
        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");
        await _fixture.InsertUserAccountAsync(targetUserId, "alvo@example.test", "Utilizador Teste 16", "ACTIVE", "NONE");

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var content = new StringContent(corpo, Encoding.UTF8, "application/json");
        var response = await client.PatchAsync($"/api/v1/users/{targetUserId:D}/status", content);

        Assert.Equal(statusEsperado, response.StatusCode);
        if (erroEsperado != "Nenhum")
        {
            var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(erroEsperado, doc.RootElement.GetProperty("code").GetString());
        }
    }

    [Fact(Timeout = 60000)]
    public async Task CA_13_3_Borda_ValidacaoDeCorpoMalformadoERepeticao()
    {
        var adminId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        await _fixture.InsertUserAccountAsync(adminId, "platadmin@example.test", "Utilizador Teste 99", "ACTIVE", "PLATFORM_ADMIN");
        await _fixture.InsertUserAccountAsync(targetUserId, "alvo@example.test", "Utilizador Teste 16", "ACTIVE", "NONE");

        var token = _fixture.CunharToken(sub: adminId, platformRole: "PLATFORM_ADMIN");

        using var client = _fixture.CreateHttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        string reason256 = new string('z', 256);
        var payloadLong = new { status = "ACTIVE", reason = reason256 };
        var resLong = await client.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", payloadLong);
        Assert.Equal(HttpStatusCode.BadRequest, resLong.StatusCode);

        var payloadBlank = new { status = "ACTIVE", reason = "       " };
        var resBlank = await client.PatchAsJsonAsync($"/api/v1/users/{targetUserId:D}/status", payloadBlank);
        Assert.Equal(HttpStatusCode.BadRequest, resBlank.StatusCode);
    }

    #endregion

    #region Fixture e Infraestrutura

    public sealed class F03Fixture : IAsyncLifetime
    {
        private readonly PostgreSqlContainer _postgres;
        private readonly RedisContainer _redis;
        private WebApplicationFactory<Program>? _factory;
        private RSA _rsa = null!;
        private TestClock _clock = null!;
        private string _connectionString = null!;
        private string _redisConn = null!;
        private IConnectionMultiplexer _redisMultiplexer = null!;

        public F03Fixture()
        {
            _postgres = new PostgreSqlBuilder("postgres:17.6")
                .WithDatabase("identity")
                .WithUsername("postgres")
                .WithPassword("postgres-test")
                .Build();

            _redis = new RedisBuilder("redis:7.4.6").Build();
        }

        public async Task InitializeAsync()
        {
            _rsa = RSA.Create(2048);
            var pem = _rsa.ExportPkcs8PrivateKeyPem();
            _clock = new TestClock(DateTimeOffset.Parse("2026-10-19T18:00:00Z"));

            await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());

            _connectionString = _postgres.GetConnectionString();
            _redisConn = _redis.GetConnectionString();

            Environment.SetEnvironmentVariable("DB_CONNECTION_STRING", _connectionString);
            Environment.SetEnvironmentVariable("REDIS_CONNECTION_STRING", _redisConn);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Testing");
            Environment.SetEnvironmentVariable("JWT_RSA_PRIVATE_KEY_PEM", pem);
            Environment.SetEnvironmentVariable("MFA_ENCRYPTION_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

            _redisMultiplexer = await ConnectionMultiplexer.ConnectAsync($"{_redisConn},allowAdmin=true");

            _factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseEnvironment("Testing");
                    builder.ConfigureServices(services =>
                    {
                        services.AddSingleton<TimeProvider>(_clock);
                    });
                });

            // Inicializar WebApplicationFactory para executar migrações de banco
            _ = _factory.CreateClient();
        }

        public async Task DisposeAsync()
        {
            _redisMultiplexer.Dispose();
            if (_factory != null) await _factory.DisposeAsync();
            await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask());
            _rsa.Dispose();
        }

        public HttpClient CreateHttpClient() => _factory!.CreateClient();

        public WebApplicationFactory<Program> CreateFactoryWithRedis(string redisConn)
        {
            return new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseEnvironment("Testing");
                    builder.ConfigureServices(services =>
                    {
                        services.AddSingleton<TimeProvider>(_clock);
                        var existing = services.FirstOrDefault(d => d.ServiceType == typeof(IConnectionMultiplexer));
                        if (existing != null)
                        {
                            services.Remove(existing);
                        }
                        var mux = ConnectionMultiplexer.Connect(redisConn + ",abortConnect=false,connectTimeout=1000,syncTimeout=1000");
                        services.AddSingleton<IConnectionMultiplexer>(mux);
                    });
                });
        }

        public async Task ResetDatabaseAndRedisAsync()
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "TRUNCATE user_account, refresh_token, auth_audit_log CASCADE;";
            await cmd.ExecuteNonQueryAsync();

            var server = _redisMultiplexer.GetServer(_redisMultiplexer.GetEndPoints()[0]);
            await server.FlushDatabaseAsync();
        }

        public string CunharToken(
            Guid sub,
            string platformRole = "NONE",
            Guid? fid = null,
            long? iat = null,
            long? exp = null)
        {
            long nowSec = iat ?? _clock.GetUtcNow().ToUnixTimeSeconds();
            long expSec = exp ?? (nowSec + 900);

            var effectiveFid = fid ?? OpenSession(sub);

            var payloadObj = new JsonObject
            {
                ["jti"] = Guid.CreateVersion7().ToString("D"),
                ["sub"] = sub.ToString("D"),
                ["iat"] = nowSec,
                ["exp"] = expSec,
                ["iss"] = "identity-service",
                ["aud"] = "identity",
                ["platform_role"] = platformRole
            };

            payloadObj["fid"] = effectiveFid.ToString("D");

            var signingCredentials = new SigningCredentials(
                new RsaSecurityKey(_rsa) { KeyId = "key-2026-01" },
                SecurityAlgorithms.RsaSha256);

            var handler = new JsonWebTokenHandler();
            return handler.CreateToken(payloadObj.ToJsonString(), signingCredentials);
        }

        public async Task InsertUserAccountAsync(Guid id, string email, string name, string status, string platformRole, int failedAttempts = 0, DateTimeOffset? lockedUntil = null)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, locked_until, created_at, updated_at) VALUES (@id, @email, @pwd, @name, @status, @role, @failed, @locked, @now, @now) ON CONFLICT (id) DO NOTHING;";
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("email", email);
            cmd.Parameters.AddWithValue("pwd", "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHRzb21lc2FsdA$abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG");
            cmd.Parameters.AddWithValue("name", name);
            cmd.Parameters.AddWithValue("status", status);
            cmd.Parameters.AddWithValue("role", platformRole);
            cmd.Parameters.AddWithValue("failed", failedAttempts);
            cmd.Parameters.AddWithValue("locked", (object?)lockedUntil ?? DBNull.Value);
            cmd.Parameters.AddWithValue("now", _clock.GetUtcNow());
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Sessão ativa que o login teria gravado: a administração a confere no banco.</summary>
        private Guid OpenSession(Guid userId)
        {
            var family = Guid.CreateVersion7();
            using var conn = new NpgsqlConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, expires_at, created_at) VALUES (gen_random_uuid(), @f, @u, @h, 'ACTIVE', @e, @n);";
            cmd.Parameters.AddWithValue("f", family);
            cmd.Parameters.AddWithValue("u", userId);
            cmd.Parameters.AddWithValue("h", family.ToString("N") + family.ToString("N"));
            cmd.Parameters.AddWithValue("e", _clock.GetUtcNow().AddDays(7));
            cmd.Parameters.AddWithValue("n", _clock.GetUtcNow());
            cmd.ExecuteNonQuery();
            return family;
        }

        public async Task InsertRefreshTokenAsync(
            Guid id, Guid familyId, Guid userId, string tokenHash, string status)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, expires_at, created_at) VALUES (@id, @familyId, @userId, @hash, @status, @expires, @now);";
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("familyId", familyId);
            cmd.Parameters.AddWithValue("userId", userId);
            cmd.Parameters.AddWithValue("hash", tokenHash);
            cmd.Parameters.AddWithValue("status", status);
            cmd.Parameters.AddWithValue("expires", _clock.GetUtcNow().AddDays(7));
            cmd.Parameters.AddWithValue("now", _clock.GetUtcNow());
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<int> GetActiveRefreshTokensForUserAsync(Guid userId)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM refresh_token WHERE user_id = @id AND status = 'ACTIVE';";
            cmd.Parameters.AddWithValue("id", userId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
        }

        public sealed record UserRecord(string Status, int FailedLoginAttempts, DateTimeOffset? LockedUntil);

        public async Task<UserRecord?> GetUserAsync(Guid userId)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT status, failed_login_attempts, locked_until FROM user_account WHERE id = @id;";
            cmd.Parameters.AddWithValue("id", userId);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                return new UserRecord(
                    reader.GetString(0),
                    reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetDateTime(2)
                );
            }
            return null;
        }

        public async Task<int> GetAuditCountAsync(string eventType, Guid? userId = null)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            var sql = "SELECT COUNT(*) FROM auth_audit_log WHERE event_type = @eventType";
            cmd.Parameters.AddWithValue("eventType", eventType);
            if (userId.HasValue)
            {
                sql += " AND user_id = @userId";
                cmd.Parameters.AddWithValue("userId", userId.Value);
            }
            cmd.CommandText = sql;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
        }

        public async Task<string?> GetRedisStringAsync(string key)
        {
            var db = _redisMultiplexer.GetDatabase();
            var val = await db.StringGetAsync(key);
            return val.IsNullOrEmpty ? null : val.ToString();
        }

        public async Task SetRedisStringAsync(string key, string value, TimeSpan? ttl = null)
        {
            var db = _redisMultiplexer.GetDatabase();
            await db.StringSetAsync(key, value);
            if (ttl.HasValue)
            {
                await db.KeyExpireAsync(key, ttl.Value);
            }
        }

        private sealed class TestClock : TimeProvider
        {
            private DateTimeOffset _utcNow;

            public TestClock(DateTimeOffset initial)
            {
                _utcNow = new DateTimeOffset(initial.Year, initial.Month, initial.Day, initial.Hour, initial.Minute, initial.Second, TimeSpan.Zero);
            }

            public override DateTimeOffset GetUtcNow() => _utcNow;
            public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
            public void Set(DateTimeOffset time) =>
                _utcNow = new DateTimeOffset(time.Year, time.Month, time.Day, time.Hour, time.Minute, time.Second, TimeSpan.Zero);
        }
    }

    #endregion
}
