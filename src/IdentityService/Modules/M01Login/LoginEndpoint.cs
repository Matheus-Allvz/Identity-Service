using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

public static class LoginEndpoint
{
    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IPasswordHasher passwordHasher,
        LoginSession loginSession,
        IAuditLog auditLog,
        IAuthContext authContext,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // 1. Read body and validate JSON
        var body = await ReadAndValidateJsonAsync(httpContext.Request);
        var (email, password) = ValidateFormat(body);

        var normalizedEmail = email.ToLowerInvariant();

        var attempt = await CredentialCheck.VerifyPasswordAsync(
            normalizedEmail, password, authContext.IpAddress, dbContext, passwordHasher, auditLog, timeProvider, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await CredentialCheck.ConfirmAsync(attempt, dbContext, auditLog, timeProvider, cancellationToken);
        var now = timeProvider.GetUtcNow();

        // NEW-08 (RN-NEW08.9): conta com troca de senha pendente não recebe sessão nem token.
        if (user.MustChangePassword)
        {
            if (user.TemporaryPasswordExpiresAt is not { } expiresAt || expiresAt <= now)
            {
                // Senha temporária vencida: a senha está certa, então o contador não é incrementado.
                throw await CredentialCheck.RejectAsync(user.Id, dbContext, auditLog, cancellationToken, reason: CredentialCheck.TemporaryExpiredReason);
            }

            // Senha temporária válida: a senha provou-se certa (contagem zerada como ao entrar), mas não há sessão.
            LoginThrottle.Forget(user, authContext.IpAddress, now);
            user.LockedUntil = null;
            user.UpdatedAt = now;
            auditLog.Append(AuditEventType.LOGIN_FAILED, user.Id, null, null, new { reason = CredentialCheck.TemporaryReason });
            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            throw new ApiErrorException("ERR-AUTH-011", "Troca de palavra-passe obrigatória");
        }

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        // ADR-27 §2.6: quem tem segundo fator, e o administrador, que é obrigado a ter, ainda não entrou. O contador de
        // falhas continua como está e não há LOGIN_SUCCESS: senão a senha certa daria novas tentativas de código. A senha certa
        // fica na auditoria já aqui, porque não há como saber se a pessoa vai desistir.
        if (user.MfaEnabledAt != null || user.PlatformRole == PlatformRole.PLATFORM_ADMIN)
        {
            var token = await httpContext.RequestServices.GetRequiredService<MfaTokenStore>().IssueAsync(user);
            auditLog.Append(AuditEventType.LOGIN_MFA_REQUIRED, user.Id, null, null, null);
            await dbContext.SaveChangesAsync(cancellationToken); // com a trava vencida que a senha certa desfez
            await tx.CommitAsync(cancellationToken);
            return Results.Ok(new { mfa_required = true, mfa_token = token, enroll = user.MfaEnabledAt == null });
        }

        return await loginSession.OpenAsync(user, auditMetadata: null, recoveryCodes: null, cancellationToken);
    }

    private static async Task<JsonElement> ReadAndValidateJsonAsync(HttpRequest request)
    {
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync();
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

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (!keys.Add(prop.Name))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Name is not ("email" or "password"))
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

        if (!keys.Contains("email") || !keys.Contains("password"))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return root;
    }

    private static (string Email, string Password) ValidateFormat(JsonElement root)
    {
        var rawEmail = root.GetProperty("email").GetString()!;
        var rawPassword = root.GetProperty("password").GetString()!;

        var trimmedEmail = CredentialFormat.ValidateEmail(rawEmail);
        CredentialFormat.ValidatePasswordPolicy(rawPassword);

        return (trimmedEmail, rawPassword);
    }
}
