using System.Text.Json;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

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
        IDenylist denylist,
        IEventOutbox eventOutbox,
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
        var now = timeProvider.GetUtcNow();

        // Passo 5: busca; inexistente → hash fictício, LOGIN_FAILED, 401.
        var user = await dbContext.UserAccounts
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, cancellationToken);

        // C1 (TDD §4.6.1): conta DELETED responde como inexistente, antes do bloco LOCKED e da senha, sem contador.
        var treatment = user == null
            ? LoginAttemptTreatment.TreatAsNonexistent
            : AccountStatusRule.LoginAttempt(user.Status);

        if (user == null || treatment == LoginAttemptTreatment.TreatAsNonexistent)
        {
            passwordHasher.VerifyPasswordDummy(currentPassword);
            auditLog.Append(AuditEventType.LOGIN_FAILED, user?.Id, null, null, null, null, null);
            await dbContext.SaveChangesAsync(cancellationToken);
            throw InvalidCredentials();
        }

        // Passo 6: LOCKED no prazo → 401; vencido → desbloqueio automático (como no login).
        if (treatment == LoginAttemptTreatment.CheckLock)
        {
            if (user.LockedUntil.HasValue && user.LockedUntil.Value > now)
            {
                passwordHasher.VerifyPasswordDummy(currentPassword);
                auditLog.Append(AuditEventType.LOGIN_FAILED, user.Id, null, null, null, null, null);
                await dbContext.SaveChangesAsync(cancellationToken);
                throw InvalidCredentials();
            }

            user.Status = UserStatus.ACTIVE;
            user.FailedLoginAttempts = 0;
            user.LockedUntil = null;
            user.UpdatedAt = now;
        }

        // Passo 7: senha atual errada → rotina de falha compartilhada com o login.
        var readHash = user.PasswordHash;
        if (!passwordHasher.VerifyPassword(currentPassword, readHash))
        {
            await CredentialFailureHandler.HandleAsync(
                user, now, dbContext, auditLog, denylist, sessionStore, eventOutbox, cancellationToken);
        }

        // Passo 8: senha certa e conta SUSPENDED (sem alterar o banco).
        if (treatment == LoginAttemptTreatment.RejectAsSuspended)
        {
            throw new ApiErrorException("ERR-AUTH-004", "Utilizador suspenso ou revogado globalmente");
        }

        // Passos 9 e 10: sem troca pendente ou senha temporária vencida → 401, sem incrementar o contador
        // (a senha está certa; o EP-16 não pode virar caminho de bloqueio).
        if (!user.MustChangePassword ||
            user.TemporaryPasswordExpiresAt is not { } expiresAt ||
            expiresAt <= now)
        {
            auditLog.Append(AuditEventType.LOGIN_FAILED, user.Id, null, null, null, null, null);
            await dbContext.SaveChangesAsync(cancellationToken);
            throw InvalidCredentials();
        }

        // Passo 11: transação com atualização condicional pelo id e pelo mesmo hash lido.
        var newHash = passwordHasher.HashPassword(newPassword);
        var userId = user.Id;

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var updated = await dbContext.UserAccounts
            .Where(u => u.Id == userId && u.MustChangePassword && u.PasswordHash == readHash)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PasswordHash, newHash)
                .SetProperty(u => u.MustChangePassword, false)
                .SetProperty(u => u.TemporaryPasswordExpiresAt, (DateTimeOffset?)null)
                .SetProperty(u => u.FailedLoginAttempts, 0)
                .SetProperty(u => u.UpdatedAt, now),
                cancellationToken);

        if (updated == 0)
        {
            // Uma reemissão aconteceu no meio do caminho.
            await tx.RollbackAsync(cancellationToken);
            throw InvalidCredentials();
        }

        await sessionStore.RevokeByUserAsync(userId, cancellationToken);
        auditLog.Append(AuditEventType.PASSWORD_CHANGED, userId, null, null, null, null, null);
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";
        return Results.NoContent();
    }

    private static ApiErrorException InvalidCredentials() => new("ERR-AUTH-001", "Credenciais inválidas");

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
            doc = JsonDocument.Parse(jsonText);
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
