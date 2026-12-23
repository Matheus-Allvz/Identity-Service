using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>EP-56: o código do aplicativo ou um de recuperação, cada um no seu campo, porque o teclado é outro.</summary>
public class CodigoModel(IAntiforgery antiforgery, GatewaySettings settings, PendingLogins pendings, BrowserSession browser,
    IIdentityClient identity, ILogger<CodigoModel> logger) : SecondStepPageModel(antiforgery, settings, pendings, browser, identity, logger)
{
    public IActionResult OnGet() => Locate(enroll: false, out _) ?? Page();

    public async Task<IActionResult> OnPostAsync()
    {
        var form = await ReadFormAsync();
        if (form?["Acao"].ToString() == "desistir")
        {
            return StartOver();
        }

        if (Locate(enroll: false, out var login) is { } elsewhere)
        {
            return elsewhere;
        }

        if (form == null)
        {
            return Page();
        }

        var field = form.ContainsKey("Recuperacao") ? "Recuperacao" : "Codigo";
        return await SendAsync(login, form[field], field);
    }
}
