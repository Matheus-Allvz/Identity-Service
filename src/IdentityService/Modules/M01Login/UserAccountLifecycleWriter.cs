using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

public class UserAccountLifecycleWriter : IUserAccountLifecycleWriter
{
    private readonly IdentityDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public UserAccountLifecycleWriter(IdentityDbContext dbContext, TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<AccountDeleteResult> DeleteAsync(Guid userId, Guid deletedBy, CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.LockUserAccountAsync(userId, cancellationToken);
        if (user == null)
        {
            return new AccountDeleteResult(AccountDeleteOutcome.NotFound, null);
        }

        // C1 (ADR-26): valor de status_before_delete; null = já excluída, nada muda (AC-005.18).
        var keep = AccountStatusRule.StatusToKeepOnDelete(user.Status);
        if (keep == null)
        {
            return new AccountDeleteResult(AccountDeleteOutcome.AlreadyDeleted, null);
        }

        var previousStatus = user.Status;
        var now = _timeProvider.GetUtcNow();

        // Os checks ck_user_account_deleted e ck_user_account_deleted_state exigem deleted_at e status_before_delete
        // juntos com DELETED, na mesma gravação.
        user.Status = UserStatus.DELETED;
        user.StatusBeforeDelete = keep;
        user.DeletedAt = now;
        user.DeletedBy = deletedBy;
        user.FailedLoginAttempts = 0;
        user.LoginFailures = null;
        user.LockedUntil = null;
        user.UpdatedAt = now;

        return new AccountDeleteResult(AccountDeleteOutcome.Deleted, previousStatus);
    }

    public async Task<AccountUnlockResult> UnlockAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.LockUserAccountAsync(userId, cancellationToken);

        // C1: DELETED some das rotas de gestão (responde como inexistente, AC-009.5).
        if (user == null || !AccountStatusRule.AppearsInListing(user.Status))
        {
            return new AccountUnlockResult(false, false, default, 0, null);
        }

        var changed = user.Status == UserStatus.LOCKED || user.FailedLoginAttempts > 0 || user.LoginFailures != null || user.LockedUntil != null;
        if (changed)
        {
            // SUSPENDED continua SUSPENDED: o destravamento só zera a contagem, os bloqueios de origem e o prazo.
            if (user.Status == UserStatus.LOCKED)
            {
                user.Status = UserStatus.ACTIVE;
            }

            user.FailedLoginAttempts = 0;
            user.LoginFailures = null;
            user.LockedUntil = null;
            user.UpdatedAt = _timeProvider.GetUtcNow();
        }

        return new AccountUnlockResult(true, changed, user.Status, user.FailedLoginAttempts, user.LockedUntil);
    }

    public async Task<AccountRestoreResult> RestoreAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.LockUserAccountAsync(userId, cancellationToken);
        if (user == null)
        {
            return new AccountRestoreResult(AccountRestoreOutcome.NotFound, null);
        }

        if (user.AnonymizedAt != null)
        {
            return new AccountRestoreResult(AccountRestoreOutcome.Anonymized, null);
        }

        if (user.Status != UserStatus.DELETED)
        {
            return new AccountRestoreResult(AccountRestoreOutcome.NotDeleted, user);
        }

        // C1 (ADR-26): SUSPENDED continua SUSPENDED; ACTIVE (e o LOCKED de antes, já normalizado na exclusão) volta ACTIVE.
        // O check ck_user_account_deleted_state exige limpar status_before_delete junto com a saída de DELETED.
        user.Status = AccountStatusRule.RestoreTarget(user.StatusBeforeDelete);
        user.StatusBeforeDelete = null;
        user.DeletedAt = null;
        user.DeletedBy = null;
        user.UpdatedAt = _timeProvider.GetUtcNow();

        return new AccountRestoreResult(AccountRestoreOutcome.Restored, user);
    }

    public async Task<AccountAnonymizeResult> AnonymizeAsync(Guid userId, Guid actorUserId, string discardedPasswordHash, CancellationToken cancellationToken = default)
    {
        // Leitura com trava de linha (TDD §4.6.8 passo 1); a entidade fica rastreada para a gravação.
        var user = await _dbContext.UserAccounts
            .FromSql($"SELECT * FROM user_account WHERE id = {userId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (user == null)
        {
            return new AccountAnonymizeResult(AccountAnonymizeOutcome.NotFound, false);
        }

        if (user.AnonymizedAt != null)
        {
            return new AccountAnonymizeResult(AccountAnonymizeOutcome.AlreadyAnonymized, true);
        }

        var now = _timeProvider.GetUtcNow();
        var previouslyDeleted = user.Status == UserStatus.DELETED;
        if (!previouslyDeleted)
        {
            // ck_user_account_deleted_state: status_before_delete junto com DELETED (ADR-26).
            user.StatusBeforeDelete = AccountStatusRule.StatusToKeepOnDelete(user.Status);
            user.DeletedAt = now;
            user.DeletedBy = actorUserId;
            user.Status = UserStatus.DELETED;
        }

        user.Name = "Usuário anonimizado";
        user.Email = $"anon-{userId:D}@anonimizado.invalid";
        user.PasswordHash = discardedPasswordHash;
        user.AnonymizedAt = now;
        user.FailedLoginAttempts = 0;
        user.LoginFailures = null;
        user.LockedUntil = null;
        user.MustChangePassword = false;
        user.TemporaryPasswordExpiresAt = null;
        user.TotpSecretEnc = null;
        user.MfaEnabledAt = null;
        user.LastTotpStep = 0;
        user.UpdatedAt = now;
        await _dbContext.RecoveryCodes.Where(r => r.UserId == userId).ExecuteDeleteAsync(cancellationToken);

        return new AccountAnonymizeResult(AccountAnonymizeOutcome.Anonymized, previouslyDeleted);
    }
}
