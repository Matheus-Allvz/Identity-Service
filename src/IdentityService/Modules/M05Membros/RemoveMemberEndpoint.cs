using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-29 — remover vínculo do membro (REQ-004, TDD §4.4 e §4.6.3).</summary>
public static class RemoveMemberEndpoint
{
    public static async Task<IResult> HandleAsync(
        string tenant_id,
        string member_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAccessRevoker accessRevoker,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(tenant_id, "D", out var tenantId) ||
            !Guid.TryParseExact(member_id, "D", out var memberId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // C14: act → 403 (AC-004.10); admin no tenant com membro:remover (AC-004.8); tenant fora do alcance → 404.
        WriteGuard.RequireTenantAdmin(authContext, tenantId, PermissionCatalog.MembroRemover, isWrite: true);

        // PRS-51: autoriza a escrita no tenant antes de abrir a conexão.
        authContext.AuthorizeTenantWrite(tenantId);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await MemberProtection.LockTenantAsync(dbContext, tenantId, cancellationToken);

        // Vínculo de outro tenant, inexistente ou de conta excluída → 404 (AC-004.7); segunda chamada também.
        var member = await MemberDetail.Visible(dbContext, tenantId, memberId)
            .AsNoTracking()
            .Select(m => new { m.Id, m.UserId, m.IsOwner, m.Tenant.GroupId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        // Último administrador do tenant → 409 ERR-CTX-009 (AC-004.5).
        await MemberProtection.EnsureTenantKeepsAdminAsync(dbContext, tenantId, memberId, remainsAdmin: false, cancellationToken);

        var rolesBefore = await dbContext.MemberRoles
            .AsNoTracking()
            .Where(mr => mr.TenantMemberId == memberId)
            .Select(mr => mr.RoleId)
            .ToListAsync(cancellationToken);

        // C4: famílias do usuário que tocam o tenant e denylist:user, antes do commit (AC-004.3).
        var sessionsRevoked = await accessRevoker.RevokeAsync(
            RevocationOperation.UserInTenants, member.UserId, [tenantId], cancellationToken: cancellationToken);

        // Só o vínculo e os papéis deste tenant; a conta e os outros vínculos ficam (AC-004.1, AC-004.2).
        await dbContext.MemberRoles.Where(mr => mr.TenantMemberId == memberId).ExecuteDeleteAsync(cancellationToken);
        await dbContext.TenantMembers.Where(m => m.Id == memberId).ExecuteDeleteAsync(cancellationToken);

        auditLog.Append(
            AuditEventType.MEMBER_REMOVED,
            userId: member.UserId,
            actorUserId: authContext.UserId,
            tenantId: tenantId,
            groupId: member.GroupId,
            ticketId: null,
            metadata: new
            {
                roles_before = rolesBefore.Select(id => id.ToString("D")).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                is_owner = member.IsOwner,
                sessions_revoked = sessionsRevoked
            });

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.NoContent();
    }
}
