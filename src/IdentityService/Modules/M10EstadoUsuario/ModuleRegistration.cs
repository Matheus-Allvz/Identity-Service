using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace IdentityService.Modules.M10EstadoUsuario;

public static class ModuleRegistration
{
    public static IEndpointRouteBuilder MapM10EstadoUsuario(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapAdministration().MapPatch("/api/v1/users/{user_id}/status", UserStatusEndpoint.HandleAsync).LimitHashing();
        return endpoints;
    }
}
