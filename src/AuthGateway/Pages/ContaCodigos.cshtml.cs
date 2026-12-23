using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Novos códigos de recuperação no lugar dos antigos (AC-006.6).</summary>
public class ContaCodigosModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : ContaPageModel(antiforgery, settings, verifier, changes, identity)
{
    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? (Sessao.MfaEnabled ? Page() : Redirect("/conta"));

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.RecoveryCodes, ["Senha", "Codigo"], async (form, change, print) =>
    {
        if (!Sessao.MfaEnabled)
        {
            return Redirect("/conta");
        }

        if (RejectBlank(form, "Senha", "Codigo") is { } blank)
        {
            return blank;
        }

        var answer = await Identity.RenewRecoveryCodesAsync(Sessao, form["Senha"]!, CleanCode(form["Codigo"]), ClientIp);
        return answer.Value != null
            ? Accept(change, print, new(null, answer.Value))
            : await RefuseAsync(answer.Status, answer.Code, " Os códigos antigos podem já ter sido trocados: gere outros com o próximo código do aplicativo.");
    });
}
