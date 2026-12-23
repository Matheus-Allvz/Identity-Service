using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Um projeto: editar, reativar, quem tem acesso e o trecho do Caddy (EP-52 e EP-53). Suspender tem tela própria, porque tira o acesso de todos.</summary>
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
    public string? Versao => Projeto == null || !Mudou ? Valor("Versao", Projeto == null ? null : VersionOf(Projeto.Data)) : VersionOf(Projeto.Data);

    /// <summary>O bloco do que está salvo, nunca do que foi digitado; nulo se o endereço não serve para o login.</summary>
    public string? Trecho => Projeto == null ? null : CaddySite.Snippet(Projeto.Slug, Projeto.Data.Url, Settings);

    /// <summary>O aviso pedido no endereço, se for um destes: o texto nunca vem de fora.</summary>
    public string? Aviso => Request.Query["aviso"].ToString() switch
    {
        "criado" => "Projeto criado. Para colocá-lo atrás do login, leve o trecho abaixo ao Caddy.",
        "ja-suspenso" => "Este projeto já existe com estes mesmos dados, e está suspenso: ninguém entra nele. Para voltar a usá-lo, escolha Reativar o projeto, em Situação, no fim desta tela.",
        "salvo" => "Alterações salvas. O portal as mostra em até um minuto. Se o endereço mudou, atualize também o Caddy.",
        "suspenso" => "Projeto suspenso. Quem estava nele perde o acesso em até um minuto.",
        "acesso" => "Acesso salvo. Ele vale em até um minuto.",
        "removido" => "Acesso removido. Ele para de valer em até um minuto.",
        "reativado" => "Projeto reativado. Quem tinha acesso volta a entrar em até um minuto.",
        _ => null
    };

    public override IReadOnlyList<Acesso> Acessos => Projeto == null ? [] :
        [.. Pessoas.Where(p => p.Access.ContainsKey(Projeto.Slug)).Select(p => new Acesso(p.Id, p.Name, UrlOf(p),
            (p.Status == PersonStatus.Suspended ? "Suspensa · " : "") + (p.IsAdmin ? "Administra o portal · " : "") + p.Email,
            p.Access[Projeto.Slug], UrlToRemove(p, Projeto) + "?de=projeto"))];

    public override IReadOnlyList<(string Valor, string Texto)> ParaLiberar => Projeto == null ? [] :
        [.. Pessoas.Where(p => !p.Access.ContainsKey(Projeto.Slug)).Select(p => (p.Id.ToString(), $"{p.Name} ({p.Email}{(p.IsAdmin ? ", administra o portal" : "")})"))];

    protected override async Task<IActionResult?> EnterAsync() => await base.EnterAsync() ?? await LoadProjectAsync(Id) ?? await LoadPeopleAsync();

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Panel, ["Acao", "Nome", "Endereco", "Icone", "Ordem", "Versao", .. AccessFields], async (form, change, print) =>
    {
        var project = Projeto!;
        if (form["Acao"].ToString() is Grant or ChangeRole)
        {
            return await SetAccessAsync(FindPerson(form["Alvo"]), project, "Escolha uma pessoa da lista.", UrlOf(project, "acesso"), form, change, print);
        }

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
        if (form["Versao"] != VersionOf(project.Data))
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
