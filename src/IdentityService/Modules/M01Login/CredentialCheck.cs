using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// Conferência de e-mail e senha do login e do EP-16, em duas etapas: o Argon2 roda sem transação
/// (<see cref="VerifyPasswordAsync"/>) e a decisão sai do estado relido com a conta travada (<see cref="ConfirmAsync"/>).
/// O que mudou na conta durante o Argon2 vale: senha redefinida, suspensão, exclusão ou outra falha.
/// </summary>
public static class CredentialCheck
{
    /// <summary>
    /// A conta como foi lida antes do Argon2, sem rastreamento, se a senha confere com o hash lido e o <c>metadata</c> do
    /// <c>LOGIN_FAILED</c>, se houver.
    /// </summary>
    public sealed record Attempt(UserAccount Account, bool PasswordMatched, object? FailureMetadata);

    /// <summary>
    /// Conta inexistente, excluída ou travada: verificação fictícia, <c>LOGIN_FAILED</c> e <c>ERR-AUTH-001</c>.
    /// <paramref name="failureMetadata"/> diz na auditoria onde a senha foi pedida, fora do login.
    /// </summary>
    public static async Task<Attempt> VerifyPasswordAsync(
        string normalizedEmail,
        string password,
        IdentityDbContext dbContext,
        IPasswordHasher passwordHasher,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        object? failureMetadata = null)
    {
        var account = await dbContext.UserAccounts.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, cancellationToken);

        if (account == null || !AcceptsAttempt(account, timeProvider.GetUtcNow()))
        {
            passwordHasher.VerifyPasswordDummy(password);
            throw await RejectAsync(account?.Id, dbContext, auditLog, cancellationToken, metadata: failureMetadata);
        }

        return new Attempt(account, passwordHasher.VerifyPassword(password, account.PasswordHash), failureMetadata);
    }

    /// <summary>
    /// Trava a conta e decide. Só devolve (rastreada, com a trava vencida já desfeita) a conta que pode seguir com a
    /// senha certa; senão conta a falha, se for o caso, e recusa. Exige a transação aberta por quem chama.
    /// </summary>
    public static async Task<UserAccount> ConfirmAsync(
        Attempt attempt,
        IdentityDbContext dbContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var user = await dbContext.LockUserAccountAsync(attempt.Account.Id, cancellationToken);
        var now = timeProvider.GetUtcNow();

        // E-mail trocado no meio: o endereço informado já não é desta conta.
        if (user == null || user.Email != attempt.Account.Email || !AcceptsAttempt(user, now))
        {
            throw await RejectAsync(attempt.Account.Id, dbContext, auditLog, cancellationToken, metadata: attempt.FailureMetadata);
        }

        if (user.Status == UserStatus.LOCKED)
        {
            // Lock expired -> Automatic unlock (RN-31, D-08)
            user.Status = UserStatus.ACTIVE;
            user.FailedLoginAttempts = 0;
            user.LockedUntil = null;
            user.UpdatedAt = now;
        }

        // Hash diferente do conferido: a senha foi trocada no meio, e a informada vale como errada.
        if (!attempt.PasswordMatched || user.PasswordHash != attempt.Account.PasswordHash)
        {
            // C1: só ACTIVE/LOCKED contam falha. SUSPENDED nunca vira LOCKED.
            if (!AccountStatusRule.CountsPasswordFailure(user.Status))
            {
                throw await RejectAsync(user.Id, dbContext, auditLog, cancellationToken, metadata: attempt.FailureMetadata);
            }

            throw await RejectAsync(user.Id, dbContext, auditLog, cancellationToken, CountFailure(user, now), attempt.FailureMetadata);
        }

        if (AccountStatusRule.LoginAttempt(user.Status) == LoginAttemptTreatment.RejectAsSuspended)
        {
            // RN-33, RG-05: sem alterar BD
            throw new ApiErrorException("ERR-AUTH-004", "Utilizador suspenso ou revogado globalmente");
        }

        return user;
    }

    /// <summary>
    /// Soma uma falha de login à conta travada na transação, da senha ou do segundo fator, e devolve o evento a auditar.
    /// Quem chama já conferiu que a conta aceita login.
    /// </summary>
    public static AuditEventType CountFailure(UserAccount user, DateTimeOffset now)
    {
        // O teto é o do check do banco: conta ACTIVE já com 5 falhas (só por UPDATE manual) também trava.
        user.FailedLoginAttempts = Math.Min(user.FailedLoginAttempts + 1, 5);
        user.UpdatedAt = now;
        if (user.FailedLoginAttempts < 5)
        {
            return AuditEventType.LOGIN_FAILED;
        }

        // 5.ª falha: trava só logins novos. As sessões abertas continuam (ADR-27 §2.5, AC-002.8).
        user.Status = UserStatus.LOCKED;
        user.LockedUntil = now.AddSeconds(900);
        return AuditEventType.USER_LOCKED;
    }

    /// <summary>Audita, grava o que estiver pendente, confirma a transação aberta (se houver) e devolve o <c>ERR-AUTH-001</c> a lançar.</summary>
    public static async Task<ApiErrorException> RejectAsync(
        Guid? userId,
        IdentityDbContext dbContext,
        IAuditLog auditLog,
        CancellationToken cancellationToken,
        AuditEventType eventType = AuditEventType.LOGIN_FAILED,
        object? metadata = null)
    {
        auditLog.Append(eventType, userId, null, null, eventType == AuditEventType.LOGIN_FAILED ? metadata : null);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (dbContext.Database.CurrentTransaction is { } transaction)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return new ApiErrorException("ERR-AUTH-001", "Credenciais inválidas");
    }

    // C1 (TDD §4.6.1): DELETED é tratada como inexistente e LOCKED no prazo recusa, ambas sem passar pelo contador.
    private static bool AcceptsAttempt(UserAccount account, DateTimeOffset now) => AccountStatusRule.LoginAttempt(account.Status) switch
    {
        LoginAttemptTreatment.TreatAsNonexistent => false,
        LoginAttemptTreatment.CheckLock => account.LockedUntil is not { } until || until <= now,
        _ => true
    };
}
