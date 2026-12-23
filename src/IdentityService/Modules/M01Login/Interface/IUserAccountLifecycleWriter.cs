using IdentityService.Modules.M11Esquema.Persistence.Entities;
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

/// <summary>Resultado da restauração pela C2.</summary>
public enum AccountRestoreOutcome
{
    /// <summary>A conta não existe.</summary>
    NotFound,

    /// <summary>A conta foi anonimizada: não tem volta (AC-015.9).</summary>
    Anonymized,

    /// <summary>A conta não está <c>DELETED</c>: nada muda.</summary>
    NotDeleted,

    /// <summary>A conta voltou ao status de antes da exclusão.</summary>
    Restored
}

/// <summary>Resultado da restauração; <see cref="User"/> vem preenchido em <see cref="AccountRestoreOutcome.NotDeleted"/> e <see cref="AccountRestoreOutcome.Restored"/>.</summary>
public readonly record struct AccountRestoreResult(AccountRestoreOutcome Outcome, UserAccount? User);

/// <summary>Resultado da anonimização pela C2.</summary>
public enum AccountAnonymizeOutcome
{
    /// <summary>A conta não existe.</summary>
    NotFound,

    /// <summary>A conta já estava anonimizada: nada muda.</summary>
    AlreadyAnonymized,

    /// <summary>A conta foi mascarada.</summary>
    Anonymized
}

/// <summary>Resultado da anonimização; <see cref="PreviouslyDeleted"/> diz se a conta já estava <c>DELETED</c> antes.</summary>
public readonly record struct AccountAnonymizeResult(AccountAnonymizeOutcome Outcome, bool PreviouslyDeleted);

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
    /// EP-37: <c>LOCKED</c> → <c>ACTIVE</c> com contador e <c>locked_until</c> zerados; <c>ACTIVE</c> com falha ou origem bloqueada
    /// só zera; <c>ACTIVE</c> limpa não muda nada; <c>SUSPENDED</c> zera e continua <c>SUSPENDED</c>. Conta inexistente
    /// ou <c>DELETED</c> devolve <c>Found = false</c>. <c>Changed</c> diz se algo foi gravado.
    /// </summary>
    Task<AccountUnlockResult> UnlockAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// EP-31 (ADR-26): <c>DELETED</c> → <c>status_before_delete</c> (<c>ACTIVE</c> ou <c>SUSPENDED</c>), limpando
    /// <c>status_before_delete</c>, <c>deleted_at</c> e <c>deleted_by</c> na mesma gravação. Conta anonimizada não volta.
    /// </summary>
    Task<AccountRestoreResult> RestoreAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// EP-47 (ADR-25, ADR-26): mascara a conta (nome, e-mail <c>anon-{id}@anonimizado.invalid</c>, hash descartado), deixa-a
    /// <c>DELETED</c> com <c>anonymized_at</c> (mantém <c>deleted_at</c>/<c>deleted_by</c>/<c>status_before_delete</c> se já
    /// excluída; senão grava agora, o ator e o status normalizado) e zera contador e prazos. A linha deve estar travada.
    /// </summary>
    Task<AccountAnonymizeResult> AnonymizeAsync(Guid userId, Guid actorUserId, string discardedPasswordHash, CancellationToken cancellationToken = default);
}
