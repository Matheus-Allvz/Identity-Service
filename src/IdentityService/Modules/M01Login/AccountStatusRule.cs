using System.Linq.Expressions;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M01Login;

/// <summary>Como a tentativa de login / troca de senha deve tratar a conta, pelo status (TDD §4.6.1, linha 1).</summary>
public enum LoginAttemptTreatment
{
    /// <summary>Segue o fluxo normal (confere a senha).</summary>
    Proceed,

    /// <summary>Confere o bloqueio: destrava se o prazo venceu, senão recusa como bloqueada.</summary>
    CheckLock,

    /// <summary>Confere a senha, se a conta não está no teto de falhas; com a senha certa responde <c>ERR-AUTH-004</c>.</summary>
    RejectAsSuspended,

    /// <summary>Tratada como inexistente: verificação fictícia + <c>ERR-AUTH-001</c>, sem contador, antes do bloco <c>LOCKED</c>.</summary>
    TreatAsNonexistent
}

/// <summary>Caminhos que podem devolver uma conta a <c>ACTIVE</c> (TDD §4.6.1, linha 5).</summary>
public enum ReactivationPath
{
    /// <summary>PATCH de status global com <c>ACTIVE</c>.</summary>
    StatusPatch,

    /// <summary>Reemissão de senha temporária (EP-54).</summary>
    TemporaryPasswordReissue,

    /// <summary>Confirmação do esqueci-senha (EP-25).</summary>
    PasswordReset,

    /// <summary>Destravamento (prazo vencido ou EP-37).</summary>
    Unlock
}

/// <summary>
/// C1 — regra única de status da conta (TDD §4.6.1, ADR-19, ADR-26). É o único lugar que responde, por status, o que
/// uma conta pode fazer. Cada pergunta tem a versão em memória (<c>Can…</c>) e, quando o caminho filtra ou grava no
/// banco, a versão em expressão (<c>…Filter</c>) para <c>Where</c> e <c>ExecuteUpdate</c> condicional. As duas
/// versões saem do mesmo conjunto de status, para não divergirem.
/// </summary>
public static class AccountStatusRule
{
    // Conjuntos da tabela-verdade do §4.6.1. DELETED não está em nenhum: nada o trata como conta utilizável.
    private static readonly UserStatus[] LockableStatuses = [UserStatus.ACTIVE, UserStatus.LOCKED];
    private static readonly UserStatus[] SessionStatuses = [UserStatus.ACTIVE, UserStatus.LOCKED];
    private static readonly UserStatus[] CodeStatuses = [UserStatus.ACTIVE, UserStatus.LOCKED];
    private static readonly UserStatus[] ListedStatuses = [UserStatus.ACTIVE, UserStatus.LOCKED, UserStatus.SUSPENDED];

    // Status de origem aceitos por cada caminho de reativação. ACTIVE entra porque o caminho roda sem mudar o status
    // (ex.: reset de conta ativa); a linha "—" da tabela significa "não há o que reativar", não "recusado".
    private static readonly UserStatus[] PatchSourceStatuses = [UserStatus.ACTIVE, UserStatus.LOCKED, UserStatus.SUSPENDED];
    private static readonly UserStatus[] RecoverySourceStatuses = [UserStatus.ACTIVE, UserStatus.LOCKED];

    /// <summary>Linha 1: como tratar uma tentativa de login ou de troca de senha.</summary>
    public static LoginAttemptTreatment LoginAttempt(UserStatus status) => status switch
    {
        UserStatus.ACTIVE => LoginAttemptTreatment.Proceed,
        UserStatus.LOCKED => LoginAttemptTreatment.CheckLock,
        UserStatus.SUSPENDED => LoginAttemptTreatment.RejectAsSuspended,
        UserStatus.DELETED => LoginAttemptTreatment.TreatAsNonexistent,
        _ => throw Unknown(status)
    };

    /// <summary>
    /// Linha 2: no teto de falhas, a conta vira <c>LOCKED</c>? <c>SUSPENDED</c> também conta a falha e respeita os dois limites
    /// (ADR-27 §2.5), mas nunca muda de estado por isso.
    /// </summary>
    public static bool LocksAtFailureLimit(UserStatus status) => In(status, LockableStatuses);

    /// <summary>Linha 3: pode renovar a sessão e passar no <c>CheckUserAsync</c>?</summary>
    public static bool CanUseSession(UserStatus status) => In(status, SessionStatuses);

    /// <summary>Linha 3, versão para consulta.</summary>
    public static Expression<Func<UserAccount, bool>> CanUseSessionFilter() => Filter(SessionStatuses);

    /// <summary>Linha 4: recebe código de reset ou convite? Se não, a resposta continua neutra.</summary>
    public static bool CanReceiveCode(UserStatus status) => In(status, CodeStatuses);

    /// <summary>
    /// Linha 5: o caminho pode rodar sobre a conta (e, se for o caso, devolvê-la a <c>ACTIVE</c>)? <c>DELETED</c> nunca;
    /// <c>SUSPENDED</c> só pelo PATCH de status.
    /// </summary>
    public static bool CanBeReactivated(UserStatus status, ReactivationPath path) => In(status, SourceStatuses(path));

    /// <summary>Linha 5, versão para gravação condicional (<c>Where</c> antes do <c>ExecuteUpdate</c>).</summary>
    public static Expression<Func<UserAccount, bool>> CanBeReactivatedFilter(ReactivationPath path) => Filter(SourceStatuses(path));

    /// <summary>Linha 6: aparece em listagem e detalhe?</summary>
    public static bool AppearsInListing(UserStatus status) => In(status, ListedStatuses);

    /// <summary>Linha 6, versão para consulta (o filtro explícito das listagens, ADR-19).</summary>
    public static Expression<Func<UserAccount, bool>> AppearsInListingFilter() => Filter(ListedStatuses);

    /// <summary>Linha 6, o avesso: excluída que a restauração (linha 8) ainda aceita. A anonimizada não volta.</summary>
    public static Expression<Func<UserAccount, bool>> CanBeRestoredFilter() =>
        u => u.Status == UserStatus.DELETED && u.AnonymizedAt == null;

    /// <summary>
    /// Linha 7 (ADR-26): valor a gravar em <c>status_before_delete</c> ao excluir. <c>LOCKED</c> é normalizado para
    /// <c>ACTIVE</c>. Conta já excluída devolve <c>null</c> (nada muda).
    /// </summary>
    public static UserStatus? StatusToKeepOnDelete(UserStatus status) => status switch
    {
        UserStatus.ACTIVE or UserStatus.LOCKED => UserStatus.ACTIVE,
        UserStatus.SUSPENDED => UserStatus.SUSPENDED,
        UserStatus.DELETED => null,
        _ => throw Unknown(status)
    };

    /// <summary>
    /// Linha 8 (ADR-26): status para onde a conta volta na restauração. Só aceita <c>ACTIVE</c> ou <c>SUSPENDED</c>,
    /// os únicos valores que o check <c>ck_user_account_status_before_delete</c> permite.
    /// </summary>
    public static UserStatus RestoreTarget(UserStatus? statusBeforeDelete) => statusBeforeDelete switch
    {
        UserStatus.ACTIVE => UserStatus.ACTIVE,
        UserStatus.SUSPENDED => UserStatus.SUSPENDED,
        _ => throw new InvalidOperationException(
            $"status_before_delete inválido para restauração: '{statusBeforeDelete?.ToString() ?? "null"}'.")
    };

    private static UserStatus[] SourceStatuses(ReactivationPath path) => path switch
    {
        ReactivationPath.StatusPatch => PatchSourceStatuses,
        ReactivationPath.TemporaryPasswordReissue or ReactivationPath.PasswordReset or ReactivationPath.Unlock => RecoverySourceStatuses,
        _ => throw new ArgumentOutOfRangeException(nameof(path), path, "Caminho de reativação desconhecido.")
    };

    private static bool In(UserStatus status, UserStatus[] allowed)
    {
        if (!Enum.IsDefined(status))
        {
            throw Unknown(status);
        }

        return Array.IndexOf(allowed, status) >= 0;
    }

    // u => u.Status == A || u.Status == B ... — igualdades simples, que o EF traduz com a conversão para texto.
    private static Expression<Func<UserAccount, bool>> Filter(UserStatus[] allowed)
    {
        var user = Expression.Parameter(typeof(UserAccount), "u");
        var status = Expression.Property(user, nameof(UserAccount.Status));
        Expression? body = null;
        foreach (var value in allowed)
        {
            var equals = Expression.Equal(status, Expression.Constant(value));
            body = body == null ? equals : Expression.OrElse(body, equals);
        }

        return Expression.Lambda<Func<UserAccount, bool>>(body ?? Expression.Constant(false), user);
    }

    private static ArgumentOutOfRangeException Unknown(UserStatus status) =>
        new(nameof(status), status, "Status de conta desconhecido.");
}
