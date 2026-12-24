using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-34 (REQ-007, TDD §4.4): <c>POST /api/v1/users/{user_id}/email-change</c>. Titular ou PLATFORM_ADMIN.
/// O titular manda a senha atual, conferida antes de qualquer resposta sobre o novo e-mail; o administrador também, se a conta é
/// de outro administrador, e na conta comum, não. Guarda o hash do código + o novo e-mail (C7) e enfileira o código para o <b>novo</b> endereço (C6).
/// Resposta 202 sem corpo.
/// </summary>
public static class RequestEmailChangeEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/email-change";

    /// <summary>Limite de pedidos por usuário por janela (TDD §4.4, premissa: 3 por hora).</summary>
    public const int MaxRequestsPerWindow = 3;
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "new_email", "current_password" };

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "email_change";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        OwnerPassword ownerPassword,
        IUserCodeStore codeStore,
        IPasswordHasher passwordHasher,
        UserCodeTtls ttls,
        ITransactionalMail mail,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // C14: nem titular nem PLATFORM_ADMIN → 403.
        await WriteGuard.RequireSelfAsync(httpContext, targetUserId, allowPlatformAdmin: true);

        // Corpo estrito → 400; formato inválido → 422 ERR-VAL-003 (AC-007.7).
        var body = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, requiredKeys: ["new_email"]);
        var newEmail = CredentialFormat.ValidateNewEmail(StrictJson.ReadString(body, "new_email")).ToLowerInvariant();

        // Envio desligado → 503, sem gravar nada (§4.6.6).
        if (!mail.SendingEnabled)
        {
            throw new ApiErrorException("ERR-SYS-002", "Dependência indisponível");
        }

        var attempt = await ownerPassword.VerifyForAsync(targetUserId, body, Place, cancellationToken);
        var code = PasswordResetCode.Generate();
        var codeHash = passwordHasher.HashPassword(code); // Argon2: antes da transação, que pode pegar a trava da plataforma

        // Com a conta travada até o fim: quem revoga as sessões apaga o pedido sob a mesma trava, e este não nasce no meio.
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await ownerPassword.ConfirmForAsync(attempt, targetUserId, cancellationToken);
        var user = await dbContext.LockUserAccountAsync(targetUserId, cancellationToken);
        if (user is null || !AccountStatusRule.AppearsInListing(user.Status))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        if (string.Equals(user.Email, newEmail, StringComparison.Ordinal))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // Conta no limite ANTES do 409, para que testar e-mails alheios também esbarre no 429 (TDD §6, enumeração).
        if (await codeStore.RegisterRequestAsync(UserCodeFamily.EmailChange, targetUserId, Window) > MaxRequestsPerWindow)
        {
            throw new ApiErrorException("ERR-REQ-005", "Limite de pedidos excedido");
        }

        // Qualquer conta, inclusive DELETED não anonimizada (a anonimizada já não tem o e-mail) → 409 genérico (AC-007.6).
        if (await dbContext.UserAccounts.AnyAsync(u => u.Email == newEmail, cancellationToken))
        {
            throw new ApiErrorException("ERR-CTX-005", "Conflito de unicidade de registo");
        }

        // Pedido novo substitui o anterior; no Redis só o hash do código, a impressão da senha de agora e o novo e-mail.
        await codeStore.StoreAsync(UserCodeFamily.EmailChange, targetUserId, StoredUserCode.Create(codeHash, $"{PasswordResetCode.Fingerprint(user.PasswordHash)}|{newEmail}"), ttls.EmailChange);

        // Para o novo endereço (AC-007.3); fila cheia → 503 antes da auditoria.
        mail.EnqueueCodeOrFail(MailMessageKind.EmailChangeCode, newEmail, PasswordResetCode.Format(code), ttls.EmailChange);

        auditLog.Append(
            AuditEventType.EMAIL_CHANGE_REQUESTED,
            userId: targetUserId,
            actorUserId: authContext.UserId,
            projectId: null,
            metadata: new { new_email = newEmail });
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return Results.StatusCode(StatusCodes.Status202Accepted);
    }
}
