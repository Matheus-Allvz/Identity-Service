using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>
/// A pessoa cuida do próprio segundo fator, com a sessão aberta (ADR-27 §2.6): liga ou troca de aparelho (EP-55), gera
/// novos códigos e desliga (EP-58). Tudo pede a senha e, se a conta já tem segundo fator, um código dele; o erro conta para
/// o bloqueio como no login. Conta, sessão e papel são relidos com a conta travada: o que mudou no meio do pedido vale.
/// Senha errada, <c>401 ERR-AUTH-001</c>; código errado ou cadastro que não serve, <c>401 ERR-AUTH-012</c>; teto de
/// códigos errados da conta ou da cota por IP, <c>429 ERR-REQ-005</c>.
/// </summary>
public sealed class SecondFactorManagement(
    IdentityDbContext dbContext,
    SecondFactor factor,
    SecondFactorReset reset,
    MfaTokenStore tokens,
    IPasswordHasher passwordHasher,
    IAccessRevoker accessRevoker,
    IAuditLog auditLog,
    IAuthContext authContext,
    TimeProvider timeProvider)
{
    public const string Path = "/api/v1/auth/me/mfa";

    // Distingue na auditoria a senha errada daqui da errada no login.
    private static readonly object ManagementOrigin = new { origin = "mfa_management" };

    // Handlers estáticos: o teste de arquitetura acha por eles o guarda deste arquivo.
    public static Task<IResult> EnrollAsync(HttpContext http, SecondFactorManagement management, CancellationToken ct) => management.Enroll(http, ct);
    public static Task<IResult> ConfirmAsync(HttpContext http, SecondFactorManagement management, CancellationToken ct) => management.Confirm(http, ct);
    public static Task<IResult> NewCodesAsync(HttpContext http, SecondFactorManagement management, CancellationToken ct) => management.NewCodes(http, ct);
    public static Task<IResult> DisableAsync(HttpContext http, SecondFactorManagement management, CancellationToken ct) => management.Disable(http, ct);

    /// <summary>O segredo novo fica pendente, preso à conta e a esta sessão. O aparelho atual vale até o <c>confirm</c>.</summary>
    private async Task<IResult> Enroll(HttpContext httpContext, CancellationToken cancellationToken)
    {
        await GuardAsync(httpContext);
        var body = await factor.ReadAsync(httpContext, ["password", "code"], required: ["password"]);
        var code = body.TryGetProperty("code", out _) ? StrictJson.ReadString(body, "code") : "";

        var attempt = await VerifyPasswordAsync(body, cancellationToken);
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await ConfirmPasswordAsync(attempt, cancellationToken);
        if (user.MfaEnabledAt != null)
        {
            await SpendCodeAsync(user, code, cancellationToken);
        }

        // Repetir devolve o mesmo segredo: é o do QR que a pessoa pode já ter lido.
        var owner = Owner(user);
        var secretEnc = await tokens.ReadDeviceAsync(user.Id, owner) ?? factor.NewSecret(user.Id);
        var response = factor.Enrollment(user, secretEnc);
        await tokens.StoreDeviceAsync(user.Id, owner, secretEnc);
        await SaveAsync(tx);
        return response;
    }

    /// <summary>Só o código do aparelho novo confirma. A sessão atual continua, as outras caem e nenhuma nasce.</summary>
    private async Task<IResult> Confirm(HttpContext httpContext, CancellationToken cancellationToken)
    {
        await GuardAsync(httpContext);
        var code = StrictJson.ReadString(await factor.ReadAsync(httpContext, ["code"]), "code");

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await dbContext.LockUserAccountAsync(authContext.UserId!.Value, cancellationToken) ?? throw SessionEnded();
        await EnsureLiveSessionAsync(cancellationToken);
        if (AccountStatusRule.LoginAttempt(user.Status) != LoginAttemptTreatment.Proceed ||
            await tokens.ReadDeviceAsync(user.Id, Owner(user)) is not { } secretEnc)
        {
            throw SecondFactor.Invalid();
        }

        // A sexta tentativa encerra o cadastro.
        if (await tokens.RegisterDeviceAttemptAsync(user.Id) == 0)
        {
            throw SecondFactor.Invalid();
        }

        if (await factor.MatchPendingAsync(user, secretEnc, code) is not { } step)
        {
            throw await factor.RejectCodeAsync(user);
        }

        var codes = await factor.EnableAsync(user, secretEnc, step, user.Id, CancellationToken.None);
        user.UpdatedAt = timeProvider.GetUtcNow();
        await RevokeOthersAsync(user);
        await SaveAsync(tx);
        return Results.Ok(new { recovery_codes = codes });
    }

    private async Task<IResult> NewCodes(HttpContext httpContext, CancellationToken cancellationToken)
    {
        await GuardAsync(httpContext);
        var body = await factor.ReadAsync(httpContext, ["password", "code"]);

        var attempt = await VerifyPasswordAsync(body, cancellationToken);
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await ConfirmPasswordAsync(attempt, cancellationToken);
        await SpendCodeAsync(user, StrictJson.ReadString(body, "code"), cancellationToken);

        var codes = await factor.ReplaceRecoveryCodesAsync(user, CancellationToken.None);
        auditLog.Append(AuditEventType.MFA_RECOVERY_CODES_GENERATED, user.Id, user.Id, null, null);
        await SaveAsync(tx);
        return Results.Ok(new { recovery_codes = codes });
    }

    private async Task<IResult> Disable(HttpContext httpContext, CancellationToken cancellationToken)
    {
        await GuardAsync(httpContext);
        var body = await factor.ReadAsync(httpContext, ["password", "code"]);

        var attempt = await VerifyPasswordAsync(body, cancellationToken);
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await ConfirmPasswordAsync(attempt, cancellationToken);
        if (user.PlatformRole == PlatformRole.PLATFORM_ADMIN)
        {
            throw ProtectionRules.Refuse("admin_second_factor");
        }

        await SpendCodeAsync(user, StrictJson.ReadString(body, "code"), cancellationToken);
        await reset.ClearAsync(user, user.Id, null, CancellationToken.None);
        await RevokeOthersAsync(user);
        await SaveAsync(tx);
        return Results.NoContent();
    }

    private async Task GuardAsync(HttpContext httpContext)
    {
        SecondFactor.NoStore(httpContext);
        await WriteGuard.RequireSelfAsync(httpContext, authContext.UserId!.Value, allowPlatformAdmin: false);
    }

    /// <summary>O Argon2 roda antes da transação, como no login. Senha que a política recusa responde <c>422</c> sem contar falha.</summary>
    private async Task<CredentialCheck.Attempt> VerifyPasswordAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var password = StrictJson.ReadString(body, "password");
        CredentialFormat.ValidatePasswordPolicy(password);
        var email = await dbContext.UserAccounts.Where(u => u.Id == authContext.UserId).Select(u => u.Email).SingleOrDefaultAsync(cancellationToken)
            ?? throw SessionEnded();
        var attempt = await CredentialCheck.VerifyPasswordAsync(email, password, dbContext, passwordHasher, auditLog, timeProvider, cancellationToken, ManagementOrigin);
        return attempt.Account.Id == authContext.UserId ? attempt : throw SessionEnded(); // o e-mail mudou de dono entre as duas leituras
    }

    /// <summary>Trava a conta, decide a senha e só então confere se a sessão do token ainda vale.</summary>
    private async Task<UserAccount> ConfirmPasswordAsync(CredentialCheck.Attempt attempt, CancellationToken cancellationToken)
    {
        var user = await CredentialCheck.ConfirmAsync(attempt, dbContext, auditLog, timeProvider, cancellationToken);
        await EnsureLiveSessionAsync(cancellationToken);
        return user;
    }

    private async Task EnsureLiveSessionAsync(CancellationToken cancellationToken)
    {
        if (!await dbContext.AccountWithLiveSession(authContext, timeProvider.GetUtcNow()).AnyAsync(cancellationToken))
        {
            throw SessionEnded();
        }
    }

    /// <summary>Gasta um código do segundo fator atual. Sem segundo fator, ou sem código no pedido, não há o que contar.</summary>
    private async Task SpendCodeAsync(UserAccount user, string code, CancellationToken cancellationToken)
    {
        if (user.MfaEnabledAt == null || code == "")
        {
            throw SecondFactor.Invalid();
        }

        if (await factor.AcceptAsync(user, code, cancellationToken) == null)
        {
            throw await factor.RejectCodeAsync(user);
        }
    }

    /// <summary>A quem o cadastro pendente serve: esta sessão, enquanto a senha for a de agora.</summary>
    private string Owner(UserAccount user) => $"{authContext.FamilyId:D}|{PasswordResetCode.Fingerprint(user.PasswordHash)}";

    private Task<int> RevokeOthersAsync(UserAccount user) =>
        accessRevoker.RevokeAsync(RevocationOperation.OtherFamilies, user.Id, authContext.FamilyId, CancellationToken.None);

    /// <summary>Daqui em diante o pedido termina mesmo que o cliente desista: o código já foi gasto.</summary>
    private async Task SaveAsync(IDbContextTransaction tx)
    {
        await dbContext.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
    }

    private static ApiErrorException SessionEnded() => new("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
}
