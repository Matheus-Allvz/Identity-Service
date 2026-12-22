using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M00Transversal.Auth;

/// <summary>
/// Filtro das rotas de administração (ADR-27 §2.2): sem token, ou com a conta ou a sessão fora de uso no banco,
/// <c>401 ERR-AUTH-002</c>; sem o papel <c>PLATFORM_ADMIN</c> no banco, <c>403 ERR-CTX-007</c>. O papel do token não conta:
/// ele segue assinado depois de a sessão cair ou de o papel mudar. Tudo antes de o handler ler caminho ou corpo. Também
/// entra como metadado da rota, para os testes acharem o grupo.
/// </summary>
public sealed class RequirePlatformAdmin : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        var auth = services.GetRequiredService<IAuthContext>();
        var role = !auth.IsAuthenticated ? null : await services.GetRequiredService<IdentityDbContext>()
            .AccountWithLiveSession(auth, services.GetRequiredService<TimeProvider>().GetUtcNow())
            .Select(u => (PlatformRole?)u.PlatformRole)
            .SingleOrDefaultAsync(context.HttpContext.RequestAborted);
        WriteGuard.RequirePlatformAdmin(role
            ?? throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado"));
        return await next(context);
    }
}

public static class AdministrationRoutes
{
    /// <summary>Grupo de administração: toda rota mapeada nele exige PLATFORM_ADMIN.</summary>
    public static RouteGroupBuilder MapAdministration(this IEndpointRouteBuilder app)
    {
        var filter = new RequirePlatformAdmin();
        return app.MapGroup(string.Empty).AddEndpointFilter(filter).WithMetadata(filter);
    }
}
