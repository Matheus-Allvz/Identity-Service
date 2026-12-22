using IdentityService.Modules.M00Transversal.Errors;

namespace IdentityService.Modules.M00Transversal.Auth;

/// <summary>
/// Filtro das rotas de administração (ADR-27 §2.2): sem token, <c>401 ERR-AUTH-002</c>; sem o papel
/// <c>PLATFORM_ADMIN</c> no token, <c>403 ERR-CTX-007</c>. Tudo antes de o handler ler caminho ou corpo. Também entra
/// como metadado da rota, para os testes acharem o grupo.
/// </summary>
public sealed class RequirePlatformAdmin : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var auth = context.HttpContext.RequestServices.GetRequiredService<IAuthContext>();
        if (!auth.IsAuthenticated)
            throw new ApiErrorException("ERR-AUTH-002", "Token de acesso ausente, inválido, expirado ou revogado");
        WriteGuard.RequirePlatformAdmin(auth);
        return next(context);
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
