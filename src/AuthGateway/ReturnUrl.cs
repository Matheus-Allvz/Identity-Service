namespace AuthGateway;

public static class ReturnUrl
{
    /// <summary>
    /// O endereço de volta, se for <c>https</c> e do mesmo host e porta de um projeto da lista; senão, nulo. Quem redireciona
    /// usa o <see cref="Uri.AbsoluteUri"/> do que foi conferido aqui, nunca o texto que chegou. Fora do domínio do cookie a
    /// sessão não chega ao projeto, e o <c>/verificar</c> mandaria de volta ao login, sem fim.
    /// </summary>
    public static Uri? Resolve(string? raw, IReadOnlyList<ProjectView> projects, string cookieDomain) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps
        && url.UserInfo.Length == 0
        && IsInDomain(url, cookieDomain)
        && projects.Any(p => p.Url.Host.Equals(url.Host, StringComparison.OrdinalIgnoreCase) && p.Url.Port == url.Port)
            ? url
            : null;

    /// <summary>O host é o domínio do cookie ou está abaixo dele.</summary>
    public static bool IsInDomain(Uri url, string cookieDomain) =>
        $".{url.IdnHost}".EndsWith($".{cookieDomain}", StringComparison.OrdinalIgnoreCase);
}
