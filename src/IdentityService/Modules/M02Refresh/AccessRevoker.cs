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
        IReadOnlyList<Guid>? tenantIds = null,
        Guid? familyId = null,
        CancellationToken cancellationToken = default)
    {
        var rule = RevocationMatrix.For(operation);

        if (rule.RefreshSingleFamily && familyId is null)
        {
            throw new ArgumentException("familyId é obrigatório para revogar uma família.", nameof(familyId));
        }

        if (rule.RefreshInTenantsOnly && tenantIds is null)
        {
            throw new ArgumentException("tenantIds é obrigatório para revogar por tenants.", nameof(tenantIds));
        }

        // Conta famílias (sessões), não linhas: uma família que girou N vezes tem N+1 linhas.
        var families = (rule.RefreshInTenantsOnly && tenantIds!.Count == 0)
            ? Array.Empty<Guid>()
            : await _sessionStore.GetRevocableFamilyIdsAsync(
                userId,
                rule.RefreshInTenantsOnly ? tenantIds : null,
                rule.RefreshSingleFamily ? familyId : null,
                cancellationToken);

        if (rule.RefreshSingleFamily)
        {
            await _sessionStore.RevokeFamilyAsync(familyId!.Value, cancellationToken);
        }
        else if (rule.RefreshInTenantsOnly)
        {
            if (tenantIds!.Count > 0)
            {
                await _sessionStore.RevokeByUserAndTenantsAsync(userId, tenantIds, cancellationToken);
            }
        }
        else
        {
            await _sessionStore.RevokeByUserAsync(userId, cancellationToken);
        }

        if (rule.WritesDenylist)
        {
            // Antes do commit: se o Redis falhar a exceção sobe e a transação desfaz (falha fechada).
            if (rule.RefreshInTenantsOnly)
            {
                // ADR-20: as famílias dos outros tenants seguem ativas; só o access token cai.
                await _denylist.BlockUserInTenantsAsync(userId, cancellationToken);
            }
            else
            {
                await _denylist.BlockUserAsync(userId, cancellationToken);
            }
        }

        IdentityTelemetry.SessionsRevoked(operation switch
        {
            RevocationOperation.UserInTenants => "user_in_tenants",
            RevocationOperation.UserEverywhere => "user_everywhere",
            RevocationOperation.OwnFamily => "own_family",
            _ => "family_by_admin"
        }, families.Count);

        return families.Count;
    }
}
