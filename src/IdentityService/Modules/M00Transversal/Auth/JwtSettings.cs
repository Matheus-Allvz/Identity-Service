namespace IdentityService.Modules.M00Transversal.Auth;

/// <summary>Emissor e público do access token, os mesmos para quem emite e para quem valida. Variável vazia vale como ausente.</summary>
public static class JwtSettings
{
    public static string Issuer(IConfiguration configuration) => Read(configuration, "JWT_ISSUER", "identity-service");

    public static string Audience(IConfiguration configuration) => Read(configuration, "JWT_AUDIENCE", "identity");

    private static string Read(IConfiguration configuration, string variable, string fallback) =>
        configuration[variable] is { } value && !string.IsNullOrWhiteSpace(value) ? value : fallback;
}
