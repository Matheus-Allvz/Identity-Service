using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using StackExchange.Redis;

namespace AuthGateway.Pages;

/// <summary>O segundo passo do login, com o código do aparelho: conferir, em <c>/entrar/codigo</c>, ou cadastrar, em <c>/entrar/configurar</c>.</summary>
public abstract class SecondStepPageModel(IAntiforgery antiforgery, GatewaySettings settings, PendingLogins pendings,
    BrowserSession browser, IIdentityClient identity, ILogger logger) : AccessPageModel(antiforgery, settings)
{
    /// <summary>Quantos códigos o Identity confere por login; depois disso, o <c>mfa_token</c> não serve mais.</summary>
    private const int MaxAttempts = 5;

    protected const string LimitReached = "Muitos códigos enviados. Espere 15 minutos e entre de novo.";

    protected IIdentityClient Identity => identity;

    /// <summary>Os códigos de recuperação recém-criados, mostrados só na resposta do envio.</summary>
    public IReadOnlyList<string>? CodigosDeRecuperacao { get; private set; }

    /// <summary>O aparelho foi cadastrado, mas a sessão não abriu.</summary>
    public bool SemSessao { get; private set; }

    /// <summary>O login pendente deste navegador, se for desta tela; senão, para onde ir.</summary>
    protected IActionResult? Locate(bool enroll, out PendingLogin login)
    {
        login = pendings.Find(Request)!;
        return login == null ? StartOver("entrada-vencida")
            : login.Challenge.Enroll != enroll ? Redirect(To(enroll ? "/entrar/codigo" : "/entrar/configurar"))
            : null;
    }

    protected IActionResult StartOver(string? aviso = null)
    {
        pendings.Drop(HttpContext);
        return Redirect(To("/entrar", aviso));
    }

    /// <summary>
    /// Envia o código do campo. Um pedido por vez: o envio repetido do mesmo código espera o primeiro e recebe a mesma resposta,
    /// porque o código só vale uma vez e o Identity mostra os de recuperação uma vez.
    /// </summary>
    protected async Task<IActionResult> SendAsync(PendingLogin login, string? typed, string field)
    {
        // Os aplicativos mostram "123 456"; os códigos de recuperação têm hífen.
        var code = string.Concat((typed ?? "").Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)));
        if (code.Length == 0)
        {
            return Reject(StatusCodes.Status422UnprocessableEntity, "Digite o código.", field);
        }

        await login.Turn.WaitAsync(HttpContext.RequestAborted);
        try
        {
            if (login.Answer is { } first)
            {
                return first.Code == code ? Deliver(login, first) : StartOver("entrada-vencida");
            }

            // A pessoa desistiu ou esgotou as tentativas enquanto este pedido esperava.
            if (pendings.Find(Request) != login)
            {
                return StartOver("entrada-vencida");
            }

            // Sem o cancelamento do pedido, como no login: só esta resposta traz a sessão e os códigos.
            var answer = await Identity.SendCodeAsync(login.Challenge, code, ClientIp, CancellationToken.None);
            return answer.Value is { } accepted ? await FinishAsync(login, code, accepted) : Refuse(login, answer, field);
        }
        finally
        {
            login.Turn.Release();
        }
    }

    private IActionResult Refuse(PendingLogin login, IdentityResult<MfaAnswer> answer, string field)
    {
        var limited = answer.Code == IdentityClient.LimitReached;
        if (answer.Status == IdentityStatus.Unavailable && !limited)
        {
            login.Unsure = login.Challenge.Enroll;
            return Reject(StatusCodes.Status503ServiceUnavailable, Unavailable);
        }

        if (login.Unsure && !limited)
        {
            return StartOver("aparelho-incerto");
        }

        // O Identity responde igual ao código errado e ao token que já não serve: quem conta os envios é o gateway.
        if (++login.Refusals >= MaxAttempts)
        {
            return StartOver("codigos-esgotados");
        }

        return limited
            ? Reject(StatusCodes.Status429TooManyRequests, login.Challenge.Enroll ? LimitReached : LimitReached + " Se continuar, use um código de recuperação.")
            : Reject(StatusCodes.Status401Unauthorized, "Código incorreto, vencido ou já usado. Confira e tente de novo.", field);
    }

    private async Task<IActionResult> FinishAsync(PendingLogin login, string code, MfaAnswer accepted)
    {
        IdentityResult<OpenedSession> result;
        try
        {
            result = await browser.OpenAsync(HttpContext, accepted.Tokens, login.Gone);
        }
        catch (OperationCanceledException)
        {
            // Desistiu durante a chamada: a sessão que o navegador já tinha continua.
            result = new(IdentityStatus.Refused);
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            // O código já foi gasto: a pessoa ainda precisa ver os de recuperação.
            logger.LogError("Redis fora ao abrir a sessão depois do segundo fator: {Reason}.", ex.GetType().Name);
            result = new(IdentityStatus.Unavailable);
        }

        var (opened, clientIp) = (result.Value, ClientIp);
        if (opened == null && accepted.RecoveryCodes == null)
        {
            var over = StartOver("entrada-vencida");
            return result.Status == IdentityStatus.Refused ? over : StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var answer = new FirstAnswer(code, opened, accepted.RecoveryCodes);
        if (!pendings.Keep(login, answer, () => opened == null ? Task.CompletedTask : browser.DiscardAsync(opened, clientIp)) && opened != null)
        {
            // Desistiu, ou começou outro login, durante a chamada.
            await browser.DiscardAsync(opened, clientIp);
            if (accepted.RecoveryCodes == null)
            {
                return StartOver("entrada-vencida");
            }

            answer = answer with { Opened = null };
        }

        return Deliver(login, answer);
    }

    private IActionResult Deliver(PendingLogin login, FirstAnswer answer)
    {
        if (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // Ninguém recebe esta resposta. Quem repetir o envio a recebe; se ninguém repetir, a sessão é encerrada.
            return new EmptyResult();
        }

        if (answer.Opened != null)
        {
            if (!login.Deliver())
            {
                return StartOver("entrada-vencida");
            }

            SessionCookie.Write(Response, Settings, answer.Opened.Cookie);
        }

        if (answer.RecoveryCodes != null)
        {
            (CodigosDeRecuperacao, SemSessao) = (answer.RecoveryCodes, answer.Opened == null);
            return Page();
        }

        pendings.Drop(HttpContext);
        return Follow(answer.Opened!.Session);
    }
}
