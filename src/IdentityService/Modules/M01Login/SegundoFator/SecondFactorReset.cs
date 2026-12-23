using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>
/// Desliga o segundo fator: pela própria pessoa, pelo administrador ou pelo comando <c>recuperar-conta</c>. Separado do
/// <see cref="SecondFactor"/> porque não abre o segredo: funciona sem a <c>MFA_ENCRYPTION_KEY</c>.
/// </summary>
public sealed class SecondFactorReset(IdentityDbContext dbContext, MfaTokenStore tokens, IAuditLog auditLog, TimeProvider timeProvider)
{
    /// <summary>
    /// Apaga o segredo, os códigos, a contagem de códigos errados e o cadastro começado numa sessão aberta, da conta travada por
    /// quem chama, que grava e confirma. Falso, e sem auditoria, se ela não tinha segundo fator.
    /// </summary>
    public async Task<bool> ClearAsync(UserAccount user, Guid? actorUserId, object? auditMetadata, CancellationToken cancellationToken)
    {
        await tokens.DeleteDeviceAsync(user.Id);
        await tokens.ForgetWrongCodesAsync(user.Id);
        if (user.MfaEnabledAt == null)
        {
            return false;
        }

        user.TotpSecretEnc = null;
        user.MfaEnabledAt = null;
        user.LastTotpStep = 0;
        user.UpdatedAt = timeProvider.GetUtcNow();
        await dbContext.RecoveryCodes.Where(r => r.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);
        auditLog.Append(AuditEventType.MFA_DISABLED, user.Id, actorUserId, null, auditMetadata);
        return true;
    }
}
