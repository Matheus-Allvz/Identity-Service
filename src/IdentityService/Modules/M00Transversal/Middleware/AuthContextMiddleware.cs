using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace IdentityService.Modules.M00Transversal.Middleware;

public partial class AuthContextMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AuthContextMiddleware> _logger;

    public AuthContextMiddleware(
        RequestDelegate next,
        IConfiguration configuration,
        ILogger<AuthContextMiddleware> logger)
    {
        _next = next;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        IAuthContext authContext,
        ISigningKey signingKey,
        IDenylist denylist,
        TimeProvider timeProvider)
    {
        // O roteamento aceita a barra final: a lista das anônimas também.
        var isAnonymous = IsAnonymousEndpoint((context.Request.Path.Value ?? string.Empty).TrimEnd('/'));
        // Nega por padrão: rota da API fora da lista das anônimas exige token, inclusive a que não existe.
        var isTokenRequired = !isAnonymous && context.Request.Path.StartsWithSegments("/api/v1");
        var hasAuthHeader = context.Request.Headers.TryGetValue("Authorization", out var authHeaders) &&
                            !string.IsNullOrWhiteSpace(authHeaders);
        var authHeaderStr = hasAuthHeader ? authHeaders.ToString() : string.Empty;
        var hasBearer = hasAuthHeader && authHeaderStr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

        if (!isAnonymous && (isTokenRequired || hasBearer))
        {
            // PRS-71: Read signing key BEFORE checking Authorization header if token is required.
            // If the signing key is unavailable (CryptographicException), it must throw here.
            var key = signingKey.SigningKey;

            // RG-06: Authorization header verification
            if (!hasBearer)
            {
                throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
            }

            var jwtString = authHeaderStr[7..].Trim();
            if (string.IsNullOrEmpty(jwtString))
            {
                throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
            }

            var handler = new JsonWebTokenHandler();
            var validationParameters = new TokenValidationParameters
            {
                ValidIssuer = JwtSettings.Issuer(_configuration),
                ValidAudience = JwtSettings.Audience(_configuration),
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                ClockSkew = TimeSpan.Zero,
                LifetimeValidator = (notBefore, expires, securityToken, validationParameters) =>
                {
                    if (expires == null) return false;
                    return expires > timeProvider.GetUtcNow().UtcDateTime;
                }
            };

            var validationResult = await handler.ValidateTokenAsync(jwtString, validationParameters);
            if (!validationResult.IsValid || validationResult.SecurityToken is not JsonWebToken jwt)
            {
                _logger.LogWarning(
                    validationResult.Exception,
                    "JWT validation failed for correlation_id {CorrelationId}",
                    authContext.CorrelationId.ToString("D"));
                throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
            }

            if (jwt.Alg != "RS256" || jwt.Kid != signingKey.KeyId || jwt.Typ != "JWT")
            {
                throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
            }

            var parsedClaims = ParseAndValidateClaims(jwt);

            // RG-06 denylist:jti check
            if (await denylist.IsJtiRevokedAsync(parsedClaims.Jti))
            {
                IdentityTelemetry.DenylistHit("jti");
                throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
            }

            // RG-07 denylist:user check
            var userRevokedAt = await denylist.GetUserRevokedAtAsync(parsedClaims.UserId);
            if (userRevokedAt.HasValue && parsedClaims.Iat <= userRevokedAt.Value)
            {
                IdentityTelemetry.DenylistHit("user");
                throw new ApiErrorException("ERR-AUTH-004", "Utilizador suspenso ou revogado globalmente");
            }

            // Hydrate AuthContext
            if (authContext is AuthContext mutable)
            {
                mutable.IsAuthenticated = true;
                mutable.Jti = parsedClaims.Jti;
                mutable.UserId = parsedClaims.UserId;
                mutable.FamilyId = parsedClaims.FamilyId;
                mutable.PlatformRole = parsedClaims.PlatformRole;
                mutable.Iat = parsedClaims.Iat;
                mutable.Exp = parsedClaims.Exp;
            }
        }

        await _next(context);
    }

    private static bool IsAnonymousEndpoint(string path)
    {
        return path.Equals("/api/v1/auth/login", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/api/v1/auth/refresh", StringComparison.OrdinalIgnoreCase) ||
               // ADR-27 §2.6: segundo passo do login; a credencial é o mfa_token do corpo.
               path.Equals("/api/v1/auth/mfa/enroll", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/api/v1/auth/mfa/confirm", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/api/v1/auth/mfa/verify", StringComparison.OrdinalIgnoreCase) ||
               // NEW-13: EP-24, EP-25 e EP-44 são anônimas e ignoram Authorization, como o EP-16.
               path.Equals("/api/v1/auth/password-reset/request", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/api/v1/auth/password-reset/confirm", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/api/v1/auth/invite/accept", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/api/v1/auth/change-password", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/.well-known/jwks.json", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/metrics", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/openapi.json", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/swagger", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/health/live", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/health/ready", StringComparison.OrdinalIgnoreCase);
    }

    private static ParsedClaims ParseAndValidateClaims(JsonWebToken jwt)
    {
        try
        {
            var payloadJson = Base64UrlEncoder.Decode(jwt.EncodedPayload);
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;

            var jti = root.GetProperty("jti").GetString()!;
            var sub = Guid.Parse(root.GetProperty("sub").GetString()!);
            var iat = root.GetProperty("iat").GetInt64();
            var exp = root.GetProperty("exp").GetInt64();

            var platformRoleStr = root.GetProperty("platform_role").GetString()!;
            if (!Enum.TryParse<PlatformRole>(platformRoleStr, false, out var platformRole))
            {
                throw new ApiErrorException("ERR-AUTH-002");
            }

            // A sessão é obrigatória, e token com delegação (act) não é aceito.
            if (root.TryGetProperty("act", out _))
            {
                throw new ApiErrorException("ERR-AUTH-002");
            }

            var familyId = Guid.Parse(root.GetProperty("fid").GetString()!);

            return new ParsedClaims(jti, sub, iat, exp, platformRole, familyId);
        }
        catch (Exception ex) when (ex is not ApiErrorException)
        {
            throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
        }
    }

    private sealed record ParsedClaims(
        string Jti,
        Guid UserId,
        long Iat,
        long Exp,
        PlatformRole PlatformRole,
        Guid FamilyId);
}
