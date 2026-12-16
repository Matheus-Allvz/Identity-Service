namespace IdentityService.Modules.M00Transversal.Redis;

public interface IDenylist
{
    Task RevokeJtiAsync(string jti, long exp, CancellationToken cancellationToken = default);
    Task<bool> IsJtiRevokedAsync(string jti, CancellationToken cancellationToken = default);
    Task<long> BlockUserAsync(Guid userId, CancellationToken cancellationToken = default);
    /// <summary>Revogação limitada a tenants (ADR-20): derruba o access token, mas não o refresh das famílias fora do escopo. Padrão: bloqueio total.</summary>
    Task<long> BlockUserInTenantsAsync(Guid userId, CancellationToken cancellationToken = default) => BlockUserAsync(userId, cancellationToken);

    /// <summary>Só o bloqueio total (o que vale no refresh); ignora o limitado a tenants.</summary>
    Task<long?> GetUserFullRevokedAtAsync(Guid userId, CancellationToken cancellationToken = default) => GetUserRevokedAtAsync(userId, cancellationToken);

    Task BlockTenantAsync(Guid tenantId, CancellationToken cancellationToken = default);
    Task UnblockTenantAsync(Guid tenantId, CancellationToken cancellationToken = default);
    Task<long?> GetUserRevokedAtAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlySet<Guid>> GetBlockedTenantsAsync(IReadOnlyList<Guid> tenantIds, CancellationToken cancellationToken = default);
}
