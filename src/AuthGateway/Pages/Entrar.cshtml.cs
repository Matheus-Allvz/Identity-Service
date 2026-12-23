using System.Net;
using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Primitives;

namespace AuthGateway.Pages;

/// <summary>A conferência automática responderia com uma página de erro; aqui o formulário vencido volta para nova tentativa.</summary>
[IgnoreAntiforgeryToken]
public class EntrarModel(
    IAntiforgery antiforgery,
    IIdentityClient identity,
    IGatewaySessions sessions,
    SessionVerifier verifier,
    GatewaySettings settings,
    TimeProvider time,
    ILogger<EntrarModel> logger) : PageModel
{
    public string? Erro { get; private set; }
    public string? Email { get; private set; }
    public bool FaltaUmaEtapa { get; private set; }

    private StringValues Voltar => Request.Query["voltar"];
    private IPAddress ClientIp => HttpContext.Connection.RemoteIpAddress!;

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
    // encerrar a sessão que o Identity já abriu. Quem confere se ainda há alguém esperando é o OpenAsync.
    public async Task<IActionResult> OnPostAsync()
    {
        var valid = await antiforgery.IsRequestValidAsync(HttpContext);
        var form = await Request.ReadFormAsync();
        Email = form["Email"];
        string? password = form["Senha"];
        if (!valid)
        {
            return Reject(StatusCodes.Status400BadRequest, "Esta página ficou aberta por tempo demais. Digite a senha e tente de novo.");
        }

        if (string.IsNullOrWhiteSpace(Email) || string.IsNullOrEmpty(password))
        {
            return RejectCredentials();
        }

        var login = await identity.LoginAsync(Email, password, ClientIp, CancellationToken.None);
        if (login.Status == IdentityStatus.Unavailable)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        // Segundo fator, ou senha temporária. O mfa_token nem é lido: as telas dessas etapas são da T-014b.
        FaltaUmaEtapa = login.Code == "ERR-AUTH-011" || login is { Status: IdentityStatus.Ok, Value.Tokens: null };
        if (FaltaUmaEtapa)
        {
            return Page();
        }

        return login.Value?.Tokens is { } tokens ? await OpenAsync(tokens) : RejectCredentials();
    }

    /// <summary>Daqui em diante há uma sessão aberta no Identity: ou ela vira a do navegador, ou é encerrada.</summary>
    private async Task<IActionResult> OpenAsync(SessionTokens tokens)
    {
        var now = time.GetUtcNow();
        var projects = await identity.GetProjectsAsync(tokens.AccessToken, ClientIp, CancellationToken.None);
        if (projects.Value is not { } account)
        {
            await identity.EndSessionAsync(tokens, null, ClientIp, time, logger);
            return projects.Status == IdentityStatus.Refused ? RejectCredentials() : StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var session = new GatewaySession(account.UserId, account.Email, account.Name, account.IsAdmin,
            tokens.AccessToken, tokens.AccessExpiresAt, tokens.RefreshToken, account.Projects, CheckedAt: now, CreatedAt: now);
        GatewaySession? previous = null;
        try
        {
            // Página fechada no meio: ninguém receberia o cookie. O catch encerra a sessão do Identity, e a anterior continua.
            HttpContext.RequestAborted.ThrowIfCancellationRequested();
            if (SessionCookie.Read(Request) is { } oldCookie)
            {
                previous = await sessions.GetAsync(oldCookie, CancellationToken.None);
                await sessions.DeleteAsync(oldCookie, CancellationToken.None);
            }

            SessionCookie.Write(Response, settings, await sessions.CreateAsync(session, CancellationToken.None));
        }
        catch
        {
            await identity.EndSessionAsync(tokens, account.UserId, ClientIp, time, logger);
            throw;
        }
        finally
        {
            if (previous != null)
            {
                await identity.EndSessionAsync(new(previous.AccessToken, previous.AccessExpiresAt, previous.RefreshToken), previous.UserId,
                    ClientIp, time, logger);
            }
        }

        return Follow(session);
    }

    /// <summary>
    /// O destino pedido, se for um só e de um projeto da pessoa; senão, o portal, com aviso se havia um pedido.
    /// </summary>
    private RedirectResult Follow(GatewaySession session) =>
        StringValues.IsNullOrEmpty(Voltar)
            ? Redirect("/")
            : Redirect(ReturnUrl.Resolve(Voltar.Count == 1 ? Voltar[0] : null, session.Projects, settings.CookieDomain)?.AbsoluteUri ?? "/?aviso=endereco");

    /// <summary>Uma resposta só para senha errada e conta inexistente, travada, bloqueada ou suspensa (AC-002.4).</summary>
    private PageResult RejectCredentials() =>
        Reject(StatusCodes.Status401Unauthorized, "E-mail ou senha incorretos, ou conta bloqueada no momento. Confira e tente de novo.");

    private PageResult Reject(int status, string error)
    {
        Erro = error;
        Response.StatusCode = status;
        return Page();
    }
}
