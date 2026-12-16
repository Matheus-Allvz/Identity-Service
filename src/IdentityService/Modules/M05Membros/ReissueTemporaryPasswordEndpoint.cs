using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento.Interface;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M05Membros;

/// <summary>EP-17: POST /api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password. Reemite a senha temporária (NEW-08).</summary>
public static class ReissueTemporaryPasswordEndpoint
{
    private static readonly HashSet<string> NoKeys = new(StringComparer.Ordinal);

    public static async Task<IResult> HandleAsync(
        string tenant_id,
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        IUserAccountProvisioner provisioner,
        ITenantIsolation tenantIsolation,
        CancellationToken cancellationToken)
    {
        // Passo 2: UUIDs do path e corpo {}.
        if (!Guid.TryParseExact(tenant_id, "D", out var tenantId) ||
            !Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, NoKeys);

        var groupId = await AuthorizeAsync(tenantId, targetUserId, dbContext, authContext, tenantIsolation, cancellationToken);

        // Passo 6: transação com a IF-02.3.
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

        auditLog.Append(
            AuditEventType.TEMP_PASSWORD_REISSUED,
            targetUserId,
            authContext.UserId,
            tenantId,
            groupId,
            null,
            new { });

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        // EP-17 numa conta convidada troca o modo (TDD EP-43): o código de convite pendente deixa de existir.
        await DiscardInviteCodeAsync(httpContext.RequestServices, targetUserId);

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

    /// <summary>
    /// Passos 3 a 5 do EP-17, também usados pelo EP-43 (reenviar convite): <c>act</c> → 403; PLATFORM_ADMIN ou C15
    /// (<c>usuario:criar</c>); vínculo ativo no tenant e C17. Devolve o grupo do tenant.
    /// </summary>
    internal static async Task<Guid> AuthorizeAsync(
        Guid tenantId,
        Guid targetUserId,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        ITenantIsolation tenantIsolation,
        CancellationToken cancellationToken)
    {
        // Passo 3: autorização. Token com act é negado primeiro; depois PLATFORM_ADMIN ou C15.
        if (authContext.ActorUserId.HasValue)
        {
            throw Forbidden();
        }

        var isPlatformAdmin = authContext.PlatformRole == PlatformRole.PLATFORM_ADMIN;
        var isTenantAdmin = authContext.ViewMode != ViewMode.NONE &&
                            authContext.ActiveScope == OperationalScope.TENANT_ADMIN &&
                            authContext.Permissions.Contains("usuario:criar") &&
                            authContext.AllowedTenants.Contains(tenantId);

        if (!isPlatformAdmin && !isTenantAdmin)
        {
            throw Forbidden();
        }

        // Passos 4 e 5: existência e C17, lidos sob bypass (a RLS esconde tenants fora do token).
        var facts = await tenantIsolation.ExecuteWithBypassAsync(dbContext, async db =>
        {
            var tenant = await db.Tenants.AsNoTracking()
                .Where(t => t.Id == tenantId)
                .Select(t => new { t.Id, t.GroupId })
                .FirstOrDefaultAsync(cancellationToken);

            var activeLink = tenant != null && await db.TenantMembers.AsNoTracking()
                .AnyAsync(m => m.TenantId == tenantId && m.UserId == targetUserId && m.Status == EntityStatus.ACTIVE, cancellationToken);

            var targetRole = await db.UserAccounts.AsNoTracking()
                .Where(u => u.Id == targetUserId)
                .Select(u => (PlatformRole?)u.PlatformRole)
                .FirstOrDefaultAsync(cancellationToken);

            // C17: todos os vínculos do alvo, em qualquer estado, em tenants do mesmo grupo do token.
            var allLinksInCallerGroup = authContext.GroupId.HasValue && !await db.TenantMembers.AsNoTracking()
                .Where(m => m.UserId == targetUserId)
                .AnyAsync(m => !db.Tenants.Any(t => t.Id == m.TenantId && t.GroupId == authContext.GroupId.Value), cancellationToken);

            return new { Tenant = tenant, ActiveLink = activeLink, TargetRole = targetRole, AllLinksInCallerGroup = allLinksInCallerGroup };
        });

        if (facts.Tenant == null || !facts.ActiveLink)
        {
            throw isPlatformAdmin
                ? new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado")
                : Forbidden();
        }

        if (!isPlatformAdmin && (facts.TargetRole != PlatformRole.NONE || !facts.AllLinksInCallerGroup))
        {
            throw Forbidden();
        }

        return facts.Tenant.GroupId;
    }

    /// <summary>Apaga o código de convite pendente, se houver (sem a infraestrutura de códigos registrada, não faz nada).</summary>
    internal static async Task DiscardInviteCodeAsync(IServiceProvider services, Guid userId)
    {
        var store = services.GetService<IUserCodeStore>();
        if (store is null)
            return;
        var stored = await store.ReadAsync(UserCodeFamily.Invite, userId);
        if (stored is not null)
            await store.ConsumeAsync(UserCodeFamily.Invite, userId, stored);
    }

    private static ApiErrorException Forbidden() =>
        new("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
}
