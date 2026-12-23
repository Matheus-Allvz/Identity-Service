using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>O QR do aparelho novo e o primeiro código dele, que o faz valer e mostra uma vez os códigos de recuperação.</summary>
public class ContaConfirmarModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : ContaPageModel(antiforgery, settings, verifier, changes, identity)
{
    /// <summary>Quantos códigos o Identity confere por cadastro.</summary>
    private const int MaxAttempts = 5;

    public MfaEnrollment? Cadastro { get; private set; }

    // O código é do aparelho novo: um de recuperação não serve aqui.
    protected override string LimitReached => "Muitos envios com código. Espere 15 minutos e tente de novo.";

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? (Load() ? Page() : Restart("cadastro-vencido"));

    public async Task<IActionResult> OnPostAsync()
    {
        // Antes de tudo: a recusa também mostra o QR.
        if (SessionCookie.Read(Request) != null)
        {
            Load();
        }

        return await SubmitAsync(AccountSubject.Device, ["Codigo"], async (form, change, print) =>
        {
            // De novo: outro pedido pode ter terminado o cadastro enquanto este esperava a vez.
            if (!Load())
            {
                return Restart("cadastro-vencido");
            }

            if (RejectBlank(form, "Codigo") is { } blank)
            {
                return blank;
            }

            var answer = await Identity.ConfirmDeviceAsync(Sessao, CleanCode(form["Codigo"]), ClientIp);
            if (answer.Value != null)
            {
                change.Enrollment = null;
                return Accept(change, print, new(null, answer.Value));
            }

            // Sem resposta, o aparelho novo pode já valer, e todo código daria "incorreto".
            var unsure = change.Unsure;
            change.Unsure |= answer.Status == IdentityStatus.Unavailable && answer.Code != IdentityClient.LimitReached;
            // O Identity responde igual ao código errado e ao cadastro que já não serve: quem conta os envios é o gateway.
            if (answer.Code == IdentityClient.WrongCode && (unsure || ++change.Refusals >= MaxAttempts))
            {
                change.Enrollment = null;
                return Restart(unsure ? "aparelho-incerto" : "codigos-esgotados");
            }

            return await RefuseAsync(answer.Status, answer.Code, ChangeMayHaveHappened);
        });
    }

    /// <summary>Só no navegador que enviou a senha: quem tem só a sessão recebe a mesma resposta do cadastro vencido.</summary>
    private bool Load()
    {
        var change = Changes.Find(Cookie, AccountSubject.Device);
        Cadastro = change != null && AccountChanges.HasCookie(Request, change) ? change.Enrollment : null;
        return Cadastro != null;
    }

    private RedirectResult Restart(string aviso) => Redirect("/conta?aviso=" + aviso);
}
