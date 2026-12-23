using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M11Esquema.Persistence;

/// <summary>
/// Trava por pessoa (ADR-27 §2.5): login, refresh, revogação e mudança de status da mesma conta entram em fila.
/// Ordem das travas: a da plataforma (<c>PlatformAdminProtection</c>) sempre antes desta.
/// </summary>
public static class UserAccountLock
{
    /// <summary>
    /// Trava a linha da conta até o fim da transação de quem chama e devolve a conta como está no banco, rastreada.
    /// Exige transação aberta. Quem já leu a conta antes leu sem rastrear: o EF devolveria os valores antigos.
    /// </summary>
    public static Task<UserAccount?> LockUserAccountAsync(this IdentityDbContext db, Guid userId, CancellationToken cancellationToken)
    {
        ProtectionRules.RequireTransaction(db);
        return db.UserAccounts
            .FromSql($"SELECT * FROM user_account WHERE id = {userId} FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
    }
}
