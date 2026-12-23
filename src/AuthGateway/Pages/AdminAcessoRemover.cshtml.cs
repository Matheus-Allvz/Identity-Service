using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>A confirmação da remoção de um acesso (EP-53). Volta à tela de onde veio: a ficha ou, com <c>?de=projeto</c>, o projeto.</summary>
public class AdminAcessoRemoverModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminAcessoPageModel(antiforgery, settings, verifier, changes, identity)
{
    [FromRoute]
    public Guid Id { get; set; }

    [FromRoute(Name = "projeto")]
    public Guid ProjetoId { get; set; }

    public Person? Pessoa { get; private set; }
    public AdminProject? Projeto { get; private set; }

    /// <summary>O papel que vale agora; nulo se o acesso já não existe.</summary>
    public string? Papel => Pessoa?.Access.GetValueOrDefault(Projeto!.Slug);

    /// <summary>O papel que a pessoa viu ao abrir a tela; depois de um conflito, o que ela mostra agora.</summary>
    public string? PapelVisto => AcessoMudou ? Papel : Valor("Visto", Papel);

    public string Volta => Request.Query["de"] == "projeto" ? $"{Projects}/{ProjetoId:D}" : $"{People}/{Id:D}";

    protected override async Task<IActionResult?> EnterAsync() =>
        await base.EnterAsync() ?? await LoadPeopleAsync() ?? await LoadProjectsAsync()
        ?? ((Pessoa = Pessoas.FirstOrDefault(p => p.Id == Id)) == null || (Projeto = Projetos.FirstOrDefault(p => p.Id == ProjetoId)) == null ? NotFound() : null);

    // Sem acesso, não há o que confirmar.
    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? (Papel == null ? Redirect(Volta) : Page());

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Panel, ["Visto"], async (form, change, print) =>
    {
        // Já removido, por outra pessoa ou por um envio cuja resposta se perdeu: a resposta é a mesma.
        if (Papel != null)
        {
            if (RefuseChanged(Pessoa!, Projeto!, form["Visto"]) is { } changed)
            {
                return changed;
            }

            var answer = await Identity.RemoveAccessAsync(Sessao, ProjetoId, Id, ClientIp);
            if (answer.Status != IdentityStatus.Ok)
            {
                return await RefuseAccessAsync(answer);
            }
        }

        return Accept(change, print, new(Volta + "?aviso=removido" + Kept(Pessoa!)));
    });
}
