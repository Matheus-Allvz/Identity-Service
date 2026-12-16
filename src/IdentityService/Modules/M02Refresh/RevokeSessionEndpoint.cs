using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M02Refresh;

/// <summary>
/// EP-41 e EP-42 (REQ-012, TDD §4.4): <c>DELETE /api/v1/users/{user_id}/sessions/{session_id}</c> (204) e
/// <c>DELETE /api/v1/users/{user_id}/sessions</c> (200 <c>{sessions_revoked}</c>). Autorização do EP-40: titular,
/// PLATFORM_ADMIN ou TENANT_ADMIN com <c>membro:editar</c> e alvo no alcance; <c>act</c> → 403. A sessão é conferida
/// contra o alvo (e o alcance do TENANT_ADMIN) <b>antes</b> do revogador: sessão inexistente, de outro usuário ou fora
/// do alcance → 404. Admin também derruba a denylist do usuário (matriz do C4); o titular, numa só sessão, não.
/// </summary>
public static class RevokeSessionEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/sessions/{session_id}";

    public static async Task<IResult> HandleAsync(
        string user_id,
        string session_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAccessRevoker revoker,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId) ||
            !Guid.TryParseExact(session_id, "D", out var familyId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // C14: act → 403 antes de tudo.
        WriteGuard.DenyImpersonatedWrite(authContext);
        var (isSelf, allowed) = await RevokeSessionsAuth.AuthorizeAsync(targetUserId, dbContext, authContext, cancellationToken);

        // Dono da família: o revogador não confere isso; sem esta checagem outra sessão seria derrubada.
        var now = timeProvider.GetUtcNow();
        var family = dbContext.RefreshTokens.AsNoTracking()
            .Where(r => r.FamilyId == familyId && r.UserId == targetUserId &&
                        r.Status == RefreshTokenStatus.ACTIVE && r.ExpiresAt > now);
        if (allowed is not null)
        {
            family = family.Where(r => (r.ActiveTenantId.HasValue && allowed.Contains(r.ActiveTenantId.Value)) ||
                                       r.AllowedTenants.Any(t => allowed.Contains(t)));
        }

        if (!await family.AnyAsync(cancellationToken))
        {
            throw RevokeSessionsAuth.NotFound();
        }

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await revoker.RevokeAsync(
            isSelf ? RevocationOperation.OwnFamily : RevocationOperation.FamilyByAdmin,
            targetUserId, familyId: familyId, cancellationToken: cancellationToken);
        auditLog.Append(AuditEventType.SESSION_REVOKED, targetUserId, authContext.UserId, null, null, null,
            new { session_id = familyId.ToString("D"), scope = "ONE" });
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.NoContent();
    }

}
