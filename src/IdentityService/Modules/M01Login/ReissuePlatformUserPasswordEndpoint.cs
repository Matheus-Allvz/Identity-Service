using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento.Interface;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-21 (NEW-10): POST /api/v1/platform/users/{user_id}/temporary-password. Reemite a senha temporária de uma conta da
/// equipe da plataforma (sem tenant e com platform_role diferente de NONE), só para PLATFORM_ADMIN sem impersonation.
/// Mesmo comportamento do EP-17 (compare-and-set da IF-02.3). Nenhum evento.
/// </summary>
public static class ReissuePlatformUserPasswordEndpoint
{
    private static readonly HashSet<string> NoKeys = new(StringComparer.Ordinal);

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        IUserAccountProvisioner provisioner,
        ITenantIsolation tenantIsolation,
        CancellationToken cancellationToken)
    {
        // UUID do path e corpo {} estrito.
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, NoKeys);

        // Autorização: token com act é negado primeiro; depois só PLATFORM_ADMIN.
        if (authContext.ActorUserId.HasValue || authContext.PlatformRole != PlatformRole.PLATFORM_ADMIN)
        {
            throw Forbidden();
        }

        // Alvo: conta da plataforma (platform_role diferente de NONE) e sem nenhum vínculo a tenant (em qualquer estado).
        // O vínculo é lido sob bypass: a RLS esconderia tenants fora do token.
        var isPlatformAccount = await tenantIsolation.ExecuteWithBypassAsync(dbContext, async db =>
        {
            var role = await db.UserAccounts.AsNoTracking()
                .Where(u => u.Id == targetUserId)
                .Select(u => (PlatformRole?)u.PlatformRole)
                .FirstOrDefaultAsync(cancellationToken);

            if (role is null || role == PlatformRole.NONE)
            {
                return false;
            }

            return !await db.TenantMembers.AsNoTracking().AnyAsync(m => m.UserId == targetUserId, cancellationToken);
        });

        if (!isPlatformAccount)
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var result = await provisioner.ReissueTemporaryPasswordAsync(targetUserId, cancellationToken);
        switch (result.Outcome)
        {
            case ReissueOutcome.NotPending:
            case ReissueOutcome.Suspended:
                throw Forbidden();
            case ReissueOutcome.NotFound:
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        // Auditoria sem a senha; tenant e grupo nulos (a conta não tem tenant).
        auditLog.Append(AuditEventType.TEMP_PASSWORD_REISSUED, targetUserId, authContext.UserId, null, null, null, new { });

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        return Results.Ok(new
        {
            user_id = targetUserId.ToString("D"),
            must_change_password = true,
            temporary_password = result.TemporaryPassword,
            temporary_password_expires_at = result.TemporaryPasswordExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        });
    }

    private static ApiErrorException Forbidden() =>
        new("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
}
