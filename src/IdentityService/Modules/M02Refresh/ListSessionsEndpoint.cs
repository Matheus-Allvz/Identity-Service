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
/// EP-40 (REQ-012, TDD §4.4): <c>GET /api/v1/users/{user_id}/sessions</c>. Titular, PLATFORM_ADMIN ou TENANT_ADMIN com
/// <c>membro:editar</c> e alvo no alcance (só as sessões que tocam o alcance, sem <c>origin_ip</c>). Leitura: aceita <c>act</c>.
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

        // Titular = o próprio usuário, sem act (com act quem age de fato é o admin, e a listagem é auditada).
        var isSelf = authContext.UserId == targetUserId && authContext.ActorUserId is null;
        var isPlatformAdmin = WriteGuard.IsPlatformAdmin(authContext);
        var tenantScoped = !isSelf && !isPlatformAdmin && authContext.UserId != targetUserId;
        List<Guid>? allowed = null;

        if (tenantScoped)
        {
            if (authContext.ActiveScope != OperationalScope.TENANT_ADMIN
                || !authContext.Permissions.Contains(PermissionCatalog.MembroEditar, StringComparer.Ordinal))
            {
                throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
            }

            // Alvo sem vínculo em tenant do alcance → 404.
            allowed = authContext.AllowedTenants.ToList();
            var inScope = await dbContext.TenantMembers.AsNoTracking()
                .AnyAsync(m => m.UserId == targetUserId && allowed.Contains(m.TenantId), cancellationToken);
            if (!inScope)
            {
                throw NotFound();
            }
        }

        var status = await dbContext.UserAccounts.AsNoTracking()
            .Where(u => u.Id == targetUserId)
            .Select(u => (UserStatus?)u.Status)
            .SingleOrDefaultAsync(cancellationToken);
        if (status is null || !AccountStatusRule.AppearsInListing(status.Value))
        {
            throw NotFound();
        }

        // Famílias com token ativo e não vencido; o TENANT_ADMIN vê só as que tocam o alcance (regra do C4).
        var now = timeProvider.GetUtcNow();
        var active = dbContext.RefreshTokens.AsNoTracking()
            .Where(r => r.UserId == targetUserId && r.Status == RefreshTokenStatus.ACTIVE && r.ExpiresAt > now);
        if (allowed is not null)
        {
            active = active.Where(r => (r.ActiveTenantId.HasValue && allowed.Contains(r.ActiveTenantId.Value)) ||
                                       r.AllowedTenants.Any(t => allowed.Contains(t)));
        }

        var rows = await active
            .Select(r => new
            {
                r.FamilyId,
                r.CreatedAt,
                r.ExpiresAt,
                r.ViewMode,
                r.ActiveTenantId,
                r.ActiveScope,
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

        var items = sessions.Select(s =>
        {
            var item = new Dictionary<string, object?>
            {
                ["session_id"] = s.FamilyId.ToString("D"),
                ["created_at"] = Utc(s.FamilyCreatedAt),
                ["last_used_at"] = Utc(s.CreatedAt),
                ["expires_at"] = Utc(s.ExpiresAt),
                ["view_mode"] = s.ViewMode.ToString(),
                ["active_tenant_id"] = s.ActiveTenantId?.ToString("D"),
                ["active_scope"] = s.ActiveScope?.ToString(),
            };
            // Decisão da pessoa: o TENANT_ADMIN não vê o IP.
            if (!tenantScoped)
            {
                item["origin_ip"] = s.OriginIp;
            }

            item["current"] = authContext.FamilyId == s.FamilyId;
            return item;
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
                metadata: new { sessions_count = items.Count, scope = tenantScoped ? "TENANT" : "ALL" });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { items });
    }

    private static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");

    private static ApiErrorException NotFound() => new("ERR-CTX-008", "Recurso de domínio não encontrado");
}
