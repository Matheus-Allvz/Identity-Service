using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M10EstadoUsuario;

public static class UserStatusEndpoint
{
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "status",
        "reason",
        "current_password"
    };

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "user_reactivation";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserAccountStatusWriter userAccountStatusWriter,
        IAccessRevoker accessRevoker,
        MfaTokenStore tokens,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        OwnerPassword ownerPassword,
        CancellationToken cancellationToken)
    {
        // Layer 3 (b): Validate path parameter user_id
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var body = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, requiredKeys: ["status", "reason"]);
        var (statusStr, trimmedReason) = ReadRequest(body);

        var targetStatus = Enum.Parse<UserStatus>(statusStr);

        // Ninguém suspende nem reativa a si mesmo. Reativar zera a contagem de senhas erradas, que a própria conta não zera (ADR-27 §2.5).
        if (targetUserId == authContext.UserId)
        {
            throw ProtectionRules.Refuse("self_target");
        }

        // Reativar um administrador pede a senha de quem reativa; suspender, não: cortar acesso tem de ser rápido (ADR-27 §2.4).
        var attempt = targetStatus == UserStatus.ACTIVE
            ? await ownerPassword.VerifyForAsync(targetUserId, body, Place, cancellationToken)
            : await ownerPassword.VerifyIfAsync(false, body, Place, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await ownerPassword.ConfirmForAsync(attempt, targetUserId, cancellationToken);
        var now = timeProvider.GetUtcNow();

        if (targetStatus == UserStatus.SUSPENDED)
        {
            // AC-005.5: duas suspensões simultâneas entram em fila, e a segunda já vê a primeira.
            await PlatformAdminProtection.LockPlatformAsync(dbContext, cancellationToken);
            await PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(dbContext, targetUserId, remainsActiveAdmin: false, cancellationToken);
        }

        var previousStatus = await userAccountStatusWriter.SetAdministrativeStatusAsync(
            targetUserId,
            targetStatus,
            cancellationToken);

        if (previousStatus == null)
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        if (targetStatus == UserStatus.SUSPENDED)
        {
            // C4: todas as famílias de refresh (IF-01.4) e denylist:user (IF-04.2), antes do commit
            await accessRevoker.RevokeAsync(
                RevocationOperation.UserEverywhere, targetUserId, cancellationToken: cancellationToken);
        }
        else
        {
            // Reativar destrava a conta, como o EP-37.
            await tokens.ForgetWrongCodesAsync(targetUserId);
        }

        // Audit log USER_STATUS_CHANGED (IF-03.1)
        auditLog.Append(
            AuditEventType.USER_STATUS_CHANGED,
            userId: targetUserId,
            actorUserId: authContext.UserId,
            projectId: null,
            metadata: new
            {
                status = targetStatus.ToString(),
                reason = trimmedReason
            });

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            user_id = targetUserId.ToString("D"),
            status = targetStatus.ToString(),
            updated_at = now.ToString("yyyy-MM-ddTHH:mm:ssZ")
        });
    }

    private static (string Status, string Reason) ReadRequest(JsonElement body)
    {
        var statusStr = StrictJson.ReadString(body, "status");
        if (statusStr is not ("ACTIVE" or "SUSPENDED"))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var trimmedReason = StrictJson.ReadString(body, "reason").Trim();
        if (trimmedReason.Length is < 5 or > 255)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return (statusStr, trimmedReason);
    }
}
