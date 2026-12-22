using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M08Acessos;

public static class LiveSession
{
    /// <summary>
    /// A conta do token, se ela (<c>ACTIVE</c> ou <c>LOCKED</c>) e a sessão dela seguem valendo no banco; senão, nada. O
    /// token sozinho não mostra a sessão revogada nem o papel que mudou (ADR-27 §2.4 e §2.5). Exige token já validado.
    /// </summary>
    public static IQueryable<UserAccount> AccountWithLiveSession(this IdentityDbContext dbContext, IAuthContext auth, DateTimeOffset now)
    {
        var (userId, familyId) = (auth.UserId!.Value, auth.FamilyId!.Value);
        return dbContext.UserAccounts.AsNoTracking()
            .Where(AccountStatusRule.CanUseSessionFilter())
            .Where(u => u.Id == userId && dbContext.RefreshTokens.Any(r =>
                r.FamilyId == familyId && r.UserId == userId && r.Status == RefreshTokenStatus.ACTIVE && r.ExpiresAt > now));
    }
}
