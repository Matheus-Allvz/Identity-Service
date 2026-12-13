using System.Data;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

public static class AddMemberEndpoint
{
    public static async Task<IResult> HandleAsync(
        string tenant_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // Layer 3 (b): Validate path parameter tenant_id
        if (!Guid.TryParseExact(tenant_id, "D", out var tenantId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var (userId, isOwner, canViewGroup, roleIds) =
            await MemberLinkValidation.ReadAndValidateRequestAsync(httpContext.Request);

        // Layer 4: Authorization (RN-71)
        var isPlatformAdmin = authContext.PlatformRole == PlatformRole.PLATFORM_ADMIN;
        var isTenantAdmin = authContext.ActiveScope == OperationalScope.TENANT_ADMIN &&
                            authContext.Permissions.Contains("membro:vincular") &&
                            authContext.AllowedTenants.Contains(tenantId);

        if (!isPlatformAdmin && !isTenantAdmin)
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        // PRS-51: AuthorizeTenantWrite before opening transaction connection
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State == ConnectionState.Open)
        {
            await dbContext.Database.CloseConnectionAsync();
        }

        authContext.AuthorizeTenantWrite(tenantId);

        // Layer 5: Existence (RN-72)
        var tenant = await dbContext.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, cancellationToken);

        if (tenant == null)
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        var user = await dbContext.UserAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        // C1: conta DELETED é tratada como inexistente (REQ-005, RT-6); não ganha vínculo.
        if (user == null || !AccountStatusRule.AppearsInListing(user.Status))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        var roles = await MemberLinkValidation.LoadRolesAsync(dbContext, roleIds, cancellationToken);

        // Layer 6: Business rules
        // RN-73: Uniqueness of (tenant_id, user_id)
        await MemberLinkValidation.EnsureNotAlreadyMemberAsync(dbContext, tenantId, userId, cancellationToken);

        // RN-74: Active scopes in tenant matching each role's scope
        await MemberLinkValidation.EnsureRoleScopesActiveAsync(dbContext, tenantId, roles, cancellationToken);

        var now = timeProvider.GetUtcNow();
        var memberId = Guid.CreateVersion7(now);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var member = new TenantMember
        {
            Id = memberId,
            TenantId = tenantId,
            UserId = userId,
            IsOwner = isOwner,
            CanViewGroup = canViewGroup,
            Status = EntityStatus.ACTIVE,
            CreatedAt = now,
            UpdatedAt = now
        };
        dbContext.TenantMembers.Add(member);

        foreach (var roleId in roleIds)
        {
            dbContext.MemberRoles.Add(new MemberRole
            {
                Id = Guid.CreateVersion7(now),
                TenantId = tenantId,
                TenantMemberId = memberId,
                RoleId = roleId,
                CreatedAt = now
            });
        }

        // Audit log (AUD.M05)
        auditLog.Append(
            AuditEventType.MEMBER_ADDED,
            userId,
            authContext.UserId,
            tenantId,
            tenant.GroupId,
            null,
            new { });

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        var sortedRoles = roles
            .Select(r => r.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        var responsePayload = new
        {
            member_id = memberId.ToString("D"),
            tenant_id = tenantId.ToString("D"),
            user_id = userId.ToString("D"),
            is_owner = isOwner,
            can_view_group = canViewGroup,
            status = "ACTIVE",
            roles = sortedRoles,
            created_at = now.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };

        return Results.Created($"/api/v1/tenants/{tenantId:D}/members/{memberId:D}", responsePayload);
    }
}
