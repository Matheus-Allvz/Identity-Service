using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Config;
using IdentityService.Modules.M00Transversal.Middleware;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M00Transversal.Telemetry;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace IdentityService.Modules.M00Transversal;

public static class ModuleRegistration
{
    public static IServiceCollection AddM00Transversal(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddSingleton<ISigningKey, SigningKeyProvider>();
        services.AddScoped<IAuthContext, AuthContext>();
        services.AddScoped<IAuditLog, AuditLog>();

        var redisCs = EnvironmentConfigResolver.ResolveRedisConnectionString(configuration);
        if (!string.IsNullOrWhiteSpace(redisCs))
        {
            var mux = ConnectionMultiplexer.Connect(redisCs + ",abortConnect=false");
            services.TryAddSingleton<IConnectionMultiplexer>(mux);
        }

        services.AddScoped<IDenylist, DenylistService>();
        services.AddHashLimit();

        services.AddIdentityTelemetry(configuration);
        services.AddObservability(configuration);

        return services;
    }

    public static IApplicationBuilder UseM00Transversal(this IApplicationBuilder app)
    {
        // NEW-09: antes do tratador de erros, para contar o status final; só com METRICS_ENABLED=true.
        if (ObservabilitySettings.IsMetricsEnabled(app.ApplicationServices.GetRequiredService<IConfiguration>()))
        {
            app.UseMiddleware<HttpMetricsMiddleware>();
        }

        app.UseMiddleware<GlobalExceptionHandlerMiddleware>();
        app.UseMiddleware<CorrelationAndIpMiddleware>();
        app.UseMiddleware<TransportValidationMiddleware>();
        app.UseMiddleware<AuthContextMiddleware>();
        // Depois de ler o corpo e conferir o token: cliente lento ou sem sessão não ocupa vaga.
        app.UseRateLimiter();
        return app;
    }

    /// <summary>EP-39 (gestão de usuários, REQ-011): GET /api/v1/users/{user_id}/audit-events.</summary>
    public static IEndpointRouteBuilder MapM00Auditoria(this IEndpointRouteBuilder app)
    {
        app.MapAdministration().MapGet("/api/v1/users/{user_id}/audit-events", UserAuditEventsEndpoint.HandleAsync);
        // EP-45 (REQ-015): exportar os dados do titular.
        app.MapGet("/api/v1/users/{user_id}/data-export", UserDataExportEndpoint.HandleAsync);
        return app;
    }

    /// <summary>EP-18 (NEW-09): GET /metrics, anônimo e interno; a rota só existe com METRICS_ENABLED=true e fica fora do OpenAPI.</summary>
    public static IEndpointRouteBuilder MapM00Metrics(this IEndpointRouteBuilder app)
    {
        var configuration = app.ServiceProvider.GetRequiredService<IConfiguration>();
        if (!ObservabilitySettings.IsMetricsEnabled(configuration))
        {
            return app;
        }

        ObservabilityRegistration.StartMeterAdapter();
        app.MapGet("/metrics", async (HttpContext context) =>
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(context.Response.Body, context.RequestAborted);
        }).ExcludeFromDescription();

        return app;
    }
}
