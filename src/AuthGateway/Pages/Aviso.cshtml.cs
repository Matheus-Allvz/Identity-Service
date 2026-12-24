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
    /// <summary>De volta à tela de acesso ou da conta que falhou, com o endereço pedido; senão, o portal.</summary>
    public string Volta { get; private set; } = "/";

    public bool TentarDeNovo { get; private set; }

    /// <summary>Falhou no <c>/verificar</c>: a tela sai no domínio do projeto, e os endereços dela são completos.</summary>
    public bool NoProjeto { get; private set; }

    /// <summary>O <c>403</c> do <c>/verificar</c> foi por o pedido não vir de uma página do projeto.</summary>
    public bool DeOutroLugar => VerifyEndpoint.IsForeign(HttpContext);

    /// <summary>O <c>403</c> foi por a pessoa não administrar o portal: tentar de novo não adianta.</summary>
    public bool SoAdministrador => AdminPageModel.IsNotAdmin(HttpContext);

    public IActionResult OnGet() => Show();
    public IActionResult OnPost() => Show();

    private IActionResult Show()
    {
        if (Response.StatusCode == StatusCodes.Status200OK)
        {
            return NotFound();
        }

        var failed = HttpContext.Features.Get<IStatusCodeReExecuteFeature>();
        if (!SoAdministrador && AccessPageModel.Paths.Concat(AccessPageModel.AccountPaths).FirstOrDefault(p => p.Equals(failed?.OriginalPath, StringComparison.OrdinalIgnoreCase)) is { } access)
        {
            (Volta, TentarDeNovo) = (access + failed!.OriginalQueryString, true);
        }

        NoProjeto = VerifyEndpoint.Matches(failed?.OriginalPath ?? HttpContext.Features.Get<IExceptionHandlerPathFeature>()?.Path);
        if (!NoProjeto)
        {
            return Page();
        }

        Volta = settings.PublicOrigin + "/";
        return VerifyEndpoint.AcceptsHtml(Request) ? Page() : Content(ShortText(Response.StatusCode, DeOutroLugar), "text/plain", Encoding.UTF8);
    }

    private static string ShortText(int status, bool foreign) => status switch
    {
        StatusCodes.Status401Unauthorized => "Entre pelo portal para continuar.",
        StatusCodes.Status403Forbidden when foreign => "O pedido não partiu de uma página deste projeto.",
        StatusCodes.Status403Forbidden => "Sem acesso a este projeto.",
        StatusCodes.Status503ServiceUnavailable => "Login fora do ar. Tente de novo em alguns minutos.",
        _ => "Não foi possível verificar o acesso."
    };
}
