using IdentityService.Modules.M00Transversal.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace IdentityService.Modules.M05Acessos;

public static class ModuleRegistration
{
    public static IEndpointRouteBuilder MapM05Acessos(this IEndpointRouteBuilder app)
    {
        var admin = app.MapAdministration();
        admin.MapGet(ProjectAccessEndpoints.Path, ProjectAccessEndpoints.ListAsync);
        admin.MapPut(ProjectAccessEndpoints.UserPath, ProjectAccessEndpoints.PutAsync);
        admin.MapDelete(ProjectAccessEndpoints.UserPath, ProjectAccessEndpoints.DeleteAsync);
        return app;
    }
}
