using System.Globalization;
using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>A conta de quem entrou: o que ela tem e as sessões abertas (EP-40, EP-41).</summary>
public class ContaModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity, BrowserSession browser) : ContaPageModel(antiforgery, settings, verifier, changes, identity)
{
    /// <summary>A atual primeiro; depois, a usada por último.</summary>
    public IReadOnlyList<OpenSession> Sessoes { get; private set; } = [];

    /// <summary>O aviso pedido no endereço, se for um destes: o texto nunca vem de fora.</summary>
    public string? Aviso => Request.Query["aviso"].ToString() switch
    {
        "sessao-encerrada" => "Essa sessão não está mais aberta. Um projeto que ela tinha aberto para de responder em até um minuto.",
        "segundo-fator-desligado" => "Segundo fator desligado. A partir de agora, só a senha protege a sua conta.",
        "cadastro-vencido" => "O cadastro do aplicativo venceu ou já terminou. Se o segundo fator não está como você queria, comece de novo.",
        "codigos-esgotados" => "Foram códigos errados demais, e o cadastro do aplicativo foi cancelado. Comece de novo.",
        "aparelho-incerto" => "Não deu para saber se o aplicativo novo ficou cadastrado. Gere novos códigos de recuperação com o código dele; "
            + "se não for aceito, vale o que havia antes, e você pode começar de novo.",
        _ => null
    };

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? await LoadAsync() ?? Page();

    public async Task<IActionResult> OnPostAsync()
    {
        var form = await ReadFormAsync();
        if (await EnterAsync() is { } elsewhere)
        {
            return elsewhere;
        }

        // Só o que está na lista da própria conta: o administrador poderia encerrar, no Identity, a sessão de qualquer pessoa.
        if (await LoadAsync() is { } failed)
        {
            return failed;
        }

        if (form == null)
        {
            return Page();
        }

        if (Guid.TryParse(form["Sessao"], out var id) && Sessoes.FirstOrDefault(s => s.Id == id) is { } session)
        {
            if (session.Current)
            {
                await browser.CloseAsync(HttpContext);
                return Redirect("/entrar");
            }

            var answer = await Identity.RevokeSessionAsync(Sessao, id, ClientIp);
            // Desconhecida: caiu entre a lista e o pedido.
            if (answer.Status != IdentityStatus.Ok && answer.Code != IdentityClient.UnknownSession)
            {
                return await RefuseAsync(answer.Status, answer.Code);
            }
        }

        return Redirect("/conta?aviso=sessao-encerrada");
    }

    private async Task<IActionResult?> LoadAsync()
    {
        var answer = await Identity.GetSessionsAsync(Sessao, ClientIp, HttpContext.RequestAborted);
        if (answer.Value is { } sessions)
        {
            Sessoes = [.. sessions.OrderByDescending(s => s.Current).ThenByDescending(s => s.LastUsedAt)];
            return null;
        }

        return answer.Status == IdentityStatus.Refused && await EnterAsync() is { } elsewhere
            ? elsewhere
            : StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    // ponytail: horário de Brasília fixo, porque sem JavaScript o servidor não sabe o fuso; se houver gente em outro, gravar na conta.
    public static string Hora(DateTimeOffset instante) =>
        instante.ToOffset(TimeSpan.FromHours(-3)).ToString("dd/MM/yyyy 'às' HH:mm", CultureInfo.InvariantCulture);
}
