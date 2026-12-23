using System.Text;
using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>A tela de toda resposta de erro sem corpo. Só o <c>Program</c> chega aqui; aberta direto, é uma página que não existe.</summary>
[IgnoreAntiforgeryToken]
public class AvisoModel(GatewaySettings settings) : PageModel
{
    /// <summary>De volta ao login com o endereço pedido, se foi nele que falhou; senão, o portal.</summary>
    public string Volta { get; private set; } = "/";

    /// <summary>Falhou no <c>/verificar</c>: a tela sai no domínio do projeto, e os endereços dela são completos.</summary>
    public bool NoProjeto { get; private set; }

    public IActionResult OnGet() => Show();
    public IActionResult OnPost() => Show();

    private IActionResult Show()
    {
        if (Response.StatusCode == StatusCodes.Status200OK)
        {
            return NotFound();
        }

        var failed = HttpContext.Features.Get<IStatusCodeReExecuteFeature>();
        if (string.Equals(failed?.OriginalPath, "/entrar", StringComparison.OrdinalIgnoreCase))
        {
            Volta = "/entrar" + failed!.OriginalQueryString;
        }

        NoProjeto = VerifyEndpoint.Matches(failed?.OriginalPath ?? HttpContext.Features.Get<IExceptionHandlerPathFeature>()?.Path);
        if (!NoProjeto)
        {
            return Page();
        }

        Volta = settings.PublicOrigin + "/";
        return VerifyEndpoint.AcceptsHtml(Request) ? Page() : Content(ShortText(Response.StatusCode), "text/plain", Encoding.UTF8);
    }

    private static string ShortText(int status) => status switch
    {
        StatusCodes.Status401Unauthorized => "Entre pelo portal para continuar.",
        StatusCodes.Status403Forbidden => "Sem acesso a este projeto.",
        StatusCodes.Status503ServiceUnavailable => "Login fora do ar. Tente de novo em alguns minutos.",
        _ => "Não foi possível verificar o acesso."
    };
}
