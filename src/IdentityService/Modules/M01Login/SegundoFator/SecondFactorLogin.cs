using IdentityService.Modules.M00Transversal;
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
/// <c>401 ERR-AUTH-012</c>. Acima da cota por IP ou do teto de códigos errados da conta, <c>429 ERR-REQ-005</c>.
/// </summary>
public sealed class SecondFactorLogin(
    IdentityDbContext dbContext,
    MfaTokenStore tokens,
    SecondFactor factor,
    LoginSession loginSession)
{
    public async Task<IResult> EnrollAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        SecondFactor.NoStore(httpContext);
        var body = await factor.ReadAsync(httpContext, ["mfa_token"]);
        var token = StrictJson.ReadString(body, "mfa_token");

        var pending = await FindAsync(token, enroll: true);
        var user = await dbContext.UserAccounts.AsNoTracking().SingleOrDefaultAsync(u => u.Id == pending.UserId, cancellationToken);
        if (user == null || !CanContinue(user, pending))
        {
            throw SecondFactor.Invalid();
        }

        if (pending.SecretEnc == null)
        {
            pending = await tokens.SetSecretAsync(token, pending, factor.NewSecret(user.Id)) ?? throw SecondFactor.Invalid();
        }

        return factor.Enrollment(user, pending.SecretEnc!);
    }

    public Task<IResult> ConfirmAsync(HttpContext httpContext, CancellationToken cancellationToken) =>
        FinishAsync(httpContext, enroll: true, cancellationToken);

    public Task<IResult> VerifyAsync(HttpContext httpContext, CancellationToken cancellationToken) =>
        FinishAsync(httpContext, enroll: false, cancellationToken);

    private async Task<IResult> FinishAsync(HttpContext httpContext, bool enroll, CancellationToken cancellationToken)
    {
        SecondFactor.NoStore(httpContext);
        var body = await factor.ReadAsync(httpContext, ["mfa_token", "code"]);
        var token = StrictJson.ReadString(body, "mfa_token");
        var code = StrictJson.ReadString(body, "code");

        var pending = await FindAsync(token, enroll);
        if (enroll && pending.SecretEnc == null)
        {
            throw SecondFactor.Invalid();
        }

        var attempt = await tokens.RegisterAttemptAsync(token);
        if (attempt == 0)
        {
            throw SecondFactor.Invalid();
        }

        // A conta vale como está agora, com a trava: o que mudou depois da senha impede a sessão.
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await dbContext.LockUserAccountAsync(pending.UserId, cancellationToken);
        if (user == null || user.AnonymizedAt != null)
        {
            // Conta que deixou de existir: como nas rotas que a procuram por e-mail, nada novo (nem o IP) fica ligado a ela.
            throw SecondFactor.Invalid();
        }

        if (!CanContinue(user, pending))
        {
            throw await factor.RejectAsync(pending.UserId, AuditEventType.LOGIN_FAILED);
        }

        var step = enroll ? await factor.MatchPendingAsync(user, pending.SecretEnc!, code) : null;
        var used = enroll ? (step == null ? null : "totp") : await factor.AcceptAsync(user, code, cancellationToken);
        if (used == null)
        {
            if (attempt == MfaTokenStore.MaxAttempts)
            {
                await tokens.ConsumeAsync(token, pending);
            }

            throw await factor.RejectCodeAsync(user);
        }

        // Uso único. Se a transação falhar depois disto, a pessoa entra de novo com a senha.
        if (!await tokens.ConsumeAsync(token, pending))
        {
            throw SecondFactor.Invalid();
        }

        var recoveryCodes = step is { } first ? await factor.EnableAsync(user, pending.SecretEnc!, first, null, cancellationToken) : null;
        return await loginSession.OpenAsync(user, new { second_factor = used }, recoveryCodes, cancellationToken);
    }

    private async Task<PendingLogin> FindAsync(string token, bool enroll) =>
        await tokens.ReadAsync(token) is { } pending && pending.Enroll == enroll ? pending : throw SecondFactor.Invalid();

    private static bool CanContinue(UserAccount user, PendingLogin pending) =>
        AccountStatusRule.LoginAttempt(user.Status) == LoginAttemptTreatment.Proceed &&
        !user.MustChangePassword &&
        (user.MfaEnabledAt == null) == pending.Enroll &&
        PasswordResetCode.Fingerprint(user.PasswordHash) == pending.PasswordFingerprint;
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

    /// <summary>Gestão pela própria pessoa, com a sessão aberta.</summary>
    public static IEndpointRouteBuilder MapSecondFactorManagement(this IEndpointRouteBuilder app)
    {
        app.MapPost(SecondFactorManagement.Path + "/enroll", SecondFactorManagement.EnrollAsync);
        app.MapPost(SecondFactorManagement.Path + "/confirm", SecondFactorManagement.ConfirmAsync);
        app.MapPost(SecondFactorManagement.Path + "/recovery-codes", SecondFactorManagement.NewCodesAsync);
        app.MapDelete(SecondFactorManagement.Path, SecondFactorManagement.DisableAsync);
        return app;
    }
}
