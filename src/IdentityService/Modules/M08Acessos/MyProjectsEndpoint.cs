using System.Data;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M08Acessos;

/// <summary>
/// EP-51 (ADR-27 §2.4 e §2.5): a conta do token e os projetos ativos que ela abre. O gateway decide com esta resposta quem
/// entra, então tudo sai do banco a cada chamada, inclusive o papel na plataforma: o token continua assinado e válido
/// depois de a sessão cair ou de o papel mudar.
/// </summary>
public static class MyProjectsEndpoint
{
    public const string Path = "/api/v1/auth/me/projects";

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var (userId, familyId, now) = (authContext.UserId!.Value, authContext.FamilyId!.Value, timeProvider.GetUtcNow());

        // As duas leituras saem do mesmo instante: uma suspensão ou um rebaixamento entre elas não mistura permissões.
        await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);

        var user = await dbContext.UserAccounts.AsNoTracking()
            .Where(AccountStatusRule.CanUseSessionFilter())
            .Where(u => u.Id == userId && dbContext.RefreshTokens.Any(r =>
                r.FamilyId == familyId && r.UserId == userId && r.Status == RefreshTokenStatus.ACTIVE && r.ExpiresAt > now))
            .Select(u => new { u.Id, u.Email, u.Name, u.PlatformRole })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");

        var active = dbContext.Projects.AsNoTracking().Where(p => p.Status == ProjectStatus.ACTIVE);
        var allowed = user.PlatformRole == PlatformRole.PLATFORM_ADMIN
            ? active.Select(p => new { Project = p, Role = ProjectRole.ADMIN })
            : active.Join(dbContext.ProjectAccesses.Where(a => a.UserId == userId), p => p.Id, a => a.ProjectId,
                (p, a) => new { Project = p, a.Role });
        var projects = await allowed
            .OrderBy(x => x.Project.SortOrder).ThenBy(x => x.Project.Name).ThenBy(x => x.Project.Slug)
            .ToListAsync(cancellationToken);

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";
        return Results.Ok(new
        {
            user = new { id = user.Id.ToString("D"), email = user.Email, name = user.Name, platform_role = user.PlatformRole.ToString() },
            projects = projects.Select(x => new
            {
                slug = x.Project.Slug,
                name = x.Project.Name,
                url = x.Project.Url,
                icon = x.Project.Icon,
                role = x.Role.ToString()
            })
        });
    }
}
