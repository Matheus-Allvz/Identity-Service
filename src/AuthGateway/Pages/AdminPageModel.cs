using System.Security.Cryptography;
using System.Text.Json;
using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>
/// As telas do painel (REQ-005), só para administrador. Quem decide é o Identity, a cada chamada; aqui o papel é conferido
/// antes de tudo, para quem não administra receber sempre o mesmo <c>403</c>, exista ou não o que pediu.
/// </summary>
public abstract class AdminPageModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier,
    AccountChanges changes, IIdentityClient identity) : ContaPageModel(antiforgery, settings, verifier, changes, identity)
{
    public const string Projects = "/admin/projetos";
    public const string People = "/admin/pessoas";

    protected const string CheckFirst = " A mudança pode já ter valido: confira antes de repetir.";
    protected const string InvalidName = "Use de 2 a 160 caracteres, sem caracteres invisíveis.";

    private static readonly object NotAdminKey = new();

    /// <summary>O <c>403</c> foi por a pessoa não administrar o portal.</summary>
    public static bool IsNotAdmin(HttpContext context) => context.Items.ContainsKey(NotAdminKey);

    /// <summary>Todos os projetos, inclusive os suspensos.</summary>
    public IReadOnlyList<AdminProject> Projetos { get; private set; } = [];

    /// <summary>Todas as contas, menos as excluídas.</summary>
    public IReadOnlyList<Person> Pessoas { get; private set; } = [];

    /// <summary>As contas excluídas que dá para restaurar, depois de <see cref="LoadDeletedAsync"/>.</summary>
    public IReadOnlyList<DeletedPerson> Excluidas { get; private set; } = [];

    /// <summary>O login só volta a endereços fixos: a lista, e não a tela de um projeto ou de uma pessoa.</summary>
    protected override string LoginReturn => Path.StartsWith(People, StringComparison.Ordinal) ? People : Projects;

    /// <summary>O campo veio no envio?</summary>
    public bool Digitou(string campo) => HttpMethods.IsPost(Request.Method) && Request.Form.ContainsKey(campo);

    /// <summary>O que a pessoa digitou neste campo ou, se ele não veio, o que está salvo.</summary>
    public string? Valor(string campo, string? salvo) => Digitou(campo) ? Request.Form[campo].ToString() : salvo;

    /// <summary>A impressão do que está salvo, para notar a mudança feita por outra pessoa enquanto a tela estava aberta.</summary>
    protected static string VersionOf<T>(T saved) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(saved)));

    protected static string UrlOf(Person person, string? aviso = null) => $"{People}/{person.Id:D}" + (aviso == null ? "" : "?aviso=" + aviso);

    protected override Task<IActionResult?> EnterAsync() => EnterAsAdminAsync();

    private async Task<IActionResult?> EnterAsAdminAsync()
    {
        var elsewhere = await base.EnterAsync();
        if (Sessao is not { IsAdmin: false })
        {
            return elsewhere;
        }

        HttpContext.Items[NotAdminKey] = true;
        return StatusCode(StatusCodes.Status403Forbidden);
    }

    /// <summary>Nulo: os projetos estão em <see cref="Projetos"/>. Senão, a resposta a dar.</summary>
    protected async Task<IActionResult?> LoadProjectsAsync()
    {
        var answer = await Identity.ListProjectsAsync(Sessao, ClientIp, HttpContext.RequestAborted);
        Projetos = answer.Value ?? [];
        return answer.Value == null ? await WithoutListAsync(answer.Status) : null;
    }

    /// <summary>Nulo: as contas estão em <see cref="Pessoas"/>. Senão, a resposta a dar.</summary>
    protected async Task<IActionResult?> LoadPeopleAsync()
    {
        var answer = await Identity.ListPeopleAsync(Sessao, ClientIp, HttpContext.RequestAborted);
        Pessoas = answer.Value ?? [];
        return answer.Value == null ? await WithoutListAsync(answer.Status) : null;
    }

    /// <summary>Nulo: as contas estão em <see cref="Excluidas"/>. Senão, a resposta a dar.</summary>
    protected async Task<IActionResult?> LoadDeletedAsync()
    {
        var answer = await Identity.ListDeletedPeopleAsync(Sessao, ClientIp, HttpContext.RequestAborted);
        Excluidas = answer.Value ?? [];
        return answer.Value == null ? await WithoutListAsync(answer.Status) : null;
    }

    protected async Task<IActionResult> WithoutListAsync(IdentityStatus status)
    {
        // Recusado: a sessão caiu, ou o papel mudou, depois de conferidos. Não pelo EnterAsync, que nas telas de um item volta aqui.
        var elsewhere = status == IdentityStatus.Refused ? await EnterAsAdminAsync() : null;
        return elsewhere ?? (HttpMethods.IsPost(Request.Method)
            ? Reject(StatusCodes.Status503ServiceUnavailable, Unavailable)
            : StatusCode(StatusCodes.Status503ServiceUnavailable));
    }
}
