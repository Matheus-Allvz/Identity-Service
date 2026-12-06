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

    /// <summary>
    /// Só leitura: confirma que o schema de DB_SCHEMA existe. Sem isso o PostgreSQL ignora o schema inexistente no
    /// search_path e o EF tentaria criar o histórico no public. Lança com mensagem explícita, sem tentar DDL.
    /// </summary>
    public static async Task EnsureSchemaExistsAsync(string connectionString, string? schema, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            return;
        }

        var name = schema.Trim();
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM information_schema.schemata WHERE schema_name = @name)", connection);
        command.Parameters.AddWithValue("name", name);
        var exists = (bool)(await command.ExecuteScalarAsync() ?? false);

        if (!exists)
        {
            var message = $"schema '{name}' não existe (DB_SCHEMA); aplicar o DDL dos DBAs. Nenhum DDL foi tentado.";
            logger?.LogError("{Message}", message);
            throw new InvalidOperationException(message);
        }

        logger?.LogInformation("Schema '{Schema}' encontrado.", name);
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
