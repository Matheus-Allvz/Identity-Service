using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using M11Module = IdentityService.Modules.M11Esquema.ModuleRegistration;

namespace IdentityService.Tests;

/// <summary>
/// Proteção do último PLATFORM_ADMIN ativo (TDD §4.6.3, RT-4): regra "não piora", contagem, trava de chave fixa e duas
/// mutações simultâneas nos dois últimos administradores → só uma passa. Direto no banco.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M10ProtecaoPlataformaTests
{
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdGVzdGU$aGFzaHRlc3Rl";

    private readonly TestcontainersFixture _fixture;

    public M10ProtecaoPlataformaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, -1, false)]
    [InlineData(1, 0, true)]
    [InlineData(2, 1, false)]
    [InlineData(3, 0, true)]
    public void RT_4_LeavesNone_SoRecusaQuandoPiora(int before, int after, bool expected)
    {
        Assert.Equal(expected, ProtectionRules.LeavesNone(before, after));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_17_UltimoPlatformAdminAtivo_Da409()
    {
        var cs = await NewDatabaseAsync();
        var admin = await InsertUserAsync(cs, "ACTIVE", "PLATFORM_ADMIN");
        await InsertUserAsync(cs, "SUSPENDED", "PLATFORM_ADMIN"); // não conta
        await InsertUserAsync(cs, "DELETED", "PLATFORM_ADMIN");   // não conta
        var common = await InsertUserAsync(cs, "ACTIVE", "NONE");

        await using var db = Db(cs);
        Assert.Equal(1, await PlatformAdminProtection.CountActivePlatformAdminsAsync(db, default));
        await using (await db.Database.BeginTransactionAsync())
        {
            await PlatformAdminProtection.LockPlatformAsync(db, default);
            Assert.Equal("ERR-CTX-009", (await Assert.ThrowsAsync<ApiErrorException>(() =>
                PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(db, admin, remainsActiveAdmin: false, default))).Code);
            await PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(db, common, remainsActiveAdmin: false, default);
        }

        await InsertUserAsync(cs, "LOCKED", "PLATFORM_ADMIN"); // LOCKED conta
        Assert.Equal(2, await PlatformAdminProtection.CountActivePlatformAdminsAsync(db, default));
        await using (await db.Database.BeginTransactionAsync())
        {
            await PlatformAdminProtection.LockPlatformAsync(db, default);
            await PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(db, admin, remainsActiveAdmin: false, default);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task RT_4_SemTransacao_ARegraRecusaRodar()
    {
        var cs = await NewDatabaseAsync();
        await using var db = Db(cs);
        await Assert.ThrowsAsync<InvalidOperationException>(() => PlatformAdminProtection.LockPlatformAsync(db, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(db, Guid.NewGuid(), false, default));
        // A trava da conta sairia na hora, e a revogação não entraria em fila com o login e o refresh.
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.LockUserAccountAsync(Guid.NewGuid(), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SessionStore(db, TimeProvider.System).RevokeByUserAsync(Guid.NewGuid()));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_17_DuasMutacoesSimultaneasNosDoisUltimos_SoUmaPassa()
    {
        var cs = await NewDatabaseAsync();
        var a1 = await InsertUserAsync(cs, "ACTIVE", "PLATFORM_ADMIN");
        var a2 = await InsertUserAsync(cs, "ACTIVE", "PLATFORM_ADMIN");

        // A 1ª passa na contagem (2 administradores) e segura a transação; a 2ª começa e tem de esperar a trava.
        var firstChecked = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();
        var first = DeleteAdminAsync(cs, a1, firstChecked, releaseFirst.Task);
        await firstChecked.Task;

        var second = DeleteAdminAsync(cs, a2, null, Task.CompletedTask);
        await WaitUntilBlockedOnAdvisoryLockAsync(cs);
        Assert.False(second.IsCompleted);

        releaseFirst.SetResult();
        Assert.Null(await first);
        Assert.Equal("ERR-CTX-009", await second);

        await using var db = Db(cs);
        Assert.Equal(1, await PlatformAdminProtection.CountActivePlatformAdminsAsync(db, default));
    }

    /// <summary>Exclui o administrador com a trava e a regra; devolve o código do erro ou null.</summary>
    private static async Task<string?> DeleteAdminAsync(string cs, Guid admin, TaskCompletionSource? afterCheck, Task release)
    {
        await Task.Yield();
        await using var db = Db(cs);
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            await PlatformAdminProtection.LockPlatformAsync(db, default);
            await PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(db, admin, remainsActiveAdmin: false, default);
        }
        catch (ApiErrorException ex)
        {
            return ex.Code;
        }
        afterCheck?.SetResult();
        await release;
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE user_account SET status = 'DELETED', status_before_delete = 'ACTIVE', deleted_at = now() WHERE id = {0}", [admin]);
        await tx.CommitAsync();
        return null;
    }

    private static async Task WaitUntilBlockedOnAdvisoryLockAsync(string cs)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await ScalarAsync(cs, "SELECT count(*)::text FROM pg_locks WHERE locktype = 'advisory' AND NOT granted") != "0")
                return;
            await Task.Delay(50);
        }
        Assert.Fail("A segunda mutação não ficou esperando a trava.");
    }

    // ---------- apoio ----------

    private static IdentityDbContext Db(string cs) =>
        new(new DbContextOptionsBuilder<IdentityDbContext>().UseNpgsql(cs).UseSnakeCaseNamingConvention().Options);

    private async Task<string> NewDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_test_prot_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        var cs = new NpgsqlConnectionStringBuilder(master) { Database = name, Pooling = false }.ConnectionString;
        await M11Module.MigrateDatabaseAsync(cs);
        return cs;
    }

    private static async Task<Guid> InsertUserAsync(string cs, string status, string platformRole = "NONE")
    {
        var id = Guid.NewGuid();
        var deleted = status == "DELETED";
        await ExecAsync(cs,
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, " +
            "locked_until, deleted_at, status_before_delete, created_at, updated_at) " +
            $"VALUES ('{id}', 'u{id:N}@exemplo.test', '{FakeHash}', 'Usuario Teste', '{status}', '{platformRole}', 0, false, " +
            $"{(status == "LOCKED" ? "now() + interval '15 minutes'" : "NULL")}, " +
            $"{(deleted ? "now()" : "NULL")}, {(deleted ? "'ACTIVE'" : "NULL")}, now(), now())");
        return id;
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }
}
