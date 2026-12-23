using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>EP-24. A resposta é a mesma, exista a conta ou não.</summary>
public class EsqueciModel(IAntiforgery antiforgery, GatewaySettings settings, IIdentityClient identity) : AccessPageModel(antiforgery, settings)
{
    public bool Pedido { get; private set; }

    public async Task<IActionResult> OnPostAsync()
    {
        if (await ReadFormAsync() == null)
        {
            return Page();
        }

        var answer = await identity.RequestPasswordResetAsync(Email ?? "", ClientIp, HttpContext.RequestAborted);
        Pedido = answer.Status == IdentityStatus.Ok;
        return answer.Status switch
        {
            IdentityStatus.Ok => Page(),
            // Só o formato é conferido; o Identity nunca diz se a conta existe.
            IdentityStatus.Refused => Reject(StatusCodes.Status422UnprocessableEntity, "Confira o e-mail.", "Email"),
            _ => Reject(StatusCodes.Status503ServiceUnavailable, Unavailable)
        };
    }
}
