using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento.Interface;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M05Membros;

/// <summary>
/// EP-43 (REQ-014, AC-014.5, AC-014.7): <c>POST /api/v1/tenants/{tenant_id}/users/{user_id}/invite</c> reenvia o convite.
/// Autorização do EP-17; só conta com troca pendente (senão 404); envio desligado → 503. Novo segredo descartado, novo
/// código (substitui o anterior) e novo prazo; <c>INVITE_SENT</c> com <c>{resend: true}</c>; <c>202 {invite_expires_at}</c>.
/// </summary>
public static class ResendInviteEndpoint
{
    public const string Path = "/api/v1/tenants/{tenant_id}/users/{user_id}/invite";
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
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(tenant_id, "D", out var tenantId) ||
            !Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, NoKeys);

        // C14: act → 403 antes de tudo; depois a autorização do EP-17.
        WriteGuard.DenyImpersonatedWrite(authContext);
        var groupId = await ReissueTemporaryPasswordEndpoint.AuthorizeAsync(
            tenantId, targetUserId, dbContext, authContext, tenantIsolation, cancellationToken);

        // AC-014.6 / ADR-22: envio desligado → 503 antes de mudar qualquer coisa.
        var services = httpContext.RequestServices;
        var transactionalMail = services.GetService<ITransactionalMail>();
        if (transactionalMail is not { SendingEnabled: true })
            throw new ApiErrorException("ERR-SYS-002", "Dependência indisponível");

        var now = timeProvider.GetUtcNow();
        var ttl = services.GetRequiredService<UserCodeTtls>().Invite;
        var inviteExpiresAt = now.Add(ttl);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Mesma regra da reemissão (só com troca pendente, nem suspensa nem excluída), com a senha gerada descartada:
        // a conta segue sem senha utilizável (inclusive se antes tinha senha temporária) e a impressão muda.
        var result = await provisioner.ReissueTemporaryPasswordAsync(targetUserId, cancellationToken);
        switch (result.Outcome)
        {
            case ReissueOutcome.NotPending:
            case ReissueOutcome.NotFound:
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
            case ReissueOutcome.Suspended:
                throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        await dbContext.UserAccounts
            .Where(u => u.Id == targetUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.TemporaryPasswordExpiresAt, inviteExpiresAt), cancellationToken);
        var account = await dbContext.UserAccounts.AsNoTracking()
            .Where(u => u.Id == targetUserId)
            .Select(u => new { u.Email, u.PasswordHash })
            .SingleAsync(cancellationToken);

        // AC-014.7: só a chave permitida resend, sem e-mail nem código.
        auditLog.Append(AuditEventType.INVITE_SENT, targetUserId, authContext.UserId, tenantId, groupId, null, new { resend = true });
        await dbContext.SaveChangesAsync(cancellationToken);

        // Como no EP-15 com INVITE (TDD §4.6.6): código e e-mail por último, ainda na transação; fila cheia → 503 e nada muda.
        var code = PasswordResetCode.Generate();
        var codes = services.GetRequiredService<UserCodes>();
        await services.GetRequiredService<IUserCodeStore>().StoreAsync(
            UserCodeFamily.Invite, targetUserId, codes.Protect(code, PasswordResetCode.Fingerprint(account.PasswordHash)), ttl);
        transactionalMail.EnqueueCodeOrFail(MailMessageKind.InviteCode, account.Email, PasswordResetCode.Format(code), ttl);

        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Accepted(value: new
        {
            invite_expires_at = inviteExpiresAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        });
    }
}
