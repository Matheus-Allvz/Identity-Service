using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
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
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-47 (REQ-015, C11, ADR-25): <c>POST /api/v1/users/{user_id}/anonymize</c>. Só PLATFORM_ADMIN sem <c>act</c>; corpo
/// opcional <c>{ "ticket_id" }</c>. Roda só quando o admin chama (nenhuma rotina agenda). Uma transação, na ordem do
/// TDD §4.6.8. A gravação da conta é da C2; a revogação, da C4; a limpeza da auditoria, da função de banco.
/// </summary>
public static partial class AnonymizeUserEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/anonymize";

    [GeneratedRegex(@"^[A-Z]{2,10}-[0-9]{1,10}\z")]
    private static partial Regex TicketPattern();

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserAccountLifecycleWriter lifecycleWriter,
        IUserPendingCodes pendingCodes,
        IAccessRevoker accessRevoker,
        IPasswordHasher passwordHasher,
        IAuditLog auditLog,
        IEventOutbox eventOutbox,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
            throw Invalid();

        // C14: act → 403 (AC-015.13); só PLATFORM_ADMIN → senão 403 (AC-015.11).
        WriteGuard.RequirePlatformAdmin(authContext, isWrite: true);
        var actorUserId = authContext.UserId!.Value;

        var ticketId = await ReadTicketAsync(httpContext.Request, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Passo 1: trava da plataforma e, dentro da C2, leitura com trava de linha.
        await PlatformAdminProtection.LockPlatformAsync(dbContext, cancellationToken);

        if (targetUserId == actorUserId)
            throw new ApiErrorException("ERR-CTX-009", "Operação recusada por regra de proteção da conta ou do tenant");

        var exists = await dbContext.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == targetUserId, cancellationToken);
        if (!exists)
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        var alreadyAnonymized = await dbContext.UserAccounts.AsNoTracking()
            .AnyAsync(u => u.Id == targetUserId && u.AnonymizedAt != null, cancellationToken);
        if (alreadyAnonymized)
            return Results.NoContent();

        // Passo 2: último PLATFORM_ADMIN ativo → 409.
        await PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(dbContext, targetUserId, remainsActiveAdmin: false, cancellationToken);

        var requestFound = await dbContext.AuthAuditLogs.AsNoTracking()
            .AnyAsync(a => a.UserId == targetUserId && a.EventType == AuditEventType.ANONYMIZATION_REQUESTED, cancellationToken);

        // Passo 3: conta mascarada; o hash é de 32 bytes aleatórios, descartados.
        var discardedHash = passwordHasher.HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var result = await lifecycleWriter.AnonymizeAsync(targetUserId, actorUserId, discardedHash, cancellationToken);
        switch (result.Outcome)
        {
            case AccountAnonymizeOutcome.NotFound:
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
            case AccountAnonymizeOutcome.AlreadyAnonymized:
                return Results.NoContent();
        }

        // Passo 4: IP de origem das famílias e revogação em todos os tenants (C4).
        await dbContext.RefreshTokens.Where(r => r.UserId == targetUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.OriginIp, (string?)null), cancellationToken);
        await accessRevoker.RevokeAsync(RevocationOperation.UserEverywhere, targetUserId, cancellationToken: cancellationToken);

        // Passo 5: função de banco (IP 0.0.0.0 só nas linhas da pessoa, chaves pessoais fora, nenhuma linha apagada).
        await dbContext.Database.ExecuteSqlAsync($"SELECT anonymize_user_audit({targetUserId})", cancellationToken);

        // Passo 6: auditoria sem dado pessoal (nasce depois da função, não é tocada por ela).
        auditLog.Append(
            AuditEventType.USER_ANONYMIZED,
            userId: targetUserId,
            actorUserId: actorUserId,
            tenantId: null,
            groupId: null,
            ticketId: ticketId,
            metadata: new { request_found = requestFound, previously_deleted = result.PreviouslyDeleted });

        // Passo 7: EV-07 (só com o interruptor ligado).
        eventOutbox.EnqueueUserUpdated(targetUserId, "ANONYMIZED", "ANONYMIZED");

        // Passo 8: códigos do Redis antes do commit; falha → 503 e a transação desfaz.
        await pendingCodes.DeleteAllAsync(targetUserId, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return Results.NoContent();
    }

    /// <summary>Corpo opcional: vazio, <c>{}</c> ou <c>{ "ticket_id": "AAA-123" }</c>; outro formato → 400.</summary>
    private static async Task<string?> ReadTicketAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var text = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var props = doc.RootElement.EnumerateObject().ToList();
                if (props.Count == 0)
                    return null;
                if (props.Count == 1 && props[0].Name == "ticket_id" && props[0].Value.ValueKind == JsonValueKind.String &&
                    TicketPattern().IsMatch(props[0].Value.GetString()!))
                    return props[0].Value.GetString();
            }
        }
        catch (JsonException)
        {
        }

        throw Invalid();
    }

    private static ApiErrorException Invalid() => new("ERR-VAL-001", "Pedido inválido ou malformado");
}
