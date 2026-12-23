using System.Net.Http.Headers;
using System.Text;

namespace AuthGateway.Verificacao;

/// <summary>
/// <c>/verificar?projeto={slug}</c>: o Caddy chama antes de cada acesso (ADR-27 §2.7 e §2.8). Com <c>200</c>, o pedido segue
/// para o projeto com a identidade nos cabeçalhos; qualquer outra resposta vai para a pessoa, no domínio do projeto.
/// </summary>
public static class VerifyEndpoint
{
    public const string Path = "/verificar";
    private const int MaxSlugLength = 40;

    /// <summary>O limite do gateway para a primeira linha de um pedido, com método, endereço e fim de linha.</summary>
    public const int MaxRequestLine = 8 * 1024;

    public static bool Matches(PathString path) => path.StartsWithSegments(Path);

    public static async Task<IResult> HandleAsync(HttpContext context, SessionVerifier verifier, GatewaySettings settings, ILogger<Program> logger)
    {
        if (settings.IsPublicHost(context.Request.Host))
        {
            return Results.StatusCode(StatusCodes.Status404NotFound);
        }

        var (session, unavailable) = await verifier.VerifyAsync(context);
        if (unavailable)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (session == null)
        {
            // Só a navegação é levada ao login: redirecionar um envio descartaria os dados em silêncio.
            return OpenedUrl(context.Request) is { } url
                ? Results.Redirect(settings.PublicOrigin + LoginPath(url))
                : Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        var slug = context.Request.Query["projeto"];
        if (slug.Count != 1 || session.Projects.FirstOrDefault(p => p.Slug == slug[0]) is not { } project)
        {
            logger.LogWarning("Acesso negado ao projeto \"{Slug}\" para a conta {UserId}.", ForLog(slug.ToString()), session.UserId);
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var headers = context.Response.Headers;
        headers["X-Auth-Email"] = Encode(session.Email);
        headers["X-Auth-User"] = Encode(session.Name);
        headers["X-Auth-UserId"] = session.UserId.ToString();
        headers["X-Auth-Role"] = project.Role;
        return Results.Ok();
    }

    /// <summary>Aceita HTML quem cita <c>text/html</c>: o <c>*/*</c> vem de imagens, scripts e chamadas de API.</summary>
    public static bool AcceptsHtml(HttpRequest request) => request.Headers.Accept
        .SelectMany(header => (header ?? "").Split(','))
        .Any(item => MediaTypeWithQualityHeaderValue.TryParse(item, out var type)
            && "text/html".Equals(type.MediaType, StringComparison.OrdinalIgnoreCase) && type.Quality != 0);

    /// <summary>
    /// O endereço que a pessoa abriu, se foi uma navegação. Quem o informa é o Caddy, e o <see cref="RequestGuard"/> já recusou
    /// conexão de outra rede. Não é confiável como destino: quem confere é o <see cref="ReturnUrl"/>, depois do login.
    /// </summary>
    private static string? OpenedUrl(HttpRequest request)
    {
        var isNavigation = Single("X-Forwarded-Method") == HttpMethods.Get && request.Headers.Upgrade.Count == 0 && AcceptsHtml(request);
        return isNavigation && Single("X-Forwarded-Uri") is ['/', ..] and var uri
            && Single("X-Forwarded-Host") is { } host && Uri.CheckHostName(new HostString(host).Host) != UriHostNameType.Unknown
            ? $"https://{host}{uri}"
            : null;

        string? Single(string name) => request.Headers[name] is [{ Length: > 0 } value] ? value : null;
    }

    /// <summary>
    /// A tela de login com o endereço de volta, ou sem ele se o envio do formulário, a linha mais longa, não coubesse. A folga
    /// é para as outras telas de acesso e o login com aviso, que levam o mesmo endereço.
    /// </summary>
    private static string LoginPath(string url)
    {
        var path = "/entrar?voltar=" + Uri.EscapeDataString(url);
        return $"POST {path} HTTP/1.1\r\n".Length <= MaxRequestLine - 32 ? path : "/entrar";
    }

    /// <summary>ASCII imprimível passa igual; o resto e o próprio <c>%</c> vão em percent-encoding de UTF-8 (ADR-27 §2.8).</summary>
    private static string Encode(string value) => string.Concat(
        Encoding.UTF8.GetBytes(value).Select(b => b is >= 0x20 and <= 0x7E and not (byte)'%' ? ((char)b).ToString() : $"%{b:X2}"));

    /// <summary>O slug vem do Caddy, mas pode estar errado: só ASCII imprimível, e não mais que o maior slug possível.</summary>
    private static string ForLog(string slug) =>
        string.Concat(slug.Take(MaxSlugLength).Select(c => c is >= ' ' and <= '~' ? c : '?'));
}
