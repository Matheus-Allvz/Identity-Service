using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-37 (REQ-009): <c>POST /api/v1/users/{user_id}/unlock</c>. PLATFORM_ADMIN, ou TENANT_ADMIN com
/// <c>usuario:suspender</c> e alvo com vínculo em tenant do seu alcance. Não revoga sessões. A gravação é da C2.
/// </summary>
public static class UnlockUserEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/unlock";

    public static async Task<IResult> HandleAsync(
        string user_id,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserAccountLifecycleWriter lifecycleWriter,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // AC-009.6: act → 403; sem permissão → 403.
        WriteGuard.DenyImpersonatedWrite(authContext);
        var isPlatformAdmin = WriteGuard.IsPlatformAdmin(authContext);
        if (!isPlatformAdmin
            && (authContext.ActiveScope != OperationalScope.TENANT_ADMIN
                || !authContext.Permissions.Contains(PermissionCatalog.UsuarioSuspender, StringComparer.Ordinal)))
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        // AC-009.7: TENANT_ADMIN só alcança quem tem vínculo em tenant do seu alcance; senão 404.
        if (!isPlatformAdmin)
        {
            var allowed = authContext.AllowedTenants.ToList();
            var inScope = await dbContext.TenantMembers.AsNoTracking()
                .AnyAsync(m => m.UserId == targetUserId && allowed.Contains(m.TenantId), cancellationToken);
            if (!inScope)
            {
                throw NotFound();
            }
        }

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var result = await lifecycleWriter.UnlockAsync(targetUserId, cancellationToken);
        if (!result.Found)
        {
            throw NotFound();
        }

        if (result.Changed)
        {
            auditLog.Append(
                AuditEventType.USER_UNLOCKED,
                userId: targetUserId,
                actorUserId: authContext.UserId,
                tenantId: null,
                groupId: null,
                ticketId: null,
                metadata: new { });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        return Results.Ok(new
        {
            user_id = targetUserId.ToString("D"),
            status = result.Status.ToString(),
            failed_login_attempts = result.FailedLoginAttempts,
            locked_until = result.LockedUntil
        });
    }

    private static ApiErrorException NotFound() => new("ERR-CTX-008", "Recurso de domínio não encontrado");
}
