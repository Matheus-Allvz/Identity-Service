using System.Diagnostics.CodeAnalysis;
using System.Net;
using StackExchange.Redis;

namespace AuthGateway;

/// <summary>Configuração lida das variáveis de ambiente e conferida na subida.</summary>
/// <param name="PublicOrigin">O endereço público no formato do cabeçalho <c>Origin</c>: sem barra no fim.</param>
public sealed record GatewaySettings(Uri IdentityUrl, ConfigurationOptions Redis, string PublicOrigin, string CookieDomain, IPNetwork TrustedProxy)
{
    /// <summary>O nome que a pessoa vê, no topo e no título de cada tela.</summary>
    public const string PortalName = "Portal Allvz";

    /// <summary>O pedido veio pelo endereço público? Maiúsculas, porta e ponto final não mudam o host.</summary>
    public bool IsPublicHost(HostString host) => host.Host.TrimEnd('.').Equals(new Uri(PublicOrigin).IdnHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Valor ausente ou inválido lança <see cref="InvalidOperationException"/> com o nome da variável, nunca o valor.</summary>
    public static GatewaySettings Load(IConfiguration configuration)
    {
        if (!TryReadOrigin(configuration["IDENTITY_URL"], out var identity) || identity.Scheme is not ("http" or "https"))
        {
            throw Invalid("IDENTITY_URL", "use o endereço interno do Identity, sem caminho, como http://pessoal-identity:8080");
        }

        if (!TryReadOrigin(configuration["PUBLIC_URL"], out var publicUrl) || publicUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw Invalid("PUBLIC_URL", "use o endereço público do portal, em https e sem caminho");
        }

        var domain = configuration["COOKIE_DOMAIN"] ?? "";
        if (Uri.CheckHostName(domain) != UriHostNameType.Dns || !domain.Trim('.').Contains('.') || domain[0] == '.'
            || !$".{publicUrl.IdnHost}".EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("COOKIE_DOMAIN", "use o domínio que o PUBLIC_URL e os projetos têm em comum, sem ponto no começo");
        }

        // 0.0.0.0/0 aceitaria o X-Real-IP de qualquer um.
        if (!IPNetwork.TryParse(configuration["TRUSTED_PROXY"], out var proxy) || proxy.PrefixLength == 0)
        {
            throw Invalid("TRUSTED_PROXY", "use a rede de onde o Caddy conecta, no formato 172.30.0.0/24");
        }

        return new GatewaySettings(identity, ReadRedis(configuration["REDIS_CONNECTION_STRING"]),
            publicUrl.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped), domain, proxy);
    }

    private static bool TryReadOrigin(string? raw, [NotNullWhen(true)] out Uri? url) =>
        Uri.TryCreate(raw, UriKind.Absolute, out url) && url is { PathAndQuery: "/", Fragment: "", UserInfo: "" };

    private static ConfigurationOptions ReadRedis(string? raw)
    {
        ConfigurationOptions? options = null;
        try
        {
            options = ConfigurationOptions.Parse(raw ?? "");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // Sem a exceção original: a mensagem dela cita o trecho recusado, que pode ser a senha.
        }

        if (options is not { EndPoints.Count: > 0 } || string.IsNullOrWhiteSpace(raw))
        {
            throw Invalid("REDIS_CONNECTION_STRING", "use o formato do StackExchange.Redis, como pessoal-redis:6379");
        }

        // Redis fora na subida: o gateway sobe, responde 503 e se recupera sozinho.
        options.AbortOnConnectFail = false;
        // Todo acesso espera o Redis: fora, ele falha em cerca de 1 s, e não nos 5 s do padrão. Os comandos esperam na fila uma
        // conexão nova até esse prazo, que vale também para os assíncronos, então uma oscilação curta não aparece. O prazo só é
        // conferido a cada batida.
        options.SyncTimeout = Math.Min(options.SyncTimeout, 1000);
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(250);
        return options;
    }

    private static InvalidOperationException Invalid(string name, string hint) => new($"{name} ausente ou inválida: {hint}.");
}
