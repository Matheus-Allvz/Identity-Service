using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// A senha de quem está com a sessão aberta, pedida de novo no que essa sessão, roubada, não pode fazer sozinha: mexer no
/// segundo fator ou no e-mail da própria conta e criar administrador. É a
/// conferência do login (<see cref="CredentialCheck"/>), com a mesma contagem de falhas, sobre a conta e a sessão do token.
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

    public async Task EnsureLiveSessionAsync(CancellationToken cancellationToken)
    {
        if (!await dbContext.AccountWithLiveSession(authContext, timeProvider.GetUtcNow()).AnyAsync(cancellationToken))
        {
            throw SessionEnded();
        }
    }

    public static ApiErrorException SessionEnded() => new("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
}
