using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>ADR-27 §2.5: o que cai em cada revogação, a trava por senha errada e a janela de 30 s do refresh.</summary>
[Trait("Fase", "Pessoal")]
[Collection("SharedContainers")]
public class PessoalRevogacaoTests(TestcontainersFixture fixture) : IAsyncLifetime
{
    private const string Password = "PasswordSegura123!";
    private const string AdminEmail = "admin@example.test";
    private const string Email = "pessoa@example.test";
    private const int Repeticoes = 15;

    private readonly TestTimeProvider _time = new();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly HookedPasswordHasher _hasher = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    private sealed record Session(string Access, string Refresh);

    /// <summary>Hasher real com ganchos: o que o teste faz no gancho acontece durante o Argon2 do pedido.</summary>
    private sealed class HookedPasswordHasher : IPasswordHasher
    {
        private readonly PasswordHasher _inner = new();
        public Action? OnVerify { get; set; }
        public Action? OnHash { get; set; }

        public string HashPassword(string password)
        {
            OnHash?.Invoke();
            return _inner.HashPassword(password);
        }

        public bool VerifyPassword(string password, string passwordHash)
        {
            OnVerify?.Invoke();
            return _inner.VerifyPassword(password, passwordHash);
        }

        public void VerifyPasswordDummy(string password) => _inner.VerifyPasswordDummy(password);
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
                s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01"));
                s.AddSingleton<TimeProvider>(_time);
                s.AddSingleton<IPasswordHasher>(_hasher);
            });
        });
        _client = _factory.CreateClient();

        var hash = _hasher.HashPassword(Password);
        var now = _time.GetUtcNow();
        await using var db = fixture.CreateDbContext();
        db.UserAccounts.AddRange(
            new UserAccount { Id = _userId, Email = Email, PasswordHash = hash, Name = "Pessoa Teste", PlatformRole = PlatformRole.NONE, CreatedAt = now, UpdatedAt = now },
            new UserAccount { Id = Guid.NewGuid(), Email = AdminEmail, PasswordHash = hash, Name = "Admin Teste", PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private async Task<(HttpStatusCode Status, string? Code, Session? Session)> PostAsync(string path, object body)
    {
        using var response = await _client.PostAsJsonAsync(path, body);
        return await ReadAsync(response);
    }

    private static async Task<(HttpStatusCode Status, string? Code, Session? Session)> ReadAsync(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.NoContent)
            return (response.StatusCode, null, null);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        return response.IsSuccessStatusCode
            ? (response.StatusCode, null, new Session(root.GetProperty("access_token").GetString()!, root.GetProperty("refresh_token").GetString()!))
            : (response.StatusCode, root.GetProperty("code").GetString(), null);
    }

    private async Task<(HttpStatusCode Status, string? Code, Session? Session)> TryLoginAsync(string email = Email, string password = Password)
    {
        using var response = await SegundoFator.EntrarAsync(_client, email, password, _time.GetUtcNow());
        return await ReadAsync(response);
    }

    private async Task<Session> LoginAsync(string email = Email) => (await TryLoginAsync(email)).Session!;

    private Task<(HttpStatusCode Status, string? Code, Session? Session)> TryRefreshAsync(string raw) =>
        PostAsync("/api/v1/auth/refresh", new { refresh_token = raw });

    private async Task<Session> RefreshAsync(string raw)
    {
        var (status, _, session) = await TryRefreshAsync(raw);
        Assert.Equal(HttpStatusCode.OK, status);
        return session!;
    }

    private async Task AssertRefusedAsync(string raw, HttpStatusCode status, string code)
    {
        var result = await TryRefreshAsync(raw);
        Assert.Equal((status, code), (result.Status, result.Code));
    }

    private Task AssertReuseAsync(string raw) => AssertRefusedAsync(raw, HttpStatusCode.Unauthorized, "ERR-AUTH-006");

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, string access)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    private async Task AssertAliveAsync(Session session)
    {
        Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Get, "/api/v1/auth/me", session.Access));
        await RefreshAsync(session.Refresh);
    }

    private static string Hash(string raw) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)));

    /// <summary>Todos os tokens da sessão a que o refresh token pertence.</summary>
    private async Task<List<RefreshToken>> FamilyOfAsync(string raw)
    {
        var hash = Hash(raw);
        await using var db = fixture.CreateDbContext();
        var family = await db.RefreshTokens.Where(r => r.TokenHash == hash).Select(r => r.FamilyId).SingleAsync();
        return await db.RefreshTokens.AsNoTracking().Where(r => r.FamilyId == family).ToListAsync();
    }

    private async Task AssertSessionDeadAsync(string raw) =>
        Assert.All(await FamilyOfAsync(raw), r => Assert.Equal(RefreshTokenStatus.REVOKED, r.Status));

    private async Task<int> AuditCountAsync(AuditEventType type)
    {
        await using var db = fixture.CreateDbContext();
        return await db.AuthAuditLogs.CountAsync(a => a.UserId == _userId && a.EventType == type);
    }

    private async Task AssertNoDenylistAsync()
    {
        using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(fixture.GetRedisConnectionString());
        Assert.False(await redis.GetDatabase().KeyExistsAsync($"denylist:user:{_userId:D}"), "denylist:user derrubaria as outras sessões");
    }

    private static async Task<T[]> ParallelAsync<T>(params Func<Task<T>>[] calls)
    {
        using var barrier = new Barrier(calls.Length);
        return await Task.WhenAll(calls.Select(call => Task.Run(() =>
        {
            barrier.SignalAndWait();
            return call();
        })));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_8_trava_nao_derruba_sessao_aberta()
    {
        var a = await LoginAsync();
        var b = await LoginAsync();
        _time.Advance(TimeSpan.FromSeconds(5));

        await fixture.SeedLoginFailuresAsync(_userId, 45, _time.GetUtcNow());
        for (var i = 0; i < 5; i++)
            Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-001"), await StatusAndCodeAsync(TryLoginAsync(password: "SenhaErrada123!")));

        await using (var db = fixture.CreateDbContext())
        {
            var user = await db.UserAccounts.SingleAsync(u => u.Id == _userId);
            Assert.Equal((UserStatus.LOCKED, 50, _time.GetUtcNow().AddMinutes(15)), (user.Status, user.FailedLoginAttempts, user.LockedUntil));
        }

        Assert.Equal(1, await AuditCountAsync(AuditEventType.USER_LOCKED));
        await AssertNoDenylistAsync();

        // As duas sessões abertas seguem, com o access token antigo e com a renovação.
        await AssertAliveAsync(a);
        await AssertAliveAsync(b);

        // Login novo, só depois dos 15 minutos, mesmo com a senha certa.
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-001"), await StatusAndCodeAsync(TryLoginAsync()));
        _time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-001"), await StatusAndCodeAsync(TryLoginAsync()));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((HttpStatusCode.OK, null), await StatusAndCodeAsync(TryLoginAsync()));
    }

    private static async Task<(HttpStatusCode, string?)> StatusAndCodeAsync(Task<(HttpStatusCode Status, string? Code, Session? Session)> call)
    {
        var result = await call;
        return (result.Status, result.Code);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_2_revogar_uma_sessao_preserva_a_outra()
    {
        var a = await LoginAsync();
        var b = await LoginAsync();
        var admin = await LoginAsync(AdminEmail);
        _time.Advance(TimeSpan.FromSeconds(5));
        var family = (await FamilyOfAsync(a.Refresh)).Single().FamilyId;

        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Delete, $"/api/v1/users/{_userId:D}/sessions/{family:D}", admin.Access));

        await AssertRefusedAsync(a.Refresh, HttpStatusCode.Unauthorized, "ERR-AUTH-005");
        await AssertSessionDeadAsync(a.Refresh);
        await AssertNoDenylistAsync();
        await AssertAliveAsync(b);
        Assert.Equal(1, await AuditCountAsync(AuditEventType.SESSION_REVOKED));
        // Token revogado de sessão já encerrada não é reuso.
        Assert.Equal(0, await AuditCountAsync(AuditEventType.TOKEN_REUSE_DETECTED));
    }

    [Fact(Timeout = 120000)]
    public async Task Refresh_repetido_em_10s_emite_novo_par()
    {
        var a = await LoginAsync();
        var b = await LoginAsync();
        var lost = await RefreshAsync(a.Refresh);
        var consumedAt = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromSeconds(10));

        var again = await RefreshAsync(a.Refresh);

        Assert.NotEqual(lost.Refresh, again.Refresh);
        var family = await FamilyOfAsync(a.Refresh);
        Assert.Equal(3, family.Count);
        var original = family.Single(r => r.TokenHash == Hash(a.Refresh));
        var successor = family.Single(r => r.TokenHash == Hash(lost.Refresh));
        var current = family.Single(r => r.TokenHash == Hash(again.Refresh));
        Assert.Equal((RefreshTokenStatus.CONSUMED, consumedAt, current.Id), (original.Status, original.ConsumedAt, original.ReplacedById));
        Assert.Equal((RefreshTokenStatus.REVOKED, _time.GetUtcNow()), (successor.Status, successor.RevokedAt));
        Assert.Equal(RefreshTokenStatus.ACTIVE, current.Status);
        Assert.Equal(0, await AuditCountAsync(AuditEventType.TOKEN_REUSE_DETECTED));
        await AssertNoDenylistAsync();
        await AssertAliveAsync(again);
        await AssertAliveAsync(b);
    }

    [Fact(Timeout = 120000)]
    public async Task Refresh_janela_conta_do_primeiro_uso_e_fecha_em_30s_exatos()
    {
        var a = await LoginAsync();
        await RefreshAsync(a.Refresh);
        _time.Advance(TimeSpan.FromSeconds(20));
        await RefreshAsync(a.Refresh);
        _time.Advance(TimeSpan.FromMilliseconds(9999));
        await RefreshAsync(a.Refresh);
        _time.Advance(TimeSpan.FromMilliseconds(1));

        await AssertReuseAsync(a.Refresh);
        await AssertSessionDeadAsync(a.Refresh);
    }

    [Fact(Timeout = 120000)]
    public async Task Refresh_repetido_apos_31s_revoga_so_a_sessao()
    {
        var a = await LoginAsync();
        var b = await LoginAsync();
        var next = await RefreshAsync(a.Refresh);
        _time.Advance(TimeSpan.FromSeconds(31));

        await AssertReuseAsync(a.Refresh);

        await AssertSessionDeadAsync(a.Refresh);
        await AssertRefusedAsync(next.Refresh, HttpStatusCode.Unauthorized, "ERR-AUTH-005");
        Assert.Equal(1, await AuditCountAsync(AuditEventType.TOKEN_REUSE_DETECTED));
        await AssertNoDenylistAsync();
        await AssertAliveAsync(b);
    }

    [Fact(Timeout = 120000)]
    public async Task Refresh_repetido_com_sucessor_ja_usado_revoga_a_sessao()
    {
        var a = await LoginAsync();
        var b = await LoginAsync();
        var next = await RefreshAsync(a.Refresh);
        await RefreshAsync(next.Refresh);
        _time.Advance(TimeSpan.FromSeconds(10));

        await AssertReuseAsync(a.Refresh);

        await AssertSessionDeadAsync(a.Refresh);
        Assert.Equal(1, await AuditCountAsync(AuditEventType.TOKEN_REUSE_DETECTED));
        await AssertNoDenylistAsync();
        await AssertAliveAsync(b);
    }

    // Quem copiou o token e o repetiu na janela ficou com a sessão; a vítima, ao usar o sucessor substituído, a encerra.
    [Fact(Timeout = 120000)]
    public async Task Sucessor_substituido_na_janela_conta_como_reuso()
    {
        var a = await LoginAsync();
        var b = await LoginAsync();
        var victim = await RefreshAsync(a.Refresh);
        _time.Advance(TimeSpan.FromSeconds(10));
        var thief = await RefreshAsync(a.Refresh);

        await AssertReuseAsync(victim.Refresh);

        await AssertSessionDeadAsync(a.Refresh);
        await AssertRefusedAsync(thief.Refresh, HttpStatusCode.Unauthorized, "ERR-AUTH-005");
        await AssertRefusedAsync(victim.Refresh, HttpStatusCode.Unauthorized, "ERR-AUTH-005");
        Assert.Equal(1, await AuditCountAsync(AuditEventType.TOKEN_REUSE_DETECTED));
        await AssertNoDenylistAsync();
        await AssertAliveAsync(b);
    }

    [Theory(Timeout = 120000)]
    [InlineData(UserStatus.SUSPENDED)]
    [InlineData(UserStatus.DELETED)]
    public async Task Refresh_repetido_na_janela_confere_a_conta(UserStatus status)
    {
        var a = await LoginAsync();
        await RefreshAsync(a.Refresh);
        await using (var db = fixture.CreateDbContext())
        {
            var user = await db.UserAccounts.SingleAsync(u => u.Id == _userId);
            user.Status = status;
            user.DeletedAt = status == UserStatus.DELETED ? _time.GetUtcNow() : null;
            user.StatusBeforeDelete = status == UserStatus.DELETED ? UserStatus.ACTIVE : null;
            await db.SaveChangesAsync();
        }

        await AssertRefusedAsync(a.Refresh, HttpStatusCode.Forbidden, "ERR-AUTH-004");
        await AssertSessionDeadAsync(a.Refresh);
    }

    [Fact(Timeout = 120000)]
    public async Task Dois_refresh_simultaneos_deixam_um_token_ativo()
    {
        for (var i = 0; i < Repeticoes; i++)
        {
            var a = await LoginAsync();

            // Primeiro com o token ainda ativo; depois os dois repetem o token já usado.
            for (var round = 0; round < 2; round++)
            {
                var results = await ParallelAsync(() => TryRefreshAsync(a.Refresh), () => TryRefreshAsync(a.Refresh));

                Assert.All(results, r => Assert.Equal((HttpStatusCode.OK, null), (r.Status, r.Code)));
                var active = Assert.Single(await FamilyOfAsync(a.Refresh), r => r.Status == RefreshTokenStatus.ACTIVE);
                Assert.Contains(active.TokenHash, results.Select(r => Hash(r.Session!.Refresh)));
            }
        }

        Assert.Equal(0, await AuditCountAsync(AuditEventType.TOKEN_REUSE_DETECTED));
        await AssertNoDenylistAsync();
    }

    // Nas duas ordens possíveis, o segundo a chegar é reuso: o sucessor já foi usado, ou já foi substituído.
    [Fact(Timeout = 120000)]
    public async Task Repeticao_junto_com_uso_do_sucessor_nao_deixa_dois_ativos()
    {
        for (var i = 0; i < Repeticoes; i++)
        {
            var a = await LoginAsync();
            var next = await RefreshAsync(a.Refresh);

            var results = await ParallelAsync(() => TryRefreshAsync(a.Refresh), () => TryRefreshAsync(next.Refresh));

            Assert.Single(results, r => r.Status == HttpStatusCode.OK);
            Assert.Single(results, r => (r.Status, r.Code) == (HttpStatusCode.Unauthorized, "ERR-AUTH-006"));
            await AssertSessionDeadAsync(a.Refresh);
        }
    }

    // Sem denylist, a revogação precisa alcançar também o token que nasce no meio dela.
    [Fact(Timeout = 120000)]
    public async Task Revogar_a_sessao_junto_com_refresh_nao_deixa_token_ativo()
    {
        var admin = await LoginAsync(AdminEmail);
        for (var i = 0; i < Repeticoes; i++)
        {
            var a = await LoginAsync();
            var family = (await FamilyOfAsync(a.Refresh)).Single().FamilyId;

            var results = await ParallelAsync(
                async () => (await TryRefreshAsync(a.Refresh)).Status,
                () => SendAsync(HttpMethod.Delete, $"/api/v1/users/{_userId:D}/sessions/{family:D}", admin.Access));

            Assert.Contains(results[0], new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
            Assert.Equal(HttpStatusCode.NoContent, results[1]);
            await AssertSessionDeadAsync(a.Refresh);
        }
    }

    // ---------- ordem forçada ----------

    private async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Roda <paramref name="sql"/> em uma transação do teste com a linha da conta travada, dispara o pedido, espera ele
    /// ficar parado em uma trava do banco e só então confirma: o pedido corre sempre no meio da outra gravação.
    /// </summary>
    private async Task<T> DuringAsync<T>(string sql, Func<Task<T>> request)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"SELECT id FROM user_account WHERE id = '{_userId}' FOR NO KEY UPDATE; {sql}", conn, tx))
            await cmd.ExecuteNonQueryAsync();

        var pending = Task.Run(request);
        await using (var probe = new NpgsqlConnection(fixture.GetConnectionString()))
        {
            await probe.OpenAsync();
            await using var blocked = new NpgsqlCommand($"SELECT count(*) FROM pg_stat_activity WHERE {conn.ProcessID} = ANY (pg_blocking_pids(pid))", probe);
            for (var i = 0; (long)(await blocked.ExecuteScalarAsync())! == 0; i++)
            {
                Assert.True(i < 500 && !pending.IsCompleted, "o pedido não esperou a trava da conta");
                await Task.Delay(20);
            }
        }

        await tx.CommitAsync();
        return await pending;
    }

    private async Task<(HttpStatusCode Status, int? Revoked)> RevokeAllAsync(string access)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/users/{_userId:D}/sessions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var response = await _client.SendAsync(request);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.TryGetProperty("sessions_revoked", out var n) ? n.GetInt32() : null);
    }

    // O refresh já girou o token, mas ainda não confirmou, quando chega o "revogar todas".
    [Fact(Timeout = 120000)]
    public async Task Revogar_todas_no_meio_de_um_refresh_alcanca_o_token_novo()
    {
        var admin = await LoginAsync(AdminEmail);
        var a = await LoginAsync();
        var family = (await FamilyOfAsync(a.Refresh)).Single().FamilyId;

        var result = await DuringAsync(
            $"UPDATE refresh_token SET status = 'CONSUMED', consumed_at = created_at WHERE family_id = '{family}'; " +
            "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, created_at, expires_at) " +
            $"SELECT gen_random_uuid(), family_id, user_id, '{Hash("sucessor")}', 'ACTIVE', created_at, expires_at FROM refresh_token WHERE family_id = '{family}'",
            () => RevokeAllAsync(admin.Access));

        Assert.Equal((HttpStatusCode.OK, 1), result);
        Assert.Equal(2, (await FamilyOfAsync(a.Refresh)).Count);
        await AssertSessionDeadAsync(a.Refresh);
    }

    [Fact(Timeout = 120000)]
    public async Task Revogar_todas_nao_conta_sessao_encerrada_no_meio()
    {
        var admin = await LoginAsync(AdminEmail);
        var a = await LoginAsync();
        await LoginAsync();
        var family = (await FamilyOfAsync(a.Refresh)).Single().FamilyId;

        var result = await DuringAsync(
            $"UPDATE refresh_token SET status = 'REVOKED', revoked_at = created_at WHERE family_id = '{family}'",
            () => RevokeAllAsync(admin.Access));

        Assert.Equal((HttpStatusCode.OK, 1), result);
    }

    [Fact(Timeout = 120000)]
    public async Task Refresh_repetido_na_janela_com_conta_na_denylist_recusa()
    {
        var a = await LoginAsync();
        await RefreshAsync(a.Refresh);
        _time.Advance(TimeSpan.FromSeconds(10));
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IdentityService.Modules.M00Transversal.Redis.IDenylist>().BlockUserAsync(_userId);

        await AssertRefusedAsync(a.Refresh, HttpStatusCode.Forbidden, "ERR-AUTH-004");
        await AssertSessionDeadAsync(a.Refresh);
    }

    // ---------- a conta muda durante o Argon2 ----------

    private static readonly string OtherHash = new PasswordHasher().HashPassword("OutraSenhaSegura123!");

    private const string Suspend = "status = 'SUSPENDED', locked_until = NULL";
    private const string Delete = "status = 'DELETED', deleted_at = now(), status_before_delete = 'ACTIVE', locked_until = NULL";

    /// <summary>Durante a conferência da senha do próximo pedido, outra conexão altera a conta e confirma.</summary>
    private void ChangeAccountDuringVerify(string set) => _hasher.OnVerify = () =>
    {
        _hasher.OnVerify = null;
        ExecAsync($"UPDATE user_account SET {set} WHERE id = '{_userId}'").GetAwaiter().GetResult();
    };

    private Task<(HttpStatusCode Status, string? Code, Session? Session)> TryChangePasswordAsync(string current, string next = "SenhaNovaSegura123!") =>
        PostAsync("/api/v1/auth/change-password", new { email = Email, current_password = current, new_password = next });

    private Task MarkPasswordChangePendingAsync() => ExecAsync(
        $"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = '{_time.GetUtcNow().AddHours(72):O}' WHERE id = '{_userId}'");

    private async Task<UserAccount> AccountAsync()
    {
        await using var db = fixture.CreateDbContext();
        return await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == _userId);
    }

    public static TheoryData<string, HttpStatusCode, string> MudancasNoMeio => new()
    {
        { $"password_hash = '{OtherHash}'", HttpStatusCode.Unauthorized, "ERR-AUTH-001" },
        { "email = 'novo@example.test'", HttpStatusCode.Unauthorized, "ERR-AUTH-001" },
        { Suspend, HttpStatusCode.Forbidden, "ERR-AUTH-004" },
        { Delete, HttpStatusCode.Unauthorized, "ERR-AUTH-001" },
        { "status = 'LOCKED', failed_login_attempts = 5, locked_until = '2027-01-01'", HttpStatusCode.Unauthorized, "ERR-AUTH-001" },
    };

    // A senha estava certa quando foi lida; o que vale é a conta na hora de gravar.
    [Theory(Timeout = 120000)]
    [MemberData(nameof(MudancasNoMeio))]
    public async Task Login_com_a_conta_alterada_durante_o_hash_nao_abre_sessao(string set, HttpStatusCode status, string code)
    {
        ChangeAccountDuringVerify(set);
        var depois = await StatusAndCodeAsync(TryLoginAsync());

        Assert.Equal((status, code), depois);
        await using var db = fixture.CreateDbContext();
        Assert.False(await db.RefreshTokens.AnyAsync(r => r.UserId == _userId));
        Assert.Equal(0, await AuditCountAsync(AuditEventType.LOGIN_SUCCESS));
    }

    [Theory(Timeout = 120000)]
    [MemberData(nameof(MudancasNoMeio))]
    public async Task Troca_de_senha_com_a_conta_alterada_durante_o_hash_nao_troca(string set, HttpStatusCode status, string code)
    {
        // A trava vencida é o caso em que o pedido gravaria ACTIVE por cima do estado novo.
        await MarkPasswordChangePendingAsync();
        await ExecAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_time.GetUtcNow().AddMinutes(-1):O}' WHERE id = '{_userId}'");
        ChangeAccountDuringVerify(set);

        Assert.Equal((status, code), await StatusAndCodeAsync(TryChangePasswordAsync(Password)));

        var user = await AccountAsync();
        Assert.True(user.MustChangePassword);
        Assert.False(new PasswordHasher().VerifyPassword("SenhaNovaSegura123!", user.PasswordHash));
        Assert.Equal(0, await AuditCountAsync(AuditEventType.PASSWORD_CHANGED));
        if (set == Suspend || set == Delete)
            Assert.Equal(set == Suspend ? UserStatus.SUSPENDED : UserStatus.DELETED, user.Status);
    }

    // O segundo hash da troca (o da senha nova) também roda sem segurar a trava: a suspensão no meio dele vale.
    [Fact(Timeout = 120000)]
    public async Task Troca_de_senha_com_suspensao_durante_o_hash_da_senha_nova_nao_troca()
    {
        await MarkPasswordChangePendingAsync();
        _hasher.OnHash = () =>
        {
            _hasher.OnHash = null;
            ExecAsync($"UPDATE user_account SET {Suspend} WHERE id = '{_userId}'").GetAwaiter().GetResult();
        };

        Assert.Equal((HttpStatusCode.Forbidden, "ERR-AUTH-004"), await StatusAndCodeAsync(TryChangePasswordAsync(Password)));
        var user = await AccountAsync();
        Assert.Equal((UserStatus.SUSPENDED, true), (user.Status, user.MustChangePassword));
    }

    [Theory(Timeout = 120000)]
    [InlineData(false, Suspend, HttpStatusCode.Forbidden, "ERR-AUTH-004")]
    [InlineData(false, Delete, HttpStatusCode.Unauthorized, "ERR-AUTH-001")]
    [InlineData(true, Suspend, HttpStatusCode.Forbidden, "ERR-AUTH-004")]
    [InlineData(true, Delete, HttpStatusCode.Unauthorized, "ERR-AUTH-001")]
    public async Task Quinquagesima_senha_errada_nao_trava_conta_suspensa_ou_excluida_no_meio(bool changePassword, string set, HttpStatusCode status, string code)
    {
        await fixture.SeedLoginFailuresAsync(_userId, 49, _time.GetUtcNow());
        ChangeAccountDuringVerify(set);

        var last = changePassword ? TryChangePasswordAsync("SenhaErrada123!") : TryLoginAsync(password: "SenhaErrada123!");

        Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-001"), await StatusAndCodeAsync(last));
        var user = await AccountAsync();
        // A suspensa conta a falha e chega ao teto, sem travar (T-014d); a excluída não conta.
        Assert.Equal((set == Suspend ? UserStatus.SUSPENDED : UserStatus.DELETED, set == Suspend ? 50 : 49, null), (user.Status, user.FailedLoginAttempts, user.LockedUntil));
        Assert.Equal((0, 1), (await AuditCountAsync(AuditEventType.USER_LOCKED), await AuditCountAsync(AuditEventType.LOGIN_FAILED)));

        // Passado o prazo da trava que não houve, a senha certa não reativa a conta.
        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal((status, code), await StatusAndCodeAsync(TryLoginAsync()));
    }

    [Theory(Timeout = 120000)]
    [InlineData(4, false)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    public async Task Senhas_erradas_simultaneas_contam_todas_ate_travar(int total, bool changePassword)
    {
        // 45 falhas de outras origens: a 5.ª daqui bloqueia esta origem e é a 50.ª da conta.
        await fixture.SeedLoginFailuresAsync(_userId, 45, _time.GetUtcNow());

        // A barreira solta as conferências de quatro em quatro, as vagas do limite: as da mesma leva leram a conta antes de
        // qualquer uma delas gravar, e a segunda leva passa da 49.ª para a 50.ª falha.
        using var barrier = new Barrier(HashLimit.Permits);
        _hasher.OnVerify = () => Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(60)));

        var results = await Task.WhenAll(Enumerable.Range(0, total).Select(_ => Task.Run(() =>
            StatusAndCodeAsync(changePassword ? TryChangePasswordAsync("SenhaErrada123!") : TryLoginAsync(password: "SenhaErrada123!")))));
        _hasher.OnVerify = null;

        Assert.All(results, r => Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-001"), r));
        var user = await AccountAsync();
        var locks = total >= 5;
        Assert.Equal((locks ? UserStatus.LOCKED : UserStatus.ACTIVE, 45 + Math.Min(total, 5)), (user.Status, user.FailedLoginAttempts));
        Assert.Equal(locks ? _time.GetUtcNow().AddMinutes(15) : null, user.LockedUntil);
        Assert.Equal(locks ? 1 : 0, await AuditCountAsync(AuditEventType.USER_LOCKED));
        Assert.Equal(total, await AuditCountAsync(AuditEventType.LOGIN_FAILED)); // a que trava a conta também bloqueia a origem, com evento próprio
    }

    // ---------- administração no meio da senha errada que trava ----------

    [Theory(Timeout = 120000)]
    [InlineData("suspender", UserStatus.SUSPENDED)]
    [InlineData("reativar", UserStatus.ACTIVE)]
    [InlineData("destravar", UserStatus.ACTIVE)]
    [InlineData("excluir", UserStatus.DELETED)]
    public async Task Administracao_no_meio_da_trava_por_senha_grava_estado_coerente(string operation, UserStatus expected)
    {
        var admin = await LoginAsync(AdminEmail);
        var path = $"/api/v1/users/{_userId:D}";
        using var request = operation switch
        {
            "excluir" => new HttpRequestMessage(HttpMethod.Delete, path),
            "destravar" => new HttpRequestMessage(HttpMethod.Post, $"{path}/unlock"),
            _ => new HttpRequestMessage(HttpMethod.Patch, $"{path}/status")
            {
                Content = JsonContent.Create(new { status = expected.ToString(), reason = "motivo do teste" })
            }
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin.Access);

        using var response = await DuringAsync(
            $"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_time.GetUtcNow().AddMinutes(15):O}' WHERE id = '{_userId}'",
            () => _client.SendAsync(request));

        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}");
        var user = await AccountAsync();
        // Suspender é a única que preserva a contagem (T-014a, rodada 5).
        Assert.Equal((expected, operation == "suspender" ? 5 : 0, null), (user.Status, user.FailedLoginAttempts, user.LockedUntil));
    }
}
