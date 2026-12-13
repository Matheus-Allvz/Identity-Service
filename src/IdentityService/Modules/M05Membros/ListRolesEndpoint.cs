using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-36 — catálogo de papéis (REQ-008, TDD §4.9). Antes da fase 4 (REQ-013) só existem papéis globais.</summary>
public static class ListRolesEndpoint
{
    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        CancellationToken cancellationToken)
    {
        Guid? tenantId = null;
        if (httpContext.Request.Query.TryGetValue("tenant_id", out var values))
        {
            if (values.Count != 1 || !Guid.TryParseExact(values[0], "D", out var parsed))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            tenantId = parsed;
        }

        // AC-008.5: PLATFORM_ADMIN ou token com membro:listar → senão 403.
        var isPlatformAdmin = WriteGuard.IsPlatformAdmin(authContext);
        if (!isPlatformAdmin && !authContext.Permissions.Contains(PermissionCatalog.MembroListar, StringComparer.Ordinal))
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        // Quem não é PLATFORM_ADMIN usa o tenant do token; outro tenant tem de estar em allowed_tenants (senão 404).
        if (!isPlatformAdmin)
        {
            tenantId ??= authContext.ActiveTenantId;
            if (tenantId.HasValue && !authContext.AllowedTenants.Contains(tenantId.Value))
            {
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
            }
        }

        if (tenantId.HasValue && !await dbContext.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId.Value, cancellationToken))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        var roles = await dbContext.Roles.AsNoTracking()
            .Select(r => new { r.Id, r.Name, r.Scope, r.Permissions })
            .ToListAsync(cancellationToken);

        var items = roles
            .Select(r => new { Scope = r.Scope.ToString(), r.Id, r.Name, r.Permissions })
            .OrderBy(r => r.Scope, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => new
            {
                role_id = r.Id.ToString("D"),
                name = r.Name,
                scope = r.Scope,
                permissions = r.Permissions.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
                tenant_id = (string?)null
            })
            .ToList();

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { items });
    }
}
