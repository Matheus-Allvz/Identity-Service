using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M02Refresh.Interface;

namespace IdentityService.Modules.M02Refresh;

public class AccessRevoker : IAccessRevoker
{
    private readonly ISessionStore _sessionStore;
    private readonly IDenylist _denylist;

    public AccessRevoker(ISessionStore sessionStore, IDenylist denylist)
    {
        _sessionStore = sessionStore;
        _denylist = denylist;
    }

    public async Task<int> RevokeAsync(
        RevocationOperation operation,
        Guid userId,
        Guid? familyId = null,
        CancellationToken cancellationToken = default)
    {
        var rule = RevocationMatrix.For(operation);

        if (rule.RefreshSingleFamily && familyId is null)
        {
            throw new ArgumentException("familyId é obrigatório para revogar uma família.", nameof(familyId));
        }

        // Conta famílias (sessões), não linhas: uma família que girou N vezes tem N+1 linhas.
        var families = await _sessionStore.GetRevocableFamilyIdsAsync(
            userId, rule.RefreshSingleFamily ? familyId : null, cancellationToken);

        if (rule.RefreshSingleFamily)
        {
            await _sessionStore.RevokeFamilyAsync(familyId!.Value, cancellationToken);
        }
        else
        {
            await _sessionStore.RevokeByUserAsync(userId, cancellationToken);
        }

        if (rule.WritesDenylist)
        {
            // Antes do commit: se o Redis falhar a exceção sobe e a transação desfaz (falha fechada).
            await _denylist.BlockUserAsync(userId, cancellationToken);
        }

        IdentityTelemetry.SessionsRevoked(operation switch
        {
            RevocationOperation.UserEverywhere => "user_everywhere",
            RevocationOperation.OwnFamily => "own_family",
            _ => "family_by_admin"
        }, families.Count);

        return families.Count;
    }
}
