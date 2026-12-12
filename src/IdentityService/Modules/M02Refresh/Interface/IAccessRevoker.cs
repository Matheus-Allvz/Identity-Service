namespace IdentityService.Modules.M02Refresh.Interface;

/// <summary>
/// Operações que derrubam acesso. Cada uma tem uma linha fixa na matriz de revogação (TDD §4.6.2, ADR-20).
/// </summary>
public enum RevocationOperation
{
    /// <summary>EP-28, EP-29, EP-32, EP-38 e suspensão por grupo: famílias que tocam os tenants, mais denylist. EP-42 por admin também usa esta operação, com os tenants do alcance do admin.</summary>
    UserInTenants,

    /// <summary>EP-30, EP-35, EP-47, suspensão global e EP-42 pelo titular (o EP-42 por admin usa <see cref="UserInTenants"/>): todas as famílias, mais denylist.</summary>
    UserEverywhere,

    /// <summary>EP-41 pelo titular: só a família, sem denylist.</summary>
    OwnFamily,

    /// <summary>EP-41 por admin: a família, mais denylist.</summary>
    FamilyByAdmin
}

/// <summary>O que uma operação revoga: escopo do refresh e se grava <c>denylist:user</c>.</summary>
public readonly record struct RevocationRule(bool RefreshInTenantsOnly, bool RefreshSingleFamily, bool WritesDenylist);

/// <summary>Matriz do TDD §4.6.2 (operação → o que revoga), em um só lugar.</summary>
public static class RevocationMatrix
{
    public static RevocationRule For(RevocationOperation operation) => operation switch
    {
        RevocationOperation.UserInTenants => new(true, false, true),
        RevocationOperation.UserEverywhere => new(false, false, true),
        RevocationOperation.OwnFamily => new(false, true, false),
        RevocationOperation.FamilyByAdmin => new(false, true, true),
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
    /// <param name="tenantIds">Obrigatório em <see cref="RevocationOperation.UserInTenants"/>.</param>
    /// <param name="familyId">Obrigatório nas operações de uma família.</param>
    Task<int> RevokeAsync(
        RevocationOperation operation,
        Guid userId,
        IReadOnlyList<Guid>? tenantIds = null,
        Guid? familyId = null,
        CancellationToken cancellationToken = default);
}
