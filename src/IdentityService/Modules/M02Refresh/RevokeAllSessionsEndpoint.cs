using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M02Refresh;

/// <summary>EP-42: revoga todas as sessões (ver <see cref="RevokeSessionEndpoint"/>).</summary>
public static class RevokeAllSessionsEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/sessions";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAccessRevoker revoker,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // C14: act → 403 antes de tudo.
        WriteGuard.DenyImpersonatedWrite(authContext);
        var (_, allowed) = await RevokeSessionsAuth.AuthorizeAsync(targetUserId, dbContext, authContext, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var revoked = await revoker.RevokeAsync(
            allowed is null ? RevocationOperation.UserEverywhere : RevocationOperation.UserInTenants,
            targetUserId, tenantIds: allowed, cancellationToken: cancellationToken);
        auditLog.Append(AuditEventType.SESSION_REVOKED, targetUserId, authContext.UserId, null, null, null,
            new { scope = allowed is null ? "ALL" : "TENANT", sessions_revoked = revoked });
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { sessions_revoked = revoked });
    }

}
