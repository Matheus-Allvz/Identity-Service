using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M00Transversal.Auth;

/// <summary>
/// Regras de autorização das rotas autenticadas (ADR-27 §2.2; RT-1: o corpo nunca concede poder): administração da
/// plataforma ou titular da conta. Nada além disso. As duas conferem no banco a conta e a sessão do token, e é de lá que
/// vem o papel: o token segue assinado depois de a sessão cair ou de o papel mudar.
/// </summary>
public static class WriteGuard
{
    /// <summary>Rotas de administração (aplicada pelo filtro <see cref="Auth.RequirePlatformAdmin"/>) → senão <c>403 ERR-CTX-007</c>.</summary>
    public static async Task RequirePlatformAdminAsync(HttpContext context)
    {
        if (await LiveRoleAsync(context) != PlatformRole.PLATFORM_ADMIN)
            throw Forbidden();
    }

    /// <summary>
    /// Rotas do titular (<c>sub = userId</c>), com ou sem <c>PLATFORM_ADMIN</c> (EP-33/34/40/41/42/45: sim; EP-35/46: só o
    /// titular) → senão <c>403 ERR-CTX-007</c>. Devolve se o ator é o titular.
    /// </summary>
    public static async Task<bool> RequireSelfAsync(HttpContext context, Guid userId, bool allowPlatformAdmin)
    {
        var role = await LiveRoleAsync(context);
        var isSelf = context.RequestServices.GetRequiredService<IAuthContext>().UserId == userId;
        if (!isSelf && !(allowPlatformAdmin && role == PlatformRole.PLATFORM_ADMIN))
            throw Forbidden();
        return isSelf;
    }

    /// <summary>Papel no banco; sem token, ou com a conta ou a sessão fora de uso, <c>401 ERR-AUTH-002</c>.</summary>
    private static async Task<PlatformRole> LiveRoleAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var auth = services.GetRequiredService<IAuthContext>();
        var role = !auth.IsAuthenticated ? null : await services.GetRequiredService<IdentityDbContext>()
            .AccountWithLiveSession(auth, services.GetRequiredService<TimeProvider>().GetUtcNow())
            .Select(u => (PlatformRole?)u.PlatformRole)
            .SingleOrDefaultAsync(context.RequestAborted);
        return role ?? throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
    }

    private static ApiErrorException Forbidden() => new("ERR-CTX-007", "Permissão insuficiente");
}
