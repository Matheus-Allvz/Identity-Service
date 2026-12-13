using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M01Login.Interface;

/// <summary>Resultado da exclusão pela C2.</summary>
public enum AccountDeleteOutcome
{
    /// <summary>A conta não existe.</summary>
    NotFound,

    /// <summary>A conta já estava <c>DELETED</c> (anonimizada ou não): nada muda (AC-005.18).</summary>
    AlreadyDeleted,

    /// <summary>A conta passou a <c>DELETED</c>.</summary>
    Deleted
}

/// <summary>Resultado da exclusão; <see cref="PreviousStatus"/> é o status real de antes (inclusive <c>LOCKED</c>), só em <see cref="AccountDeleteOutcome.Deleted"/>.</summary>
public readonly record struct AccountDeleteResult(AccountDeleteOutcome Outcome, UserStatus? PreviousStatus);

/// <summary>Resultado do destravamento (EP-37); <see cref="Found"/> falso = conta inexistente ou <c>DELETED</c>.</summary>
public readonly record struct AccountUnlockResult(
    bool Found, bool Changed, UserStatus Status, int FailedLoginAttempts, DateTimeOffset? LockedUntil);

/// <summary>
/// C2 — gravador único do ciclo de vida da conta (TDD §4.1 e §4.6.1, ADR-19, ADR-26): o único lugar que grava
/// <c>DELETED</c> (e, nas próximas tarefas, restaura, desbloqueia e anonimiza). Só altera a entidade rastreada: quem
/// chama abre a transação, aplica as proteções, chama <c>SaveChanges</c> e faz o commit.
/// </summary>
public interface IUserAccountLifecycleWriter
{
    /// <summary>
    /// EP-30: <c>ACTIVE</c>/<c>LOCKED</c>/<c>SUSPENDED</c> → <c>DELETED</c>, com <c>status_before_delete</c> normalizado
    /// pela C1 (<c>LOCKED</c> vira <c>ACTIVE</c>), <c>deleted_at</c>, <c>deleted_by</c>, contador e <c>locked_until</c> zerados.
    /// </summary>
    Task<AccountDeleteResult> DeleteAsync(Guid userId, Guid deletedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// EP-37: <c>LOCKED</c> → <c>ACTIVE</c> com contador e <c>locked_until</c> zerados; <c>ACTIVE</c> com contador &gt; 0
    /// só zera; <c>ACTIVE</c> limpa não muda nada; <c>SUSPENDED</c> zera e continua <c>SUSPENDED</c>. Conta inexistente
    /// ou <c>DELETED</c> devolve <c>Found = false</c>. <c>Changed</c> diz se algo foi gravado.
    /// </summary>
    Task<AccountUnlockResult> UnlockAsync(Guid userId, CancellationToken cancellationToken = default);
}
