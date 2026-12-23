using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M01Login;

public class UserAccountStatusWriter : IUserAccountStatusWriter
{
    private readonly IdentityDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public UserAccountStatusWriter(IdentityDbContext dbContext, TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<UserStatus?> SetAdministrativeStatusAsync(Guid userId, UserStatus status, CancellationToken cancellationToken = default)
    {
        if (status == UserStatus.LOCKED)
        {
            throw new ArgumentException("Status LOCKED cannot be set administratively.", nameof(status));
        }

        var user = await _dbContext.LockUserAccountAsync(userId, cancellationToken);

        // C1: conta DELETED não passa pelo PATCH (nem ACTIVE nem SUSPENDED); só a restauração a tira de DELETED.
        // Responde como inexistente (ERR-CTX-008, AC-009.5, RT-6).
        if (user == null || !AccountStatusRule.CanBeReactivated(user.Status, ReactivationPath.StatusPatch))
        {
            return null;
        }

        var previousStatus = user.Status;
        user.Status = status;
        // Suspender não pede senha e pode ser repetido: se zerasse, livraria a origem bloqueada (ADR-27 §2.5).
        if (status == UserStatus.ACTIVE)
        {
            user.FailedLoginAttempts = 0;
            user.LoginFailures = null;
        }

        user.LockedUntil = null; // só a conta LOCKED tem prazo
        user.UpdatedAt = _timeProvider.GetUtcNow();

        return previousStatus;
    }
}
