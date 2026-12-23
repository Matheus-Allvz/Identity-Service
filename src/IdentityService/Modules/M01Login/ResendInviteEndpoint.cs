using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-54 (AC-005.2): <c>POST /api/v1/users/{user_id}/invite</c> reenvia o convite, só para PLATFORM_ADMIN. Só conta com
/// troca pendente (senão 404); envio desligado → 503. Novo segredo descartado, novo código (substitui o anterior) e novo
/// prazo; <c>INVITE_SENT</c> com <c>{resend: true}</c>; <c>202 {invite_expires_at}</c>. Na conta de um administrador, pede a senha
/// de quem reenvia (ADR-27 §2.4).
/// </summary>
public static class ResendInviteEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/invite";
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "current_password" };

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "invite_resend";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        IUserAccountProvisioner provisioner,
        TimeProvider timeProvider,
        OwnerPassword ownerPassword,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var body = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, requiredKeys: []);
        var attempt = await ownerPassword.VerifyForAsync(targetUserId, body, Place, cancellationToken);

        if (!await dbContext.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == targetUserId, cancellationToken))
        {
            throw NotFound();
        }

        // Envio desligado → 503 antes de mudar qualquer coisa (ADR-22).
        var services = httpContext.RequestServices;
        var mail = services.GetService<ITransactionalMail>();
        if (mail is not { SendingEnabled: true })
        {
            throw new ApiErrorException("ERR-SYS-002", "Dependência indisponível");
        }

        var ttl = services.GetRequiredService<UserCodeTtls>().Invite;
        var inviteExpiresAt = timeProvider.GetUtcNow().Add(ttl);

        // Os dois Argon2 antes da transação: a trava da plataforma, se for pega, não espera por eles.
        var password = provisioner.GenerateTemporaryPassword();
        var code = AccountInvite.NewCode(services);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await ownerPassword.ConfirmForAsync(attempt, targetUserId, cancellationToken);

        // Mesma regra da reemissão (só com troca pendente, nem suspensa nem excluída), com a senha gerada descartada:
        // a conta segue sem senha utilizável (inclusive se antes tinha senha temporária) e a impressão muda.
        var result = await provisioner.ReissueTemporaryPasswordAsync(targetUserId, password, cancellationToken);
        switch (result.Outcome)
        {
            case ReissueOutcome.NotPending:
            case ReissueOutcome.NotFound:
                throw NotFound();
            case ReissueOutcome.Suspended:
                throw new ApiErrorException("ERR-CTX-007", "Permissão insuficiente");
        }

        await dbContext.UserAccounts
            .Where(u => u.Id == targetUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.TemporaryPasswordExpiresAt, inviteExpiresAt), cancellationToken);
        var account = await dbContext.UserAccounts.AsNoTracking()
            .Where(u => u.Id == targetUserId)
            .Select(u => new { u.Email, u.PasswordHash })
            .SingleAsync(cancellationToken);

        // Só a chave permitida resend, sem e-mail nem código.
        auditLog.Append(AuditEventType.INVITE_SENT, targetUserId, authContext.UserId, null, new { resend = true });
        await dbContext.SaveChangesAsync(cancellationToken);

        await AccountInvite.SendAsync(services, mail, code, targetUserId, account.Email, account.PasswordHash, ttl);

        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Accepted(value: new
        {
            invite_expires_at = inviteExpiresAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        });
    }

    private static ApiErrorException NotFound() => new("ERR-CTX-008", "Recurso de domínio não encontrado");
}
