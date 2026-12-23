using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M05Acessos;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-47 (REQ-015, C11, ADR-25): <c>POST /api/v1/users/{user_id}/anonymize</c>. Só PLATFORM_ADMIN; corpo
/// opcional <c>{ "ticket_id" }</c>, e <c>current_password</c> na conta de um administrador: não tem volta e libera o e-mail dele
/// (ADR-27 §2.4). Roda só quando o admin chama (nenhuma rotina agenda). Uma transação, na ordem do
/// TDD §4.6.8. A gravação da conta é da C2; a revogação, da C4; a limpeza da auditoria, da função de banco.
/// </summary>
public static partial class AnonymizeUserEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/anonymize";

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "ticket_id", "current_password" };

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "user_anonymization";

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
        OwnerPassword ownerPassword,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
            throw Invalid();

        var actorUserId = authContext.UserId!.Value;

        var body = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, requiredKeys: [], optional: true);
        var ticketId = ReadTicket(body);

        if (targetUserId == actorUserId)
            throw ProtectionRules.Refuse("self_target");

        var attempt = await ownerPassword.VerifyForAsync(targetUserId, body, Place, cancellationToken);

        // O hash é de 32 bytes aleatórios, descartados. O Argon2 roda antes da transação: a trava da plataforma não espera por ele.
        var discardedHash = passwordHasher.HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await ownerPassword.ConfirmForAsync(attempt, targetUserId, cancellationToken);

        // Passo 1: trava da plataforma e, dentro da C2, leitura com trava de linha.
        await PlatformAdminProtection.LockPlatformAsync(dbContext, cancellationToken);

        var exists = await dbContext.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == targetUserId, cancellationToken);
        if (!exists)
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        var alreadyAnonymized = await dbContext.UserAccounts.AsNoTracking()
            .AnyAsync(u => u.Id == targetUserId && u.AnonymizedAt != null, cancellationToken);
        httpContext.Response.Headers.CacheControl = "no-store";
        if (alreadyAnonymized)
            return Results.NoContent();

        // Passo 2: último PLATFORM_ADMIN ativo → 409.
        await PlatformAdminProtection.EnsurePlatformKeepsAdminAsync(dbContext, targetUserId, remainsActiveAdmin: false, cancellationToken);

        var requestFound = await dbContext.AuthAuditLogs.AsNoTracking()
            .AnyAsync(a => a.UserId == targetUserId && a.EventType == AuditEventType.ANONYMIZATION_REQUESTED, cancellationToken);

        // Passo 3: conta mascarada.
        var result = await lifecycleWriter.AnonymizeAsync(targetUserId, actorUserId, discardedHash, cancellationToken);
        switch (result.Outcome)
        {
            case AccountAnonymizeOutcome.NotFound:
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
            case AccountAnonymizeOutcome.AlreadyAnonymized:
                return Results.NoContent();
        }

        // Passo 4: IP de origem das famílias e revogação de todas (C4).
        await dbContext.RefreshTokens.Where(r => r.UserId == targetUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.OriginIp, (string?)null), cancellationToken);
        await accessRevoker.RevokeAsync(RevocationOperation.UserEverywhere, targetUserId, cancellationToken: cancellationToken);

        await ProjectAccessEndpoints.RemoveAllAsync(dbContext, auditLog, targetUserId, actorUserId, cancellationToken);

        // Passo 5: função de banco (IP 0.0.0.0 só nas linhas da pessoa, chaves pessoais fora, nenhuma linha apagada).
        await dbContext.Database.ExecuteSqlAsync($"SELECT anonymize_user_audit({targetUserId})", cancellationToken);

        // Passo 6: auditoria sem dado pessoal (nasce depois da função, não é tocada por ela).
        auditLog.Append(
            AuditEventType.USER_ANONYMIZED,
            userId: targetUserId,
            actorUserId: actorUserId,
            projectId: null,
            metadata: new { request_found = requestFound, previously_deleted = result.PreviouslyDeleted, ticket_id = ticketId });

        // Passo 8: códigos do Redis antes do commit; falha → 503 e a transação desfaz.
        await pendingCodes.DeleteAllAsync(targetUserId, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return Results.NoContent();
    }

    private static string? ReadTicket(JsonElement body)
    {
        if (!body.TryGetProperty("ticket_id", out _))
            return null;

        var ticketId = StrictJson.ReadString(body, "ticket_id");
        return TicketPattern().IsMatch(ticketId) ? ticketId : throw Invalid();
    }

    private static ApiErrorException Invalid() => new("ERR-VAL-001", "Pedido inválido ou malformado");
}
