using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Liga o segundo fator ou começa a troca de aparelho (AC-006.5, AC-006.6). O QR sai na tela seguinte.</summary>
public class ContaAparelhoModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity, TimeProvider time) : ContaPageModel(antiforgery, settings, verifier, changes, identity)
{
    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Device, ["Senha", "Codigo"], async (form, change, print) =>
    {
        if (RejectBlank(form, Sessao.MfaEnabled ? ["Senha", "Codigo"] : ["Senha"]) is { } blank)
        {
            return blank;
        }

        // Antes da chamada: o prazo do gateway acaba antes do prazo do Identity.
        var start = time.GetUtcNow();
        var answer = await Identity.EnrollDeviceAsync(Sessao, form["Senha"]!, Sessao.MfaEnabled ? CleanCode(form["Codigo"]) : null, ClientIp);
        if (answer.Value == null)
        {
            // Ligado depois de a sessão ser conferida: esta tela não tem o campo do código, e a do próximo envio terá.
            return answer.Code == IdentityClient.WrongCode && !Sessao.MfaEnabled
                ? Reject(StatusCodes.Status401Unauthorized,
                    "O segundo fator desta conta acabou de ser ligado. Envie a senha de novo, e a tela vai pedir também o código.")
                : await RefuseAsync(answer.Status, answer.Code);
        }

        (change.Enrollment, change.Refusals, change.Unsure) = (answer.Value, 0, false);
        return Accept(change, print, new("/conta/aparelho/confirmar"), start + AccountChanges.MaxAge);
    });
}
