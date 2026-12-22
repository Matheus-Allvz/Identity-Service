using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M01Login;

/// <summary>Envio do convite, comum à criação e ao reenvio (REQ-014).</summary>
public static class AccountInvite
{
    /// <summary>
    /// E-mail na fila (C6) e só depois código no Redis (C7). Chamar por último e ainda na transação: fila cheia → 503
    /// <c>ERR-SYS-002</c>, nada é gravado e o convite anterior continua valendo (TDD §4.6.6). A carga do código é a
    /// impressão da senha descartada.
    /// </summary>
    public static async Task SendAsync(
        IServiceProvider services, ITransactionalMail mail, Guid userId, string email, string passwordHash, TimeSpan ttl)
    {
        var code = PasswordResetCode.Generate();
        var codes = services.GetRequiredService<UserCodes.UserCodes>();
        mail.EnqueueCodeOrFail(MailMessageKind.InviteCode, email, PasswordResetCode.Format(code), ttl);
        await services.GetRequiredService<IUserCodeStore>().StoreAsync(
            UserCodeFamily.Invite, userId, codes.Protect(code, PasswordResetCode.Fingerprint(passwordHash)), ttl);
    }
}
