namespace AuthGateway;

public static class ReturnUrl
{
    /// <summary>
    /// O endereço de volta, se for <c>https</c> e do mesmo host e porta de um projeto da lista; senão, nulo. Quem redireciona
    /// usa o <see cref="Uri.AbsoluteUri"/> do que foi conferido aqui, nunca o texto que chegou.
    /// </summary>
    public static Uri? Resolve(string? raw, IReadOnlyList<ProjectView> projects) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps
        && url.UserInfo.Length == 0
        && projects.Any(p => p.Url.Host.Equals(url.Host, StringComparison.OrdinalIgnoreCase) && p.Url.Port == url.Port)
            ? url
            : null;
}
