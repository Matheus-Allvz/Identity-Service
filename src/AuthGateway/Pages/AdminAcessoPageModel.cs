using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Um acesso na lista da ficha ou do projeto: o alvo é o que varia nela, o projeto ou a pessoa.</summary>
/// <param name="SemEfeito">A pessoa administra o portal, e entra em todos os projetos ativos com ou sem este acesso.</param>
public sealed record Acesso(Guid Alvo, string Nome, string Tela, string Detalhe, string Papel, string Remover, bool SemEfeito);

/// <summary>
/// Quem entra em cada projeto (EP-53). A ficha da pessoa e a tela do projeto mostram e mudam a mesma coisa, cada uma pelo seu
/// lado, com os mesmos formulários (<c>_Acessos.cshtml</c>).
/// </summary>
public abstract class AdminAcessoPageModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier,
    AccountChanges changes, IIdentityClient identity) : AdminPageModel(antiforgery, settings, verifier, changes, identity)
{
    protected const string CheckFirst = " A mudança pode já ter valido: confira antes de repetir.";
    protected const string Grant = "liberar", ChangeRole = "papel";
    protected static readonly string[] AccessFields = ["Alvo", "Papel", "Visto"];

    public static readonly IReadOnlyList<(string Valor, string Texto)> Papeis = [("USER", "Usuário"), ("ADMIN", "Administrador")];

    /// <summary>O que dizer depois de mudar um acesso; nulo se o aviso pedido é outro.</summary>
    protected static string? AvisoDeAcesso(string? aviso) => aviso switch
    {
        "acesso" => "Acesso salvo. Ele vale em até um minuto.",
        "removido" => "Acesso removido. Ele para de valer em até um minuto.",
        "acesso-guardado" => "Papel guardado. Ele não tem efeito enquanto a pessoa administra o portal, porque ela já entra em todos os projetos ativos.",
        "removido-guardado" => "Papel guardado apagado. A pessoa continua entrando em todos os projetos ativos, porque administra o portal.",
        _ => null
    };

    /// <summary>Quem já tem acesso.</summary>
    public virtual IReadOnlyList<Acesso> Acessos => [];

    /// <summary>O que falta liberar, para escolher.</summary>
    public virtual IReadOnlyList<(string Valor, string Texto)> ParaLiberar => [];

    /// <summary>Outra pessoa mudou o acesso enquanto esta tela estava aberta: ela mostra como ficou.</summary>
    protected bool AcessoMudou { get; private set; }

    public static string NomeDoPapel(string papel) => Papeis.FirstOrDefault(p => p.Valor == papel).Texto ?? papel;

    /// <summary>O que a pessoa escolheu ao liberar, para a tela do erro não perder; nulo se o envio foi outro.</summary>
    public string? Escolhido(string campo) => Valor("Acao", null) == Grant ? Valor(campo, null) : null;

    /// <summary>O papel a marcar na lista: o escolhido no envio recusado ou o que vale.</summary>
    public string PapelEscolhido(Acesso acesso) => Enviado(acesso) ? Valor("Papel", acesso.Papel)! : acesso.Papel;

    /// <summary>
    /// O papel que a pessoa viu. Depois de um erro continua o de antes, senão a mudança de outra pessoa passaria por vista; só
    /// avança quando a tela a mostra.
    /// </summary>
    public string Visto(Acesso acesso) => Enviado(acesso) && !AcessoMudou ? Valor("Visto", acesso.Papel)! : acesso.Papel;

    private bool Enviado(Acesso acesso) => Valor("Acao", null) == ChangeRole && Valor("Alvo", null) == acesso.Alvo.ToString();

    protected static string UrlOf(Person person, string? aviso = null) => $"{People}/{person.Id:D}" + (aviso == null ? "" : "?aviso=" + aviso);

    protected static string UrlOf(AdminProject project, string? aviso = null) => $"{Projects}/{project.Id:D}" + (aviso == null ? "" : "?aviso=" + aviso);

    protected static string UrlToRemove(Person person, AdminProject project) => $"{People}/{person.Id:D}/projetos/{project.Id:D}/remover";

    protected AdminProject? FindProject(string? id) => Projetos.FirstOrDefault(p => p.Id.ToString() == id);

    protected Person? FindPerson(string? id) => Pessoas.FirstOrDefault(p => p.Id.ToString() == id);

    /// <summary>Libera ou troca o papel. Quem já entra com ele recebe a mesma resposta.</summary>
    /// <param name="missing">O que dizer se o alvo não foi escolhido ou deixou de existir.</param>
    /// <param name="back">A tela que mostra o resultado.</param>
    protected async Task<IActionResult> SetAccessAsync(
        Person? person, AdminProject? project, string missing, string back, IFormCollection form, AccountChange change, byte[] print)
    {
        var first = form["Acao"] == Grant && ParaLiberar.Count > 0;
        if (person == null || project == null)
        {
            return Reject(StatusCodes.Status422UnprocessableEntity, missing, first ? "Alvo" : null);
        }

        var role = form["Papel"].ToString();
        if (Papeis.All(p => p.Valor != role))
        {
            return Reject(StatusCodes.Status422UnprocessableEntity, "Escolha o papel.", first ? "Papel" : null);
        }

        // Já está assim: nada mudou, ou a resposta de um envio anterior se perdeu.
        if (person.Access.GetValueOrDefault(project.Slug) != role)
        {
            if (RefuseChanged(person, project, form["Visto"]) is { } changed)
            {
                return changed;
            }

            var answer = await Identity.SetAccessAsync(Sessao, project.Id, person.Id, role, ClientIp);
            if (answer.Status != IdentityStatus.Ok)
            {
                return await RefuseAccessAsync(answer);
            }
        }

        return Accept(change, print, new(back + "?aviso=acesso" + Kept(person)));
    }

    /// <summary>O fim do nome do aviso quando a pessoa administra o portal.</summary>
    protected static string Kept(Person person) => person.IsAdmin ? "-guardado" : "";

    /// <summary>A recusa se o acesso não é mais o que a pessoa viu, para uma não desfazer em silêncio o que outra fez; nula se é.</summary>
    // ponytail: entre esta leitura e a gravação cabe outra mudança, por milissegundos; se incomodar, o papel visto no PUT do Identity.
    protected IActionResult? RefuseChanged(Person person, AdminProject project, string? seen)
    {
        var current = person.Access.GetValueOrDefault(project.Slug);
        if ((current ?? "") == (seen ?? ""))
        {
            return null;
        }

        AcessoMudou = true;
        var (who, what) = (person.Name, project.Data.Name);
        return Reject(StatusCodes.Status409Conflict, current == null
            ? $"Outra pessoa já tirou o acesso de {who} a {what}, e nada mais foi mudado. Para devolvê-lo, libere de novo."
            : string.IsNullOrEmpty(seen)
            ? $"{who} já tem acesso a {what}, como {NomeDoPapel(current)}, e nada foi mudado. Para trocar o papel, use a lista."
            : $"Outra pessoa mudou o papel de {who} em {what} para {NomeDoPapel(current)} depois que você abriu a tela, e nada mais foi mudado. Confira e, se ainda for o caso, envie de novo.");
    }

    /// <summary>A conta excluída no meio some da lista: a ficha dela vira página não encontrada, e a tela do projeto diz o que houve.</summary>
    protected async Task<IActionResult> RefuseAccessAsync(IdentityResult<string> answer) => answer.Code == IdentityClient.NotFound
        ? await EnterAsync() ?? Reject(StatusCodes.Status409Conflict, "Esta conta acabou de ser excluída, e nada foi mudado.")
        : await RefuseAsync(answer.Status, answer.Code, CheckFirst);
}
