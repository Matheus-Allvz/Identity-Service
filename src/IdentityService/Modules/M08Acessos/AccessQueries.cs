using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M08Acessos.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M08Acessos;

public class AccessQueries : IAccessQueries
{
    private readonly IdentityDbContext _dbContext;
    private readonly IDenylist _denylist;

    public AccessQueries(IdentityDbContext dbContext, IDenylist denylist)
    {
        _dbContext = dbContext;
        _denylist = denylist;
    }

    public async Task<AccessResult> CheckUserAsync(Guid userId, long? tRef, CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.UserAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        // C1 (TDD §4.6.1): SUSPENDED e DELETED não renovam a sessão (RT-6).
        if (user == null || !AccountStatusRule.CanUseSession(user.Status))
        {
            return AccessResult.Failure("ERR-AUTH-004");
        }

        if (tRef.HasValue)
        {
            var revokedAt = await _denylist.GetUserRevokedAtAsync(userId, cancellationToken);
            if (revokedAt.HasValue)
            {
                if (tRef.Value == 0 || tRef.Value <= revokedAt.Value)
                {
                    return AccessResult.Failure("ERR-AUTH-004");
                }
            }
        }

        return AccessResult.Success();
    }
}
