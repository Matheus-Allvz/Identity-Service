using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M02Refresh.Interface;
using Xunit;

namespace IdentityService.Tests;

public class M02AccessRevokerTests
{
    // Matriz da ADR-27 §2.5: operação → (só uma família, denylist:user)
    [Theory]
    [InlineData(RevocationOperation.UserEverywhere, false, true)]
    [InlineData(RevocationOperation.OwnFamily, true, false)]
    [InlineData(RevocationOperation.FamilyByAdmin, true, false)]
    [InlineData(RevocationOperation.OtherFamilies, false, false)]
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

        var n = await new AccessRevoker(store, deny, new FakeCodes()).RevokeAsync(RevocationOperation.UserEverywhere, user);

        Assert.Equal(2, n);
        Assert.Equal(["user"], store.Calls);
        Assert.Equal([user], deny.Blocked);
    }

    [Fact]
    public async Task OwnFamily_RevogaAFamiliaSemDenylist()
    {
        var store = new FakeStore();
        var deny = new FakeDenylist();

        var n = await new AccessRevoker(store, deny, new FakeCodes()).RevokeAsync(RevocationOperation.OwnFamily, Guid.NewGuid(), familyId: Guid.NewGuid());

        Assert.Equal(1, n);
        Assert.Equal(["family"], store.Calls);
        Assert.Empty(deny.Blocked);
    }

    [Fact]
    public async Task FamilyByAdmin_RevogaAFamiliaSemDenylist()
    {
        var store = new FakeStore();
        var deny = new FakeDenylist();

        await new AccessRevoker(store, deny, new FakeCodes()).RevokeAsync(RevocationOperation.FamilyByAdmin, Guid.NewGuid(), familyId: Guid.NewGuid());

        Assert.Equal(["family"], store.Calls);
        Assert.Empty(deny.Blocked);
    }

    [Fact]
    public async Task OtherFamilies_RevogaTudoMenosAInformada_SemDenylist()
    {
        var store = new FakeStore();
        var deny = new FakeDenylist();
        var family = Guid.NewGuid();

        await new AccessRevoker(store, deny, new FakeCodes()).RevokeAsync(RevocationOperation.OtherFamilies, Guid.NewGuid(), familyId: family);

        Assert.Equal([$"user menos {family}"], store.Calls);
        Assert.Empty(deny.Blocked);
    }

    [Fact]
    public async Task FalhaDoRedis_SobeParaATransacaoDesfazer()
    {
        var deny = new FakeDenylist { Fail = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AccessRevoker(new FakeStore(), deny, new FakeCodes()).RevokeAsync(RevocationOperation.UserEverywhere, Guid.NewGuid()));
    }

    [Fact]
    public async Task ParametrosObrigatoriosAusentes_Lancam()
    {
        var r = new AccessRevoker(new FakeStore(), new FakeDenylist(), new FakeCodes());
        await Assert.ThrowsAsync<ArgumentException>(() => r.RevokeAsync(RevocationOperation.OwnFamily, Guid.NewGuid()));
        await Assert.ThrowsAsync<ArgumentException>(() => r.RevokeAsync(RevocationOperation.FamilyByAdmin, Guid.NewGuid()));
        await Assert.ThrowsAsync<ArgumentException>(() => r.RevokeAsync(RevocationOperation.OtherFamilies, Guid.NewGuid()));
    }

    // T-014a: só quem encerra todas as sessões apaga a troca de e-mail pendente, e nenhum outro código.
    [Theory]
    [InlineData(RevocationOperation.UserEverywhere, true)]
    [InlineData(RevocationOperation.OwnFamily, false)]
    [InlineData(RevocationOperation.FamilyByAdmin, false)]
    [InlineData(RevocationOperation.OtherFamilies, false)]
    public async Task T014a_TrocaDeEmailPendente_CaiComTodasAsSessoes(RevocationOperation op, bool consumed)
    {
        var codes = new FakeCodes();
        var user = Guid.NewGuid();

        await new AccessRevoker(new FakeStore(), new FakeDenylist(), codes).RevokeAsync(op, user, familyId: Guid.NewGuid());

        Assert.Equal(consumed ? [(UserCodeFamily.EmailChange, user)] : [], codes.Consumed);
    }

    // O Redis pode cair depois da denylist, na leitura ou na remoção do pedido: a operação falha, em vez de deixá-lo valendo.
    [Theory]
    [InlineData(nameof(IUserCodeStore.ReadAsync))]
    [InlineData(nameof(IUserCodeStore.ConsumeAsync))]
    public async Task T014a_FalhaDoRedisNaLimpezaDoPedido_SobeParaATransacaoDesfazer(string failAt)
    {
        var deny = new FakeDenylist();
        var user = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AccessRevoker(new FakeStore(), deny, new FakeCodes { FailAt = failAt }).RevokeAsync(RevocationOperation.UserEverywhere, user));

        Assert.Equal([user], deny.Blocked);
    }

    private sealed class FakeCodes : IUserCodeStore
    {
        public List<(UserCodeFamily, Guid)> Consumed { get; } = [];
        public string? FailAt { get; init; }

        public Task<StoredUserCode?> ReadAsync(UserCodeFamily family, Guid userId) => FailAt == nameof(ReadAsync)
            ? throw new InvalidOperationException("redis")
            : Task.FromResult<StoredUserCode?>(StoredUserCode.Create("hash", "carga"));
        public Task<bool> ConsumeAsync(UserCodeFamily family, Guid userId, StoredUserCode expected)
        {
            if (FailAt == nameof(ConsumeAsync)) throw new InvalidOperationException("redis");
            Consumed.Add((family, userId));
            return Task.FromResult(true);
        }
        public Task StoreAsync(UserCodeFamily family, Guid userId, StoredUserCode value, TimeSpan ttl) => throw new NotSupportedException();
        public Task<(PasswordResetAttempt Result, long Attempt)> RegisterAttemptAsync(UserCodeFamily family, Guid userId, int maxAttempts) => throw new NotSupportedException();
        public Task<long> RegisterRequestAsync(UserCodeFamily family, Guid userId, TimeSpan window) => throw new NotSupportedException();
    }

    private sealed class FakeStore : ISessionStore
    {
        public List<string> Calls { get; } = [];

        public Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default) { Calls.Add("family"); return Task.FromResult(3); }
        public Task<int> RevokeByUserAsync(Guid userId, CancellationToken cancellationToken = default, Guid? keepFamilyId = null) { Calls.Add(keepFamilyId is null ? "user" : $"user menos {keepFamilyId}"); return Task.FromResult(2); }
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
