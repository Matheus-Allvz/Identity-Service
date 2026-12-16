using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.UserCodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IdentityService.Modules.M01Login;

public static class ModuleRegistration
{
    public static IServiceCollection AddM01Login(this IServiceCollection services, IConfiguration? configuration = null)
    {
        // Com configuração explícita, um TEMP_PASSWORD_TTL_HOURS inválido falha já aqui (a aplicação não sobe).
        if (configuration != null)
        {
            services.AddSingleton(TemporaryPasswordTtl.Resolve(configuration));
            services.AddSingleton(UserCodeTtls.Resolve(configuration));
        }
        else
        {
            services.AddSingleton(sp => TemporaryPasswordTtl.Resolve(sp.GetRequiredService<IConfiguration>()));
            services.AddSingleton(sp => UserCodeTtls.Resolve(sp.GetRequiredService<IConfiguration>()));
        }

        services.AddSingleton<ITemporaryPasswordStrategy, RandomTemporaryPasswordStrategy>();
        services.AddSingleton<ITemporaryPasswordGenerator, TemporaryPasswordGenerator>();
        services.AddScoped<IUserAccountProvisioner, UserAccountProvisioner>();
        services.AddSingleton<IPasswordHasher, PasswordHasher>();
        services.AddScoped<IUserAccountStatusWriter, UserAccountStatusWriter>();
        services.AddScoped<IUserAccountLifecycleWriter, UserAccountLifecycleWriter>();
        services.AddSingleton<IUserPendingCodes, RedisUserPendingCodes>();
        services.AddSingleton<IUserCodeStore, RedisUserCodeStore>();
        services.AddSingleton<UserCodes.UserCodes>();
        return services;
    }

    /// <summary>
    /// NEW-13 (ADR-18): configuração da recuperação de senha e os contratos entre as trilhas, com implementações padrão
    /// inertes (<c>TryAdd</c>: a trilha B registra as reais antes ou no lugar), mais o núcleo da trilha A
    /// (<see cref="PasswordResetRegistration.AddPasswordResetCore"/>).
    /// </summary>
    public static IServiceCollection AddM01PasswordReset(this IServiceCollection services, PasswordResetSettings settings)
    {
        services.AddSingleton(settings);
        services.TryAddSingleton<IPasswordResetMailer, NoopPasswordResetMailer>();
        services.TryAddSingleton<IPasswordChangedNotifier, NoopPasswordChangedNotifier>();
        services.TryAddSingleton<IPasswordResetMetrics, TelemetryPasswordResetMetrics>();
        services.AddPasswordResetCore();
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
        app.MapDelete(DeleteUserEndpoint.Path, DeleteUserEndpoint.HandleAsync);
        app.MapPatch(DeleteUserEndpoint.Path, UpdateUserEndpoint.HandleAsync);
        app.MapPost(RequestEmailChangeEndpoint.Path, RequestEmailChangeEndpoint.HandleAsync);
        app.MapPost(ConfirmEmailChangeEndpoint.Path, ConfirmEmailChangeEndpoint.HandleAsync);
        app.MapPost(UnlockUserEndpoint.Path, UnlockUserEndpoint.HandleAsync);
        app.MapPost(RestoreUserEndpoint.Path, RestoreUserEndpoint.HandleAsync);
        app.MapPost(AnonymizeUserEndpoint.Path, AnonymizeUserEndpoint.HandleAsync);
        app.MapPost(AnonymizationRequestEndpoint.Path, AnonymizationRequestEndpoint.HandleAsync);
        app.MapPasswordReset();
        return app;
    }
}
