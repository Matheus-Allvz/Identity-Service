using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M00Transversal.Auth;

/// <summary>
/// Regras de autorização das rotas autenticadas (ADR-27 §2.2; RT-1: o corpo nunca concede poder): administração da
/// plataforma, pelo papel no banco, ou titular da conta, pelo token. Nada além disso.
/// </summary>
public static class WriteGuard
{
    /// <summary>Rotas de administração (aplicada pelo filtro <see cref="Auth.RequirePlatformAdmin"/>) → senão <c>403 ERR-CTX-007</c>.</summary>
    public static void RequirePlatformAdmin(PlatformRole role)
    {
        if (role != PlatformRole.PLATFORM_ADMIN)
            throw Forbidden();
    }

    /// <summary>
    /// Rotas do titular (<c>sub = userId</c>), com ou sem <c>PLATFORM_ADMIN</c> (EP-33/34/40/41/42/45: sim; EP-35/46: só o
    /// titular) → senão <c>403 ERR-CTX-007</c>. Devolve se o ator é o titular.
    /// </summary>
    public static bool RequireSelf(IAuthContext auth, Guid userId, bool allowPlatformAdmin)
    {
        ArgumentNullException.ThrowIfNull(auth);
        var isSelf = auth.UserId == userId;
        if (!isSelf && !(allowPlatformAdmin && auth.PlatformRole == PlatformRole.PLATFORM_ADMIN))
            throw Forbidden();
        return isSelf;
    }

    private static ApiErrorException Forbidden() => new("ERR-CTX-007", "Permissão insuficiente");
}
