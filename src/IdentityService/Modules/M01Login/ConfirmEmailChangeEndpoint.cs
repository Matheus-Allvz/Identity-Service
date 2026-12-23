using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-35 (REQ-007, TDD §4.4): <c>POST /api/v1/users/{user_id}/email-change/confirm</c>. Só o titular.
/// Com o código certo troca o e-mail, revoga todas as sessões (C4), audita e avisa o endereço antigo.
/// </summary>
public static class ConfirmEmailChangeEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/email-change/confirm";

    /// <summary>Tentativas por código, como o reset (TDD §4.4).</summary>
    public const int MaxAttempts = 5;

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IUserCodeStore codeStore,
        UserCodes.UserCodes userCodes,
        IAccessRevoker accessRevoker,
        IUserPendingCodes pendingCodes,
        ITransactionalMail mail,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var codeInput = await ReadCodeAsync(httpContext.Request, cancellationToken);

        // C14: só o titular (o código prova a posse do novo endereço).
        await WriteGuard.RequireSelfAsync(httpContext, targetUserId, allowPlatformAdmin: false);

        var status = await dbContext.UserAccounts.AsNoTracking()
            .Where(u => u.Id == targetUserId)
            .Select(u => (UserStatus?)u.Status)
            .SingleOrDefaultAsync(cancellationToken);
        if (status is null || !AccountStatusRule.AppearsInListing(status.Value))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        // Errado, vencido, esgotado ou inexistente → a mesma resposta, e o e-mail fica igual (AC-007.5).
        var formatOk = PasswordResetCode.TryNormalize(codeInput, out var code);
        var probe = formatOk ? code : codeInput;

        var stored = await codeStore.ReadAsync(UserCodeFamily.EmailChange, targetUserId);
        if (stored is null)
        {
            userCodes.VerifyDummy(probe);
            throw InvalidCode();
        }

        var (attempt, number) = await codeStore.RegisterAttemptAsync(UserCodeFamily.EmailChange, targetUserId, MaxAttempts);
        if (attempt != PasswordResetAttempt.Allowed)
        {
            userCodes.VerifyDummy(probe);
            throw InvalidCode();
        }

        if (!(userCodes.Matches(stored, probe) && formatOk))
        {
            if (number >= MaxAttempts)
            {
                // A última tentativa errou: o código não serve mais.
                await codeStore.ConsumeAsync(UserCodeFamily.EmailChange, targetUserId, stored);
            }

            throw InvalidCode();
        }

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var user = await dbContext.UserAccounts
            .FromSql($"SELECT * FROM user_account WHERE id = {targetUserId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null || !AccountStatusRule.AppearsInListing(user.Status))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        // A senha mudou desde o pedido: ele não vale mais.
        if (stored.Payload.Split('|', 2) is not [var fingerprint, var newEmail] || fingerprint != PasswordResetCode.Fingerprint(user.PasswordHash))
        {
            throw InvalidCode();
        }

        // Conferência de novo: alguém pode ter pegado o e-mail desde o pedido (a corrida final fica com o índice único).
        if (await dbContext.UserAccounts.AnyAsync(u => u.Email == newEmail, cancellationToken))
        {
            throw Conflict();
        }

        // Uso único, com a conta já travada: outra requisição pode ter consumido o código, ou uma revogação, apagado o pedido.
        if (!await codeStore.ConsumeAsync(UserCodeFamily.EmailChange, targetUserId, stored))
        {
            throw InvalidCode();
        }

        var oldEmail = user.Email;
        var now = timeProvider.GetUtcNow();
        user.Email = newEmail;
        user.UpdatedAt = now;

        auditLog.Append(
            AuditEventType.USER_UPDATED,
            userId: targetUserId,
            actorUserId: authContext.UserId,
            projectId: null,
            metadata: new { field = "email", old_email = oldEmail, new_email = newEmail });

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw Conflict();
        }

        // C4 em todas as sessões (AC-007.8), depois da gravação do e-mail e antes do commit: Redis fora → 503 e desfaz.
        await accessRevoker.RevokeAsync(RevocationOperation.UserEverywhere, targetUserId, cancellationToken: cancellationToken);

        // O código de redefinição de senha pendente foi para o endereço antigo.
        await pendingCodes.DeletePasswordResetAsync(targetUserId);

        await tx.CommitAsync(cancellationToken);

        // AC-007.9: aviso ao endereço antigo, melhor esforço (nunca derruba a troca).
        mail.TryEnqueueEmailChangedNotice(oldEmail, now);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            user_id = user.Id.ToString("D"),
            email = user.Email,
            updated_at = user.UpdatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        });
    }

    private static ApiErrorException InvalidCode() => new("ERR-VAL-001", "Código inválido ou expirado");

    private static ApiErrorException Conflict() => new("ERR-CTX-005", "Conflito de unicidade de registo");

    /// <summary>Corpo estrito <c>{"code": string}</c>; outra forma → 400.</summary>
    private static async Task<string> ReadCodeAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync(cancellationToken);

        try
        {
            using var doc = StrictJson.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var props = root.EnumerateObject().ToList();
                if (props.Count == 1 && props[0].Name == "code" && props[0].Value.ValueKind == JsonValueKind.String)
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
