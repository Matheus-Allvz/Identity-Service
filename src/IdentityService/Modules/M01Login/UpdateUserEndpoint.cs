using System.Text.Json;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-33 (REQ-007, TDD §4.4): <c>PATCH /api/v1/users/{user_id}</c> edita o nome. Titular ou PLATFORM_ADMIN; <c>act</c> → 403.
/// Não revoga sessões (o nome não é claim de acesso).
/// </summary>
public static class UpdateUserEndpoint
{
    public const int MinNameLength = 2;
    public const int MaxNameLength = 160;

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IEventOutbox eventOutbox,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var name = await ReadNameAsync(httpContext.Request, cancellationToken);

        // C14: act → 403 (AC-007.12); nem titular nem PLATFORM_ADMIN → 403 (AC-007.11).
        WriteGuard.RequireSelf(authContext, targetUserId, allowPlatformAdmin: true, isWrite: true);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var user = await dbContext.UserAccounts
            .FromSql($"SELECT * FROM user_account WHERE id = {targetUserId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        // Conta inexistente ou excluída → 404 (C1, linha 6).
        if (user is null || !AccountStatusRule.AppearsInListing(user.Status))
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        if (!string.Equals(user.Name, name, StringComparison.Ordinal))
        {
            var oldName = user.Name;
            user.Name = name;
            user.UpdatedAt = timeProvider.GetUtcNow();

            // AC-007.10: valores anterior e novo; evento sem dado pessoal (ADR-24).
            auditLog.Append(
                AuditEventType.USER_UPDATED,
                userId: targetUserId,
                actorUserId: authContext.UserId,
                tenantId: null,
                groupId: null,
                ticketId: null,
                metadata: new { field = "name", old_name = oldName, new_name = name });

            eventOutbox.EnqueueUserUpdated(targetUserId, user.Status.ToString(), "PROFILE_UPDATED");

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            user_id = user.Id.ToString("D"),
            email = user.Email,
            name = user.Name,
            status = user.Status.ToString(),
            updated_at = user.UpdatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        });
    }

    /// <summary>Corpo estrito <c>{"name": string}</c>, com trim, 2 a 160 caracteres; outra chave (inclusive <c>email</c>) → 400.</summary>
    private static async Task<string> ReadNameAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync(cancellationToken);

        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var props = root.EnumerateObject().ToList();
                if (props.Count == 1 && props[0].Name == "name" && props[0].Value.ValueKind == JsonValueKind.String)
                {
                    var name = props[0].Value.GetString()!.Trim();
                    if (name.Length is >= MinNameLength and <= MaxNameLength && !name.Contains('\0'))
                    {
                        return name;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
    }
}
