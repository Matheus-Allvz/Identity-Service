using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// A senha de quem está com a sessão aberta, pedida de novo no que essa sessão, roubada, não pode fazer sozinha: mexer no
/// segundo fator ou no e-mail da própria conta, criar administrador, dar, devolver ou facilitar o acesso de outro e anonimizá-lo. É a conferência do login
/// (<see cref="CredentialCheck"/>), com a mesma contagem de falhas, sobre a conta e a sessão do token.
/// </summary>
public sealed class OwnerPassword(
    IdentityDbContext dbContext,
    IPasswordHasher passwordHasher,
    IAuditLog auditLog,
    IAuthContext authContext,
    TimeProvider timeProvider)
{
    /// <summary>
    /// O Argon2 roda antes da transação, como no login. Senha que a política recusa responde <c>422</c> sem contar falha.
    /// <paramref name="place"/> diz na auditoria onde a senha foi pedida.
    /// </summary>
    public async Task<CredentialCheck.Attempt> VerifyAsync(string password, string place, CancellationToken cancellationToken)
    {
        CredentialFormat.ValidatePasswordPolicy(password);
        var email = await dbContext.UserAccounts.Where(u => u.Id == authContext.UserId).Select(u => u.Email).SingleOrDefaultAsync(cancellationToken)
            ?? throw SessionEnded();
        var attempt = await CredentialCheck.VerifyPasswordAsync(email, password, authContext.IpAddress, dbContext, passwordHasher, auditLog, timeProvider, cancellationToken, place);
        return attempt.Account.Id == authContext.UserId ? attempt : throw SessionEnded(); // o e-mail mudou de dono entre as duas leituras
    }

    /// <summary>Trava a conta, decide a senha e só então confere se a sessão do token ainda vale. Exige transação aberta.</summary>
    public async Task<UserAccount> ConfirmAsync(CredentialCheck.Attempt attempt, CancellationToken cancellationToken)
    {
        var user = await CredentialCheck.ConfirmAsync(attempt, dbContext, auditLog, timeProvider, cancellationToken);
        await EnsureLiveSessionAsync(cancellationToken);
        return user;
    }

    /// <summary>
    /// Para dar, devolver ou facilitar o acesso de <paramref name="targetUserId"/>, ou anonimizar a conta: a senha é pedida se a conta é a de quem age ou a de um
    /// administrador, em qualquer estado (ADR-27 §2.4). Ver <see cref="VerifyIfAsync"/>.
    /// </summary>
    public async Task<CredentialCheck.Attempt?> VerifyForAsync(Guid targetUserId, JsonElement body, string place, CancellationToken cancellationToken) =>
        await VerifyIfAsync(targetUserId == authContext.UserId || await dbContext.UserAccounts
            .AnyAsync(u => u.Id == targetUserId && u.PlatformRole == PlatformRole.PLATFORM_ADMIN, cancellationToken), body, place, cancellationToken);

    /// <summary>Confere <c>current_password</c> do corpo quando é pedida. Pedida e ausente, ou enviada sem ser pedida: <c>400</c>.</summary>
    public async Task<CredentialCheck.Attempt?> VerifyIfAsync(bool asked, JsonElement body, string place, CancellationToken cancellationToken)
    {
        if (body.TryGetProperty("current_password", out _) != asked)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return asked ? await VerifyAsync(StrictJson.ReadString(body, "current_password"), place, cancellationToken) : null;
    }

    /// <summary>
    /// <see cref="ConfirmAsync"/> da conferência de <see cref="VerifyForAsync"/>, antes de travar a conta de
    /// <paramref name="targetUserId"/>. Com duas contas a travar, a trava da plataforma vem primeiro: dois administradores agindo
    /// um sobre o outro não se bloqueiam.
    /// </summary>
    public async Task ConfirmForAsync(CredentialCheck.Attempt? attempt, Guid targetUserId, CancellationToken cancellationToken)
    {
        if (attempt == null)
        {
            return;
        }

        if (attempt.Account.Id != targetUserId)
        {
            await PlatformAdminProtection.LockPlatformAsync(dbContext, cancellationToken);
        }

        await ConfirmAsync(attempt, cancellationToken);
    }

    public async Task EnsureLiveSessionAsync(CancellationToken cancellationToken)
    {
        if (!await dbContext.AccountWithLiveSession(authContext, timeProvider.GetUtcNow()).AnyAsync(cancellationToken))
        {
            throw SessionEnded();
        }
    }

    public static ApiErrorException SessionEnded() => new("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
}
