using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M02Refresh;

/// <summary>Autorização e erros comuns do EP-41 e do EP-42.</summary>
internal static class RevokeSessionsAuth
{
    /// <summary>
    /// Autorização comum (igual à do EP-40, mas de escrita). Devolve se é o titular e, para o TENANT_ADMIN, os tenants
    /// do alcance (<c>null</c> para titular e PLATFORM_ADMIN).
    /// </summary>
    internal static async Task<(bool IsSelf, List<Guid>? Allowed)> AuthorizeAsync(
        Guid targetUserId, IdentityDbContext dbContext, IAuthContext authContext, CancellationToken cancellationToken)
    {
        var isSelf = authContext.UserId == targetUserId;
        if (isSelf)
        {
            return (true, null);
        }

        if (WriteGuard.IsPlatformAdmin(authContext))
        {
            if (!await dbContext.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == targetUserId, cancellationToken))
            {
                throw RevokeSessionsAuth.NotFound();
            }

            return (false, null);
        }

        if (authContext.ActiveScope != OperationalScope.TENANT_ADMIN
            || !authContext.Permissions.Contains(PermissionCatalog.MembroEditar, StringComparer.Ordinal))
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        var allowed = authContext.AllowedTenants.ToList();
        if (!await dbContext.TenantMembers.AsNoTracking()
                .AnyAsync(m => m.UserId == targetUserId && allowed.Contains(m.TenantId), cancellationToken))
        {
            throw RevokeSessionsAuth.NotFound();
        }

        return (false, allowed);
    }

    internal static ApiErrorException NotFound() => new("ERR-CTX-008", "Recurso de domínio não encontrado");
}
