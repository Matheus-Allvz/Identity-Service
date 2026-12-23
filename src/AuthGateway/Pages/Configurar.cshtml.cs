using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using QRCoder;

namespace AuthGateway.Pages;

/// <summary>EP-55: cadastra o aparelho durante o login e, com o código certo, mostra uma vez os códigos de recuperação.</summary>
public class ConfigurarModel(IAntiforgery antiforgery, GatewaySettings settings, PendingLogins pendings, BrowserSession browser,
    IIdentityClient identity, ILogger<ConfigurarModel> logger) : SecondStepPageModel(antiforgery, settings, pendings, browser, identity, logger)
{
    /// <summary>Nulo: o Identity não respondeu, e a tela só tem o erro.</summary>
    public MfaEnrollment? Cadastro { get; private set; }

    /// <summary>A chave em grupos de quatro, para digitar.</summary>
    public string Chave => string.Join(' ', Cadastro!.Secret.Chunk(4).Select(c => new string(c)));

    public async Task<IActionResult> OnGetAsync() =>
        Locate(enroll: true, out var login)
        // Concluído: os códigos de recuperação não aparecem de novo.
        ?? (login.Answer != null ? StartOver() : await LoadAsync(login) ?? Page());

    public async Task<IActionResult> OnPostAsync()
    {
        var form = await ReadFormAsync();
        // Antes de procurar o login pendente: guardar os códigos leva mais que os 60 segundos dele.
        if (form?["Acao"].ToString() is "desistir" or "continuar")
        {
            return StartOver();
        }

        if (Locate(enroll: true, out var login) is { } elsewhere)
        {
            return elsewhere;
        }

        // A recusa também mostra o QR.
        return await LoadAsync(login) ?? (form == null ? Page() : await SendAsync(login, form["Codigo"], "Codigo"));
    }

    /// <summary>O segredo é pedido uma vez por login: recarregar mostra o mesmo QR.</summary>
    private async Task<IActionResult?> LoadAsync(PendingLogin login)
    {
        await login.Turn.WaitAsync(HttpContext.RequestAborted);
        try
        {
            if (login.Enrollment == null)
            {
                var answer = await Identity.EnrollAsync(login.Challenge, ClientIp, HttpContext.RequestAborted);
                if (answer.Value == null)
                {
                    return answer.Status == IdentityStatus.Refused ? StartOver("entrada-vencida")
                        : answer.Code == IdentityClient.LimitReached ? Reject(StatusCodes.Status429TooManyRequests, LimitReached)
                        : Reject(StatusCodes.Status503ServiceUnavailable, Unavailable);
                }

                login.Enrollment = answer.Value;
            }

            Cadastro = login.Enrollment;
            return null;
        }
        finally
        {
            login.Turn.Release();
        }
    }

    /// <summary>O QR em SVG, preto no branco também no tema escuro, que é como os leitores esperam.</summary>
    public static string Desenhar(string uri)
    {
        using var data = QRCodeGenerator.GenerateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        using var qr = new SvgQRCode(data);
        return qr.GetGraphic(1, "#000", "#fff", sizingMode: SvgQRCode.SizingMode.ViewBoxAttribute);
    }
}
