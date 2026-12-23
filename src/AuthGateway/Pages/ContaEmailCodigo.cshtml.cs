using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>EP-35: confirma a troca com o código do endereço novo. O Identity encerra todas as sessões da conta, inclusive esta.</summary>
public class ContaEmailCodigoModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity, BrowserSession browser) : ContaPageModel(antiforgery, settings, verifier, changes, identity)
{
    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Email, ["Codigo"], async (form, change, print) =>
    {
        if (RejectBlank(form, "Codigo") is { } blank)
        {
            return blank;
        }

        var answer = await Identity.ConfirmEmailChangeAsync(Sessao, form["Codigo"]!, ClientIp);
        if (answer.Status == IdentityStatus.Ok)
        {
            var done = Accept(change, print, new("/entrar?aviso=email-novo"));
            await browser.CloseAfterChangeAsync(HttpContext);
            return done;
        }

        return answer.Code switch
        {
            IdentityClient.InvalidRequest or IdentityClient.InvalidFormat => Reject(StatusCodes.Status401Unauthorized, WrongCode, "Codigo"),
            IdentityClient.AlreadyInUse => Reject(StatusCodes.Status409Conflict, "Este e-mail passou a ser de outra conta. Peça a troca para outro endereço.", "Codigo"),
            _ => await RefuseAsync(answer.Status, answer.Code, " A troca pode já ter valido: se a sessão terminar, entre com o e-mail novo.")
        };
    });
}
