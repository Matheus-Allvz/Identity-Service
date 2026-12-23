using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// EP-46 (REQ-015, AC-015.4, TDD §4.4): <c>POST /api/v1/users/{user_id}/anonymization-request</c> registra o pedido de
/// anonimização do titular. Só o titular. O pedido é a linha <c>ANONYMIZATION_REQUESTED</c> da auditoria
/// (o PLATFORM_ADMIN o acha pelo EP-39 e executa pelo EP-47); repetido em menos de 24 h → 202 sem nova linha.
/// </summary>
public static class AnonymizationRequestEndpoint
{
    public const string Path = "/api/v1/users/{user_id}/anonymization-request";
    public const int MaxNoteLength = 500;
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromHours(24);

    public static async Task<IResult> HandleAsync(
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(user_id, "D", out var targetUserId))
            throw Invalid();

        // A nota é só validada e descartada: não vai à auditoria nem ao log (texto livre pode ter dado pessoal).
        await ValidateBodyAsync(httpContext.Request, cancellationToken);

        await WriteGuard.RequireSelfAsync(httpContext, targetUserId, allowPlatformAdmin: false);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Trava a conta para que dois pedidos simultâneos não gravem duas linhas.
        var user = await dbContext.UserAccounts
            .FromSql($"SELECT * FROM user_account WHERE id = {targetUserId} FOR UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null || !AccountStatusRule.AppearsInListing(user.Status))
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");

        var since = timeProvider.GetUtcNow() - RepeatWindow;
        var alreadyRequested = await dbContext.AuthAuditLogs.AsNoTracking()
            .AnyAsync(a => a.UserId == targetUserId && a.EventType == AuditEventType.ANONYMIZATION_REQUESTED && a.CreatedAt > since,
                cancellationToken);
        if (!alreadyRequested)
        {
            auditLog.Append(AuditEventType.ANONYMIZATION_REQUESTED, targetUserId, authContext.UserId, null, null);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Accepted();
    }

    /// <summary>Corpo opcional: vazio, ou o objeto estrito <c>{}</c> / <c>{"note": string 1..500}</c>; outro → 400.</summary>
    private static async Task ValidateBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(jsonText))
            return;

        try
        {
            using var doc = StrictJson.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var props = root.EnumerateObject().ToList();
                if (props.Count == 0)
                    return;
                if (props.Count == 1 && props[0].Name == "note" && props[0].Value.ValueKind == JsonValueKind.String &&
                    props[0].Value.GetString()!.Length is >= 1 and <= MaxNoteLength)
                    return;
            }
        }
        catch (JsonException)
        {
        }

        throw Invalid();
    }

    private static ApiErrorException Invalid() => new("ERR-VAL-001", "Pedido inválido ou malformado");
}
