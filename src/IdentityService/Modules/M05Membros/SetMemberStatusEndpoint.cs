using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-38 — suspender ou reativar o membro só neste tenant (REQ-010, TDD §4.4 e §4.6.3).</summary>
public static class SetMemberStatusEndpoint
{
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "status", "reason" };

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

        // Corpo: status ACTIVE|SUSPENDED obrigatório; reason opcional de 1 a 500 caracteres (AC-010.7).
        var root = await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, AllowedKeys, requireAll: false);
        var statusText = root.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == System.Text.Json.JsonValueKind.String
            ? statusProp.GetString()
            : null;
        if (statusText is not ("ACTIVE" or "SUSPENDED"))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var newStatus = statusText == "ACTIVE" ? EntityStatus.ACTIVE : EntityStatus.SUSPENDED;

        string? reason = null;
        if (root.TryGetProperty("reason", out var reasonProp))
        {
            reason = reasonProp.ValueKind == System.Text.Json.JsonValueKind.String ? reasonProp.GetString() : null;
            if (reason is null || reason.Length is < 1 or > 500)
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
        }

        // C14: act → 403 (AC-010.11); usuario:suspender (AC-010.10); tenant fora do alcance → 404 (AC-010.8).
        WriteGuard.RequireTenantAdmin(authContext, tenantId, PermissionCatalog.UsuarioSuspender, isWrite: true);
        authContext.AuthorizeTenantWrite(tenantId);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await MemberProtection.LockTenantAsync(dbContext, tenantId, cancellationToken);

        var member = await MemberDetail.Visible(dbContext, tenantId, memberId)
            .AsNoTracking()
            .Select(m => new { m.Id, m.UserId, m.Status, m.Tenant.GroupId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        // Mesmo status → 200 sem revogar nem auditar (§4.6.4).
        if (member.Status != newStatus)
        {
            // Suspender o último administrador ativo → 409 ERR-CTX-009.
            await MemberProtection.EnsureTenantKeepsAdminAsync(
                dbContext, tenantId, memberId, remainsAdmin: newStatus == EntityStatus.ACTIVE, cancellationToken);

            var now = timeProvider.GetUtcNow();
            await dbContext.TenantMembers
                .Where(m => m.Id == memberId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, newStatus).SetProperty(m => m.UpdatedAt, now), cancellationToken);

            // C4 só ao suspender: sessões do usuário nesse tenant (AC-010.3); as dos outros tenants seguem (AC-010.2).
            if (newStatus == EntityStatus.SUSPENDED)
            {
                await accessRevoker.RevokeAsync(
                    RevocationOperation.UserInTenants, member.UserId, [tenantId], cancellationToken: cancellationToken);
            }

            auditLog.Append(
                AuditEventType.MEMBER_STATUS_CHANGED,
                userId: member.UserId,
                actorUserId: authContext.UserId,
                tenantId: tenantId,
                groupId: member.GroupId,
                ticketId: null,
                metadata: new { status = newStatus.ToString(), reason });

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        var detail = await MemberDetail.LoadAsync(dbContext, tenantId, memberId, cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(detail);
    }
}
