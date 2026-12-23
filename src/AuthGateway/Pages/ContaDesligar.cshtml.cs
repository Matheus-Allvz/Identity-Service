using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Desliga o segundo fator de quem não é administrador (AC-006.5). Quem decide é o Identity; a tela só não oferece.</summary>
public class ContaDesligarModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : ContaPageModel(antiforgery, settings, verifier, changes, identity)
{
    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? (Sessao.MfaEnabled ? Page() : Redirect("/conta"));

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Disable, ["Senha", "Codigo"], async (form, change, print) =>
    {
        if (!Sessao.MfaEnabled)
        {
            return Redirect("/conta");
        }

        if (RejectBlank(form, "Senha", "Codigo") is { } blank)
        {
            return blank;
        }

        var answer = await Identity.DisableMfaAsync(Sessao, form["Senha"]!, CleanCode(form["Codigo"]), ClientIp);
        if (answer.Status != IdentityStatus.Ok)
        {
            return await RefuseAsync(answer.Status, answer.Code, ChangeMayHaveHappened);
        }

        // O cadastro aberto em outra aba ligaria de novo o que a pessoa acabou de desligar.
        Changes.Drop(Cookie);
        return Accept(change, print, new("/conta?aviso=segundo-fator-desligado"));
    });
}
