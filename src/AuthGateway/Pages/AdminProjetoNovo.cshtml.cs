using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Cadastra um projeto (EP-52).</summary>
public class AdminProjetoNovoModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminProjetoPageModel(antiforgery, settings, verifier, changes, identity)
{
    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Project, ["Slug", "Nome", "Endereco", "Icone", "Ordem"], async (form, change, print) =>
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

        if (RefuseUrl(data.Url, slug) is { } refused)
        {
            return refused;
        }

        var answer = await Identity.CreateProjectAsync(Sessao, slug, data, ClientIp);
        return answer.Value is { } project ? Accept(change, print, new(UrlOf(project, "criado"))) : await RefuseProjectAsync(answer);
    });
}
