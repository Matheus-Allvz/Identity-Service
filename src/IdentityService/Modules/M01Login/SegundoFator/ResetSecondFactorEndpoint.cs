using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema.Persistence;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>
/// EP-57 (AC-005.2): <c>DELETE /api/v1/users/{user_id}/mfa</c>, só para PLATFORM_ADMIN. Zera o segundo fator de outra
/// pessoa e revoga todas as sessões dela. Conta sem segundo fator: nada muda, nem auditoria. O cadastro começado numa sessão
/// aberta é descartado; o do login, preso ao <c>mfa_token</c> que a senha deu, segue até vencer.
/// Na conta de um administrador, pede a senha de quem zera (ADR-27 §2.4).
/// </summary>
public static class ResetSecondFactorEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/mfa";
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "current_password" };

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "mfa_reset";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        SecondFactorReset reset,
        IAccessRevoker accessRevoker,
        OwnerPassword ownerPassword,
        CancellationToken cancellationToken)
    {
        SecondFactor.NoStore(httpContext);
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // O próprio administrador troca de aparelho com senha e código; quem perdeu os dois usa o comando do servidor.
        if (targetUserId == authContext.UserId)
        {
            throw ProtectionRules.Refuse("self_target");
        }

        var body = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, requiredKeys: [], optional: true);
        var attempt = await ownerPassword.VerifyForAsync(targetUserId, body, Place, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await ownerPassword.ConfirmForAsync(attempt, targetUserId, cancellationToken);
        var user = await dbContext.LockUserAccountAsync(targetUserId, cancellationToken);
        if (user == null || !AccountStatusRule.AppearsInListing(user.Status))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        if (await reset.ClearAsync(user, authContext.UserId, null, cancellationToken))
        {
            await accessRevoker.RevokeAsync(RevocationOperation.UserEverywhere, targetUserId, cancellationToken: cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return Results.NoContent();
    }
}
