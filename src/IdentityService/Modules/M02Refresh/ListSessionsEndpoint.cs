using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M02Refresh;

/// <summary>
/// EP-40 (REQ-012, TDD §4.4): <c>GET /api/v1/users/{user_id}/sessions</c>. Titular ou PLATFORM_ADMIN.
/// Nunca devolve o valor do token. Quem lista e não é o titular grava <c>SESSIONS_LISTED</c>.
/// </summary>
public static class ListSessionsEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/sessions";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var isSelf = WriteGuard.RequireSelf(authContext, targetUserId, allowPlatformAdmin: true);

        var status = await dbContext.UserAccounts.AsNoTracking()
            .Where(u => u.Id == targetUserId)
            .Select(u => (UserStatus?)u.Status)
            .SingleOrDefaultAsync(cancellationToken);
        if (status is null || !AccountStatusRule.AppearsInListing(status.Value))
        {
            throw NotFound();
        }

        // Famílias com token ativo e não vencido.
        var now = timeProvider.GetUtcNow();
        var active = dbContext.RefreshTokens.AsNoTracking()
            .Where(r => r.UserId == targetUserId && r.Status == RefreshTokenStatus.ACTIVE && r.ExpiresAt > now);

        var rows = await active
            .Select(r => new
            {
                r.FamilyId,
                r.CreatedAt,
                r.ExpiresAt,
                r.OriginIp,
                FamilyCreatedAt = dbContext.RefreshTokens.Where(f => f.FamilyId == r.FamilyId).Min(f => f.CreatedAt)
            })
            .ToListAsync(cancellationToken);

        var sessions = rows
            .GroupBy(r => r.FamilyId)
            .Select(g => g.OrderByDescending(r => r.CreatedAt).First())
            .OrderByDescending(r => r.CreatedAt)
            .ThenBy(r => r.FamilyId)
            .ToList();

        var items = sessions.Select(s => new
        {
            session_id = s.FamilyId.ToString("D"),
            created_at = Utc(s.FamilyCreatedAt),
            last_used_at = Utc(s.CreatedAt),
            expires_at = Utc(s.ExpiresAt),
            origin_ip = s.OriginIp,
            current = authContext.FamilyId == s.FamilyId
        }).ToList();

        // AC-012.4: só quem não é o titular gera linha; sem token nem IP na metadata.
        if (!isSelf)
        {
            auditLog.Append(
                AuditEventType.SESSIONS_LISTED,
                userId: targetUserId,
                actorUserId: authContext.UserId,
                tenantId: null,
                groupId: null,
                ticketId: null,
                metadata: new { sessions_count = items.Count });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { items });
    }

    private static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");

    private static ApiErrorException NotFound() => new("ERR-CTX-008", "Recurso de domínio não encontrado");
}
