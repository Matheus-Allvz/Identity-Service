using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-32 — editar vínculo do membro: <c>is_owner</c> e <c>can_view_group</c> (REQ-006, TDD §4.4 e §4.6.3).</summary>
public static class UpdateMemberEndpoint
{
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "is_owner", "can_view_group" };

    public static async Task<IResult> HandleAsync(
        string tenant_id,
        string member_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAccessRevoker accessRevoker,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(tenant_id, "D", out var tenantId) ||
            !Guid.TryParseExact(member_id, "D", out var memberId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // Corpo estrito: ao menos uma de is_owner/can_view_group, booleanas; outra chave ou tipo errado → 400 (AC-006.4).
        var root = await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, AllowedKeys, requireAll: false);
        bool? newOwner = root.TryGetProperty("is_owner", out _) ? MemberLinkValidation.ReadBoolean(root, "is_owner") : null;
        bool? newView = root.TryGetProperty("can_view_group", out _) ? MemberLinkValidation.ReadBoolean(root, "can_view_group") : null;

        // C14: act → 403 (AC-006.9); admin no tenant com membro:editar (AC-006.7); tenant fora do alcance → 404 (AC-006.8).
        WriteGuard.RequireTenantAdmin(authContext, tenantId, PermissionCatalog.MembroEditar, isWrite: true);
        authContext.AuthorizeTenantWrite(tenantId);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await MemberProtection.LockTenantAsync(dbContext, tenantId, cancellationToken);

        var member = await MemberDetail.Visible(dbContext, tenantId, memberId)
            .AsNoTracking()
            .Select(m => new { m.Id, m.UserId, m.IsOwner, m.CanViewGroup, m.Tenant.GroupId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        var ownerAfter = newOwner ?? member.IsOwner;
        var viewAfter = newView ?? member.CanViewGroup;

        // Mesmos valores → 200 sem revogar nem auditar (§4.6.4).
        if (ownerAfter != member.IsOwner || viewAfter != member.CanViewGroup)
        {
            // Tirar o último dono → 409 ERR-CTX-009 (AC-006.5).
            await MemberProtection.EnsureTenantKeepsOwnerAsync(dbContext, tenantId, memberId, ownerAfter, cancellationToken);

            var now = timeProvider.GetUtcNow();
            await dbContext.TenantMembers
                .Where(m => m.Id == memberId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.IsOwner, ownerAfter)
                    .SetProperty(m => m.CanViewGroup, viewAfter)
                    .SetProperty(m => m.UpdatedAt, now), cancellationToken);

            // C4: famílias do usuário que tocam o tenant e denylist:user, antes do commit (AC-006.3).
            await accessRevoker.RevokeAsync(
                RevocationOperation.UserInTenants, member.UserId, [tenantId], cancellationToken: cancellationToken);

            auditLog.Append(
                AuditEventType.MEMBER_UPDATED,
                userId: member.UserId,
                actorUserId: authContext.UserId,
                tenantId: tenantId,
                groupId: member.GroupId,
                ticketId: null,
                metadata: new
                {
                    before = new { is_owner = member.IsOwner, can_view_group = member.CanViewGroup },
                    after = new { is_owner = ownerAfter, can_view_group = viewAfter }
                });

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        var detail = await MemberDetail.LoadAsync(dbContext, tenantId, memberId, cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(detail);
    }
}
