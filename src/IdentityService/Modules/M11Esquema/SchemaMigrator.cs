using IdentityService.Modules.M11Esquema.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace IdentityService.Modules.M11Esquema;

/// <summary>
/// Migração no arranque. Primeiro compara, só com leitura, o histórico do banco com as migrações do assembly:
/// sem pendentes, nenhum DDL roda (nem o CREATE TABLE IF NOT EXISTS do histórico), o que permite subir com um
/// usuário só com DML (ambientes onde os DBAs aplicam o esquema). Com pendentes, aplica (AUTO_MIGRATE=true) ou falha.
/// </summary>
public static class SchemaMigrator
{
    public const string AutoMigrateVariable = "AUTO_MIGRATE";

    // Chave fixa do pg_advisory_lock que serializa a migração entre processos (sem DDL, sem privilégio extra).
    private const long MigrationLockKey = 0x1D3A71_0C0A11E5;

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
        // Migrações podem levar mais que o Command Timeout curto do tempo de execução (A-09).
        var migrationConnection = new NpgsqlConnectionStringBuilder(connectionString);
        if (migrationConnection.CommandTimeout is > 0 and < 300)
        {
            migrationConnection.CommandTimeout = 300;
        }

        optionsBuilder.UseNpgsql(migrationConnection.ConnectionString).UseSnakeCaseNamingConvention();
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

        // A-02: o lock só vale quando de fato vai migrar (o caminho só leitura acima nunca o toma). Dois processos
        // subindo juntos numa base vazia se serializam: o segundo espera e, ao entrar, vê que não há pendências.
        await using var lockConnection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await lockConnection.OpenAsync();
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", lockConnection))
        {
            lockCommand.Parameters.AddWithValue("key", MigrationLockKey);
            lockCommand.CommandTimeout = 0; // espera o outro processo terminar de migrar
            await lockCommand.ExecuteNonQueryAsync();
        }

        try
        {
            // Relê o histórico já com o lock: outro processo pode ter migrado enquanto esperávamos.
            var appliedNow = (await history.GetAppliedMigrationsAsync()).Select(h => h.MigrationId).ToList();
            var pendingNow = known.Except(appliedNow, StringComparer.Ordinal).ToList();
            if (pendingNow.Count == 0)
            {
                logger?.LogInformation(
                    "Outro processo já aplicou as migrações pendentes ({Applied} no histórico): nada a aplicar.", appliedNow.Count);
                return;
            }

            logger?.LogInformation(
                "Aplicando {Count} migração(ões) pendente(s): {Pending}. Já aplicadas: {Applied}.",
                pendingNow.Count, string.Join(", ", pendingNow), appliedNow.Count);
            await dbContext.Database.MigrateAsync();
            logger?.LogInformation("Migrações aplicadas: {Pending}.", string.Join(", ", pendingNow));
        }
        finally
        {
            // Fechar a conexão também libera o lock; o unlock explícito só evita esperar o fechamento.
            try
            {
                await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", lockConnection);
                unlock.Parameters.AddWithValue("key", MigrationLockKey);
                await unlock.ExecuteNonQueryAsync();
            }
            catch
            {
                // a conexão será descartada logo em seguida
            }
        }
    }
}
