using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M07Chaves.Interface;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace IdentityService.Modules.M07Chaves;

public class TokenIssuer : ITokenIssuer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly ISigningKey _signingKey;
    private readonly TimeProvider _timeProvider;
    private readonly IConfiguration _configuration;

    public TokenIssuer(
        ISigningKey signingKey,
        TimeProvider timeProvider,
        IConfiguration configuration)
    {
        _signingKey = signingKey;
        _timeProvider = timeProvider;
        _configuration = configuration;
    }

    public IssuedToken Issue(AccessTokenClaims claims)
    {
        ArgumentNullException.ThrowIfNull(claims);

        // RN-99: Obtain key (throws CryptographicException if broken)
        var key = _signingKey.SigningKey;

        // RN-93, RN-94
        var now = _timeProvider.GetUtcNow();
        var iat = now.ToUnixTimeSeconds();
        var exp = iat + 900;
        var jti = Guid.CreateVersion7(now).ToString("D");

        var issuer = _configuration["JWT_ISSUER"] ?? "identity-service";
        var audience = _configuration["JWT_AUDIENCE"] ?? "b2b-platform";

        var payloadDict = new Dictionary<string, object?>
        {
            ["jti"] = jti,
            ["sub"] = claims.Sub.ToString("D"),
            ["iat"] = iat,
            ["exp"] = exp,
            ["iss"] = issuer,
            ["aud"] = audience,
            ["platform_role"] = claims.PlatformRole.ToString(),
            ["fid"] = claims.FamilyId.ToString("D")
        };

        var payloadJson = JsonSerializer.Serialize(payloadDict, JsonOptions);

        // RN-98: Sign JWT with RS256
        var credentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);
        var handler = new JsonWebTokenHandler();
        var accessToken = handler.CreateToken(payloadJson, credentials);

        IdentityTelemetry.TokenIssued();

        return new IssuedToken(accessToken, jti, iat, exp);
    }
}
