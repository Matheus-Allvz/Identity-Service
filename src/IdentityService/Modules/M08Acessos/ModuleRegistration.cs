using IdentityService.Modules.M08Acessos.Interface;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M08Acessos;

public static class ModuleRegistration
{
    public static IServiceCollection AddM08Acessos(this IServiceCollection services)
    {
        services.AddScoped<IAccessQueries, AccessQueries>();
        return services;
    }

    public static IEndpointRouteBuilder MapM08Acessos(this IEndpointRouteBuilder app)
    {
        app.MapGet(MyProjectsEndpoint.Path, MyProjectsEndpoint.HandleAsync);
        return app;
    }
}
