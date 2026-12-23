using IdentityService.Modules.M00Transversal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// NEW-13: registro do núcleo da recuperação de senha (trilha A), chamado uma vez pelo tronco
/// (<c>AddM01PasswordReset</c> e <c>MapM01Login</c>), para mexer o mínimo em arquivo comum.
/// </summary>
public static class PasswordResetRegistration
{
    public static IServiceCollection AddPasswordResetCore(this IServiceCollection services)
    {
        services.TryAddSingleton<IPasswordResetCodeStore, RedisPasswordResetCodeStore>();
        services.TryAddSingleton<PasswordResetCodes>();
        services.TryAddSingleton<IPasswordResetLimiter>(sp => new RedisPasswordResetLimiter(
            sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(),
            sp.GetRequiredService<PasswordResetSettings>(),
            sp.GetRequiredService<ILogger<RedisPasswordResetLimiter>>()));
        services.TryAddSingleton<PasswordResetQueue>();
        services.TryAddScoped<Mail.ITransactionalMail, Mail.TransactionalMail>();
        services.AddHostedService<PasswordResetWorker>();
        return services;
    }

    /// <summary>
    /// Mapeia o EP-24 (e, na T-007, o EP-25). Só quando a configuração da recuperação está registrada
    /// (<c>AddM01PasswordReset</c>): apps que usam o <c>MapM01Login</c> sem ela (como os apps montados à mão nos testes)
    /// seguem iguais.
    /// </summary>
    public static IEndpointRouteBuilder MapPasswordReset(this IEndpointRouteBuilder app)
    {
        if (app.ServiceProvider.GetService<PasswordResetSettings>() is null)
        {
            return app;
        }

        app.MapPost(RequestPasswordResetEndpoint.Path, RequestPasswordResetEndpoint.HandleAsync).AllowAnonymous();
        app.MapPost(ConfirmPasswordResetEndpoint.Path, ConfirmPasswordResetEndpoint.HandleAsync).AllowAnonymous().LimitHashing();
        app.MapPost(AcceptInviteEndpoint.Path, AcceptInviteEndpoint.HandleAsync).AllowAnonymous().LimitHashing();
        return app;
    }
}
