using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Um projeto: editar, reativar e o trecho do Caddy (EP-52). Suspender tem tela própria, porque tira o acesso de todos.</summary>
public class AdminProjetoModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminProjetoPageModel(antiforgery, settings, verifier, changes, identity)
{
    [FromRoute]
    public Guid Id { get; set; }

    /// <summary>Outra pessoa mudou o projeto enquanto esta tela estava aberta: ela mostra o que ficou salvo.</summary>
    public bool Mudou { get; private set; }

    /// <summary>
    /// O que a pessoa viu salvo. Depois de um erro continua a de antes, senão a mudança de outra pessoa passaria por vista; só
    /// avança quando a tela a mostra.
    /// </summary>
    public string? Versao => Projeto == null || !Mudou ? Valor("Versao", Projeto == null ? null : VersionOf(Projeto)) : VersionOf(Projeto);

    /// <summary>O bloco do que está salvo, nunca do que foi digitado; nulo se o endereço não serve para o login.</summary>
    public string? Trecho => Projeto == null ? null : CaddySite.Snippet(Projeto.Slug, Projeto.Data.Url, Settings);

    /// <summary>O aviso pedido no endereço, se for um destes: o texto nunca vem de fora.</summary>
    public string? Aviso => Request.Query["aviso"].ToString() switch
    {
        "criado" => "Projeto criado. Para colocá-lo atrás do login, leve o trecho abaixo ao Caddy.",
        "salvo" => "Alterações salvas. O portal as mostra em até um minuto. Se o endereço mudou, atualize também o Caddy.",
        "suspenso" => "Projeto suspenso. Quem estava nele perde o acesso em até um minuto.",
        "reativado" => "Projeto reativado. Quem tinha acesso volta a entrar em até um minuto.",
        _ => null
    };

    protected override async Task<IActionResult?> EnterAsync() => await base.EnterAsync() ?? await LoadProjectAsync(Id);

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Project, ["Acao", "Nome", "Endereco", "Icone", "Ordem", "Versao"], async (form, change, print) =>
    {
        var project = Projeto!;
        if (form["Acao"] == "reativar")
        {
            var status = await Identity.SetProjectStatusAsync(Sessao, project.Id, active: true, ClientIp);
            return status.Status == IdentityStatus.Ok ? Accept(change, print, new(UrlOf(project, "reativado"))) : await RefuseProjectAsync(status);
        }

        if (ReadData(form) is not { } data)
        {
            return Page();
        }

        // Já está assim: nada mudou, ou a resposta de um envio anterior se perdeu.
        if (data == project.Data)
        {
            return Accept(change, print, new(UrlOf(project, "salvo")));
        }

        // ponytail: entre esta leitura e a gravação cabe outra mudança, por milissegundos; se incomodar, versão no PATCH do Identity.
        if (form["Versao"] != VersionOf(project))
        {
            Mudou = true;
            return Reject(StatusCodes.Status409Conflict,
                "Outra pessoa mudou este projeto depois que você abriu a tela, e o que você digitou não foi salvo. Confira o que está salvo agora; se salvar de novo, vale o que está nos campos.");
        }

        if (data.Url != project.Data.Url && RefuseUrl(data.Url, project.Slug) is { } refused)
        {
            return refused;
        }

        var answer = await Identity.UpdateProjectAsync(Sessao, project, data, ClientIp);
        return answer.Status == IdentityStatus.Ok ? Accept(change, print, new(UrlOf(project, "salvo"))) : await RefuseProjectAsync(answer);
    });
}
