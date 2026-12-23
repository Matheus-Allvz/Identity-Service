using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>
/// As telas de quem já entrou (REQ-006). A sessão é conferida com o Identity a cada pedido, e a conta em que se mexe é a dela:
/// nenhum formulário diz de quem é.
/// </summary>
public abstract class ContaPageModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier,
    AccountChanges changes, IIdentityClient identity) : AccessPageModel(antiforgery, settings)
{
    public const string AdministradorNaoDesliga =
        "Administrador não pode desligar o segundo fator: a conta dele abre todos os projetos e as contas de todo mundo.";

    protected const string ChangeMayHaveHappened = " A mudança pode já ter valido: confira em Minha conta antes de repetir.";

    protected IIdentityClient Identity => identity;
    protected AccountChanges Changes => changes;

    /// <summary>A sessão conferida agora; nula só quando a resposta não é a tela.</summary>
    public GatewaySession Sessao { get; private set; } = null!;

    /// <summary>Os códigos de recuperação recém-criados, mostrados só na resposta do envio.</summary>
    public IReadOnlyList<string>? CodigosDeRecuperacao { get; private set; }

    /// <summary>A senha temporária recém-gerada para outra pessoa, mostrada só na resposta do envio.</summary>
    public TemporaryPassword? SenhaTemporaria { get; private set; }

    /// <summary>O que dizer quando o Identity recusa por excesso de envios.</summary>
    protected virtual string LimitReached => "Muitos envios com código. Espere 15 minutos e tente de novo."
        + (Sessao.MfaEnabled ? " Se continuar, use um código de recuperação." : "");

    protected string Cookie => SessionCookie.Read(Request)!;

    /// <summary>Para onde o login volta: um dos <see cref="AccessPageModel.AccountPaths"/>.</summary>
    protected virtual string LoginReturn => Path;

    // Da rota, e não do endereço, que tem mais de uma grafia.
    protected string Path => "/" + PageContext.ActionDescriptor.AttributeRouteInfo!.Template;

    /// <summary>Nulo: a pessoa pode seguir. Senão, o login, com volta para cá, ou o erro do Identity fora.</summary>
    protected virtual async Task<IActionResult?> EnterAsync()
    {
        var sent = HttpMethods.IsPost(Request.Method);
        var (session, unavailable) = await verifier.VerifyAsync(HttpContext, always: true);
        if (session == null && !unavailable)
        {
            return Redirect($"/entrar?{(sent ? "aviso=sessao-terminada&" : "")}voltar={Uri.EscapeDataString(LoginReturn)}");
        }

        Sessao = session!;
        return session is { FailedAt: null } ? null
            : sent && session != null ? Reject(StatusCodes.Status503ServiceUnavailable, Unavailable)
            : StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>
    /// Recebe um envio. Um por vez em cada assunto: o repetido espera o primeiro e recebe a mesma resposta, porque o código só
    /// vale uma vez e o Identity mostra os de recuperação uma vez.
    /// </summary>
    protected async Task<IActionResult> SubmitAsync(
        AccountSubject subject, string[] fields, Func<IFormCollection, AccountChange, byte[], Task<IActionResult>> act)
    {
        if (await ReadFormAsync() is not { } form)
        {
            return await EnterAsync() ?? Page();
        }

        var cookie = SessionCookie.Read(Request);
        var change = cookie == null ? null : changes.Enter(cookie, subject);
        try
        {
            var elsewhere = await EnterAsync();
            change ??= elsewhere == null ? changes.EnterOrStart(cookie!, subject) : null;
            if (change == null)
            {
                return elsewhere!;
            }

            await change.Turn.WaitAsync(HttpContext.RequestAborted);
            try
            {
                // O token do formulário muda a cada vez que a tela abre: quem volta a ela e pede outro código não é envio repetido.
                var print = AccountChanges.Fingerprint([Path, .. RouteData.Values.OrderBy(v => v.Key).Select(v => v.Value?.ToString()), form["__RequestVerificationToken"], .. fields.Select(f => (string?)form[f])]);
                if (change.Repeated(print) is { } first && MayRepeat(change, first, elsewhere == null))
                {
                    return Deliver(change, first);
                }

                return elsewhere ?? await act(form, change, print);
            }
            finally
            {
                change.Turn.Release();
            }
        }
        finally
        {
            if (change != null)
            {
                changes.Leave(change);
            }
        }

        // Os códigos e a senha temporária, só com a sessão de pé e para quem enviou a senha: ela está no próprio envio ou, no cadastro
        // do aparelho, no cookie dado por ela. A temporária de conta comum não pede senha, e o painel exige que ainda administre. Para onde ir, também para o repetido do envio que encerrou a sessão; no painel, nenhum a
        // encerra, e quem deixou de administrar recebe o 403.
        bool MayRepeat(AccountChange change, ChangeAnswer first, bool entered) => first is { RecoveryCodes: null, Password: null }
            ? entered || subject != AccountSubject.Panel
            : entered && changes.Find(cookie!, subject) == change && (subject != AccountSubject.Device || AccountChanges.HasCookie(Request, change));
    }

    protected IActionResult Accept(AccountChange change, byte[] print, ChangeAnswer answer, DateTimeOffset? expiresAt = null)
    {
        changes.Accept(change, print, answer, expiresAt);
        return Deliver(change, answer);
    }

    private IActionResult Deliver(AccountChange change, ChangeAnswer answer)
    {
        // Só há cadastro aberto na resposta do envio que o começou, com a senha, ou na do repetido dele.
        if (change.Enrollment != null)
        {
            AccountChanges.GiveCookie(Response, change);
        }

        (CodigosDeRecuperacao, SenhaTemporaria) = (answer.RecoveryCodes, answer.Password);
        return answer.Destination is { } destination ? Redirect(destination) : Page();
    }

    /// <summary>A recusa pelo <c>code</c>: errar a senha ou o código fica na tela; sessão encerrada em outro lugar vai ao login.</summary>
    /// <param name="hint">O que dizer a mais quando a resposta se perdeu.</param>
    protected async Task<IActionResult> RefuseAsync(IdentityStatus status, string? code, string hint = "") => code switch
    {
        IdentityClient.LimitReached => Reject(StatusCodes.Status429TooManyRequests, LimitReached),
        IdentityClient.ProtectedAccount => Reject(StatusCodes.Status409Conflict, AdministradorNaoDesliga),
        // Senha fora da regra é senha errada.
        IdentityClient.WrongPassword or IdentityClient.InvalidFormat => Reject(StatusCodes.Status401Unauthorized,
            "Senha incorreta, ou conta bloqueada no momento. Confira e tente de novo.", "Senha"),
        IdentityClient.WrongCode => Reject(StatusCodes.Status401Unauthorized, WrongCode, "Codigo"),
        _ when status == IdentityStatus.Unavailable => Reject(StatusCodes.Status503ServiceUnavailable, Unavailable + hint),
        _ => await EnterAsync() ?? Reject(StatusCodes.Status503ServiceUnavailable, Unavailable)
    };

    /// <summary>A recusa do primeiro destes campos que veio em branco, sem gastar um envio ao Identity; nula se não há.</summary>
    protected IActionResult? RejectBlank(IFormCollection form, params string[] fields) => fields.FirstOrDefault(f => IsBlank(f, form[f])) switch
    {
        null => null,
        "Senha" => Reject(StatusCodes.Status422UnprocessableEntity, "Digite a senha.", "Senha"),
        "Email" => Reject(StatusCodes.Status422UnprocessableEntity, "Digite o e-mail.", "Email"),
        var field => Reject(StatusCodes.Status422UnprocessableEntity, "Digite o código.", field)
    };

    private static bool IsBlank(string field, string? typed) =>
        field == "Codigo" ? CleanCode(typed).Length == 0 : string.IsNullOrWhiteSpace(typed);
}
