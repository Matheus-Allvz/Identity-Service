using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-54 (AC-005.2): <c>POST /api/v1/users/{user_id}/temporary-password</c>, só para PLATFORM_ADMIN. Gera a senha temporária
/// de qualquer conta com troca pendente (IF-02.3) e descarta o convite em aberto. A senha só existe na resposta.
/// Na conta de um administrador, pede a senha de quem gera (ADR-27 §2.4).
/// </summary>
public static class ReissueTemporaryPasswordEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/temporary-password";
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "current_password" };

    // Distingue na auditoria a senha errada daqui da errada no login.
    private const string Place = "temporary_password";

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        IUserAccountProvisioner provisioner,
        OwnerPassword ownerPassword,
        CancellationToken cancellationToken)
    {
        // UUID do path e corpo estrito.
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var body = await StrictJson.ReadObjectAsync(httpContext.Request, AllowedKeys, requiredKeys: []);
        var attempt = await ownerPassword.VerifyForAsync(targetUserId, body, Place, cancellationToken);
        var password = provisioner.GenerateTemporaryPassword(); // Argon2: antes da transação, que pode pegar a trava da plataforma

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await ownerPassword.ConfirmForAsync(attempt, targetUserId, cancellationToken);

        var result = await provisioner.ReissueTemporaryPasswordAsync(targetUserId, password, cancellationToken);
        switch (result.Outcome)
        {
            case ReissueOutcome.NotPending:
            case ReissueOutcome.Suspended:
                throw new ApiErrorException("ERR-CTX-007", "Permissão insuficiente");
            case ReissueOutcome.NotFound:
                throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        // Auditoria sem a senha.
        auditLog.Append(AuditEventType.TEMP_PASSWORD_REISSUED, targetUserId, authContext.UserId, null, new { });

        await dbContext.SaveChangesAsync(cancellationToken);

        // Numa conta convidada a senha temporária troca o modo: o código de convite pendente deixa de existir. Antes do
        // commit: a linha ainda está bloqueada (um reenvio concorrente espera) e Redis fora desfaz a troca.
        var store = httpContext.RequestServices.GetRequiredService<IUserCodeStore>();
        if (await store.ReadAsync(UserCodeFamily.Invite, targetUserId) is { } stored)
        {
            await store.ConsumeAsync(UserCodeFamily.Invite, targetUserId, stored);
        }

        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        return Results.Ok(new
        {
            user_id = targetUserId.ToString("D"),
            must_change_password = true,
            temporary_password = result.TemporaryPassword,
            temporary_password_expires_at = result.TemporaryPasswordExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        });
    }
}
