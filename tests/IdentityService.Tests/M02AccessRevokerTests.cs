using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Xunit;

namespace IdentityService.Tests;

public class M02AccessRevokerTests
{
    // Matriz do TDD §4.6.2: operação → (refresh no escopo, denylist:user)
    [Theory]
    [InlineData(RevocationOperation.UserInTenants, true, false, true)]
    [InlineData(RevocationOperation.UserEverywhere, false, false, true)]
    [InlineData(RevocationOperation.OwnFamily, false, true, false)]
    [InlineData(RevocationOperation.FamilyByAdmin, false, true, true)]
    public void Matriz_DizOQueCadaOperacaoRevoga(RevocationOperation op, bool tenantsOnly, bool singleFamily, bool denylist)
    {
        var rule = RevocationMatrix.For(op);
        Assert.Equal(tenantsOnly, rule.RefreshInTenantsOnly);
        Assert.Equal(singleFamily, rule.RefreshSingleFamily);
        Assert.Equal(denylist, rule.WritesDenylist);
    }

    [Fact]
    public async Task UserInTenants_RevogaPorTenantsEGravaDenylist()
    {
        var store = new FakeStore();
        var deny = new FakeDenylist();
        var user = Guid.NewGuid();

        var n = await new AccessRevoker(store, deny).RevokeAsync(RevocationOperation.UserInTenants, user, [Guid.NewGuid()]);

        Assert.Equal(2, n); // famílias, não linhas
        Assert.Equal(["tenants"], store.Calls);
        Assert.Equal([user], deny.Blocked);
    }

    [Fact]
    public async Task UserInTenants_SemTenantsNaoRevogaRefreshMasGravaDenylist()
    {
        var store = new FakeStore();
        var deny = new FakeDenylist();

        var n = await new AccessRevoker(store, deny).RevokeAsync(RevocationOperation.UserInTenants, Guid.NewGuid(), []);

        Assert.Equal(0, n);
        Assert.Empty(store.Calls);
        Assert.Single(deny.Blocked);
    }

    [Fact]
    public async Task UserEverywhere_RevogaTudoEGravaDenylist()
    {
        var store = new FakeStore();
        var deny = new FakeDenylist();
        var user = Guid.NewGuid();

        var n = await new AccessRevoker(store, deny).RevokeAsync(RevocationOperation.UserEverywhere, user);

        Assert.Equal(2, n);
        Assert.Equal(["user"], store.Calls);
        Assert.Equal([user], deny.Blocked);
    }

    [Fact]
    public async Task OwnFamily_RevogaAFamiliaSemDenylist()
    {
        var store = new FakeStore();
        var deny = new FakeDenylist();

        store.Families = [Guid.NewGuid()];
        var n = await new AccessRevoker(store, deny).RevokeAsync(RevocationOperation.OwnFamily, Guid.NewGuid(), familyId: Guid.NewGuid());

        Assert.Equal(1, n);
        Assert.Equal(["family"], store.Calls);
        Assert.Empty(deny.Blocked);
    }

    [Fact]
    public async Task FamilyByAdmin_RevogaAFamiliaEGravaDenylist()
    {
        var store = new FakeStore();
        var deny = new FakeDenylist();

        await new AccessRevoker(store, deny).RevokeAsync(RevocationOperation.FamilyByAdmin, Guid.NewGuid(), familyId: Guid.NewGuid());

        Assert.Equal(["family"], store.Calls);
        Assert.Single(deny.Blocked);
    }

    [Fact]
    public async Task FalhaDoRedis_SobeParaATransacaoDesfazer()
    {
        var deny = new FakeDenylist { Fail = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AccessRevoker(new FakeStore(), deny).RevokeAsync(RevocationOperation.UserEverywhere, Guid.NewGuid()));
    }

    [Fact]
    public async Task ParametrosObrigatoriosAusentes_Lancam()
    {
        var r = new AccessRevoker(new FakeStore(), new FakeDenylist());
        await Assert.ThrowsAsync<ArgumentException>(() => r.RevokeAsync(RevocationOperation.UserInTenants, Guid.NewGuid()));
        await Assert.ThrowsAsync<ArgumentException>(() => r.RevokeAsync(RevocationOperation.OwnFamily, Guid.NewGuid()));
    }

    private sealed class FakeStore : ISessionStore
    {
        public List<string> Calls { get; } = [];
        public IReadOnlyList<Guid> Families { get; set; } = [Guid.NewGuid(), Guid.NewGuid()];

        public Task<IReadOnlyList<Guid>> GetRevocableFamilyIdsAsync(Guid userId, IReadOnlyList<Guid>? tenantIds, Guid? familyId, CancellationToken cancellationToken = default) => Task.FromResult(Families);

        public Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default) { Calls.Add("family"); return Task.FromResult(1); }
        public Task<int> RevokeByUserAsync(Guid userId, CancellationToken cancellationToken = default) { Calls.Add("user"); return Task.FromResult(3); }
        public Task<int> RevokeByUserAndTenantsAsync(Guid userId, IReadOnlyList<Guid> tenantIds, CancellationToken cancellationToken = default) { Calls.Add("tenants"); return Task.FromResult(2); }
        public Task<int> RevokeByTenantAsync(Guid tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NewSession> CreateFamilyAsync(Guid userId, CancellationToken cancellationToken = default, InitialSingleContext? initialContext = null, string? originIp = null) => throw new NotSupportedException();
        public Task<bool> UpdateActiveContextAsync(Guid familyId, ViewMode viewMode, Guid groupId, Guid? activeTenantId, IReadOnlyList<Guid> allowedTenants, OperationalScope activeScope, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeDenylist : IDenylist
    {
        public List<Guid> Blocked { get; } = [];
        public bool Fail { get; set; }

        public Task<long> BlockUserAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("redis");
            }

            Blocked.Add(userId);
            return Task.FromResult(0L);
        }

        public Task RevokeJtiAsync(string jti, long exp, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsJtiRevokedAsync(string jti, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task BlockTenantAsync(Guid tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UnblockTenantAsync(Guid tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long?> GetUserRevokedAtAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlySet<Guid>> GetBlockedTenantsAsync(IReadOnlyList<Guid> tenantIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
