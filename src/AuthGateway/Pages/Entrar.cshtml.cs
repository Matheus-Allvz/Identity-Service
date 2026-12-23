using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>E-mail e senha. Quem ainda deve um passo segue para a tela dele, sem sessão.</summary>
public class EntrarModel(
    IAntiforgery antiforgery,
    IIdentityClient identity,
    PendingLogins pendings,
    BrowserSession browser,
    SessionVerifier verifier,
    GatewaySettings settings,
    TimeProvider time) : AccessPageModel(antiforgery, settings)
{
    /// <summary>O aviso pedido no endereço, se for um destes: o texto nunca vem de fora.</summary>
    public string? Aviso => Request.Query["aviso"].ToString() switch
    {
        "email-novo" => "E-mail trocado. Entre com o e-mail novo e a mesma senha.",
        "sessao-terminada" => "Sua sessão terminou. Entre de novo para continuar.",
        "senha-nova" => "Senha nova salva. Entre com ela.",
        "entrada-vencida" => "O tempo para digitar o código acabou, ou o login foi interrompido. Entre de novo com e-mail e senha.",
        "aparelho-incerto" => "O aplicativo pode já estar cadastrado. Entre com e-mail e senha e use o código dele. "
            + "Os códigos de recuperação podem ser gerados em Minha conta.",
        "codigos-esgotados" => "Foram códigos errados demais. Entre de novo com e-mail e senha.",
        _ => null
    };

    public async Task<IActionResult> OnGetAsync()
    {
        var (session, unavailable) = await verifier.VerifyAsync(HttpContext);
        if (unavailable)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return session != null ? Follow(session) : Page();
    }

    // As chamadas não são canceladas se a pessoa fechar a página: a resposta do login traz os tokens, e sem eles não dá para
    // encerrar a sessão que o Identity já abriu. Quem confere se ainda há alguém esperando é o BrowserSession.
    public async Task<IActionResult> OnPostAsync()
    {
        if (await ReadFormAsync() is not { } form)
        {
            return Page();
        }

        string? password = form["Senha"];
        if (string.IsNullOrWhiteSpace(Email) || string.IsNullOrEmpty(password))
        {
            return RejectCredentials();
        }

        // Começou outro login: o que esperava o código deixa de valer.
        pendings.Drop(HttpContext);
        var start = time.GetUtcNow();
        var login = await identity.LoginAsync(Email, password, ClientIp, CancellationToken.None);
        if (login.Status == IdentityStatus.Unavailable)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (login.Code == IdentityClient.PasswordChangeRequired)
        {
            return Redirect(To("/trocar-senha"));
        }

        if (login.Value?.Challenge is { } challenge)
        {
            pendings.Start(Response, challenge, start);
            return Redirect(To(challenge.Enroll ? "/entrar/configurar" : "/entrar/codigo"));
        }

        if (login.Value?.Tokens is not { } tokens)
        {
            return RejectCredentials();
        }

        var opened = await browser.OpenAsync(HttpContext, tokens, HttpContext.RequestAborted);
        if (opened.Value is not { } session)
        {
            return opened.Status == IdentityStatus.Refused ? RejectCredentials() : StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        SessionCookie.Write(Response, Settings, session.Cookie);
        return Follow(session.Session);
    }

    /// <summary>Uma resposta só para senha errada e conta inexistente, travada, bloqueada ou suspensa (AC-002.4).</summary>
    private PageResult RejectCredentials() =>
        Reject(StatusCodes.Status401Unauthorized, "E-mail ou senha incorretos, ou conta bloqueada no momento. Confira e tente de novo.");
}
