using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M00Transversal.Auth;

/// <summary>
/// Guardião de escrita (C14, TDD §4.8): regras comuns de autorização das rotas da gestão de usuários, sempre pelo token
/// (RT-1; o corpo nunca concede poder). Só decide; quem chama continua responsável por
/// <see cref="IAuthContext.AuthorizeTenantWrite"/> antes de abrir a conexão (PRS-51).
/// </summary>
public static class WriteGuard
{
    /// <summary>Escrita com <c>act</c> (impersonation) → <c>403 ERR-CTX-007</c> (RT-3). Leituras aceitam <c>act</c>.</summary>
    public static void DenyImpersonatedWrite(IAuthContext auth)
    {
        ArgumentNullException.ThrowIfNull(auth);
        if (auth.ActorUserId.HasValue)
            throw Forbidden();
    }

    /// <summary>
    /// Regra "admin no tenant": <c>PLATFORM_ADMIN</c> ou (<c>active_scope = TENANT_ADMIN</c> e <paramref name="permission"/>
    /// no token) → senão <c>403 ERR-CTX-007</c>. Passada essa etapa, ator que não é PLATFORM_ADMIN com
    /// <paramref name="tenantId"/> fora de <c>allowed_tenants</c> → <c>404 ERR-CTX-008</c> (AC-001.6, RT-2). Em escrita, o
    /// <c>act</c> é recusado antes de tudo. Devolve se o ator é PLATFORM_ADMIN.
    /// </summary>
    public static bool RequireTenantAdmin(IAuthContext auth, Guid tenantId, string permission, bool isWrite)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);

        if (isWrite)
            DenyImpersonatedWrite(auth);

        if (IsPlatformAdmin(auth))
            return true;

        if (auth.ActiveScope != OperationalScope.TENANT_ADMIN || !auth.Permissions.Contains(permission, StringComparer.Ordinal))
            throw Forbidden();

        if (!auth.AllowedTenants.Contains(tenantId))
            throw NotFound();

        return false;
    }

    /// <summary>Rotas só de <c>PLATFORM_ADMIN</c> (EP-30, EP-31, EP-47) → senão <c>403 ERR-CTX-007</c>; <c>act</c> em escrita → 403.</summary>
    public static void RequirePlatformAdmin(IAuthContext auth, bool isWrite)
    {
        ArgumentNullException.ThrowIfNull(auth);
        if (isWrite)
            DenyImpersonatedWrite(auth);
        if (!IsPlatformAdmin(auth))
            throw Forbidden();
    }

    /// <summary>
    /// Rotas do titular (<c>sub = userId</c>), com ou sem <c>PLATFORM_ADMIN</c> (EP-33/34/45: sim; EP-35/46: só o titular)
    /// → senão <c>403 ERR-CTX-007</c>; <c>act</c> em escrita → 403. Devolve se o ator é o titular.
    /// </summary>
    public static bool RequireSelf(IAuthContext auth, Guid userId, bool allowPlatformAdmin, bool isWrite)
    {
        ArgumentNullException.ThrowIfNull(auth);
        if (isWrite)
            DenyImpersonatedWrite(auth);
        var isSelf = auth.UserId == userId;
        if (!isSelf && !(allowPlatformAdmin && IsPlatformAdmin(auth)))
            throw Forbidden();
        return isSelf;
    }

    /// <summary>
    /// Anti-escalada (§4.8, AC-003.10, AC-013.3): quem não é PLATFORM_ADMIN só atribui, cria ou edita papel de escopo
    /// <c>TENANT_ADMIN</c> se todas as permissões dele estiverem no próprio token → senão <c>403 ERR-CTX-007</c>. Papéis
    /// operacionais seguem liberados (escopo ativo e catálogo do escopo são conferidos por quem chama).
    /// </summary>
    public static void EnsureNoAdminEscalation(IAuthContext auth, IEnumerable<(OperationalScope Scope, IReadOnlyCollection<string> Permissions)> roles)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(roles);

        if (IsPlatformAdmin(auth))
            return;

        var own = new HashSet<string>(auth.Permissions, StringComparer.Ordinal);
        foreach (var (scope, permissions) in roles)
        {
            if (scope == OperationalScope.TENANT_ADMIN && !permissions.All(own.Contains))
                throw Forbidden();
        }
    }

    public static bool IsPlatformAdmin(IAuthContext auth) => auth.PlatformRole == PlatformRole.PLATFORM_ADMIN;

    private static ApiErrorException Forbidden() =>
        new("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");

    private static ApiErrorException NotFound() =>
        new("ERR-CTX-008", "Recurso de domínio não encontrado");
}
