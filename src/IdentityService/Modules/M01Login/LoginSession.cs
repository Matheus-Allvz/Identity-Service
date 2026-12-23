using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// Fim do login, com ou sem segundo fator: zera a contagem de falhas desta origem e a soma da conta, cria a sessão e grava
/// <c>LOGIN_SUCCESS</c>.
/// </summary>
public sealed class LoginSession(
    IdentityDbContext dbContext,
    ISessionStore sessionStore,
    ITokenIssuer tokenIssuer,
    IAuditLog auditLog,
    IAuthContext authContext,
    TimeProvider timeProvider)
{
    /// <summary>Exige a conta travada na transação aberta por quem chama, e a confirma. Quem chama põe o <c>no-store</c>.</summary>
    public async Task<IResult> OpenAsync(
        UserAccount user, object? auditMetadata, string[]? recoveryCodes, CancellationToken cancellationToken)
    {
        // RN-34: Success
        var now = timeProvider.GetUtcNow();
        LoginThrottle.Forget(user, authContext.IpAddress, now);
        user.LockedUntil = null;
        user.UpdatedAt = now;

        var newSession = await sessionStore.CreateFamilyAsync(user.Id, authContext.IpAddress, cancellationToken);
        var issuedToken = tokenIssuer.Issue(new AccessTokenClaims(user.Id, newSession.FamilyId, user.PlatformRole));

        auditLog.Append(AuditEventType.LOGIN_SUCCESS, user.Id, null, null, auditMetadata);
        await dbContext.SaveChangesAsync(cancellationToken);
        await dbContext.Database.CurrentTransaction!.CommitAsync(cancellationToken);

        var body = new Dictionary<string, object>
        {
            ["access_token"] = issuedToken.AccessToken,
            ["token_type"] = "Bearer",
            ["expires_in"] = 900,
            ["refresh_token"] = newSession.RefreshToken,
            ["refresh_expires_in"] = 604800,
            ["user"] = new
            {
                id = user.Id.ToString("D"),
                email = user.Email,
                name = user.Name,
                platform_role = user.PlatformRole.ToString()
            }
        };
        if (recoveryCodes != null)
        {
            body["recovery_codes"] = recoveryCodes;
        }

        return Results.Ok(body);
    }
}
