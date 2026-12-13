using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-27 — detalhar membro do tenant (REQ-002, TDD §4.4).</summary>
public static class GetMemberEndpoint
{
    public static async Task<IResult> HandleAsync(
        string tenant_id,
        string member_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(tenant_id, "D", out var tenantId) ||
            !Guid.TryParseExact(member_id, "D", out var memberId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // C14, igual ao EP-26: admin no tenant com membro:listar; tenant fora do alcance → 404.
        WriteGuard.RequireTenantAdmin(authContext, tenantId, PermissionCatalog.MembroListar, isWrite: false);

        var detail = await MemberDetail.LoadAsync(dbContext, tenantId, memberId, cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(detail);
    }
}

/// <summary>Corpo do detalhe do membro (EP-27), reaproveitado como resposta das rotas de edição.</summary>
public static class MemberDetail
{
    /// <summary>
    /// Devolve o detalhe, ou <c>null</c> quando o vínculo não existe nesse tenant, é de outro tenant
    /// ou o usuário está <c>DELETED</c> (AC-002.2 a AC-002.4). Não expõe hash nem segredo (AC-002.5).
    /// </summary>
    public static async Task<object?> LoadAsync(
        IdentityDbContext dbContext, Guid tenantId, Guid memberId, CancellationToken cancellationToken)
    {
        var row = await Visible(dbContext, tenantId, memberId)
            .AsNoTracking()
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
                m.CreatedAt,
                m.UpdatedAt,
                m.User.MustChangePassword,
                m.User.LockedUntil
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        var roles = await dbContext.MemberRoles
            .AsNoTracking()
            .Where(mr => mr.TenantMemberId == row.Id)
            .Select(mr => new { RoleId = mr.Role.Id, mr.Role.Name, mr.Role.Scope })
            .ToListAsync(cancellationToken);

        return new
        {
            member_id = row.Id.ToString("D"),
            user_id = row.UserId.ToString("D"),
            name = row.Name,
            email = row.Email,
            user_status = row.UserStatus.ToString(),
            member_status = row.MemberStatus.ToString(),
            is_owner = row.IsOwner,
            can_view_group = row.CanViewGroup,
            roles = roles
                .OrderBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.RoleId)
                .Select(r => new { role_id = r.RoleId.ToString("D"), name = r.Name, scope = r.Scope.ToString() })
                .ToArray(),
            created_at = Format(row.CreatedAt),
            must_change_password = row.MustChangePassword,
            locked_until = row.LockedUntil.HasValue ? Format(row.LockedUntil.Value) : null,
            updated_at = Format(row.UpdatedAt)
        };
    }

    /// <summary>
    /// Vínculo visível nas rotas de membro: existe em <paramref name="tenantId"/> e o usuário não está <c>DELETED</c>
    /// (AC-002.2 a AC-002.4, AC-003.12). Usado também pelas rotas de edição (EP-28).
    /// </summary>
    public static IQueryable<M11Esquema.Persistence.Entities.TenantMember> Visible(
        IdentityDbContext dbContext, Guid tenantId, Guid memberId) =>
        dbContext.TenantMembers.Where(m => m.Id == memberId && m.TenantId == tenantId && m.User.Status != UserStatus.DELETED);

    private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
}
