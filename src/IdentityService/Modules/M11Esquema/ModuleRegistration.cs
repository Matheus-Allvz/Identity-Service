using IdentityService.Modules.M00Transversal.Config;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M13Isolamento.Interface;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M11Esquema;

public static class ModuleRegistration
{
    public static IServiceCollection AddM11Esquema(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<IdentityDbContext>((sp, options) =>
        {
            var isolation = sp.GetRequiredService<ITenantIsolation>();
            var connStr = EnvironmentConfigResolver.ResolveRuntimePostgresConnectionString(configuration);
            options.UseNpgsql(connStr)
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));
        });

        return services;
    }

    public static Task MigrateDatabaseAsync(string connectionString, bool autoMigrate = true, ILogger? logger = null)
        => SchemaMigrator.MigrateAsync(connectionString, autoMigrate, logger);
}
