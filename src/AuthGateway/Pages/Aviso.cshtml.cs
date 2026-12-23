using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>A tela de toda resposta de erro sem corpo. Só o <c>Program</c> chega aqui; aberta direto, é uma página que não existe.</summary>
[IgnoreAntiforgeryToken]
public class AvisoModel : PageModel
{
    /// <summary>De volta ao login com o endereço pedido, se foi nele que falhou; senão, o portal.</summary>
    public string Volta { get; private set; } = "/";

    public IActionResult OnGet() => Show();
    public IActionResult OnPost() => Show();

    private IActionResult Show()
    {
        var failed = HttpContext.Features.Get<IStatusCodeReExecuteFeature>();
        if (string.Equals(failed?.OriginalPath, "/entrar", StringComparison.OrdinalIgnoreCase))
        {
            Volta = "/entrar" + failed!.OriginalQueryString;
        }

        return Response.StatusCode == StatusCodes.Status200OK ? NotFound() : Page();
    }
}
