using System.Security.Cryptography;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>
/// Segundo passo do login (ADR-27 §2.6): EP-55 (<c>enroll</c> e <c>confirm</c>) para quem ainda não tem segundo fator e
/// EP-56 (<c>verify</c>) para quem tem. Rotas anônimas: a credencial é o <c>mfa_token</c> do login. Token inválido,
/// vencido, gasto ou de outra finalidade, código errado, conta que não pode mais entrar: sempre o mesmo
/// <c>401 ERR-AUTH-012</c>. Acima da cota por IP, <c>429 ERR-REQ-005</c>.
/// </summary>
public sealed class SecondFactorLogin(
    IdentityDbContext dbContext,
    MfaTokenStore tokens,
    ISecretProtector protector,
    LoginSession loginSession,
    IAuditLog auditLog,
    IAuthContext authContext,
    TimeProvider timeProvider,
    ILogger<SecondFactorLogin> logger)
{
    private const string Issuer = "Identity";

    private static readonly object MfaOrigin = new { origin = "mfa" };

    public async Task<IResult> EnrollAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        var body = await ReadAsync(httpContext, ["mfa_token"]);
        var token = StrictJson.ReadString(body, "mfa_token");

        var pending = await FindAsync(token, enroll: true);
        var user = await dbContext.UserAccounts.AsNoTracking().SingleOrDefaultAsync(u => u.Id == pending.UserId, cancellationToken);
        if (user == null || !CanContinue(user, pending))
        {
            throw Invalid();
        }

        if (pending.SecretEnc == null)
        {
            pending = await tokens.SetSecretAsync(token, pending, protector.Protect(RandomNumberGenerator.GetBytes(20), user.Id)) ?? throw Invalid();
        }

        var base32 = Totp.ToBase32(Unprotect(pending.SecretEnc!, user.Id));
        return Results.Ok(new
        {
            secret_base32 = base32,
            otpauth_uri = $"otpauth://totp/{Issuer}:{Uri.EscapeDataString(user.Email)}" +
                          $"?secret={base32}&issuer={Issuer}&algorithm=SHA1&digits=6&period={Totp.StepSeconds}"
        });
    }

    public Task<IResult> ConfirmAsync(HttpContext httpContext, CancellationToken cancellationToken) =>
        FinishAsync(httpContext, enroll: true, cancellationToken);

    public Task<IResult> VerifyAsync(HttpContext httpContext, CancellationToken cancellationToken) =>
        FinishAsync(httpContext, enroll: false, cancellationToken);

    private async Task<IResult> FinishAsync(HttpContext httpContext, bool enroll, CancellationToken cancellationToken)
    {
        var body = await ReadAsync(httpContext, ["mfa_token", "code"]);
        var token = StrictJson.ReadString(body, "mfa_token");
        var code = StrictJson.ReadString(body, "code");

        var pending = await FindAsync(token, enroll);
        if (enroll && pending.SecretEnc == null)
        {
            throw Invalid();
        }

        var attempt = await tokens.RegisterAttemptAsync(token);
        if (attempt == 0)
        {
            throw Invalid();
        }

        // A conta vale como está agora, com a trava: o que mudou depois da senha impede a sessão.
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await dbContext.LockUserAccountAsync(pending.UserId, cancellationToken);
        if (user == null || !CanContinue(user, pending))
        {
            throw await RejectAsync(pending.UserId, AuditEventType.LOGIN_FAILED);
        }

        var secretEnc = enroll ? pending.SecretEnc! : user.TotpSecretEnc!;
        var factor = await AcceptAsync(user, Unprotect(secretEnc, user.Id), code, recoveryAllowed: !enroll, cancellationToken);
        if (factor == null)
        {
            if (attempt == MfaTokenStore.MaxAttempts)
            {
                await tokens.ConsumeAsync(token, pending);
            }

            // Uma falha de login a cada 5 códigos errados da conta, do mesmo token ou não: esgotar um token sempre conta, e
            // parar no quarto código para pedir outro token não escapa.
            var wrong = await tokens.CountWrongCodeAsync(user.Id);
            throw await RejectAsync(user.Id, wrong % MfaTokenStore.MaxAttempts == 0
                ? CredentialCheck.CountFailure(user, timeProvider.GetUtcNow())
                : AuditEventType.LOGIN_FAILED);
        }

        // Uso único. Se a transação falhar depois disto, a pessoa entra de novo com a senha.
        if (!await tokens.ConsumeAsync(token, pending))
        {
            throw Invalid();
        }

        var recoveryCodes = enroll ? await EnableAsync(user, secretEnc, cancellationToken) : null;
        return await loginSession.OpenAsync(user, new { second_factor = factor }, recoveryCodes, cancellationToken);
    }

    /// <summary>Gasta o código, por atualização condicional no banco, e diz qual fator serviu; nada, se está errado ou já foi usado.</summary>
    private async Task<string?> AcceptAsync(
        UserAccount user, byte[] secret, string code, bool recoveryAllowed, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (Totp.Match(secret, code, now, user.LastTotpStep) is { } step)
        {
            return await dbContext.UserAccounts
                .Where(u => u.Id == user.Id && u.LastTotpStep < step)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastTotpStep, step), cancellationToken) == 1 ? "totp" : null;
        }

        if (!recoveryAllowed || RecoveryCodes.Hash(code) is not { } hash)
        {
            return null;
        }

        return await dbContext.RecoveryCodes
            .Where(r => r.UserId == user.Id && r.CodeHash == hash && r.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UsedAt, now), cancellationToken) == 1 ? "recovery_code" : null;
    }

    private async Task<string[]> EnableAsync(UserAccount user, byte[] secretEnc, CancellationToken cancellationToken)
    {
        user.TotpSecretEnc = secretEnc;
        user.MfaEnabledAt = timeProvider.GetUtcNow();
        await dbContext.RecoveryCodes.Where(r => r.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);

        var codes = RecoveryCodes.Generate();
        dbContext.RecoveryCodes.AddRange(codes.Select(c => new RecoveryCode { UserId = user.Id, CodeHash = RecoveryCodes.Hash(c)! }));
        auditLog.Append(AuditEventType.MFA_ENABLED, user.Id, null, null, null);
        return codes;
    }

    /// <summary>A falha vira 503. O log diz a causa, que a resposta não diz, sem conta nem valor.</summary>
    private byte[] Unprotect(byte[] secretEnc, Guid userId)
    {
        try
        {
            return protector.Unprotect(secretEnc, userId);
        }
        catch (CryptographicException)
        {
            logger.LogError("Segundo fator: falha ao decifrar o segredo da conta. Confira se {Variable} é a chave usada no cadastro.", AesGcmSecretProtector.KeyVariable);
            throw;
        }
    }

    /// <summary>Corpo estrito e, depois dele, a cota por IP.</summary>
    private async Task<JsonElement> ReadAsync(HttpContext httpContext, HashSet<string> keys)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";
        var body = await StrictJson.ReadObjectAsync(httpContext.Request, keys);
        foreach (var key in keys)
        {
            StrictJson.ReadString(body, key);
        }

        return await tokens.TryRequestAsync(authContext.IpAddress)
            ? body
            : throw new ApiErrorException("ERR-REQ-005", "Limite de pedidos excedido");
    }

    private async Task<PendingLogin> FindAsync(string token, bool enroll) =>
        await tokens.ReadAsync(token) is { } pending && pending.Enroll == enroll ? pending : throw Invalid();

    private static bool CanContinue(UserAccount user, PendingLogin pending) =>
        AccountStatusRule.LoginAttempt(user.Status) == LoginAttemptTreatment.Proceed &&
        !user.MustChangePassword &&
        (user.MfaEnabledAt == null) == pending.Enroll &&
        PasswordResetCode.Fingerprint(user.PasswordHash) == pending.PasswordFingerprint;

    /// <summary>Grava a recusa mesmo que o cliente desista: senão ele escaparia da falha cortando a conexão.</summary>
    private async Task<ApiErrorException> RejectAsync(Guid userId, AuditEventType eventType)
    {
        auditLog.Append(eventType, userId, null, null, eventType == AuditEventType.LOGIN_FAILED ? MfaOrigin : null);
        await dbContext.SaveChangesAsync(CancellationToken.None);
        await dbContext.Database.CurrentTransaction!.CommitAsync(CancellationToken.None);
        return Invalid();
    }

    private static ApiErrorException Invalid() => new("ERR-AUTH-012", "Segundo fator inválido ou expirado");
}

public static class SecondFactorRoutes
{
    public static IEndpointRouteBuilder MapSecondFactorLogin(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/auth/mfa/enroll", (HttpContext http, SecondFactorLogin login, CancellationToken ct) => login.EnrollAsync(http, ct)).AllowAnonymous();
        app.MapPost("/api/v1/auth/mfa/confirm", (HttpContext http, SecondFactorLogin login, CancellationToken ct) => login.ConfirmAsync(http, ct)).AllowAnonymous();
        app.MapPost("/api/v1/auth/mfa/verify", (HttpContext http, SecondFactorLogin login, CancellationToken ct) => login.VerifyAsync(http, ct)).AllowAnonymous();
        return app;
    }
}
