using IdentityService.Modules.M00Transversal.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace IdentityService.Modules.M04Projetos;

public static class ModuleRegistration
{
    public static IEndpointRouteBuilder MapM04Projetos(this IEndpointRouteBuilder app)
    {
        var admin = app.MapAdministration();
        admin.MapGet(ProjectEndpoints.Path, ProjectEndpoints.ListAsync);
        admin.MapPost(ProjectEndpoints.Path, ProjectEndpoints.CreateAsync);
        admin.MapPatch(ProjectEndpoints.Path + "/{id}", ProjectEndpoints.UpdateAsync);
        return app;
    }
}
