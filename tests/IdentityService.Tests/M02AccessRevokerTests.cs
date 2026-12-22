using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M02Refresh.Interface;
using Xunit;

namespace IdentityService.Tests;

public class M02AccessRevokerTests
{
    // Matriz do TDD §4.6.2: operação → (só uma família, denylist:user)
    [Theory]
    [InlineData(RevocationOperation.UserEverywhere, false, true)]
    [InlineData(RevocationOperation.OwnFamily, true, false)]
    [InlineData(RevocationOperation.FamilyByAdmin, true, true)]
    public void Matriz_DizOQueCadaOperacaoRevoga(RevocationOperation op, bool singleFamily, bool denylist)
    {
        var rule = RevocationMatrix.For(op);
        Assert.Equal(singleFamily, rule.RefreshSingleFamily);
        Assert.Equal(denylist, rule.WritesDenylist);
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
        await Assert.ThrowsAsync<ArgumentException>(() => r.RevokeAsync(RevocationOperation.OwnFamily, Guid.NewGuid()));
        await Assert.ThrowsAsync<ArgumentException>(() => r.RevokeAsync(RevocationOperation.FamilyByAdmin, Guid.NewGuid()));
    }

    private sealed class FakeStore : ISessionStore
    {
        public List<string> Calls { get; } = [];
        public IReadOnlyList<Guid> Families { get; set; } = [Guid.NewGuid(), Guid.NewGuid()];

        public Task<IReadOnlyList<Guid>> GetRevocableFamilyIdsAsync(Guid userId, Guid? familyId, CancellationToken cancellationToken = default) => Task.FromResult(Families);

        public Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default) { Calls.Add("family"); return Task.FromResult(1); }
        public Task<int> RevokeByUserAsync(Guid userId, CancellationToken cancellationToken = default) { Calls.Add("user"); return Task.FromResult(3); }
        public Task<NewSession> CreateFamilyAsync(Guid userId, string? originIp, CancellationToken cancellationToken) => throw new NotSupportedException();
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
        public Task<long?> GetUserRevokedAtAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
