using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

public static class LoginEndpoint
{
    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IPasswordHasher passwordHasher,
        ISessionStore sessionStore,
        ITokenIssuer tokenIssuer,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        IAuthContext authContext,
        CancellationToken cancellationToken)
    {
        // 1. Read body and validate JSON
        var body = await ReadAndValidateJsonAsync(httpContext.Request);
        var (email, password) = ValidateFormat(body);

        var normalizedEmail = email.ToLowerInvariant();

        var attempt = await CredentialCheck.VerifyPasswordAsync(
            normalizedEmail, password, dbContext, passwordHasher, auditLog, timeProvider, cancellationToken);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var user = await CredentialCheck.ConfirmAsync(attempt, dbContext, auditLog, timeProvider, cancellationToken);
        var now = timeProvider.GetUtcNow();

        // NEW-08 (RN-NEW08.9): conta com troca de senha pendente não recebe sessão nem token.
        if (user.MustChangePassword)
        {
            if (user.TemporaryPasswordExpiresAt is not { } expiresAt || expiresAt <= now)
            {
                // Senha temporária vencida: a senha está certa, então o contador não é incrementado.
                throw await CredentialCheck.RejectAsync(user.Id, dbContext, auditLog, cancellationToken);
            }

            // Senha temporária válida: a senha provou-se certa (contador zerado), mas não há sessão.
            user.FailedLoginAttempts = 0;
            user.LockedUntil = null;
            user.UpdatedAt = now;
            auditLog.Append(AuditEventType.LOGIN_FAILED, user.Id, null, null, null);
            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            throw new ApiErrorException("ERR-AUTH-011", "Troca de palavra-passe obrigatória");
        }

        // RN-34: Success
        user.FailedLoginAttempts = 0;
        user.LockedUntil = null;
        user.UpdatedAt = now;

        var newSession = await sessionStore.CreateFamilyAsync(user.Id, authContext.IpAddress, cancellationToken);
        var issuedToken = tokenIssuer.Issue(new AccessTokenClaims(user.Id, newSession.FamilyId, user.PlatformRole));

        auditLog.Append(AuditEventType.LOGIN_SUCCESS, user.Id, null, null, null);
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        return Results.Ok(new
        {
            access_token = issuedToken.AccessToken,
            token_type = "Bearer",
            expires_in = 900,
            refresh_token = newSession.RefreshToken,
            refresh_expires_in = 604800,
            user = new
            {
                id = user.Id.ToString("D"),
                email = user.Email,
                name = user.Name,
                platform_role = user.PlatformRole.ToString()
            }
        });
    }

    private static async Task<JsonElement> ReadAndValidateJsonAsync(HttpRequest request)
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

            if (prop.Name is not ("email" or "password"))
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

        if (!keys.Contains("email") || !keys.Contains("password"))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return root;
    }

    private static (string Email, string Password) ValidateFormat(JsonElement root)
    {
        var rawEmail = root.GetProperty("email").GetString()!;
        var rawPassword = root.GetProperty("password").GetString()!;

        var trimmedEmail = CredentialFormat.ValidateEmail(rawEmail);
        CredentialFormat.ValidatePasswordPolicy(rawPassword);

        return (trimmedEmail, rawPassword);
    }
}
