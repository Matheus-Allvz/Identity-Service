namespace AuthGateway;

/// <summary>O cookie da sessão: vale em todos os subdomínios e só leva o valor aleatório (ADR-27 §2.7).</summary>
public static class SessionCookie
{
    private const string Name = "__Secure-ma_sessao";

    /// <summary>
    /// Lido do cabeçalho porque o <c>Request.Cookies</c> ignora maiúsculas: outro subdomínio plantaria <c>__secure-ma_sessao</c>,
    /// que o navegador não protege, e ele tomaria o lugar do verdadeiro. Com o nome repetido, vale o último: o navegador manda
    /// antes o de caminho mais longo, e o verdadeiro tem o mais curto, <c>Path=/</c>. Só o espaço comum sai das pontas: com um
    /// espaço Unicode na frente, o nome é outro, e o navegador também não o protege.
    /// </summary>
    public static string? Read(HttpRequest request, string name = Name) => request.Headers.Cookie
        .SelectMany(header => (header ?? "").Split(';'))
        .Select(cookie => cookie.Trim(' '))
        .LastOrDefault(cookie => cookie.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    public static void Write(HttpResponse response, GatewaySettings settings, string value)
    {
        var options = Options(settings);
        options.MaxAge = GatewaySessions.MaxAge;
        response.Cookies.Append(Name, value, options);
    }

    public static void Delete(HttpResponse response, GatewaySettings settings) => response.Cookies.Delete(Name, Options(settings));

    private static CookieOptions Options(GatewaySettings settings) => new()
    {
        Domain = settings.CookieDomain,
        Path = "/",
        Secure = true,
        HttpOnly = true,
        SameSite = SameSiteMode.Lax
    };
}
