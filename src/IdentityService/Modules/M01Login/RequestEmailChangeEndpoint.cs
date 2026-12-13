using System.Text.Json;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-34 (REQ-007, TDD §4.4): <c>POST /api/v1/users/{user_id}/email-change</c>. Titular ou PLATFORM_ADMIN; <c>act</c> → 403.
/// Guarda o hash do código + o novo e-mail (C7) e enfileira o código para o <b>novo</b> endereço (C6). Resposta 202 sem corpo.
/// </summary>
public static class RequestEmailChangeEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/email-change";

    /// <summary>Limite de pedidos por usuário por janela (TDD §4.4, premissa: 3 por hora).</summary>
    public const int MaxRequestsPerWindow = 3;
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserCodeStore codeStore,
        UserCodes.UserCodes userCodes,
        UserCodeTtls ttls,
        ITransactionalMail mail,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // Corpo estrito {new_email: string} → 400; formato inválido → 422 ERR-VAL-003 (AC-007.7).
        var rawEmail = await ReadNewEmailAsync(httpContext.Request, cancellationToken);
        var newEmail = CredentialFormat.ValidateEmail(rawEmail).ToLowerInvariant();

        // C14: act → 403; nem titular nem PLATFORM_ADMIN → 403.
        WriteGuard.RequireSelf(authContext, targetUserId, allowPlatformAdmin: true, isWrite: true);

        // Envio desligado → 503, sem gravar nada (§4.6.6).
        if (!mail.SendingEnabled)
        {
            throw new ApiErrorException("ERR-SYS-002", "Dependência indisponível");
        }

        var user = await dbContext.UserAccounts
            .AsNoTracking()
            .Where(u => u.Id == targetUserId)
            .Select(u => new { u.Email, u.Status })
            .SingleOrDefaultAsync(cancellationToken);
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

        // Pedido novo substitui o anterior; no Redis só o hash do código + o novo e-mail.
        var code = PasswordResetCode.Generate();
        await codeStore.StoreAsync(UserCodeFamily.EmailChange, targetUserId, userCodes.Protect(code, newEmail), ttls.EmailChange);

        // Para o novo endereço (AC-007.3); fila cheia → 503 antes da auditoria.
        mail.EnqueueCodeOrFail(MailMessageKind.EmailChangeCode, newEmail, PasswordResetCode.Format(code), ttls.EmailChange);

        auditLog.Append(
            AuditEventType.EMAIL_CHANGE_REQUESTED,
            userId: targetUserId,
            actorUserId: authContext.UserId,
            tenantId: null,
            groupId: null,
            ticketId: null,
            metadata: new { new_email = newEmail });
        await dbContext.SaveChangesAsync(cancellationToken);

        return Results.StatusCode(StatusCodes.Status202Accepted);
    }

    private static async Task<string> ReadNewEmailAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync(cancellationToken);

        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var props = root.EnumerateObject().ToList();
                if (props.Count == 1 && props[0].Name == "new_email" && props[0].Value.ValueKind == JsonValueKind.String)
                {
                    return props[0].Value.GetString()!;
                }
            }
        }
        catch (JsonException)
        {
        }

        throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
    }
}
