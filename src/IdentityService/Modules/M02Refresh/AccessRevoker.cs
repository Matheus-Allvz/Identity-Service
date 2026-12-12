using IdentityService.Modules.M00Transversal.Redis;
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
        IReadOnlyList<Guid>? tenantIds = null,
        Guid? familyId = null,
        CancellationToken cancellationToken = default)
    {
        var rule = RevocationMatrix.For(operation);

        int revoked;
        if (rule.RefreshSingleFamily)
        {
            if (familyId is null)
            {
                throw new ArgumentException("familyId é obrigatório para revogar uma família.", nameof(familyId));
            }

            revoked = await _sessionStore.RevokeFamilyAsync(familyId.Value, cancellationToken);
        }
        else if (rule.RefreshInTenantsOnly)
        {
            if (tenantIds is null)
            {
                throw new ArgumentException("tenantIds é obrigatório para revogar por tenants.", nameof(tenantIds));
            }

            revoked = tenantIds.Count == 0
                ? 0
                : await _sessionStore.RevokeByUserAndTenantsAsync(userId, tenantIds, cancellationToken);
        }
        else
        {
            revoked = await _sessionStore.RevokeByUserAsync(userId, cancellationToken);
        }

        if (rule.WritesDenylist)
        {
            // Antes do commit: se o Redis falhar a exceção sobe e a transação desfaz (falha fechada).
            await _denylist.BlockUserAsync(userId, cancellationToken);
        }

        return revoked;
    }
}
