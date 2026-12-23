using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Cadastra um projeto (EP-52).</summary>
public class AdminProjetoNovoModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminProjetoPageModel(antiforgery, settings, verifier, changes, identity)
{
    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Panel, ["Slug", "Nome", "Endereco", "Icone", "Ordem"], async (form, change, print) =>
    {
        var slug = form["Slug"].ToString().Trim();
        if (ReadData(form) is not { } data)
        {
            return Page();
        }

        if (await LoadProjectsAsync() is { } elsewhere)
        {
            return elsewhere;
        }

        // Já existe com estes dados: a resposta de um envio anterior se perdeu ou, se está suspenso, ele é mais antigo que isso.
        if (Projetos.FirstOrDefault(p => p.Slug == slug && p.Data == data) is { } same)
        {
            return Accept(change, print, new(UrlOf(same, same.Active ? "criado" : "ja-suspenso")));
        }

        if (RefuseUrl(data.Url, slug) is { } refused)
        {
            return refused;
        }

        var answer = await Identity.CreateProjectAsync(Sessao, slug, data, ClientIp);
        return answer.Value is { } project ? Accept(change, print, new(UrlOf(project, "criado"))) : await RefuseProjectAsync(answer);
    });
}
