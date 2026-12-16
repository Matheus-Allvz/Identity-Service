using System.Globalization;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Paging;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M00Transversal.Audit;

/// <summary>EP-39 — auditoria do usuário (REQ-011, TDD §4.4, C10).</summary>
public static class UserAuditEventsEndpoint
{
    private const int MaxWindowDays = 366;

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetId))
            throw Invalid();

        var query = httpContext.Request.Query;
        var page = PageRequest.FromQuery(query);
        var types = ReadTypes(query);
        var (from, to) = ReadWindow(query);

        // C14 (leitura; aceita act): PLATFORM_ADMIN, ou TENANT_ADMIN com auditoria:ler → senão 403.
        var isPlatformAdmin = WriteGuard.IsPlatformAdmin(authContext);
        if (!isPlatformAdmin &&
            (authContext.ActiveScope != OperationalScope.TENANT_ADMIN ||
             !authContext.Permissions.Contains(PermissionCatalog.AuditoriaLer, StringComparer.Ordinal)))
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        var allowed = authContext.AllowedTenants.ToList();
        var exists = isPlatformAdmin
            ? await dbContext.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == targetId, cancellationToken)
            : await dbContext.TenantMembers.AsNoTracking().AnyAsync(m => m.UserId == targetId && allowed.Contains(m.TenantId), cancellationToken);
        if (!exists)
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        var events = dbContext.AuthAuditLogs.AsNoTracking()
            .Where(a => a.UserId == targetId || a.ActorUserId == targetId);
        if (!isPlatformAdmin)
            events = events.Where(a => a.TenantId != null && allowed.Contains(a.TenantId.Value));
        if (types is not null)
            events = events.Where(a => types.Contains(a.EventType));
        if (from.HasValue)
            events = events.Where(a => a.CreatedAt >= from.Value);
        if (to.HasValue)
            events = events.Where(a => a.CreatedAt <= to.Value);

        var total = await events.LongCountAsync(cancellationToken);
        var rows = await events
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .Skip((int)page.Offset).Take(page.PageSize)
            .ToListAsync(cancellationToken);

        var items = rows.Select(a =>
        {
            var item = new Dictionary<string, object?>
            {
                ["event_id"] = a.Id.ToString("D"),
                ["event_type"] = a.EventType.ToString(),
                ["user_id"] = a.UserId?.ToString("D"),
                ["actor_user_id"] = a.ActorUserId?.ToString("D"),
                ["tenant_id"] = a.TenantId?.ToString("D"),
                ["group_id"] = a.GroupId?.ToString("D"),
                ["ticket_id"] = a.TicketId,
                ["created_at"] = a.CreatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            };
            if (isPlatformAdmin)
                item["ip_address"] = a.IpAddress;
            item["metadata"] = AuditMetadataKeys.FilterForRead(a.EventType, a.Metadata);
            return (object)item;
        }).ToList();

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(PagedResult<object>.Create(items, page, total));
    }

    private static List<AuditEventType>? ReadTypes(IQueryCollection query)
    {
        if (!query.TryGetValue("event_type", out var values))
            return null;
        if (values.Count != 1)
            throw Invalid();
        var result = new List<AuditEventType>();
        foreach (var part in values[0]!.Split(','))
        {
            if (!Enum.GetNames<AuditEventType>().Contains(part, StringComparer.Ordinal))
                throw Invalid();
            result.Add(Enum.Parse<AuditEventType>(part));
        }
        return result;
    }

    private static (DateTimeOffset? From, DateTimeOffset? To) ReadWindow(IQueryCollection query)
    {
        var from = ReadDate(query, "from");
        var to = ReadDate(query, "to");
        if (from.HasValue && to.HasValue && (from > to || to.Value - from.Value > TimeSpan.FromDays(MaxWindowDays)))
            throw Invalid();
        return (from, to);
    }

    private static DateTimeOffset? ReadDate(IQueryCollection query, string name)
    {
        if (!query.TryGetValue(name, out var values))
            return null;
        if (values.Count != 1 || !DateTimeOffset.TryParse(values[0], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
            throw Invalid();
        return value;
    }

    private static ApiErrorException Invalid() => new("ERR-VAL-001", "Pedido inválido ou malformado");
}
