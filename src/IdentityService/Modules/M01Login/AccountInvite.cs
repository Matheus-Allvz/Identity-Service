using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M01Login;

/// <summary>Envio do convite, comum à criação e ao reenvio (REQ-014).</summary>
public static class AccountInvite
{
    /// <summary>Código novo e o hash dele (Argon2id: calcule fora de transação que segure trava disputada).</summary>
    public static (string Code, string Hash) NewCode(IServiceProvider services)
    {
        var code = PasswordResetCode.Generate();
        return (code, services.GetRequiredService<IPasswordHasher>().HashPassword(code));
    }

    /// <summary>
    /// E-mail na fila (C6) e só depois código no Redis (C7). Chamar por último e ainda na transação: fila cheia → 503
    /// <c>ERR-SYS-002</c>, nada é gravado e o convite anterior continua valendo (TDD §4.6.6). A carga do código é a
    /// impressão da senha descartada.
    /// </summary>
    public static async Task SendAsync(
        IServiceProvider services, ITransactionalMail mail, (string Code, string Hash) code, Guid userId, string email, string passwordHash, TimeSpan ttl)
    {
        mail.EnqueueCodeOrFail(MailMessageKind.InviteCode, email, PasswordResetCode.Format(code.Code), ttl);
        await services.GetRequiredService<IUserCodeStore>().StoreAsync(
            UserCodeFamily.Invite, userId, StoredUserCode.Create(code.Hash, PasswordResetCode.Fingerprint(passwordHash)), ttl);
    }
}
