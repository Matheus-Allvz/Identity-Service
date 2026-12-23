using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// NEW-13, EP-25: <c>POST /api/v1/auth/password-reset/confirm</c>, anônimo (ignora <c>Authorization</c>). Corpo estrito
/// <c>{ "email", "code", "new_password" }</c>. Segue a ordem do ADR-18 §2.6. Código errado, vencido, usado, esgotado,
/// conta inexistente ou inelegível, interruptor desligado, limite estourado ou Redis fora: sempre o mesmo
/// <c>401 ERR-AUTH-001</c>. Código rejeitado com conta conhecida grava <c>LOGIN_FAILED</c> com <c>{"origin":"reset"}</c>,
/// sem motivo e sem somar ao bloqueio do login; sem conta, nenhuma linha. A conclusão grava <c>PASSWORD_CHANGED</c> com
/// <c>{"origin":"reset"}</c>, revoga as sessões e bloqueia o usuário na denylist antes do commit.
/// </summary>
public static class ConfirmPasswordResetEndpoint
{
    public const string Path = "/api/v1/auth/password-reset/confirm";

    private static readonly string[] Keys = ["email", "code", "new_password"];
    private static readonly object ResetOrigin = new { origin = "reset" };

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        PasswordResetSettings settings,
        IPasswordResetLimiter limiter,
        IPasswordResetCodeStore store,
        PasswordResetCodes codes,
        IdentityDbContext dbContext,
        IPasswordHasher passwordHasher,
        ISessionStore sessionStore,
        IAuditLog auditLog,
        IDenylist denylist,
        IPasswordChangedNotifier notifier,
        IPasswordResetMetrics metrics,
        IAuthContext authContext,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        // Passo 1: corpo, e-mail e política da senha (400/422), sem consultar nada.
        var root = await PasswordResetBody.ReadStrictAsync(httpContext.Request, Keys);
        var email = CredentialFormat.ValidateEmail(root.GetProperty("email").GetString()!).ToLowerInvariant();
        var codeInput = root.GetProperty("code").GetString()!;
        var newPassword = root.GetProperty("new_password").GetString()!;
        CredentialFormat.ValidatePasswordPolicy(newPassword);

        if (!settings.Enabled)
        {
            // Desligada: 401 e nada mais muda (AC-008.3).
            throw Invalid(metrics);
        }

        // Formato inválido depois da normalização conta como código errado (ADR-18 §2.4).
        var formatOk = PasswordResetCode.TryNormalize(codeInput, out var code);
        var probe = formatOk ? code : codeInput;
        var logger = loggerFactory.CreateLogger(typeof(ConfirmPasswordResetEndpoint));

        try
        {
            if (!await limiter.TryConfirmAsync(authContext.IpAddress))
            {
                // Limite estourado ou Redis fora (falha fechada): sem processar o código.
                throw Invalid(metrics);
            }

            // Passo 2: conta e código. Sem um deles, verificação falsa de mesmo custo.
            var user = await dbContext.UserAccounts.AsNoTracking()
                .Where(u => u.Email == email)
                .Select(u => new { u.Id, u.PasswordHash, u.Status, u.MustChangePassword })
                .FirstOrDefaultAsync(cancellationToken);

            if (user is null)
            {
                codes.VerifyDummy(probe);
                throw Invalid(metrics);
            }

            var stored = await store.ReadAsync(user.Id);
            if (stored is null)
            {
                codes.VerifyDummy(probe);
                throw await RejectedAsync(user.Id, auditLog, dbContext, metrics, cancellationToken);
            }

            // Passo 3: conta a tentativa; acima do máximo o código some.
            var (attempt, number) = await store.RegisterAttemptAsync(user.Id, settings.MaxAttempts);
            if (attempt != PasswordResetAttempt.Allowed)
            {
                codes.VerifyDummy(probe);
                throw await RejectedAsync(user.Id, auditLog, dbContext, metrics, cancellationToken);
            }

            // Passo 4: código (Argon2id), fp e elegibilidade.
            var matches = codes.Matches(stored, probe, user.PasswordHash) && formatOk;
            if (!matches)
            {
                if (number >= settings.MaxAttempts)
                {
                    // A tentativa máxima errou: o código não serve mais (AC-003.9).
                    await store.ConsumeAsync(user.Id, stored);
                }

                throw await RejectedAsync(user.Id, auditLog, dbContext, metrics, cancellationToken);
            }

            if (!AccountStatusRule.CanBeReactivated(user.Status, ReactivationPath.PasswordReset) || user.MustChangePassword)
            {
                throw await RejectedAsync(user.Id, auditLog, dbContext, metrics, cancellationToken);
            }

            // Passo 5: senha igual à atual → 422 sem consumir o código (a tentativa já contou).
            if (passwordHasher.VerifyPassword(newPassword, user.PasswordHash))
            {
                throw new ApiErrorException("ERR-VAL-003", "Formato de e-mail ou política de palavra-passe violada");
            }

            // Passo 6: consumo atômico; outra requisição pode ter vencido.
            if (!await store.ConsumeAsync(user.Id, stored))
            {
                throw await RejectedAsync(user.Id, auditLog, dbContext, metrics, cancellationToken);
            }

            // Passo 7: transação; a atualização é condicional ao hash lido e à elegibilidade (suspensão no meio do caminho).
            var newHash = passwordHasher.HashPassword(newPassword);
            var now = timeProvider.GetUtcNow();
            var readHash = user.PasswordHash;
            var userId = user.Id;

            await using (var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken))
            {
                var updated = await dbContext.UserAccounts
                    .Where(u => u.Id == userId && u.PasswordHash == readHash && !u.MustChangePassword)
                    .Where(AccountStatusRule.CanBeReactivatedFilter(ReactivationPath.PasswordReset))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.PasswordHash, newHash)
                        .SetProperty(u => u.FailedLoginAttempts, 0)
                        .SetProperty(u => u.LoginFailures, (string?)null)
                        .SetProperty(u => u.LockedUntil, (DateTimeOffset?)null)
                        .SetProperty(u => u.Status, u => u.Status == UserStatus.LOCKED ? UserStatus.ACTIVE : u.Status)
                        .SetProperty(u => u.UpdatedAt, now),
                        cancellationToken);

                if (updated == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    throw await RejectedAsync(userId, auditLog, dbContext, metrics, cancellationToken);
                }

                await sessionStore.RevokeByUserAsync(userId, cancellationToken);
                auditLog.Append(AuditEventType.PASSWORD_CHANGED, userId, null, null, ResetOrigin);
                await dbContext.SaveChangesAsync(cancellationToken);

                // Antes do commit: se a denylist falhar, a transação desfaz tudo (AC-005.12).
                await denylist.BlockUserAsync(userId, cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }

            metrics.Confirm(PasswordResetConfirmResult.Sucesso);
            logger.LogInformation("Recuperação de senha: senha redefinida para user_id {UserId}, correlation_id {CorrelationId}.",
                userId, authContext.CorrelationId);

            // Passo 8: aviso depois do commit; a falha não afeta o 204.
            try
            {
                notifier.NotifyPasswordChanged(email, now);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Recuperação de senha: aviso de senha alterada para {Email} não enfileirado ({Error}), correlation_id {CorrelationId}.",
                    EmailMask.Mask(email), ex.GetType().Name, authContext.CorrelationId);
            }

            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers.Pragma = "no-cache";
            return Results.NoContent();
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            // Redis fora depois do limitador: a mesma resposta genérica, sem trocar nada.
            logger.LogWarning("Recuperação de senha: Redis indisponível na redefinição ({Error}), correlation_id {CorrelationId}.",
                ex.GetType().Name, authContext.CorrelationId);
            throw Invalid(metrics);
        }
    }

    private static ApiErrorException Invalid(IPasswordResetMetrics metrics)
    {
        metrics.Confirm(PasswordResetConfirmResult.Invalido);
        return new ApiErrorException("ERR-AUTH-001", "Credenciais inválidas");
    }

    /// <summary>Código rejeitado com conta conhecida: LOGIN_FAILED com origin=reset, sem motivo e sem tocar no contador do login.</summary>
    private static async Task<ApiErrorException> RejectedAsync(
        Guid userId, IAuditLog auditLog, IdentityDbContext dbContext, IPasswordResetMetrics metrics, CancellationToken cancellationToken)
    {
        auditLog.Append(AuditEventType.LOGIN_FAILED, userId, null, null, ResetOrigin);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Invalid(metrics);
    }
}
