namespace IdentityService.Modules.M02Refresh.Interface;

/// <summary>
/// Operações que derrubam acesso. Cada uma tem uma linha fixa na matriz de revogação (ADR-27 §2.5).
/// </summary>
public enum RevocationOperation
{
    /// <summary>EP-30, EP-35, EP-42, EP-47 e suspensão: todas as famílias, mais denylist.</summary>
    UserEverywhere,

    /// <summary>EP-41 pelo titular: só a família, sem denylist.</summary>
    OwnFamily,

    /// <summary>EP-41 por admin: só a família, sem denylist. Separada da anterior pela métrica.</summary>
    FamilyByAdmin,

    /// <summary>
    /// A pessoa mexe no próprio segundo fator (EP-55 autenticado, EP-58): todas as famílias menos a informada, que é a
    /// sessão atual. Sem denylist, que derrubaria também o token dela.
    /// </summary>
    OtherFamilies
}

/// <summary>O que uma operação revoga: escopo do refresh e se grava <c>denylist:user</c>.</summary>
public readonly record struct RevocationRule(bool RefreshSingleFamily, bool WritesDenylist);

/// <summary>Matriz da ADR-27 §2.5 (operação → o que revoga), em um só lugar.</summary>
public static class RevocationMatrix
{
    public static RevocationRule For(RevocationOperation operation) => operation switch
    {
        RevocationOperation.UserEverywhere => new(false, true),
        RevocationOperation.OwnFamily => new(true, false),
        RevocationOperation.FamilyByAdmin => new(true, false),
        RevocationOperation.OtherFamilies => new(false, false),
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
    };
}

/// <summary>
/// C4: ponto único da revogação dupla (refresh no banco e <c>denylist:user</c> no Redis).
/// Deve ser chamado dentro da transação aberta pela rota, antes do commit: se o Redis falhar, a exceção
/// sobe (vira <c>503 ERR-SYS-002</c>) e a transação desfaz.
/// </summary>
public interface IAccessRevoker
{
    /// <summary>
    /// Revoga conforme a matriz da operação e devolve o número de <b>famílias</b> (sessões) revogadas, não de linhas
    /// de refresh: é o valor de <c>sessions_revoked</c> da auditoria. Em operação de uma família devolve 1 se havia algo a revogar, senão 0.
    /// </summary>
    /// <param name="familyId">Obrigatório nas operações de uma família e em <c>OtherFamilies</c>, onde é a que fica.</param>
    Task<int> RevokeAsync(
        RevocationOperation operation,
        Guid userId,
        Guid? familyId = null,
        CancellationToken cancellationToken = default);
}
