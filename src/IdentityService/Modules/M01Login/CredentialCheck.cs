using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// Conferência de e-mail e senha do login e do EP-16, em duas etapas: o Argon2 roda sem transação
/// (<see cref="VerifyPasswordAsync"/>) e a decisão sai do estado relido com a conta travada (<see cref="ConfirmAsync"/>).
/// O que mudou na conta durante o Argon2 vale: senha redefinida, suspensão, exclusão ou outra falha.
/// </summary>
public static class CredentialCheck
{
    // O reason do LOGIN_FAILED em que a senha estava certa; a senha errada não tem motivo.
    private const string SuspendedReason = "account_suspended";
    public const string TemporaryReason = "temporary_password";
    public const string TemporaryExpiredReason = "temporary_password_expired";

    /// <summary>
    /// A conta como foi lida antes do Argon2, sem rastreamento, se a senha confere com o hash lido, o IP de quem tenta e onde a
    /// senha foi pedida, se fora do login.
    /// </summary>
    public sealed record Attempt(UserAccount Account, bool PasswordMatched, string Ip, string? Place);

    /// <summary>
    /// Conta inexistente, excluída, travada ou suspensa no teto de falhas, ou origem bloqueada nela: verificação fictícia, <c>LOGIN_FAILED</c> e
    /// <c>ERR-AUTH-001</c>. <paramref name="place"/> diz na auditoria onde a senha foi pedida, fora do login.
    /// </summary>
    public static async Task<Attempt> VerifyPasswordAsync(
        string normalizedEmail,
        string password,
        string ip,
        IdentityDbContext dbContext,
        IPasswordHasher passwordHasher,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        string? place = null)
    {
        var account = await dbContext.UserAccounts.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, cancellationToken);

        if (account == null || !AcceptsAttempt(account, ip, timeProvider.GetUtcNow()))
        {
            passwordHasher.VerifyPasswordDummy(password);
            throw await RejectAsync(account?.Id, dbContext, auditLog, cancellationToken, place);
        }

        return new Attempt(account, passwordHasher.VerifyPassword(password, account.PasswordHash), ip, place);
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
        if (user == null || user.Email != attempt.Account.Email || !AcceptsAttempt(user, attempt.Ip, now, dbContext.GetService<ILoggerFactory>().CreateLogger(typeof(LoginThrottle))))
        {
            throw await RejectAsync(attempt.Account.Id, dbContext, auditLog, cancellationToken, attempt.Place);
        }

        if (user.Status == UserStatus.LOCKED)
        {
            // Lock expired -> Automatic unlock (RN-31, D-08)
            user.Status = UserStatus.ACTIVE;
            user.FailedLoginAttempts = 0;
            user.LoginFailures = null;
            user.LockedUntil = null;
            user.UpdatedAt = now;
        }

        // Hash diferente do conferido: a senha foi trocada no meio, e a informada vale como errada.
        if (!attempt.PasswordMatched || user.PasswordHash != attempt.Account.PasswordHash)
        {
            CountFailure(user, attempt.Ip, now, auditLog, attempt.Place);
            await SaveAsync(dbContext, cancellationToken);
            throw Invalid();
        }

        if (AccountStatusRule.LoginAttempt(user.Status) == LoginAttemptTreatment.RejectAsSuspended)
        {
            // RN-33, RG-05: a conta não muda e nenhuma falha é contada. A auditoria diz ao dono que alguém tem a senha.
            auditLog.Append(AuditEventType.LOGIN_FAILED, user.Id, null, null, attempt.Place == null
                ? new { reason = SuspendedReason }
                : new { origin = attempt.Place, reason = SuspendedReason });
            await SaveAsync(dbContext, cancellationToken);
            throw new ApiErrorException("ERR-AUTH-004", "Utilizador suspenso ou revogado globalmente");
        }

        return user;
    }

    /// <summary>
    /// Soma uma falha de login, da senha ou do segundo fator, à conta travada na transação, e a audita. Quem chama já conferiu
    /// que a conta aceita login desta origem.
    /// </summary>
    public static void CountFailure(UserAccount user, string ip, DateTimeOffset now, IAuditLog auditLog, string? place)
    {
        var originBlocked = LoginThrottle.AddFailure(user, ip, now);
        user.UpdatedAt = now;
        // C1: SUSPENDED nunca vira LOCKED. No teto, quem a recusa é AcceptsAttempt.
        var locks = user.FailedLoginAttempts >= LoginThrottle.AccountLimit && AccountStatusRule.LocksAtFailureLimit(user.Status);
        if (locks)
        {
            // Trava só logins novos. As sessões abertas continuam (ADR-27 §2.5, AC-002.8).
            user.Status = UserStatus.LOCKED;
            user.LockedUntil = now + LoginThrottle.Window;
            auditLog.Append(AuditEventType.USER_LOCKED, user.Id, null, null, null);
        }

        // A falha que trava a conta sai como USER_LOCKED; se também bloqueou a origem, o bloqueio tem o evento dele.
        if (originBlocked || !locks)
        {
            AuditFailure(user.Id, auditLog, place, originBlocked);
        }
    }

    /// <summary>Audita a recusa que não conta falha, grava e devolve o <c>ERR-AUTH-001</c> a lançar.</summary>
    /// <param name="reason">Só com a senha certa: por que ela não bastou.</param>
    public static async Task<ApiErrorException> RejectAsync(
        Guid? userId,
        IdentityDbContext dbContext,
        IAuditLog auditLog,
        CancellationToken cancellationToken,
        string? place = null,
        string? reason = null)
    {
        if (reason == null)
        {
            AuditFailure(userId, auditLog, place);
        }
        else
        {
            auditLog.Append(AuditEventType.LOGIN_FAILED, userId, null, null, new { reason });
        }

        await SaveAsync(dbContext, cancellationToken);
        return Invalid();
    }

    /// <summary>Grava o que estiver pendente e confirma a transação aberta, se houver.</summary>
    private static async Task SaveAsync(IdentityDbContext dbContext, CancellationToken cancellationToken)
    {
        await dbContext.SaveChangesAsync(cancellationToken);
        if (dbContext.Database.CurrentTransaction is { } transaction)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    private static ApiErrorException Invalid() => new("ERR-AUTH-001", "Credenciais inválidas");

    /// <summary>O IP não vai no <c>metadata</c>: a linha da auditoria já o tem, e a anonimização o apaga de lá.</summary>
    public static void AuditFailure(Guid? userId, IAuditLog auditLog, string? place, bool originBlocked = false) =>
        auditLog.Append(AuditEventType.LOGIN_FAILED, userId, null, null, (place, originBlocked) switch
        {
            (null, false) => null,
            (null, true) => new { origin_blocked = true },
            (_, false) => new { origin = place },
            _ => new { origin = place, origin_blocked = true }
        });

    // C1 (TDD §4.6.1): DELETED é tratada como inexistente; LOCKED no prazo, SUSPENDED no teto e origem bloqueada recusam. Nenhuma
    // passa pelo contador.
    private static bool AcceptsAttempt(UserAccount account, string ip, DateTimeOffset now, ILogger? logger = null) =>
        !LoginThrottle.IsBlocked(account, ip, now, logger) && AccountStatusRule.LoginAttempt(account.Status) switch
    {
        LoginAttemptTreatment.TreatAsNonexistent => false,
        LoginAttemptTreatment.CheckLock => account.LockedUntil is not { } until || until <= now,
        LoginAttemptTreatment.RejectAsSuspended => !LoginThrottle.IsAtAccountLimit(account, now),
        _ => true
    };
}
