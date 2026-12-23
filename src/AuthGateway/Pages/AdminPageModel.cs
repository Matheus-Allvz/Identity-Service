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

    private static readonly object NotAdminKey = new();

    /// <summary>O <c>403</c> foi por a pessoa não administrar o portal.</summary>
    public static bool IsNotAdmin(HttpContext context) => context.Items.ContainsKey(NotAdminKey);

    /// <summary>Todos os projetos, inclusive os suspensos.</summary>
    public IReadOnlyList<AdminProject> Projetos { get; private set; } = [];

    /// <summary>O login só volta a endereços fixos: a lista, e não a tela de um projeto.</summary>
    protected override string LoginReturn => Projects;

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
        if (answer.Value is { } projects)
        {
            Projetos = projects;
            return null;
        }

        // Recusado: a sessão caiu, ou o papel mudou, depois de conferidos. Não pelo EnterAsync, que nas telas de um projeto volta aqui.
        var elsewhere = answer.Status == IdentityStatus.Refused ? await EnterAsAdminAsync() : null;
        return elsewhere ?? (HttpMethods.IsPost(Request.Method)
            ? Reject(StatusCodes.Status503ServiceUnavailable, Unavailable)
            : StatusCode(StatusCodes.Status503ServiceUnavailable));
    }
}
