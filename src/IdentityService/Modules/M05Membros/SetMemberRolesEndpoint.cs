using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-28 — definir papéis do membro (REQ-003, TDD §4.4 e §4.3).</summary>
public static class SetMemberRolesEndpoint
{
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "role_ids" };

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

        // Corpo estrito: só role_ids, 1 a 10 UUIDs distintos (lista vazia ou repetida → 400, AC-003.3).
        var root = await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, AllowedKeys);
        var roleIds = MemberLinkValidation.ReadRoleIds(root);

        // C14: act → 403 (AC-003.13); admin no tenant com membro:editar (AC-003.9); tenant fora do alcance → 404 (AC-003.12).
        WriteGuard.RequireTenantAdmin(authContext, tenantId, PermissionCatalog.MembroEditar, isWrite: true);

        // PRS-51: autoriza a escrita no tenant antes de abrir a conexão (o PLATFORM_ADMIN não tem o tenant no token).
        authContext.AuthorizeTenantWrite(tenantId);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await MemberProtection.LockTenantAsync(dbContext, tenantId, cancellationToken);

        var member = await MemberDetail.Visible(dbContext, tenantId, memberId)
            .AsNoTracking()
            .Select(m => new { m.Id, m.UserId, m.Tenant.GroupId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        // Validação na ordem do TDD, sem gravar nada se falhar (AC-003.2).
        // 1. Cada papel existe e é visível no tenant (hoje todos os papéis são globais) → 400.
        var roles = await dbContext.Roles
            .AsNoTracking()
            .Where(r => roleIds.Contains(r.Id))
            .ToListAsync(cancellationToken);
        if (roles.Count != roleIds.Count)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // 2. Escopo de cada papel ativo no tenant → 422 ERR-CTX-006.
        await MemberLinkValidation.EnsureRoleScopesActiveAsync(dbContext, tenantId, roles, cancellationToken);

        // 3. Anti-escalada só para papéis administrativos (§4.8, AC-003.10) → 403.
        WriteGuard.EnsureNoAdminEscalation(authContext,
            roles.Select(r => (r.Scope, (IReadOnlyCollection<string>)r.Permissions)));

        // 4. Último administrador do tenant (§4.6.3, AC-003.11) → 409 ERR-CTX-009.
        var remainsAdmin = roles.Any(r => r.Scope == OperationalScope.TENANT_ADMIN);
        await MemberProtection.EnsureTenantKeepsAdminAsync(dbContext, tenantId, memberId, remainsAdmin, cancellationToken);

        var rolesBefore = await dbContext.MemberRoles
            .AsNoTracking()
            .Where(mr => mr.TenantMemberId == memberId)
            .Select(mr => mr.RoleId)
            .ToListAsync(cancellationToken);

        // Mesma lista que a atual → 200 sem revogar nem auditar (§4.6.4).
        if (!rolesBefore.ToHashSet().SetEquals(roleIds))
        {
            var now = timeProvider.GetUtcNow();

            await dbContext.MemberRoles
                .Where(mr => mr.TenantMemberId == memberId)
                .ExecuteDeleteAsync(cancellationToken);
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

            await dbContext.TenantMembers
                .Where(m => m.Id == memberId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.UpdatedAt, now), cancellationToken);

            // C4: famílias do usuário que tocam o tenant e denylist:user, antes do commit (AC-003.4 a AC-003.6).
            var sessionsRevoked = await accessRevoker.RevokeAsync(
                RevocationOperation.UserInTenants, member.UserId, [tenantId], cancellationToken: cancellationToken);

            auditLog.Append(
                AuditEventType.MEMBER_ROLES_CHANGED,
                userId: member.UserId,
                actorUserId: authContext.UserId,
                tenantId: tenantId,
                groupId: member.GroupId,
                ticketId: null,
                metadata: new
                {
                    roles_before = SortedIds(rolesBefore),
                    roles_after = SortedIds(roleIds),
                    sessions_revoked = sessionsRevoked
                });

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        var detail = await MemberDetail.LoadAsync(dbContext, tenantId, memberId, cancellationToken)
            ?? throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(detail);
    }

    private static string[] SortedIds(IEnumerable<Guid> ids) =>
        ids.Select(id => id.ToString("D")).OrderBy(id => id, StringComparer.Ordinal).ToArray();
}
