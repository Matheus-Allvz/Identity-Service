using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Acessos;

/// <summary>
/// EP-53 (ADR-27 §2.4): quem entra em cada projeto e com qual papel, só para PLATFORM_ADMIN. Toda mudança de acesso
/// acontece com a conta alvo travada: pedidos simultâneos e a exclusão da conta entram em fila.
/// </summary>
public static class ProjectAccessEndpoints
{
    public const string Path = "/api/v1/projects/{id}/access";
    public const string UserPath = Path + "/{user_id}";

    private static readonly HashSet<string> PutKeys = new(StringComparer.Ordinal) { "role" };

    public static async Task<IResult> ListAsync(
        string id, HttpContext httpContext, IdentityDbContext dbContext, CancellationToken cancellationToken)
    {
        var projectId = ReadId(id);
        await EnsureProjectAsync(dbContext, projectId, cancellationToken);

        var rows = await dbContext.ProjectAccesses.AsNoTracking()
            .Where(a => a.ProjectId == projectId)
            .Join(dbContext.UserAccounts, a => a.UserId, u => u.Id, (a, u) => new { u.Id, u.Email, u.Name, u.Status, a.Role, a.CreatedAt })
            .OrderBy(r => r.Name).ThenBy(r => r.Email)
            .ToListAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(rows.Select(r => ToResponse(r.Id, r.Email, r.Name, r.Status, r.Role, r.CreatedAt)));
    }

    public static async Task<IResult> PutAsync(
        string id,
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var (projectId, userId) = (ReadId(id), ReadId(user_id));
        var root = await StrictJson.ReadObjectAsync(httpContext.Request, PutKeys);
        var role = StrictJson.ReadString(root, "role") switch
        {
            nameof(ProjectRole.USER) => ProjectRole.USER,
            nameof(ProjectRole.ADMIN) => ProjectRole.ADMIN,
            _ => throw StrictJson.Invalid("role")
        };

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await EnsureProjectAsync(dbContext, projectId, cancellationToken);
        var user = await LockUserAsync(dbContext, userId, cancellationToken);
        var access = await FindAsync(dbContext, projectId, userId, cancellationToken);

        AuditEventType? change = access is null ? AuditEventType.PROJECT_ACCESS_GRANTED
            : access.Role != role ? AuditEventType.PROJECT_ACCESS_ROLE_CHANGED
            : null;
        if (access is null)
        {
            access = new ProjectAccess
            {
                UserId = userId,
                ProjectId = projectId,
                CreatedAt = timeProvider.GetUtcNow(),
                CreatedBy = authContext.UserId!.Value
            };
            dbContext.ProjectAccesses.Add(access);
        }

        if (change is { } eventType)
        {
            access.Role = role;
            auditLog.Append(eventType, userId, authContext.UserId, projectId, new { role });
            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(ToResponse(user.Id, user.Email, user.Name, user.Status, access.Role, access.CreatedAt));
    }

    public static async Task<IResult> DeleteAsync(
        string id,
        string user_id,
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        var (projectId, userId) = (ReadId(id), ReadId(user_id));

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await EnsureProjectAsync(dbContext, projectId, cancellationToken);
        await LockUserAsync(dbContext, userId, cancellationToken);

        if (await FindAsync(dbContext, projectId, userId, cancellationToken) is { } access)
        {
            Remove(dbContext, auditLog, access, authContext.UserId);
            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.NoContent();
    }

    /// <summary>
    /// Exclusão e anonimização da conta: tira todos os acessos, com um evento por projeto, para que restaurar a conta não os
    /// devolva em silêncio. Chamar com a conta já travada; quem chama grava e confirma.
    /// </summary>
    public static async Task RemoveAllAsync(
        IdentityDbContext dbContext, IAuditLog auditLog, Guid userId, Guid? actorUserId, CancellationToken cancellationToken)
    {
        foreach (var access in await dbContext.ProjectAccesses.Where(a => a.UserId == userId).ToListAsync(cancellationToken))
        {
            Remove(dbContext, auditLog, access, actorUserId);
        }
    }

    private static void Remove(IdentityDbContext dbContext, IAuditLog auditLog, ProjectAccess access, Guid? actorUserId)
    {
        dbContext.ProjectAccesses.Remove(access);
        auditLog.Append(AuditEventType.PROJECT_ACCESS_REMOVED, access.UserId, actorUserId, access.ProjectId, new { role = access.Role });
    }

    private static Task<ProjectAccess?> FindAsync(IdentityDbContext dbContext, Guid projectId, Guid userId, CancellationToken cancellationToken) =>
        dbContext.ProjectAccesses.SingleOrDefaultAsync(a => a.ProjectId == projectId && a.UserId == userId, cancellationToken);

    private static async Task EnsureProjectAsync(IdentityDbContext dbContext, Guid projectId, CancellationToken cancellationToken)
    {
        // Projeto não é apagado, só suspenso: basta existir.
        if (!await dbContext.Projects.AnyAsync(p => p.Id == projectId, cancellationToken))
        {
            throw NotFound();
        }
    }

    // Conta excluída responde como inexistente, como nas demais rotas de gestão (C1).
    private static async Task<UserAccount> LockUserAsync(IdentityDbContext dbContext, Guid userId, CancellationToken cancellationToken) =>
        await dbContext.LockUserAccountAsync(userId, cancellationToken) is { } user && AccountStatusRule.AppearsInListing(user.Status)
            ? user
            : throw NotFound();

    private static Guid ReadId(string value) => Guid.TryParseExact(value, "D", out var id) ? id : throw Invalid();

    private static ApiErrorException Invalid() => new("ERR-VAL-001", "Pedido inválido ou malformado");

    private static ApiErrorException NotFound() => new("ERR-CTX-008", "Recurso de domínio não encontrado");

    private static object ToResponse(Guid id, string email, string name, UserStatus status, ProjectRole role, DateTimeOffset createdAt) => new
    {
        user = new { id = id.ToString("D"), email, name, status = status.ToString() },
        role = role.ToString(),
        created_at = createdAt.ToString("yyyy-MM-ddTHH:mm:ssZ")
    };
}
