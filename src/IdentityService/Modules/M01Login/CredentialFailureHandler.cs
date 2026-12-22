using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// Rotina de falha de credencial do login (contador e bloqueio na 5.ª falha), compartilhada com o EP-16.
/// Sempre termina em ERR-AUTH-001.
/// </summary>
public static class CredentialFailureHandler
{
    public static async Task HandleAsync(
        UserAccount user,
        DateTimeOffset now,
        IdentityDbContext dbContext,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        // C1: só ACTIVE/LOCKED contam falha. SUSPENDED e DELETED (defesa em profundidade) nunca viram LOCKED.
        if (!AccountStatusRule.CountsPasswordFailure(user.Status))
        {
            auditLog.Append(AuditEventType.LOGIN_FAILED, user.Id, null, null, null);
            await dbContext.SaveChangesAsync(cancellationToken);
            throw new ApiErrorException("ERR-AUTH-001", "Credenciais inválidas");
        }

        if (user.FailedLoginAttempts + 1 < 5)
        {
            user.FailedLoginAttempts += 1;
            user.UpdatedAt = now;
            auditLog.Append(AuditEventType.LOGIN_FAILED, user.Id, null, null, null);
            await dbContext.SaveChangesAsync(cancellationToken);
            throw new ApiErrorException("ERR-AUTH-001", "Credenciais inválidas");
        }

        // 5.ª falha: trava só logins novos. As sessões abertas continuam (ADR-27 §2.5, AC-002.8).
        user.Status = UserStatus.LOCKED;
        user.FailedLoginAttempts = 5;
        user.LockedUntil = now.AddSeconds(900);
        user.UpdatedAt = now;

        auditLog.Append(AuditEventType.USER_LOCKED, user.Id, null, null, null);

        await dbContext.SaveChangesAsync(cancellationToken);
        throw new ApiErrorException("ERR-AUTH-001", "Credenciais inválidas");
    }
}
