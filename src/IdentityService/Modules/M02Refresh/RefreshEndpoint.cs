using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M08Acessos.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace IdentityService.Modules.M02Refresh;

public static class RefreshEndpoint
{
    private static readonly Regex RefreshTokenRegex = new(@"^[A-Za-z0-9_-]{43}$", RegexOptions.Compiled);
    private static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(30);

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        ISessionStore sessionStore,
        ITokenIssuer tokenIssuer,
        IAccessQueries accessQueries,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var rawToken = await ReadAndValidateJsonAsync(httpContext.Request);

        if (!RefreshTokenRegex.IsMatch(rawToken))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var tokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Com a conta travada, duas repetições, o uso do sucessor, uma revogação ou uma suspensão ao mesmo tempo entram em
        // fila. O estado do token só é lido depois da trava.
        var userId = await dbContext.RefreshTokens
            .Where(r => r.TokenHash == tokenHash)
            .Select(r => (Guid?)r.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        var user = userId == null ? null : await dbContext.LockUserAccountAsync(userId.Value, cancellationToken);
        var now = timeProvider.GetUtcNow();

        var token = await dbContext.RefreshTokens
            .AsNoTracking()
            .Include(r => r.ReplacedBy)
            .FirstOrDefaultAsync(r => r.TokenHash == tokenHash, cancellationToken);

        if (token == null || user == null)
        {
            throw new ApiErrorException("ERR-AUTH-005", "Refresh token inválido, revogado ou expirado");
        }

        // ADR-27 §2.5: resposta perdida na rede. Conta do primeiro uso, e só enquanto ninguém usou o sucessor.
        var isRetry = token is { Status: RefreshTokenStatus.CONSUMED, ReplacedBy.Status: RefreshTokenStatus.ACTIVE }
            && now - token.ConsumedAt < RetryWindow;

        // A revogação normal derruba a família inteira; token revogado com a sessão viva só existe quando a janela
        // substituiu o sucessor, e então duas pessoas têm tokens da mesma sessão.
        var isReuse = token.Status == RefreshTokenStatus.REVOKED
            ? await dbContext.RefreshTokens.AnyAsync(
                r => r.FamilyId == token.FamilyId && r.Status == RefreshTokenStatus.ACTIVE, cancellationToken)
            : token.Status == RefreshTokenStatus.CONSUMED && !isRetry;

        if (isReuse)
        {
            await sessionStore.RevokeFamilyAsync(token.FamilyId, cancellationToken);
            auditLog.Append(AuditEventType.TOKEN_REUSE_DETECTED, token.UserId, null, null, null);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new ApiErrorException("ERR-AUTH-006", "Reuso de refresh token detetado e sessão revogada");
        }

        if (!isRetry && (token.Status != RefreshTokenStatus.ACTIVE || token.ExpiresAt <= now))
        {
            throw new ApiErrorException("ERR-AUTH-005", "Refresh token inválido, revogado ou expirado");
        }

        // RN-41, D-19, PRS-84: Revalidate account
        var userCheck = await accessQueries.CheckUserAsync(token.UserId, token.CreatedAt.ToUnixTimeSeconds(), cancellationToken);
        if (!userCheck.Ok)
        {
            await sessionStore.RevokeFamilyAsync(token.FamilyId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new ApiErrorException(userCheck.ErrorCode ?? "ERR-AUTH-004");
        }

        // RN-43, RN-45: Atomic rotation
        var randomBytes = RandomNumberGenerator.GetBytes(32);
        var newRefreshToken = Base64UrlEncoder.Encode(randomBytes);
        var newHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(newRefreshToken)));
        var childId = Guid.CreateVersion7(now);

        // Sai de ACTIVE o próprio token ou, na repetição, o sucessor que ninguém usou.
        var retiredId = isRetry ? token.ReplacedById : token.Id;
        var retired = dbContext.RefreshTokens.Where(r => r.Id == retiredId && r.Status == RefreshTokenStatus.ACTIVE);
        var rowsUpdated = isRetry
            ? await retired.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, RefreshTokenStatus.REVOKED)
                .SetProperty(r => r.RevokedAt, now),
                cancellationToken)
            : await retired.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, RefreshTokenStatus.CONSUMED)
                .SetProperty(r => r.ConsumedAt, now),
                cancellationToken);

        if (rowsUpdated == 0)
        {
            // Só se alguém mudou a linha sem passar pela trava: recusa, sem emitir.
            throw new ApiErrorException("ERR-AUTH-005", "Refresh token inválido, revogado ou expirado");
        }

        dbContext.RefreshTokens.Add(new RefreshToken
        {
            Id = childId,
            FamilyId = token.FamilyId,
            UserId = token.UserId,
            TokenHash = newHash,
            Status = RefreshTokenStatus.ACTIVE,
            ReplacedById = null,
            OriginIp = token.OriginIp,
            CreatedAt = now,
            ExpiresAt = now.AddSeconds(604800),
            ConsumedAt = null,
            RevokedAt = null
        });
        auditLog.Append(AuditEventType.TOKEN_REFRESHED, token.UserId, null, null, null);
        await dbContext.SaveChangesAsync(cancellationToken);

        await dbContext.RefreshTokens
            .Where(r => r.Id == token.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReplacedById, childId), cancellationToken);

        // Antes do commit, com a conta ainda travada, como no login: uma suspensão logo a seguir grava a denylist com
        // instante igual ou maior que o iat deste token, e ele é recusado.
        var issuedToken = tokenIssuer.Issue(new AccessTokenClaims(
            Sub: token.UserId,
            FamilyId: token.FamilyId,
            PlatformRole: user.PlatformRole));

        await transaction.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        var responsePayload = new
        {
            access_token = issuedToken.AccessToken,
            token_type = "Bearer",
            expires_in = 900,
            refresh_token = newRefreshToken,
            refresh_expires_in = 604800
        };

        return Results.Ok(responsePayload);
    }

    private static async Task<string> ReadAndValidateJsonAsync(HttpRequest request)
    {
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync();
        request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        JsonDocument doc;
        try
        {
            doc = StrictJson.Parse(jsonText);
        }
        catch (JsonException)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (!keys.Add(prop.Name))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Name != "refresh_token")
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.ValueKind != JsonValueKind.String)
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.GetString()!.Contains('\0'))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
        }

        if (!keys.Contains("refresh_token"))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return root.GetProperty("refresh_token").GetString()!;
    }
}
