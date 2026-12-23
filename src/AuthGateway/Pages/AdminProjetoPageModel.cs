using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>O que as telas de criar, editar e suspender um projeto têm em comum (EP-52).</summary>
public abstract class AdminProjetoPageModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier,
    AccountChanges changes, IIdentityClient identity) : AdminPageModel(antiforgery, settings, verifier, changes, identity)
{
    private const string MayHaveHappened = " A mudança pode já ter valido: confira na lista de projetos antes de repetir.";

    /// <summary>O projeto do endereço, como está salvo; nulo na criação e quando o Identity não respondeu.</summary>
    public AdminProject? Projeto { get; private set; }

    /// <summary>O domínio em que o login funciona, para as dicas.</summary>
    public string Dominio => Settings.CookieDomain;

    /// <summary>O cursor começa no primeiro campo quando a tela é só o formulário.</summary>
    public bool SoFormulario => Projeto == null;

    protected static string UrlOf(AdminProject project, string? aviso = null) =>
        $"{Projects}/{project.Id:D}" + (aviso == null ? "" : "?aviso=" + aviso);

    /// <summary>O que a pessoa digitou neste campo ou, se ele não veio, o que está salvo.</summary>
    public string? Valor(string campo, string? salvo) =>
        HttpMethods.IsPost(Request.Method) && Request.Form.TryGetValue(campo, out var typed) ? typed.ToString() : salvo;

    /// <summary>Preenche <see cref="Projeto"/>. O endereço só é procurado depois de saber que a pessoa administra.</summary>
    protected async Task<IActionResult?> LoadProjectAsync(Guid id) =>
        await LoadProjectsAsync() ?? ((Projeto = Projetos.FirstOrDefault(p => p.Id == id)) == null ? NotFound() : null);

    /// <summary>Os dados enviados; nulos se a ordem não é um número, com a recusa pronta. O resto quem confere é o Identity.</summary>
    protected ProjectData? ReadData(IFormCollection form)
    {
        var typed = form["Ordem"].ToString().Trim();
        var order = 0;
        if (typed.Length > 0 && !int.TryParse(typed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out order))
        {
            Reject(StatusCodes.Status422UnprocessableEntity, InvalidOrder, "Ordem");
            return null;
        }

        return new(form["Nome"].ToString().Trim(), form["Endereco"].ToString().Trim(), form["Icone"].ToString().Trim(), order);
    }

    /// <summary>
    /// A recusa do endereço que o Identity aceitaria: fora do domínio do portal, onde o login não funciona e para onde uma
    /// sessão de administrador roubada mandaria todo mundo, ou com host e porta de outro projeto, porque é por eles que o Caddy e
    /// o <c>voltar</c> separam os projetos. Nula se ele serve.
    /// </summary>
    // ponytail: o repetido é conferido na lista recém-lida; com vários administradores ao mesmo tempo, índice único no Identity.
    protected IActionResult? RefuseUrl(string url, string slug)
    {
        if (CaddySite.Address(url, Settings) is not { } address)
        {
            return Reject(StatusCodes.Status422UnprocessableEntity, InvalidUrl, "Endereco");
        }

        var same = Projetos.FirstOrDefault(p => p.Slug != slug && CaddySite.Address(p.Data.Url, Settings) == address);
        return same == null ? null : Reject(StatusCodes.Status409Conflict,
            $"{address} já é do projeto {same.Data.Name}. Cada projeto precisa do próprio domínio.", "Endereco");
    }

    protected async Task<IActionResult> RefuseProjectAsync(IdentityResult<AdminProject> answer) => (answer.Code, answer.Field) switch
    {
        (IdentityClient.AlreadyInUse, _) => Reject(StatusCodes.Status409Conflict, "Este identificador já é de outro projeto. Escolha outro.", "Slug"),
        (IdentityClient.InvalidRequest, "slug") => Invalid("Use de 2 a 40 letras minúsculas sem acento, números ou hífens, sem hífen no começo.", "Slug"),
        (IdentityClient.InvalidRequest, "name") => Invalid("Use de 2 a 160 caracteres, sem caracteres invisíveis.", "Nome"),
        (IdentityClient.InvalidRequest, "url") => Invalid(InvalidUrl, "Endereco"),
        (IdentityClient.InvalidRequest, "icon") => Invalid("Use até 64 caracteres, sem caracteres invisíveis.", "Icone"),
        (IdentityClient.InvalidRequest, "sort_order") => Invalid(InvalidOrder, "Ordem"),
        (IdentityClient.InvalidRequest, _) => Invalid("Os dados não foram aceitos, e nada foi salvo. Confira os campos e tente de novo.", null),
        _ => await RefuseAsync(answer.Status, answer.Code, MayHaveHappened)
    };

    private const string InvalidOrder = "Use um número inteiro, como 10 ou -1.";

    private string InvalidUrl =>
        $"Use um endereço completo, com https:// no começo e dentro de {Dominio}, sem espaço nem #. O do próprio portal não serve.";

    private PageResult Invalid(string error, string? field) => Reject(StatusCodes.Status422UnprocessableEntity, error, field);

    /// <summary>A impressão do que está salvo, para notar a mudança feita por outra pessoa enquanto a tela estava aberta.</summary>
    protected static string VersionOf(AdminProject project) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(project.Data)));
}
