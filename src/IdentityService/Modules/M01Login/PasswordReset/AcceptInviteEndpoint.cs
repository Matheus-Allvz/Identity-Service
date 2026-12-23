using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// EP-44 (REQ-014): <c>POST /api/v1/auth/invite/accept</c>, anônimo, irmão do EP-25. Corpo estrito
/// <c>{ "email", "code", "new_password" }</c>, mesma ordem de validação, mesma verificação fictícia e mesmo limitador
/// por origem. Código errado, vencido, esgotado, conta inexistente, sem convite ou <c>DELETED</c>: sempre o mesmo
/// <c>401 ERR-AUTH-001</c>. Sucesso: grava a senha só se ainda há troca pendente e a C1 permite o status, limpa
/// <c>must_change_password</c> e o prazo, destrava a conta, apaga o código e grava <c>INVITE_ACCEPTED</c>; <c>204</c>.
/// </summary>
public static class AcceptInviteEndpoint
{
    public const string Path = "/api/v1/auth/invite/accept";

    private static readonly string[] Keys = ["email", "code", "new_password"];

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        PasswordResetSettings settings,
        IPasswordResetLimiter limiter,
        IUserCodeStore store,
        UserCodes.UserCodes codes,
        IdentityDbContext dbContext,
        IPasswordHasher passwordHasher,
        IAuditLog auditLog,
        IAuthContext authContext,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var root = await PasswordResetBody.ReadStrictAsync(httpContext.Request, Keys);
        var email = CredentialFormat.ValidateEmail(root.GetProperty("email").GetString()!).ToLowerInvariant();
        var codeInput = root.GetProperty("code").GetString()!;
        var newPassword = root.GetProperty("new_password").GetString()!;
        CredentialFormat.ValidatePasswordPolicy(newPassword);

        var formatOk = PasswordResetCode.TryNormalize(codeInput, out var code);
        var probe = formatOk ? code : codeInput;
        var logger = loggerFactory.CreateLogger(typeof(AcceptInviteEndpoint));

        try
        {
            if (!await limiter.TryConfirmAsync(authContext.IpAddress))
            {
                throw Invalid();
            }

            var user = await dbContext.UserAccounts.AsNoTracking()
                .Where(u => u.Email == email)
                .Select(u => new { u.Id, u.PasswordHash, u.Status, u.MustChangePassword })
                .FirstOrDefaultAsync(cancellationToken);

            if (user is null)
            {
                codes.VerifyDummy(probe);
                throw Invalid();
            }

            var stored = await store.ReadAsync(UserCodeFamily.Invite, user.Id);
            if (stored is null)
            {
                codes.VerifyDummy(probe);
                throw Invalid();
            }

            var (attempt, number) = await store.RegisterAttemptAsync(UserCodeFamily.Invite, user.Id, settings.MaxAttempts);
            if (attempt != PasswordResetAttempt.Allowed)
            {
                codes.VerifyDummy(probe);
                throw Invalid();
            }

            // O código confere e a senha descartada não mudou desde o convite (a carga é a impressão dela).
            var matches = codes.Matches(stored, probe) && formatOk &&
                          System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                              System.Text.Encoding.ASCII.GetBytes(stored.Payload),
                              System.Text.Encoding.ASCII.GetBytes(PasswordResetCode.Fingerprint(user.PasswordHash)));
            if (!matches)
            {
                if (number >= settings.MaxAttempts)
                {
                    await store.ConsumeAsync(UserCodeFamily.Invite, user.Id, stored);
                }

                throw Invalid();
            }

            if (!user.MustChangePassword ||
                !AccountStatusRule.CanBeReactivated(user.Status, ReactivationPath.PasswordReset))
            {
                throw Invalid();
            }

            if (!await store.ConsumeAsync(UserCodeFamily.Invite, user.Id, stored))
            {
                throw Invalid();
            }

            var newHash = passwordHasher.HashPassword(newPassword);
            var now = timeProvider.GetUtcNow();
            var userId = user.Id;
            var readHash = user.PasswordHash;

            await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            var updated = await dbContext.UserAccounts
                .Where(u => u.Id == userId && u.PasswordHash == readHash && u.MustChangePassword)
                .Where(AccountStatusRule.CanBeReactivatedFilter(ReactivationPath.PasswordReset))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.PasswordHash, newHash)
                    .SetProperty(u => u.MustChangePassword, false)
                    .SetProperty(u => u.TemporaryPasswordExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(u => u.FailedLoginAttempts, 0)
                    .SetProperty(u => u.LoginFailures, (string?)null)
                    .SetProperty(u => u.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(u => u.Status, u => u.Status == UserStatus.LOCKED ? UserStatus.ACTIVE : u.Status)
                    .SetProperty(u => u.UpdatedAt, now),
                    cancellationToken);

            if (updated == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                throw Invalid();
            }

            auditLog.Append(AuditEventType.INVITE_ACCEPTED, userId, userId, null, new { });
            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            logger.LogInformation("Convite aceito para user_id {UserId}, correlation_id {CorrelationId}.", userId, authContext.CorrelationId);

            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers.Pragma = "no-cache";
            return Results.NoContent();
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning("Convite: Redis indisponível no aceite ({Error}), correlation_id {CorrelationId}.",
                ex.GetType().Name, authContext.CorrelationId);
            throw Invalid();
        }
    }

    private static ApiErrorException Invalid() => new("ERR-AUTH-001", "Credenciais inválidas");
}
