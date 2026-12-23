using System.Globalization;
using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>O portal: os projetos da sessão, conferidos como no <c>/verificar</c>.</summary>
public class IndexModel(SessionVerifier verifier) : PageModel
{
    public GatewaySession Sessao { get; private set; } = null!;
    public bool EnderecoRecusado { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? aviso)
    {
        var (session, unavailable) = await verifier.VerifyAsync(HttpContext);
        if (session == null)
        {
            return unavailable ? StatusCode(StatusCodes.Status503ServiceUnavailable) : Redirect("/entrar");
        }

        (Sessao, EnderecoRecusado) = (session, aviso == "endereco");
        return Page();
    }

    /// <summary>O ícone cadastrado, se couber (um ou dois caracteres, como um emoji); senão, a inicial do nome.</summary>
    public static string Icone(ProjectView projeto) => new StringInfo(projeto.Icon).LengthInTextElements is 1 or 2
        ? projeto.Icon
        : StringInfo.GetNextTextElement(projeto.Name).ToUpperInvariant();
}
