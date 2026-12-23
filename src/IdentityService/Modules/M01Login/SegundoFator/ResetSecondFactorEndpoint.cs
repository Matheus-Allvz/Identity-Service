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
/// </summary>
public static class ResetSecondFactorEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/mfa";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        SecondFactorReset reset,
        IAccessRevoker accessRevoker,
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

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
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
