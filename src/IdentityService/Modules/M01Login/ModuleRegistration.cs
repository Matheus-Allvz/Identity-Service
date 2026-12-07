using IdentityService.Modules.M01Login.Interface;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace IdentityService.Modules.M01Login;

public static class ModuleRegistration
{
    public static IServiceCollection AddM01Login(this IServiceCollection services, IConfiguration? configuration = null)
    {
        // Com configuração explícita, um TEMP_PASSWORD_TTL_HOURS inválido falha já aqui (a aplicação não sobe).
        if (configuration != null)
        {
            services.AddSingleton(TemporaryPasswordTtl.Resolve(configuration));
        }
        else
        {
            services.AddSingleton(sp => TemporaryPasswordTtl.Resolve(sp.GetRequiredService<IConfiguration>()));
        }

        services.AddSingleton<ITemporaryPasswordStrategy, RandomTemporaryPasswordStrategy>();
        services.AddSingleton<ITemporaryPasswordGenerator, TemporaryPasswordGenerator>();
        services.AddScoped<IUserAccountProvisioner, UserAccountProvisioner>();
        services.AddSingleton<IPasswordHasher, PasswordHasher>();
        services.AddScoped<IUserAccountStatusWriter, UserAccountStatusWriter>();
        return services;
    }

    public static IEndpointRouteBuilder MapM01Login(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/auth/login", LoginEndpoint.HandleAsync);
        app.MapPost("/api/v1/auth/change-password", ChangePasswordEndpoint.HandleAsync).AllowAnonymous();
        app.MapPost("/api/v1/auth/introspect", IntrospectEndpoint.HandleAsync).AllowAnonymous();
        app.MapGet("/api/v1/auth/me", MeEndpoint.Handle);
        app.MapPost("/api/v1/platform/users", CreatePlatformUserEndpoint.HandleAsync);
        app.MapPost("/api/v1/platform/users/{user_id}/temporary-password", ReissuePlatformUserPasswordEndpoint.HandleAsync);
        return app;
    }
}
