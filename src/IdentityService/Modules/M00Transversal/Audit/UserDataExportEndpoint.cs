using System.Globalization;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M00Transversal.Audit;

/// <summary>
/// EP-45 — exportar os dados do titular (REQ-015, LGPD acesso/portabilidade, TDD §4.4). Titular ou PLATFORM_ADMIN;
/// só dados do próprio titular, nunca hash, token, código ou segredo (AC-015.2). O IP é de quem fez o pedido: sai só quando
/// foi o titular, ou ninguém identificado. Os acessos saem sem dizer quem os deu.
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

        var isSelf = await WriteGuard.RequireSelfAsync(httpContext, targetId, allowPlatformAdmin: true);

        var user = await dbContext.UserAccounts.AsNoTracking()
            .Where(u => u.Id == targetId)
            .Select(u => new { u.Id, u.Email, u.Name, u.Status, u.PlatformRole, MfaEnabled = u.MfaEnabledAt != null, u.CreatedAt, u.UpdatedAt })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        var projectAccess = await dbContext.ProjectAccesses.AsNoTracking()
            .Where(a => a.UserId == targetId)
            .Join(dbContext.Projects, a => a.ProjectId, p => p.Id, (a, p) => new { p.Slug, p.Name, a.Role, a.CreatedAt })
            .OrderBy(a => a.Slug)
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
            ["project_id"] = a.ProjectId?.ToString("D"),
            ["created_at"] = Format(a.CreatedAt),
            ["ip_address"] = a.ActorUserId is null || a.ActorUserId == targetId ? a.IpAddress : null,
            ["metadata"] = AuditMetadataKeys.FilterForRead(a.EventType, a.Metadata),
        }).ToList();

        auditLog.Append(AuditEventType.DATA_EXPORTED, targetId, authContext.UserId, null,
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
                mfa_enabled = user.MfaEnabled,
                created_at = Format(user.CreatedAt),
                updated_at = Format(user.UpdatedAt),
            },
            project_access = projectAccess.Select(a => new { slug = a.Slug, name = a.Name, role = a.Role.ToString(), created_at = Format(a.CreatedAt) }),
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
