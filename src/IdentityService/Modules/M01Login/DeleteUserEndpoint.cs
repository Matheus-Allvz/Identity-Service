using System.Text.Json;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-30 (REQ-005): <c>DELETE /api/v1/users/{user_id}</c>. Exclusão lógica global, só por PLATFORM_ADMIN sem
/// impersonation. Corpo opcional <c>{ "reason": 1..500 }</c>. A gravação é da C2; a revogação, da C4.
/// </summary>
public static class DeleteUserEndpoint
{
    public const string Path = "/api/v1/users/{user_id}";

    private const int MaxReasonLength = 500;

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserAccountLifecycleWriter lifecycleWriter,
        IUserPendingCodes pendingCodes,
        IAccessRevoker accessRevoker,
        IAuditLog auditLog,
        IEventOutbox eventOutbox,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // C14: act → 403 (AC-005.3); só PLATFORM_ADMIN → senão 403 (AC-005.2).
        WriteGuard.RequirePlatformAdmin(authContext, isWrite: true);
        var actorUserId = authContext.UserId!.Value;

        var reason = await ReadReasonAsync(httpContext.Request, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Serializa as mutações que podem tirar um PLATFORM_ADMIN (TDD §4.6.3) e as exclusões repetidas da mesma conta.
        await PlatformAdminProtection.LockPlatformAsync(dbContext, cancellationToken);

        // AC-005.15: excluir a si mesmo.
        if (targetUserId == actorUserId)
        {
            throw new ApiErrorException("ERR-CTX-009", "Operação recusada por regra de proteção da conta ou do tenant");
        }

        // AC-005.17: último PLATFORM_ADMIN ativo. Conta inexistente ou já excluída não conta e passa direto.
        await PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(dbContext, targetUserId, remainsActiveAdmin: false, cancellationToken);

        var result = await lifecycleWriter.DeleteAsync(targetUserId, actorUserId, cancellationToken);
        switch (result.Outcome)
        {
            case AccountDeleteOutcome.NotFound:
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
            case AccountDeleteOutcome.AlreadyDeleted:
                // AC-005.18: idempotente, sem auditoria nem evento.
                return Results.NoContent();
        }

        // Antes do commit e antes da denylist: se o Redis falhar, nada fica gravado (503 ERR-SYS-002).
        await pendingCodes.DeleteAllAsync(targetUserId, cancellationToken);

        // C4 (AC-005.5, AC-005.6): todas as famílias de refresh e denylist:user.
        await accessRevoker.RevokeAsync(RevocationOperation.UserEverywhere, targetUserId, cancellationToken: cancellationToken);

        // AC-005.9; previous_status é o real, inclusive LOCKED. As linhas anteriores da conta ficam (AC-005.19).
        auditLog.Append(
            AuditEventType.USER_DELETED,
            userId: targetUserId,
            actorUserId: actorUserId,
            tenantId: null,
            groupId: null,
            ticketId: null,
            metadata: new
            {
                reason,
                previous_status = result.PreviousStatus!.Value.ToString()
            });

        // C12 (EV-07, AC-005.8): na mesma transação; com o interruptor desligado nada é gravado.
        eventOutbox.EnqueueUserUpdated(targetUserId, "DELETED", "DELETED");

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return Results.NoContent();
    }

    /// <summary>Corpo opcional: vazio, <c>{}</c> ou <c>{ "reason": "..." }</c> (1 a 500 depois do trim). Outro formato → <c>400</c>.</summary>
    private static async Task<string?> ReadReasonAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync(cancellationToken);
        request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonText);
        }
        catch (JsonException)
        {
            throw Invalid();
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw Invalid();
            }

            string? reason = null;
            var seen = false;
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name != "reason" || seen || prop.Value.ValueKind != JsonValueKind.String)
                {
                    throw Invalid();
                }

                seen = true;
                reason = prop.Value.GetString()!.Trim();
                if (reason.Length is < 1 or > MaxReasonLength || reason.Contains('\0'))
                {
                    throw Invalid();
                }
            }

            return reason;
        }
    }

    private static ApiErrorException Invalid() => new("ERR-VAL-001", "Pedido inválido ou malformado");
}
