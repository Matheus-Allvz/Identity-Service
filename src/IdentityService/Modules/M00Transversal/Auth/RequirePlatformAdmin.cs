namespace IdentityService.Modules.M00Transversal.Auth;

/// <summary>
/// Filtro das rotas de administração (ADR-27 §2.2): aplica <see cref="WriteGuard.RequirePlatformAdminAsync"/> antes de o
/// handler ler caminho ou corpo. Também entra como metadado da rota, para os testes acharem o grupo.
/// </summary>
public sealed class RequirePlatformAdmin : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        await WriteGuard.RequirePlatformAdminAsync(context.HttpContext);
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
