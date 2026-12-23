using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-37 (REQ-009): <c>POST /api/v1/users/{user_id}/unlock</c>. Só PLATFORM_ADMIN, para outra pessoa. Não revoga sessões. Zera também os códigos
/// errados do segundo fator. A gravação é da C2. Na conta de um administrador, pede a senha de quem destrava (ADR-27 §2.4).
/// </summary>
public static class UnlockUserEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/unlock";
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "current_password" };

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "user_unlock";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserAccountLifecycleWriter lifecycleWriter,
        MfaTokenStore tokens,
        IAuditLog auditLog,
        OwnerPassword ownerPassword,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // Quem tem só a sessão zeraria a própria contagem para seguir tentando a senha (ADR-27 §2.5).
        if (targetUserId == authContext.UserId)
        {
            throw ProtectionRules.Refuse("self_target");
        }

        var body = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, requiredKeys: [], optional: true);
        var attempt = await ownerPassword.VerifyForAsync(targetUserId, body, Place, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await ownerPassword.ConfirmForAsync(attempt, targetUserId, cancellationToken);

        var result = await lifecycleWriter.UnlockAsync(targetUserId, cancellationToken);
        if (!result.Found)
        {
            throw NotFound();
        }

        if (await tokens.ForgetWrongCodesAsync(targetUserId) || result.Changed)
        {
            auditLog.Append(
                AuditEventType.USER_UNLOCKED,
                userId: targetUserId,
                actorUserId: authContext.UserId,
                projectId: null,
                metadata: new { });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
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
