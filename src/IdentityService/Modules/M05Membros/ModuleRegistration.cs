using IdentityService.Modules.M05Membros.Interface;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M05Membros;

public static class ModuleRegistration
{
    public static IServiceCollection AddM05Membros(this IServiceCollection services)
    {
        services.AddScoped<IMembershipWriter, MembershipWriter>();
        return services;
    }

    public static IEndpointRouteBuilder MapM05Membros(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/tenants/{tenant_id}/members", AddMemberEndpoint.HandleAsync);
        endpoints.MapGet("/api/v1/tenants/{tenant_id}/members", ListMembersEndpoint.HandleAsync);
        endpoints.MapGet("/api/v1/tenants/{tenant_id}/members/{member_id}", GetMemberEndpoint.HandleAsync);
        endpoints.MapPut("/api/v1/tenants/{tenant_id}/members/{member_id}/roles", SetMemberRolesEndpoint.HandleAsync);
        endpoints.MapDelete("/api/v1/tenants/{tenant_id}/members/{member_id}", RemoveMemberEndpoint.HandleAsync);
        endpoints.MapPatch("/api/v1/tenants/{tenant_id}/members/{member_id}", UpdateMemberEndpoint.HandleAsync);
        endpoints.MapPatch("/api/v1/tenants/{tenant_id}/members/{member_id}/status", SetMemberStatusEndpoint.HandleAsync);
        endpoints.MapPost("/api/v1/tenants/{tenant_id}/users", CreateUserEndpoint.HandleAsync);
        endpoints.MapGet("/api/v1/roles", ListRolesEndpoint.HandleAsync);
        endpoints.MapPost("/api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password", ReissueTemporaryPasswordEndpoint.HandleAsync);
        endpoints.MapPost(ResendInviteEndpoint.Path, ResendInviteEndpoint.HandleAsync);
        return endpoints;
    }
}
