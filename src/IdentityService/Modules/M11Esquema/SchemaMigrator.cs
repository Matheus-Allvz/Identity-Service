using IdentityService.Modules.M11Esquema.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace IdentityService.Modules.M11Esquema;

/// <summary>
/// Migração no arranque. Primeiro compara, só com leitura, o histórico do banco com as migrações do assembly:
/// sem pendentes, nenhum DDL roda (nem o CREATE TABLE IF NOT EXISTS do histórico), o que permite subir com um
/// usuário só com DML (ambientes onde os DBAs aplicam o esquema). Com pendentes, aplica (AUTO_MIGRATE=true) ou falha.
/// </summary>
public static class SchemaMigrator
{
    public const string AutoMigrateVariable = "AUTO_MIGRATE";

    /// <summary>Ausente ou vazio → true (comportamento atual). Aceita true/false/1/0; qualquer outro valor falha.</summary>
    public static bool ResolveAutoMigrate(IConfiguration configuration)
    {
        var raw = configuration[AutoMigrateVariable];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => throw new InvalidOperationException($"{AutoMigrateVariable} inválida: use true ou false.")
        };
    }

    public static async Task MigrateAsync(string connectionString, bool autoMigrate = true, ILogger? logger = null)
    {
        var optionsBuilder = new DbContextOptionsBuilder<IdentityDbContext>();
        optionsBuilder.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
        await using var dbContext = new IdentityDbContext(optionsBuilder.Options);

        // Somente leitura: o repositório de histórico do EF não cria nada ao consultar.
        var history = dbContext.GetService<IHistoryRepository>();
        var applied = (await history.GetAppliedMigrationsAsync()).Select(h => h.MigrationId).ToList();
        var known = dbContext.Database.GetMigrations().ToList();
        var pending = known.Except(applied, StringComparer.Ordinal).ToList();

        if (pending.Count == 0)
        {
            logger?.LogInformation(
                "Esquema já migrado ({Applied} migrações no histórico): nenhuma migração a aplicar, nenhum DDL executado.",
                applied.Count);
            return;
        }

        if (!autoMigrate)
        {
            var message = $"{AutoMigrateVariable}=false e há {pending.Count} migração(ões) pendente(s): " +
                          $"{string.Join(", ", pending)}. Aplique o DDL (ver Docs/DDL-AWS-AddUserProvisioning.sql e o " +
                          "Alinhamento) ou habilite AUTO_MIGRATE. Nenhum DDL foi tentado.";
            logger?.LogError("{Message}", message);
            throw new InvalidOperationException(message);
        }

        logger?.LogInformation(
            "Aplicando {Count} migração(ões) pendente(s): {Pending}. Já aplicadas: {Applied}.",
            pending.Count, string.Join(", ", pending), applied.Count);
        await dbContext.Database.MigrateAsync();
        logger?.LogInformation("Migrações aplicadas: {Pending}.", string.Join(", ", pending));
    }
}
