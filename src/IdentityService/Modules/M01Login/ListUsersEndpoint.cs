using System.Globalization;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Paging;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-54 (AC-005.2): <c>GET /api/v1/users</c>, só para PLATFORM_ADMIN. Contas em ordem de nome, com todos os acessos, mesmo
/// a projeto suspenso. Conta excluída ou anonimizada não aparece (C1, linha 6). <c>last_login_at</c> sai da auditoria.
/// Com <c>?deleted=true</c>, só as excluídas que ainda dá para restaurar, e só o que serve para achar cada uma.
/// </summary>
public static class ListUsersEndpoint
{
    private const int MaxSearchLength = 320;

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext, IdentityDbContext dbContext, CancellationToken cancellationToken)
    {
        var page = PageRequest.FromQuery(httpContext.Request.Query);
        var deleted = ReadDeleted(httpContext.Request.Query);
        var users = dbContext.UserAccounts.AsNoTracking()
            .Where(deleted ? AccountStatusRule.CanBeRestoredFilter() : AccountStatusRule.AppearsInListingFilter());
        if (ReadSearch(httpContext.Request.Query) is { } search)
        {
            var pattern = SearchTerm.ContainsPattern(search);
            users = users.Where(u => EF.Functions.ILike(u.Name, pattern, "\\") || EF.Functions.ILike(u.Email, pattern, "\\"));
        }

        httpContext.Response.Headers.CacheControl = "no-store";
        var total = await users.LongCountAsync(cancellationToken);
        users = users.OrderBy(u => u.Name).ThenBy(u => u.Id)
            .Skip((int)Math.Min(page.Offset, int.MaxValue)).Take(page.PageSize);
        if (deleted)
        {
            var gone = await users.Select(u => new { u.Id, u.Email, u.Name, u.PlatformRole, u.DeletedAt }).ToListAsync(cancellationToken);
            return Results.Ok(PagedResult<object>.Create(gone.Select(u => (object)new
            {
                id = u.Id.ToString("D"),
                email = u.Email,
                name = u.Name,
                platform_role = u.PlatformRole.ToString(),
                deleted_at = Timestamp(u.DeletedAt)
            }).ToList(), page, total));
        }

        var rows = await users
            .Select(u => new
            {
                u.Id,
                u.Email,
                u.Name,
                u.PlatformRole,
                u.Status,
                u.MustChangePassword,
                MfaEnabled = u.MfaEnabledAt != null,
                LastLoginAt = dbContext.AuthAuditLogs
                    .Where(a => a.UserId == u.Id && a.EventType == AuditEventType.LOGIN_SUCCESS)
                    .Max(a => (DateTimeOffset?)a.CreatedAt),
                Projects = dbContext.ProjectAccesses.Where(a => a.UserId == u.Id)
                    .Join(dbContext.Projects, a => a.ProjectId, p => p.Id, (a, p) => new { p.Slug, p.Name, p.SortOrder, a.Role })
                    .OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ThenBy(p => p.Slug)
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(u => (object)new
        {
            id = u.Id.ToString("D"),
            email = u.Email,
            name = u.Name,
            platform_role = u.PlatformRole.ToString(),
            status = u.Status.ToString(),
            pending_password_change = u.MustChangePassword,
            mfa_enabled = u.MfaEnabled,
            last_login_at = Timestamp(u.LastLoginAt),
            projects = u.Projects.Select(p => new { slug = p.Slug, role = p.Role.ToString() })
        }).ToList();

        return Results.Ok(PagedResult<object>.Create(items, page, total));
    }

    private static string? Timestamp(DateTimeOffset? at) =>
        at?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static bool ReadDeleted(IQueryCollection query) =>
        query.TryGetValue("deleted", out var values) && values.ToString() switch
        {
            "true" => true,
            "false" => false,
            _ => throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado")
        };

    private static string? ReadSearch(IQueryCollection query)
    {
        if (!query.TryGetValue("q", out var values))
            return null;
        var term = values.Count == 1 ? values[0]?.Trim() : null;
        if (string.IsNullOrEmpty(term) || term.Length > MaxSearchLength || term.Contains('\0'))
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        return term;
    }
}
