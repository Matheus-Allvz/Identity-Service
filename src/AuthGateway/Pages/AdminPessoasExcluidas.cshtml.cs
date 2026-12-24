using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>As contas excluídas que dá para restaurar (EP-54). A anonimizada não volta, e não aparece.</summary>
public class AdminPessoasExcluidasModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminPageModel(antiforgery, settings, verifier, changes, identity)
{
    /// <summary>O aviso pedido no endereço, se for este: o texto nunca vem de fora.</summary>
    public string? Aviso => Request.Query["aviso"] == "excluida" ? "Conta excluída. Dá para restaurá-la por esta lista." : null;

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? await LoadDeletedAsync() ?? Page();

    /// <summary>A lista não recebe envio; quem não administra recebe o mesmo <c>403</c> das outras telas.</summary>
    public async Task<IActionResult> OnPostAsync() => await EnterAsync() ?? StatusCode(StatusCodes.Status405MethodNotAllowed);
}
