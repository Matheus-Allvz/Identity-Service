using System.Text.Json;
using Npgsql;

namespace IdentityService.Modules.M16ContasServico;

public enum ServiceAccountBootstrapOutcome
{
    /// <summary>Sem as variáveis: o banco não é tocado.</summary>
    NotConfigured,

    /// <summary>As contas foram processadas (o desfecho de cada uma está em <see cref="ServiceAccountBootstrapResult.Accounts"/>).</summary>
    Completed,

    /// <summary>Formato errado, conta incompleta, tenant inexistente ou suspenso, grupo suspenso ou escopo inativo.</summary>
    Invalid,

    /// <summary>A role da conexão ignora a RLS (superusuária, BYPASSRLS ou dona da tabela): nada foi gravado.</summary>
    RlsBypassed,

    /// <summary>A role da conexão não tem INSERT em <c>service_account</c>: nada foi gravado.</summary>
    NoPermission
}

public enum ServiceAccountOutcome
{
    Created,
    AlreadyExists,
    ExistsInOtherTenant,
    NoPermission,
    Invalid
}

public sealed record ServiceAccountBootstrapAccount(string ClientId, ServiceAccountOutcome Outcome, string? Detail);

public sealed record ServiceAccountBootstrapResult(
    ServiceAccountBootstrapOutcome Outcome,
    IReadOnlyList<ServiceAccountBootstrapAccount> Accounts,
    string? Detail);

/// <summary>
/// T-015 (D-35, ADR-15 §8): cria na subida as contas de serviço de <c>SERVICE_ACCOUNT_BOOTSTRAP_&lt;n&gt;_*</c> cujo
/// <c>client_id</c> ainda não existe. Grava com a conexão da role de login, sem interceptor e sem
/// <c>SET ROLE identity_app</c>, numa transação por conta limitada ao tenant da conta (<c>app.allowed_tenants</c> e
/// <c>app.write_tenants</c> = tenant, <c>app.auth_flow</c> = false). Sem evento, rota ou migração. No log, só o
/// <c>client_id</c> e o desfecho; nunca o hash.
/// </summary>
public static class ServiceAccountBootstrapper
{
    // Chave própria, distinta da MigrationLockKey do SchemaMigrator e da BootstrapLockKey do primeiro admin.
    private const long BootstrapLockKey = 0x1D3A71_5E7AC001;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <param name="beforeInsert">Gancho de teste: roda na transação da conta, depois das verificações e antes do INSERT.</param>
    public static async Task<ServiceAccountBootstrapResult> RunAsync(
        string connectionString,
        IConfiguration configuration,
        ILogger logger,
        Func<NpgsqlConnection, NpgsqlTransaction, ServiceAccountBootstrapEntry, Task>? beforeInsert = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        // (a) Formato, antes de tocar no banco.
        var settings = ServiceAccountBootstrapSettings.Resolve(configuration);
        switch (settings.Status)
        {
            case ServiceAccountBootstrapStatus.NotConfigured:
                return new ServiceAccountBootstrapResult(ServiceAccountBootstrapOutcome.NotConfigured, [], null);
            case ServiceAccountBootstrapStatus.Invalid:
                return new ServiceAccountBootstrapResult(ServiceAccountBootstrapOutcome.Invalid, [], settings.Describe());
        }

        timeProvider ??= TimeProvider.System;

        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // (a2) Guarda de RLS: a role que ignora a RLS gravaria sem a restrição ao tenant.
        if (await IgnoresRlsAsync(connection, cancellationToken))
        {
            logger.LogWarning("Contas de serviço: role ignora a RLS; contas de serviço não criadas.");
            return new ServiceAccountBootstrapResult(
                ServiceAccountBootstrapOutcome.RlsBypassed,
                settings.Entries.Select(e => new ServiceAccountBootstrapAccount(e.ClientId, ServiceAccountOutcome.NoPermission, null)).ToList(),
                null);
        }

        // (b) Sem INSERT na tabela: erro no log e a subida segue.
        if (!await ScalarAsync<bool>(connection, null, "SELECT has_table_privilege(current_user, 'service_account', 'INSERT')", cancellationToken))
        {
            foreach (var entry in settings.Entries)
            {
                LogNoPermission(logger, entry.ClientId);
            }

            return new ServiceAccountBootstrapResult(
                ServiceAccountBootstrapOutcome.NoPermission,
                settings.Entries.Select(e => new ServiceAccountBootstrapAccount(e.ClientId, ServiceAccountOutcome.NoPermission, null)).ToList(),
                null);
        }

        // (c) Uma transação por conta.
        var accounts = new List<ServiceAccountBootstrapAccount>();
        foreach (var entry in settings.Entries)
        {
            var account = await ProcessAsync(connection, entry, beforeInsert, timeProvider, cancellationToken);
            accounts.Add(account);

            switch (account.Outcome)
            {
                case ServiceAccountOutcome.Created:
                    logger.LogInformation("Conta de serviço {ClientId}: criada.", entry.ClientId);
                    break;
                case ServiceAccountOutcome.AlreadyExists:
                    logger.LogInformation("Conta de serviço {ClientId}: já existe.", entry.ClientId);
                    break;
                case ServiceAccountOutcome.ExistsInOtherTenant:
                    logger.LogWarning("Conta de serviço {ClientId}: client_id já existe, possivelmente noutro tenant; nada alterado.", entry.ClientId);
                    break;
                case ServiceAccountOutcome.NoPermission:
                    LogNoPermission(logger, entry.ClientId);
                    break;
                case ServiceAccountOutcome.Invalid:
                    logger.LogWarning("Conta de serviço {ClientId}: inválida: {Detail}.", entry.ClientId, account.Detail);
                    break;
            }
        }

        var invalid = accounts.Where(a => a.Outcome == ServiceAccountOutcome.Invalid).Select(a => a.Detail).ToList();
        return invalid.Count > 0
            ? new ServiceAccountBootstrapResult(ServiceAccountBootstrapOutcome.Invalid, accounts, string.Join("; ", invalid))
            : new ServiceAccountBootstrapResult(ServiceAccountBootstrapOutcome.Completed, accounts, null);
    }

    private static void LogNoPermission(ILogger logger, string clientId) =>
        logger.LogError("Conta de serviço {ClientId}: sem permissão; nada criado.", clientId);

    private static async Task<bool> IgnoresRlsAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        await ScalarAsync<bool>(connection, null,
            "SELECT coalesce((SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname = current_user), false) " +
            "OR EXISTS (SELECT 1 FROM pg_tables WHERE schemaname = current_schema() AND tablename = 'service_account' AND tableowner = current_user)",
            cancellationToken);

    private static async Task<ServiceAccountBootstrapAccount> ProcessAsync(
        NpgsqlConnection connection,
        ServiceAccountBootstrapEntry entry,
        Func<NpgsqlConnection, NpgsqlTransaction, ServiceAccountBootstrapEntry, Task>? beforeInsert,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(@key)", cancellationToken, ("key", BootstrapLockKey));

            // Só o tenant da conta, nunca o fluxo de autenticação.
            var tenant = entry.TenantId.ToString();
            await ExecuteAsync(connection, transaction,
                "SELECT set_config('app.allowed_tenants', @t, true), set_config('app.write_tenants', @t, true), set_config('app.auth_flow', 'false', true)",
                cancellationToken, ("t", tenant));

            // client_id existente (visível no tenant): nada a fazer.
            if (await ScalarAsync<bool>(connection, transaction,
                    "SELECT EXISTS (SELECT 1 FROM service_account WHERE client_id = @c)", cancellationToken, ("c", entry.ClientId)))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new ServiceAccountBootstrapAccount(entry.ClientId, ServiceAccountOutcome.AlreadyExists, null);
            }

            var invalid = await ValidateAsync(connection, transaction, entry, cancellationToken);
            if (invalid.Detail is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new ServiceAccountBootstrapAccount(entry.ClientId, ServiceAccountOutcome.Invalid, invalid.Detail);
            }

            if (beforeInsert != null)
            {
                await beforeInsert(connection, transaction, entry);
            }

            var now = timeProvider.GetUtcNow();
            await ExecuteAsync(connection, transaction,
                "INSERT INTO service_account (id, client_id, client_secret_hash, tenant_id, role_id, status, created_at, updated_at) " +
                "VALUES (@id, @c, @h, @t, @r, 'ACTIVE', @now, @now)",
                cancellationToken,
                ("id", Guid.CreateVersion7(now)), ("c", entry.ClientId), ("h", entry.SecretHash),
                ("t", entry.TenantId), ("r", entry.RoleId), ("now", now));

            var metadata = JsonSerializer.Serialize(
                new { origin = "bootstrap", entity = "service_account", client_id = entry.ClientId }, JsonOptions);
            await ExecuteAsync(connection, transaction,
                "INSERT INTO auth_audit_log (id, event_type, user_id, actor_user_id, tenant_id, group_id, ticket_id, ip_address, correlation_id, metadata, created_at) " +
                "VALUES (@id, 'USER_CREATED', NULL, NULL, @t, @g, NULL, '0.0.0.0', @corr, @m::jsonb, @now)",
                cancellationToken,
                ("id", Guid.CreateVersion7(now)), ("t", entry.TenantId), ("g", invalid.GroupId),
                ("corr", Guid.CreateVersion7(now)), ("m", metadata), ("now", now));

            await transaction.CommitAsync(cancellationToken);
            return new ServiceAccountBootstrapAccount(entry.ClientId, ServiceAccountOutcome.Created, null);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // O client_id existe noutro tenant, invisível pela RLS: nada é alterado, e não é o mesmo que "já existe".
            await transaction.RollbackAsync(cancellationToken);
            return new ServiceAccountBootstrapAccount(entry.ClientId, ServiceAccountOutcome.ExistsInOtherTenant, null);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            // Sem privilégio numa das tabelas, ou a RLS recusou a linha: nada é gravado.
            await transaction.RollbackAsync(cancellationToken);
            return new ServiceAccountBootstrapAccount(entry.ClientId, ServiceAccountOutcome.NoPermission, null);
        }
    }

    // Tenant e grupo ACTIVE e escopo do papel ativo no tenant, como o TokenEndpoint exige. Detail só com o nome da variável.
    private static async Task<(string? Detail, Guid GroupId)> ValidateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ServiceAccountBootstrapEntry entry, CancellationToken cancellationToken)
    {
        string? tenantStatus = null, groupStatus = null;
        var groupId = Guid.Empty;
        await using (var command = new NpgsqlCommand(
            "SELECT t.status, g.status, t.group_id FROM tenant t JOIN economic_group g ON g.id = t.group_id WHERE t.id = @t",
            connection, transaction))
        {
            command.Parameters.AddWithValue("t", entry.TenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                tenantStatus = reader.GetString(0);
                groupStatus = reader.GetString(1);
                groupId = reader.GetGuid(2);
            }
        }

        if (tenantStatus is null)
        {
            return ($"{entry.TenantIdVariable}: tenant inexistente", groupId);
        }

        if (tenantStatus != "ACTIVE")
        {
            return ($"{entry.TenantIdVariable}: tenant suspenso", groupId);
        }

        if (groupStatus != "ACTIVE")
        {
            return ($"{entry.TenantIdVariable}: grupo econômico suspenso", groupId);
        }

        var scope = await ScalarAsync<string?>(connection, transaction, "SELECT scope FROM role WHERE id = @r", cancellationToken, ("r", entry.RoleId));
        if (scope is null)
        {
            return ($"{entry.RoleIdVariable}: papel inexistente", groupId);
        }

        if (!await ScalarAsync<bool>(connection, transaction,
                "SELECT EXISTS (SELECT 1 FROM tenant_scope WHERE tenant_id = @t AND scope = @s AND is_active)",
                cancellationToken, ("t", entry.TenantId), ("s", scope)))
        {
            return ($"{entry.RoleIdVariable}: escopo do papel inativo no tenant", groupId);
        }

        return (null, groupId);
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<T> ScalarAsync<T>(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? default! : (T)result;
    }
}
