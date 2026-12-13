using System.Text.Json;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-31 (REQ-005, ADR-26): <c>POST /api/v1/users/{user_id}/restore</c>. Só PLATFORM_ADMIN sem impersonation, corpo
/// vazio (ou <c>{}</c>). A conta volta ao status de antes da exclusão; a gravação é da C2. Não revoga nem cria sessão.
/// </summary>
public static class RestoreUserEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/restore";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserAccountLifecycleWriter lifecycleWriter,
        IEventOutbox eventOutbox,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // C14: act → 403; só PLATFORM_ADMIN → senão 403 (AC-005.13).
        WriteGuard.RequirePlatformAdmin(authContext, isWrite: true);

        await EnsureEmptyBodyAsync(httpContext.Request, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Mesma trava da exclusão: serializa exclusão e restauração da mesma conta (sem auditoria dobrada).
        await PlatformAdminProtection.LockPlatformAsync(dbContext, cancellationToken);

        var result = await lifecycleWriter.RestoreAsync(targetUserId, cancellationToken);
        switch (result.Outcome)
        {
            case AccountRestoreOutcome.NotFound:
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
            case AccountRestoreOutcome.Anonymized:
                throw new ApiErrorException("ERR-CTX-009", "Operação recusada por regra de proteção da conta ou do tenant");
            case AccountRestoreOutcome.NotDeleted:
                // Idempotente: estado atual, sem auditoria nem evento.
                return Results.Ok(Response(result.User!, restoredAt: null));
        }

        var user = result.User!;
        var restoredStatus = user.Status.ToString();

        // AC-005.14: só a chave permitida restored_status (sem dado pessoal).
        auditLog.Append(
            AuditEventType.USER_RESTORED,
            userId: targetUserId,
            actorUserId: authContext.UserId,
            tenantId: null,
            groupId: null,
            ticketId: null,
            metadata: new { restored_status = restoredStatus });

        // C12 (EV-07): status = o restaurado, não DELETED; com o interruptor desligado nada é gravado.
        eventOutbox.EnqueueUserUpdated(targetUserId, restoredStatus, "RESTORED");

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

    /// <summary>Corpo vazio ou <c>{}</c>; qualquer outra coisa → <c>400 ERR-VAL-001</c>.</summary>
    private static async Task EnsureEmptyBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.EnumerateObject().Any())
            {
                return;
            }
        }
        catch (JsonException)
        {
        }

        throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
    }
}
