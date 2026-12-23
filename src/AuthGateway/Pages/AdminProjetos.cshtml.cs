using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>A lista de projetos do painel (EP-52).</summary>
public class AdminProjetosModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminPageModel(antiforgery, settings, verifier, changes, identity)
{
    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? await LoadProjectsAsync() ?? Page();

    /// <summary>A lista não recebe envio; quem não administra recebe o mesmo <c>403</c> das outras telas.</summary>
    public async Task<IActionResult> OnPostAsync() => await EnterAsync() ?? StatusCode(StatusCodes.Status405MethodNotAllowed);
}
