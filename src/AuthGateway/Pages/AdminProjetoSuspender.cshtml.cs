using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>A confirmação da suspensão, que tira o acesso de todos (EP-52).</summary>
public class AdminProjetoSuspenderModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminProjetoPageModel(antiforgery, settings, verifier, changes, identity)
{
    [FromRoute]
    public Guid Id { get; set; }

    protected override async Task<IActionResult?> EnterAsync() => await base.EnterAsync() ?? await LoadProjectAsync(Id);

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? (Projeto!.Active ? Page() : Redirect(UrlOf(Projeto)));

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Project, [], async (_, change, print) =>
    {
        // Já suspenso por outra pessoa, o Identity responde o mesmo e não registra nada.
        var answer = await Identity.SetProjectStatusAsync(Sessao, Id, active: false, ClientIp);
        return answer.Status == IdentityStatus.Ok ? Accept(change, print, new(UrlOf(Projeto!, "suspenso"))) : await RefuseProjectAsync(answer);
    });
}
