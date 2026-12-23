using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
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
        "reason"
    };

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
        CancellationToken cancellationToken)
    {
        // Layer 3 (b): Validate path parameter user_id
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var (statusStr, trimmedReason) = await ReadAndValidateRequestAsync(httpContext.Request, cancellationToken);

        var targetStatus = Enum.Parse<UserStatus>(statusStr);

        // As duas mudanças zeram a contagem de senhas erradas, e a própria conta não a zera (ADR-27 §2.5), como no destravamento.
        if (targetUserId == authContext.UserId)
        {
            throw ProtectionRules.Refuse("self_target");
        }

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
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

    private static async Task<(string Status, string Reason)> ReadAndValidateRequestAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync(cancellationToken);
        request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        JsonDocument doc;
        try
        {
            doc = StrictJson.Parse(jsonText);
        }
        catch (JsonException)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (!seenKeys.Add(prop.Name))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (!AllowedKeys.Contains(prop.Name))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.ValueKind == JsonValueKind.Null)
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.ValueKind != JsonValueKind.String)
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.GetString()!.Contains('\0'))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
        }

        if (seenKeys.Count != 2)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var statusStr = root.GetProperty("status").GetString();
        if (statusStr is not ("ACTIVE" or "SUSPENDED"))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var reasonStr = root.GetProperty("reason").GetString()!;
        var trimmedReason = reasonStr.Trim();
        if (trimmedReason.Length is < 5 or > 255)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return (statusStr, trimmedReason);
    }
}
