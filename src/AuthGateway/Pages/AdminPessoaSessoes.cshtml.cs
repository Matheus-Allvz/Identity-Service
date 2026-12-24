using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>As sessões abertas de uma pessoa (EP-40, EP-41). Tela à parte da ficha: o Identity registra na auditoria quem as olhou.</summary>
public class AdminPessoaSessoesModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminPageModel(antiforgery, settings, verifier, changes, identity)
{
    [FromRoute]
    public Guid Id { get; set; }

    /// <summary>De quem são; nula quando o Identity não respondeu.</summary>
    public Person? Pessoa { get; private set; }

    /// <summary>A usada por último primeiro; nula quando o Identity não respondeu.</summary>
    public IReadOnlyList<OpenSession>? Sessoes { get; private set; }

    /// <summary>O aviso pedido no endereço, se for este: o texto nunca vem de fora.</summary>
    public string? Aviso => Request.Query["aviso"] == "encerrada" ? "Sessão encerrada. Um projeto que ela tinha aberto para de responder em até um minuto." : null;

    protected override async Task<IActionResult?> EnterAsync() => await base.EnterAsync()
        ?? (Id == Sessao.UserId ? Redirect("/conta") : null)
        ?? await LoadPeopleAsync()
        ?? ((Pessoa = Pessoas.FirstOrDefault(p => p.Id == Id)) == null ? NotFound() : null);

    public async Task<IActionResult> OnGetAsync() => await EnterAsync()
        ?? (await LoadSessionsAsync() is var status && Sessoes == null ? await WithoutListAsync(status) : Page());

    /// <summary>
    /// O envio encerra sem listar antes: sem a lista, ainda dá para tirar alguém, e só quem abre a tela a olhou. A do erro a mostra, se
    /// der.
    /// </summary>
    public override async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        if ((await next()).Result is PageResult && Pessoa != null && Sessoes == null)
        {
            await LoadSessionsAsync();
        }
    }

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Panel, ["Sessao"], async (form, change, print) =>
    {
        // Não achada: já encerrada, por outra pessoa ou por um envio cuja resposta se perdeu, ou de outra conta. A resposta é a mesma.
        if (Guid.TryParse(form["Sessao"], out var id))
        {
            var answer = await Identity.RevokePersonSessionsAsync(Sessao, Id, id, ClientIp);
            if (answer.Status != IdentityStatus.Ok && answer.Code != IdentityClient.NotFound)
            {
                return await RefuseAsync(answer.Status, answer.Code, CheckFirst);
            }
        }

        return Accept(change, print, new($"{People}/{Id:D}/sessoes?aviso=encerrada"));
    });

    private async Task<IdentityStatus> LoadSessionsAsync()
    {
        var answer = await Identity.GetPersonSessionsAsync(Sessao, Id, ClientIp, HttpContext.RequestAborted);
        Sessoes = answer.Value == null ? null : [.. answer.Value.OrderByDescending(s => s.LastUsedAt)];
        return answer.Status;
    }
}
