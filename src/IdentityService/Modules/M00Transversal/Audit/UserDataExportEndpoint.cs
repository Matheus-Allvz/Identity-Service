using System.Globalization;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M00Transversal.Audit;

/// <summary>
/// EP-45 — exportar os dados do titular (REQ-015, LGPD acesso/portabilidade, TDD §4.4). Titular ou PLATFORM_ADMIN
/// (leitura aceita <c>act</c>); só dados do próprio titular, nunca hash, token, código ou segredo (AC-015.2).
/// </summary>
public static class UserDataExportEndpoint
{
    /// <summary>[PREMISSA] do TDD: no máximo os 10.000 eventos de auditoria mais recentes.</summary>
    public const int MaxAuditEvents = 10_000;

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetId))
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");

        var isSelf = WriteGuard.RequireSelf(authContext, targetId, allowPlatformAdmin: true, isWrite: false);

        // O titular vê todos os próprios vínculos, não só os tenants do token: as consultas abaixo filtram sempre pelo
        // próprio user_id, como nas rotas /api/v1/auth/ (o PLATFORM_ADMIN já tem esse desvio).
        if (isSelf && authContext is AuthContext mutable)
            mutable.BypassTenantFilter = true;

        var user = await dbContext.UserAccounts.AsNoTracking()
            .Where(u => u.Id == targetId)
            .Select(u => new { u.Id, u.Email, u.Name, u.Status, u.PlatformRole, u.CreatedAt, u.UpdatedAt })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        var memberships = await dbContext.TenantMembers.AsNoTracking()
            .Where(m => m.UserId == targetId)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.TenantId)
            .Select(m => new
            {
                m.TenantId,
                m.Tenant.LegalName,
                m.Status,
                m.IsOwner,
                m.CanViewGroup,
                Roles = m.MemberRoles.Select(r => r.Role.Name).OrderBy(n => n).ToList(),
            })
            .ToListAsync(cancellationToken);

        var rows = await dbContext.AuthAuditLogs.AsNoTracking()
            .Where(a => a.UserId == targetId || a.ActorUserId == targetId)
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .Take(MaxAuditEvents + 1)
            .ToListAsync(cancellationToken);
        var truncated = rows.Count > MaxAuditEvents;

        var auditEvents = rows.Take(MaxAuditEvents).Select(a => new Dictionary<string, object?>
        {
            ["event_id"] = a.Id.ToString("D"),
            ["event_type"] = a.EventType.ToString(),
            ["user_id"] = a.UserId?.ToString("D"),
            ["actor_user_id"] = a.ActorUserId?.ToString("D"),
            ["tenant_id"] = a.TenantId?.ToString("D"),
            ["group_id"] = a.GroupId?.ToString("D"),
            ["ticket_id"] = a.TicketId,
            ["created_at"] = Format(a.CreatedAt),
            ["ip_address"] = a.IpAddress,
            ["metadata"] = AuditMetadataKeys.FilterForRead(a.EventType, a.Metadata),
        }).ToList();

        auditLog.Append(AuditEventType.DATA_EXPORTED, targetId, authContext.UserId, null, null, null,
            new { requested_by = isSelf ? "SELF" : "PLATFORM_ADMIN" });
        await dbContext.SaveChangesAsync(cancellationToken);

        var body = new
        {
            generated_at = Format(timeProvider.GetUtcNow()),
            user = new
            {
                user_id = user.Id.ToString("D"),
                email = user.Email,
                name = user.Name,
                status = user.Status.ToString(),
                platform_role = user.PlatformRole.ToString(),
                created_at = Format(user.CreatedAt),
                updated_at = Format(user.UpdatedAt),
            },
            memberships = memberships.Select(m => new
            {
                tenant_id = m.TenantId.ToString("D"),
                legal_name = m.LegalName,
                member_status = m.Status.ToString(),
                is_owner = m.IsOwner,
                can_view_group = m.CanViewGroup,
                roles = m.Roles,
            }).ToList(),
            audit_events = auditEvents,
            audit_events_truncated = truncated,
        };

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"data-export-{targetId:D}.json\"";
        return Results.Ok(body);
    }

    private static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
