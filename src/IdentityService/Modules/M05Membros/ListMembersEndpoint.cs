using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Paging;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-26 — listar membros do tenant (REQ-001, TDD §4.4).</summary>
public static class ListMembersEndpoint
{
    private const int MaxSearchLength = 100;

    public static async Task<IResult> HandleAsync(
        string tenant_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(tenant_id, "D", out var tenantId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var query = httpContext.Request.Query;
        var page = PageRequest.FromQuery(query);
        var statusFilter = ReadStatus(query);
        var search = ReadSearch(query);

        // C14: admin no tenant com membro:listar; tenant fora do alcance → 404 (RT-2).
        WriteGuard.RequireTenantAdmin(authContext, tenantId, PermissionCatalog.MembroListar, isWrite: false);

        if (!await dbContext.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId, cancellationToken))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        // Filtro fixo (AC-001.8): conta excluída não aparece.
        var members = dbContext.TenantMembers
            .AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.User.Status != UserStatus.DELETED);

        if (statusFilter.HasValue)
        {
            members = members.Where(m => m.Status == statusFilter.Value);
        }

        if (search is not null)
        {
            var pattern = SearchTerm.ContainsPattern(search);
            members = members.Where(m =>
                EF.Functions.ILike(m.User.Name, pattern, "\\") ||
                EF.Functions.ILike(m.User.Email, pattern, "\\"));
        }

        var total = await members.LongCountAsync(cancellationToken);

        var rows = await members
            .OrderBy(m => m.User.Name.ToLower())
            .ThenBy(m => m.Id)
            .Skip((int)page.Offset)
            .Take(page.PageSize)
            .Select(m => new
            {
                m.Id,
                m.UserId,
                m.User.Name,
                m.User.Email,
                UserStatus = m.User.Status,
                MemberStatus = m.Status,
                m.IsOwner,
                m.CanViewGroup,
                m.CreatedAt
            })
            .ToListAsync(cancellationToken);

        var memberIds = rows.Select(r => r.Id).ToList();
        var roleRows = memberIds.Count == 0
            ? []
            : await dbContext.MemberRoles
                .AsNoTracking()
                .Where(mr => memberIds.Contains(mr.TenantMemberId))
                .Select(mr => new { mr.TenantMemberId, RoleId = mr.Role.Id, mr.Role.Name, mr.Role.Scope })
                .ToListAsync(cancellationToken);
        var rolesByMember = roleRows
            .GroupBy(r => r.TenantMemberId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.RoleId).ToList());

        var items = rows.Select(r => (object)new
        {
            member_id = r.Id.ToString("D"),
            user_id = r.UserId.ToString("D"),
            name = r.Name,
            email = r.Email,
            user_status = r.UserStatus.ToString(),
            member_status = r.MemberStatus.ToString(),
            is_owner = r.IsOwner,
            can_view_group = r.CanViewGroup,
            roles = (rolesByMember.TryGetValue(r.Id, out var roles) ? roles : [])
                .Select(x => new { role_id = x.RoleId.ToString("D"), name = x.Name, scope = x.Scope.ToString() })
                .ToArray(),
            created_at = r.CreatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        }).ToList();

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(PagedResult<object>.Create(items, page, total));
    }

    private static EntityStatus? ReadStatus(IQueryCollection query)
    {
        if (!query.TryGetValue("status", out var values))
        {
            return null;
        }

        if (values.Count != 1 || values[0] is not ("ACTIVE" or "SUSPENDED"))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return Enum.Parse<EntityStatus>(values[0]!);
    }

    private static string? ReadSearch(IQueryCollection query)
    {
        if (!query.TryGetValue("q", out var values))
        {
            return null;
        }

        var term = values.Count == 1 ? values[0]?.Trim() : null;
        if (string.IsNullOrEmpty(term) || term.Length > MaxSearchLength || term.Contains('\0'))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return term;
    }
}
