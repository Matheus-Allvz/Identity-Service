using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>EP-34: pede a troca de e-mail. O código vai para o endereço novo.</summary>
public class ContaEmailModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : ContaPageModel(antiforgery, settings, verifier, changes, identity)
{
    protected override string LimitReached => "Muitos pedidos de troca de e-mail. Espere uma hora e tente de novo.";

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Email, ["Email", "Senha"], async (form, change, print) =>
    {
        if (RejectBlank(form, "Email", "Senha") is { } blank)
        {
            return blank;
        }

        // Conferido aqui porque o Identity usa um código só para o e-mail e a senha fora da regra.
        var email = Email!.Trim();
        if (!IsNewEmail(email) || email.Equals(Sessao.Email, StringComparison.OrdinalIgnoreCase))
        {
            return Reject(StatusCodes.Status422UnprocessableEntity, IsNewEmail(email) ? "Este já é o e-mail da sua conta." : InvalidNewEmail, "Email");
        }

        var answer = await Identity.RequestEmailChangeAsync(Sessao, email, form["Senha"]!, ClientIp);
        return answer.Status == IdentityStatus.Ok ? Accept(change, print, new("/conta/email/codigo")) : answer.Code switch
        {
            IdentityClient.InvalidRequest => Reject(StatusCodes.Status422UnprocessableEntity, "Confira o e-mail.", "Email"),
            IdentityClient.AlreadyInUse => Reject(StatusCodes.Status409Conflict, "Este e-mail não está disponível. Use outro.", "Email"),
            _ => await RefuseAsync(answer.Status, answer.Code)
        };
    });
}
