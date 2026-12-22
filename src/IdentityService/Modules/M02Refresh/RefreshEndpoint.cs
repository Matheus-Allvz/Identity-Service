using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M08Acessos.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace IdentityService.Modules.M02Refresh;

public static class RefreshEndpoint
{
    private static readonly Regex RefreshTokenRegex = new(@"^[A-Za-z0-9_-]{43}$", RegexOptions.Compiled);

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        ISessionStore sessionStore,
        ITokenIssuer tokenIssuer,
        IAccessQueries accessQueries,
        IAuditLog auditLog,
        IDenylist denylist,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var rawToken = await ReadAndValidateJsonAsync(httpContext.Request);

        if (!RefreshTokenRegex.IsMatch(rawToken))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var tokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        var now = timeProvider.GetUtcNow();

        var token = await dbContext.RefreshTokens
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.TokenHash == tokenHash, cancellationToken);

        if (token == null)
        {
            throw new ApiErrorException("ERR-AUTH-005", "Refresh token inválido, revogado ou expirado");
        }

        if (token.Status == RefreshTokenStatus.CONSUMED)
        {
            await HandleReuseAsync(token, dbContext, sessionStore, denylist, auditLog, now, cancellationToken);
            throw new ApiErrorException("ERR-AUTH-006", "Reuso de refresh token detetado e sessão revogada");
        }

        if (token.Status != RefreshTokenStatus.ACTIVE || token.ExpiresAt <= now)
        {
            throw new ApiErrorException("ERR-AUTH-005", "Refresh token inválido, revogado ou expirado");
        }

        // RN-41, D-19, PRS-84: Revalidate account
        var userCheck = await accessQueries.CheckUserAsync(token.UserId, token.CreatedAt.ToUnixTimeSeconds(), cancellationToken);
        if (!userCheck.Ok)
        {
            await sessionStore.RevokeFamilyAsync(token.FamilyId, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            throw new ApiErrorException(userCheck.ErrorCode ?? "ERR-AUTH-004");
        }

        // RN-43, RN-45: Atomic rotation
        var randomBytes = RandomNumberGenerator.GetBytes(32);
        var newRefreshToken = Base64UrlEncoder.Encode(randomBytes);
        var newHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(newRefreshToken)));
        var childId = Guid.CreateVersion7(now);

        var childEntity = new RefreshToken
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
        };

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var rowsUpdated = await dbContext.RefreshTokens
                .Where(r => r.Id == token.Id && r.Status == RefreshTokenStatus.ACTIVE)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, RefreshTokenStatus.CONSUMED)
                    .SetProperty(r => r.ConsumedAt, now),
                    cancellationToken);

            if (rowsUpdated == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                await HandleReuseAsync(token, dbContext, sessionStore, denylist, auditLog, now, cancellationToken);
                throw new ApiErrorException("ERR-AUTH-006", "Reuso de refresh token detetado e sessão revogada");
            }

            dbContext.RefreshTokens.Add(childEntity);
            auditLog.Append(AuditEventType.TOKEN_REFRESHED, token.UserId, null, null, null, null, null);

            await dbContext.SaveChangesAsync(cancellationToken);

            await dbContext.RefreshTokens
                .Where(r => r.Id == token.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReplacedById, childId), cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            await HandleReuseAsync(token, dbContext, sessionStore, denylist, auditLog, now, cancellationToken);
            throw new ApiErrorException("ERR-AUTH-006", "Reuso de refresh token detetado e sessão revogada");
        }

        var claims = new AccessTokenClaims(
            Sub: token.UserId,
            FamilyId: token.FamilyId,
            PlatformRole: token.User?.PlatformRole ?? PlatformRole.NONE);

        var issuedToken = tokenIssuer.Issue(claims);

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

    private static async Task HandleReuseAsync(
        RefreshToken token,
        IdentityDbContext dbContext,
        ISessionStore sessionStore,
        IDenylist denylist,
        IAuditLog auditLog,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await sessionStore.RevokeFamilyAsync(token.FamilyId, cancellationToken);
        await denylist.BlockUserAsync(token.UserId, cancellationToken);

        auditLog.Append(AuditEventType.TOKEN_REUSE_DETECTED, token.UserId, null, null, null, null, null);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is PostgresException pgEx && pgEx.SqlState == "23505")
            {
                return true;
            }
        }
        return false;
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
            doc = JsonDocument.Parse(jsonText);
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
