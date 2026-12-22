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

        var isSelf = WriteGuard.RequireSelf(authContext, targetUserId, allowPlatformAdmin: true);
        if (!isSelf && !await dbContext.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == targetUserId, cancellationToken))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var revoked = await revoker.RevokeAsync(
            RevocationOperation.UserEverywhere, targetUserId, cancellationToken: cancellationToken);
        auditLog.Append(AuditEventType.SESSION_REVOKED, targetUserId, authContext.UserId, null, null, null,
            new { scope = "ALL", sessions_revoked = revoked });
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { sessions_revoked = revoked });
    }
}
