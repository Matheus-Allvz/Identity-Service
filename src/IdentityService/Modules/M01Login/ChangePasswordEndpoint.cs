using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M01Login;

/// <summary>EP-16: POST /api/v1/auth/change-password. Anônimo (ignora Authorization): troca a senha temporária (NEW-08).</summary>
public static class ChangePasswordEndpoint
{
    private static readonly string[] Keys = ["email", "current_password", "new_password"];

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IPasswordHasher passwordHasher,
        ISessionStore sessionStore,
        IAuditLog auditLog,
        IAuthContext authContext,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // Passos 3 e 4: JSON, chaves e formato (nada de banco antes disto).
        var root = await ReadStrictBodyAsync(httpContext.Request);
        var email = CredentialFormat.ValidateEmail(root.GetProperty("email").GetString()!);
        var currentPassword = root.GetProperty("current_password").GetString()!;
        var newPassword = root.GetProperty("new_password").GetString()!;
        CredentialFormat.ValidatePasswordPolicy(currentPassword);
        CredentialFormat.ValidatePasswordPolicy(newPassword);
        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            throw new ApiErrorException("ERR-VAL-003", "Formato de e-mail ou política de palavra-passe violada");
        }

        var normalizedEmail = email.ToLowerInvariant();

        // Passos 5 a 8: conta, trava e senha atual, com a mesma rotina do login. Os dois Argon2 rodam antes da transação;
        // o da senha nova, só quando a troca tem chance de valer.
        var attempt = await CredentialCheck.VerifyPasswordAsync(
            normalizedEmail, currentPassword, authContext.IpAddress, dbContext, passwordHasher, auditLog, timeProvider, cancellationToken);
        var newHash = attempt.PasswordMatched && HasPendingChange(attempt.Account, timeProvider.GetUtcNow())
            ? passwordHasher.HashPassword(newPassword)
            : null;

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await CredentialCheck.ConfirmAsync(attempt, dbContext, auditLog, timeProvider, cancellationToken);
        var now = timeProvider.GetUtcNow();

        // Passos 9 e 10: sem troca pendente ou senha temporária vencida → 401, sem incrementar o contador
        // (a senha está certa; o EP-16 não pode virar caminho de bloqueio).
        if (newHash == null || !HasPendingChange(user, now))
        {
            throw await CredentialCheck.RejectAsync(user.Id, dbContext, auditLog, cancellationToken,
                reason: user.MustChangePassword ? CredentialCheck.TemporaryExpiredReason : null);
        }

        // Passo 11: a conta está travada e o hash é o mesmo que foi conferido.
        user.PasswordHash = newHash;
        user.MustChangePassword = false;
        user.TemporaryPasswordExpiresAt = null;
        LoginThrottle.Forget(user, authContext.IpAddress, now);
        user.UpdatedAt = now;

        await sessionStore.RevokeByUserAsync(user.Id, cancellationToken);
        auditLog.Append(AuditEventType.PASSWORD_CHANGED, user.Id, null, null, null);
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";
        return Results.NoContent();
    }

    private static bool HasPendingChange(UserAccount account, DateTimeOffset now) =>
        account.MustChangePassword && account.TemporaryPasswordExpiresAt > now;

    private static async Task<JsonElement> ReadStrictBodyAsync(HttpRequest request)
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

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (!seen.Add(prop.Name) ||
                !Keys.Contains(prop.Name) ||
                prop.Value.ValueKind != JsonValueKind.String ||
                prop.Value.GetString()!.Contains('\0'))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
        }

        if (seen.Count != Keys.Length)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return root;
    }
}
