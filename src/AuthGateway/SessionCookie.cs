namespace AuthGateway;

/// <summary>O cookie da sessão: vale em todos os subdomínios e só leva o valor aleatório (ADR-27 §2.7).</summary>
public static class SessionCookie
{
    private const string Name = "__Secure-ma_sessao";

    public static string? Read(HttpRequest request) => request.Cookies[Name];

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
