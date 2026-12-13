using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using M11Module = IdentityService.Modules.M11Esquema.ModuleRegistration;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-012 (TDD §4.6.3, RT-4): trava de transação por tenant e de chave fixa para PLATFORM_ADMIN;
/// contagens de administrador do tenant, dono e PLATFORM_ADMIN ativo; legado sem administrador não bloqueia o que não
/// piora; duas mutações simultâneas no último administrador → só uma passa. Direto no banco (ainda não há rota).
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M05GestaoUsuariosProtecaoTests
{
    private const string GroupManager = "01900000-0000-7000-8000-000000000004";
    private const string BuyerOperator = "01900000-0000-7000-8000-000000000001";
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdGVzdGU$aGFzaHRlc3Rl";

    private readonly TestcontainersFixture _fixture;

    public M05GestaoUsuariosProtecaoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    // ---------- unit: regra e chave ----------

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, -1, false)]
    [InlineData(1, 0, true)]
    [InlineData(2, 1, false)]
    [InlineData(3, 0, true)]
    public void RT_4_LeavesNone_SoRecusaQuandoPiora(int before, int after, bool expected)
    {
        Assert.Equal(expected, MemberProtection.LeavesNone(before, after));
    }

    [Fact]
    public void RT_4_ChaveDaTrava_EhEstavelPorTenant()
    {
        var t = Guid.Parse("01900000-0000-7000-8000-0000000000aa");
        Assert.Equal(MemberProtection.TenantLockKey(t), MemberProtection.TenantLockKey(Guid.Parse(t.ToString())));
        var keys = Enumerable.Range(0, 200).Select(_ => MemberProtection.TenantLockKey(Guid.CreateVersion7())).ToHashSet();
        Assert.True(keys.Count > 190); // espalha bem
    }

    // ---------- contagens (banco) ----------

    [Fact(Timeout = 120000)]
    public async Task AC_003_11_AdministradorDoTenant_ContaSoVinculoAtivoUsuarioAtivoOuLockedComPapelAdmin()
    {
        var cs = await NewDatabaseAsync();
        var (_, tenant) = await InsertTenantAsync(cs);
        var active = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", GroupManager);
        var locked = await InsertMemberAsync(cs, tenant, "LOCKED", "ACTIVE", GroupManager);
        await InsertMemberAsync(cs, tenant, "SUSPENDED", "ACTIVE", GroupManager); // usuário suspenso
        await InsertMemberAsync(cs, tenant, "DELETED", "ACTIVE", GroupManager);   // usuário excluído
        await InsertMemberAsync(cs, tenant, "ACTIVE", "SUSPENDED", GroupManager); // vínculo suspenso
        var operational = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", BuyerOperator);
        var both = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", BuyerOperator, GroupManager);

        await using var db = Db(cs);
        Assert.Equal(3, await MemberProtection.CountTenantAdminsAsync(db, tenant, default));
        Assert.True(await MemberProtection.IsTenantAdminAsync(db, tenant, active, default));
        Assert.True(await MemberProtection.IsTenantAdminAsync(db, tenant, locked, default));
        Assert.True(await MemberProtection.IsTenantAdminAsync(db, tenant, both, default));
        Assert.False(await MemberProtection.IsTenantAdminAsync(db, tenant, operational, default));

        // Outro tenant não entra na conta.
        var (_, other) = await InsertTenantAsync(cs);
        await InsertMemberAsync(cs, other, "ACTIVE", "ACTIVE", GroupManager);
        Assert.Equal(3, await MemberProtection.CountTenantAdminsAsync(db, tenant, default));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_11_UltimoAdministrador_Da409_EComDoisPassa()
    {
        var cs = await NewDatabaseAsync();
        var (_, tenant) = await InsertTenantAsync(cs);
        var admin = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", GroupManager);
        await InsertMemberAsync(cs, tenant, "SUSPENDED", "ACTIVE", GroupManager); // não conta

        await using var db = Db(cs);
        await using (await db.Database.BeginTransactionAsync())
        {
            await MemberProtection.LockTenantAsync(db, tenant, default);
            var ex = await Assert.ThrowsAsync<ApiErrorException>(() =>
                MemberProtection.EnsureTenantKeepsAdminAsync(db, tenant, admin, remainsAdmin: false, default));
            Assert.Equal("ERR-CTX-009", ex.Code);
            // Continua administrador (troca que mantém papel admin): passa.
            await MemberProtection.EnsureTenantKeepsAdminAsync(db, tenant, admin, remainsAdmin: true, default);
        }

        await InsertMemberAsync(cs, tenant, "LOCKED", "ACTIVE", GroupManager); // LOCKED conta
        await using (await db.Database.BeginTransactionAsync())
        {
            await MemberProtection.LockTenantAsync(db, tenant, default);
            await MemberProtection.EnsureTenantKeepsAdminAsync(db, tenant, admin, remainsAdmin: false, default);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task RT_4_TenantLegadoSemAdministrador_NaoBloqueiaOQueNaoPiora()
    {
        var cs = await NewDatabaseAsync();
        var (_, tenant) = await InsertTenantAsync(cs);
        var operational = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", BuyerOperator);
        var suspendedAdmin = await InsertMemberAsync(cs, tenant, "ACTIVE", "SUSPENDED", GroupManager);
        var noRole = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE");

        await using var db = Db(cs);
        Assert.Equal(0, await MemberProtection.CountTenantAdminsAsync(db, tenant, default));
        await using (await db.Database.BeginTransactionAsync())
        {
            await MemberProtection.LockTenantAsync(db, tenant, default);
            foreach (var member in new[] { operational, suspendedAdmin, noRole })
                await MemberProtection.EnsureTenantKeepsAdminAsync(db, tenant, member, remainsAdmin: false, default);
        }

        // Não-administrador num tenant com um único administrador também passa (a mudança não mexe na contagem).
        await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", GroupManager);
        await using (await db.Database.BeginTransactionAsync())
        {
            await MemberProtection.LockTenantAsync(db, tenant, default);
            await MemberProtection.EnsureTenantKeepsAdminAsync(db, tenant, operational, remainsAdmin: false, default);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_5_UltimoDono_Da409_SemDonoNaoTrava()
    {
        var cs = await NewDatabaseAsync();
        var (_, tenant) = await InsertTenantAsync(cs);
        var owner = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", owner: true);
        var notOwner = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE");
        var (_, noOwners) = await InsertTenantAsync(cs);
        var plain = await InsertMemberAsync(cs, noOwners, "ACTIVE", "ACTIVE");

        await using var db = Db(cs);
        Assert.Equal(1, await MemberProtection.CountOwnersAsync(db, tenant, default));
        Assert.Equal(0, await MemberProtection.CountOwnersAsync(db, noOwners, default));
        await using (await db.Database.BeginTransactionAsync())
        {
            await MemberProtection.LockTenantAsync(db, tenant, default);
            Assert.Equal("ERR-CTX-009", (await Assert.ThrowsAsync<ApiErrorException>(() =>
                MemberProtection.EnsureTenantKeepsOwnerAsync(db, tenant, owner, remainsOwner: false, default))).Code);
            await MemberProtection.EnsureTenantKeepsOwnerAsync(db, tenant, owner, remainsOwner: true, default);
            await MemberProtection.EnsureTenantKeepsOwnerAsync(db, tenant, notOwner, remainsOwner: false, default);
            await MemberProtection.EnsureTenantKeepsOwnerAsync(db, noOwners, plain, remainsOwner: false, default);
        }

        await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", owner: true);
        await using (await db.Database.BeginTransactionAsync())
        {
            await MemberProtection.LockTenantAsync(db, tenant, default);
            await MemberProtection.EnsureTenantKeepsOwnerAsync(db, tenant, owner, remainsOwner: false, default);
        }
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
        var (_, tenant) = await InsertTenantAsync(cs);
        await using var db = Db(cs);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MemberProtection.LockTenantAsync(db, tenant, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MemberProtection.EnsureTenantKeepsAdminAsync(db, tenant, Guid.NewGuid(), false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PlatformAdminProtection.LockPlatformAsync(db, default));
    }

    // ---------- concorrência ----------

    [Fact(Timeout = 120000)]
    public async Task AC_003_11_DuasTrocasSimultaneasNoUltimoAdministrador_SoUmaPassa()
    {
        var cs = await NewDatabaseAsync();
        var (_, tenant) = await InsertTenantAsync(cs);
        var m1 = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", GroupManager);
        var m2 = await InsertMemberAsync(cs, tenant, "ACTIVE", "ACTIVE", GroupManager);

        // A 1ª troca passa na contagem (2 admins) e segura a transação; a 2ª começa e tem de esperar a trava.
        var firstChecked = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();
        var first = SwapToOperationalAsync(cs, tenant, m1, firstChecked, releaseFirst.Task);
        await firstChecked.Task;

        var second = SwapToOperationalAsync(cs, tenant, m2, null, Task.CompletedTask);
        await WaitUntilBlockedOnAdvisoryLockAsync(cs);
        Assert.False(second.IsCompleted);

        releaseFirst.SetResult();
        Assert.Null(await first);
        Assert.Equal("ERR-CTX-009", await second);

        await using var db = Db(cs);
        Assert.Equal(1, await MemberProtection.CountTenantAdminsAsync(db, tenant, default));
        Assert.True(await MemberProtection.IsTenantAdminAsync(db, tenant, m2, default));
    }

    [Fact(Timeout = 120000)]
    public async Task RT_4_TravaDeUmTenant_NaoBloqueiaOutroTenant()
    {
        var cs = await NewDatabaseAsync();
        var (_, a) = await InsertTenantAsync(cs);
        var (_, b) = await InsertTenantAsync(cs);

        await using var holder = Db(cs);
        await using var tx = await holder.Database.BeginTransactionAsync();
        await MemberProtection.LockTenantAsync(holder, a, default);

        await using (var other = Db(cs))
        await using (await other.Database.BeginTransactionAsync())
        {
            var lockB = MemberProtection.LockTenantAsync(other, b, default);
            Assert.Same(lockB, await Task.WhenAny(lockB, Task.Delay(10000)));
            await lockB;
        }
        await tx.RollbackAsync();
    }

    /// <summary>Troca o papel admin do vínculo por um operacional, com a trava e a regra; devolve o código do erro ou null.</summary>
    private static async Task<string?> SwapToOperationalAsync(string cs, Guid tenant, Guid member, TaskCompletionSource? afterCheck, Task release)
    {
        await Task.Yield();
        await using var db = Db(cs);
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            await MemberProtection.LockTenantAsync(db, tenant, default);
            await MemberProtection.EnsureTenantKeepsAdminAsync(db, tenant, member, remainsAdmin: false, default);
        }
        catch (ApiErrorException ex)
        {
            return ex.Code;
        }
        afterCheck?.SetResult();
        await release;
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM member_role WHERE tenant_member_id = {0}; " +
            "INSERT INTO member_role (id, tenant_member_id, tenant_id, role_id, created_at) VALUES ({1}, {0}, {2}, {3}::uuid, now());",
            [member, Guid.NewGuid(), tenant, BuyerOperator]);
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
        Assert.Fail("A segunda troca não ficou esperando a trava do tenant.");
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

    private static async Task<(Guid Group, Guid Tenant)> InsertTenantAsync(string cs)
    {
        var group = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        await ExecAsync(cs,
            $"INSERT INTO economic_group (id, name, status, created_at, updated_at) VALUES ('{group}', 'Grupo Teste', 'ACTIVE', now(), now());" +
            "INSERT INTO tenant (id, group_id, cnpj, legal_name, branch_type, geo_lat, geo_lng, status, created_at, updated_at) " +
            $"VALUES ('{tenant}', '{group}', '{Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999)}', 'Empresa Teste', 'HQ', 0, 0, 'ACTIVE', now(), now());");
        return (group, tenant);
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

    private static async Task<Guid> InsertMemberAsync(string cs, Guid tenant, string userStatus, string memberStatus,
        params string[] roles) => await InsertMemberAsync(cs, tenant, userStatus, memberStatus, false, roles);

    private static async Task<Guid> InsertMemberAsync(string cs, Guid tenant, string userStatus, string memberStatus, bool owner,
        params string[] roles)
    {
        var user = await InsertUserAsync(cs, userStatus);
        var member = Guid.NewGuid();
        var sql = "INSERT INTO tenant_member (id, tenant_id, user_id, is_owner, can_view_group, status, created_at, updated_at) " +
                  $"VALUES ('{member}', '{tenant}', '{user}', {(owner ? "true" : "false")}, false, '{memberStatus}', now(), now());";
        foreach (var role in roles)
            sql += $"INSERT INTO member_role (id, tenant_member_id, tenant_id, role_id, created_at) VALUES ('{Guid.NewGuid()}', '{member}', '{tenant}', '{role}', now());";
        await ExecAsync(cs, sql);
        return member;
    }

    private static Task<Guid> InsertMemberAsync(string cs, Guid tenant, string userStatus, string memberStatus, bool owner) =>
        InsertMemberAsync(cs, tenant, userStatus, memberStatus, owner, []);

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
