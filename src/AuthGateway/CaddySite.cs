using System.Text.RegularExpressions;

namespace AuthGateway;

/// <summary>
/// O projeto no Caddy (ADR-27 §2.8). O trecho só leva o slug e o host, os dois conferidos aqui também: o que não casa não vira
/// texto escapado, e sim trecho nenhum, para nada digitado abrir uma diretiva nova.
/// </summary>
public static partial class CaddySite
{
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,39}\z")]
    private static partial Regex SlugRegex();

    [GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)+\z")]
    private static partial Regex HostRegex();

    /// <summary>
    /// O host do projeto, com a porta se não for a padrão; nulo se o login não funciona nele: fora do <c>https</c> ou do
    /// domínio do cookie, ou no endereço do próprio portal.
    /// </summary>
    public static string? Address(string url, GatewaySettings settings) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && ReturnUrl.IsInDomain(uri, settings.CookieDomain)
        && !settings.IsPublicHost(new HostString(uri.IdnHost))
        && HostRegex().IsMatch(uri.IdnHost)
            ? uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}"
            : null;

    /// <summary>O bloco pronto para colar, com a porta interna por preencher: ela não está no cadastro.</summary>
    public static string? Snippet(string slug, string url, GatewaySettings settings) =>
        SlugRegex().IsMatch(slug) && Address(url, settings) is { } address
            ? string.Join('\n',
                $"{address} {{",
                "\timport cloudflare",
                $"\timport login {slug}",
                "\treverse_proxy 127.0.0.1:PORTA {",
                $"\t\theader_up Cookie \"(^|;\\s*){SessionCookie.Name}=[^;]*\" \"\"",
                "\t\theader_up Cookie \"^;\\s*\" \"\"",
                "\t}",
                "}")
            : null;
}
