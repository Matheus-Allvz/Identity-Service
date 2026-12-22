namespace IdentityService.Modules.M00Transversal.Redis;

public interface IDenylist
{
    Task RevokeJtiAsync(string jti, long exp, CancellationToken cancellationToken = default);
    Task<bool> IsJtiRevokedAsync(string jti, CancellationToken cancellationToken = default);
    Task<long> BlockUserAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<long?> GetUserRevokedAtAsync(Guid userId, CancellationToken cancellationToken = default);
}
