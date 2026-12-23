namespace IdentityService.Modules.M01Login.Interface;

/// <summary>
/// Códigos pendentes da conta no Redis (C7, TDD §4.5): <c>pwreset:*</c>, <c>invite:*</c> e <c>email-change:*</c> do usuário, e o
/// segundo fator em cadastro (<c>mfa:device*</c>) e os códigos errados dele (<c>mfa:wrong</c>).
/// </summary>
public interface IUserPendingCodes
{
    /// <summary>
    /// Apaga todos os códigos pendentes do usuário. Chamar antes do commit: se o Redis falhar a exceção sobe
    /// (vira <c>503 ERR-SYS-002</c>) e a transação desfaz (EP-30, EP-47).
    /// </summary>
    Task DeleteAllAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Apaga só o código de redefinição de senha. Mesma regra: antes do commit.</summary>
    Task DeletePasswordResetAsync(Guid userId);
}
