using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-31 (REQ-005, ADR-26): <c>POST /api/v1/users/{user_id}/restore</c>. Só PLATFORM_ADMIN. Sem corpo
/// (ou <c>{}</c>), salvo na conta de um administrador, que pede a senha de quem restaura (ADR-27 §2.4). A conta volta ao status de antes da exclusão; a gravação é da C2. Não revoga nem cria sessão.
/// </summary>
public static class RestoreUserEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/restore";
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "current_password" };

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "user_restore";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserAccountLifecycleWriter lifecycleWriter,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        OwnerPassword ownerPassword,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var body = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, requiredKeys: [], optional: true);
        var attempt = await ownerPassword.VerifyForAsync(targetUserId, body, Place, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await ownerPassword.ConfirmForAsync(attempt, targetUserId, cancellationToken);

        // Mesma trava da exclusão: serializa exclusão e restauração da mesma conta (sem auditoria dobrada).
        await PlatformAdminProtection.LockPlatformAsync(dbContext, cancellationToken);

        var result = await lifecycleWriter.RestoreAsync(targetUserId, cancellationToken);
        httpContext.Response.Headers.CacheControl = "no-store";
        switch (result.Outcome)
        {
            case AccountRestoreOutcome.NotFound:
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
            case AccountRestoreOutcome.Anonymized:
                throw ProtectionRules.Refuse("anonymized_account");
            case AccountRestoreOutcome.NotDeleted:
                // Idempotente: estado atual, sem auditoria.
                return Results.Ok(Response(result.User!, restoredAt: null));
        }

        var user = result.User!;
        var restoredStatus = user.Status.ToString();

        // AC-005.14: só a chave permitida restored_status (sem dado pessoal).
        auditLog.Append(
            AuditEventType.USER_RESTORED,
            userId: targetUserId,
            actorUserId: authContext.UserId,
            projectId: null,
            metadata: new { restored_status = restoredStatus });

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return Results.Ok(Response(user, restoredAt: user.UpdatedAt));
    }

    private static object Response(UserAccount user, DateTimeOffset? restoredAt) => new
    {
        user_id = user.Id.ToString("D"),
        email = user.Email,
        name = user.Name,
        status = user.Status.ToString(),
        platform_role = user.PlatformRole.ToString(),
        restored_at = restoredAt?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
    };
}
