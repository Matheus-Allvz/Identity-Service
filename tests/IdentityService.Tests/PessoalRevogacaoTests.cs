using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    private sealed record Session(string Access, string Refresh);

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
            });
        });
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().HashPassword(Password);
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
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        return response.IsSuccessStatusCode
            ? (response.StatusCode, null, new Session(root.GetProperty("access_token").GetString()!, root.GetProperty("refresh_token").GetString()!))
            : (response.StatusCode, root.GetProperty("code").GetString(), null);
    }

    private Task<(HttpStatusCode Status, string? Code, Session? Session)> TryLoginAsync(string email = Email, string password = Password) =>
        PostAsync("/api/v1/auth/login", new { email, password });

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

        for (var i = 0; i < 5; i++)
            Assert.Equal((HttpStatusCode.Unauthorized, "ERR-AUTH-001"), await StatusAndCodeAsync(TryLoginAsync(password: "SenhaErrada123!")));

        await using (var db = fixture.CreateDbContext())
        {
            var user = await db.UserAccounts.SingleAsync(u => u.Id == _userId);
            Assert.Equal((UserStatus.LOCKED, 5, _time.GetUtcNow().AddMinutes(15)), (user.Status, user.FailedLoginAttempts, user.LockedUntil));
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
}
