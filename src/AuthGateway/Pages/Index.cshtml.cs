using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>O portal: os projetos guardados na sessão.</summary>
public class IndexModel(IGatewaySessions sessions) : PageModel
{
    public GatewaySession Sessao { get; private set; } = null!;
    public bool EnderecoRecusado { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? aviso, CancellationToken ct)
    {
        if (SessionCookie.Read(Request) is not { } cookie || await sessions.GetAsync(cookie, ct) is not { } session)
        {
            return Redirect("/entrar");
        }

        (Sessao, EnderecoRecusado) = (session, aviso == "endereco");
        return Page();
    }

    /// <summary>O ícone cadastrado, se couber (um ou dois caracteres, como um emoji); senão, a inicial do nome.</summary>
    public static string Icone(ProjectView projeto) => new StringInfo(projeto.Icon).LengthInTextElements is 1 or 2
        ? projeto.Icon
        : StringInfo.GetNextTextElement(projeto.Name).ToUpperInvariant();
}
