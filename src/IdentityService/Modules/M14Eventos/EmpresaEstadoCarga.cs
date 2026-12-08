using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M04Tenants.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IdentityService.Modules.M14Eventos;

/// <summary>Quantidades de uma execução da carga inicial do EV-06.</summary>
public sealed record EmpresaEstadoCargaResult(int Published, int Skipped, int Failed);

/// <summary>
/// NEW-12 (ADR-17 §2, "Carga inicial"): grava um EV-06 <c>empresa_atualizada</c> por tenant existente, com o estado lido do
/// banco (IF-10.x) e gravado pela IF-07.7. Percorre os tenants em lotes de até 100, ordenados por <c>id</c>; cada lote tem
/// transação própria com <c>pg_advisory_xact_lock</c> bloqueante na mesma chave (duas instâncias se alternam lote a lote) e
/// <c>app.auth_flow</c> local à transação. Por tenant, num <c>SAVEPOINT</c>: pula se a outbox já tem EV-06 da mesma versão
/// (<c>updated_at</c> comparado como data) e não <c>FAILED</c>; senão grava. Um erro num tenant desfaz só o savepoint, gera
/// aviso com o id do tenant e o SQLSTATE (sem CNPJ nem razão social) e a carga segue. Sem token: cabeçalhos com
/// <c>initiator_user_id</c> = <c>tenant_id</c>, sem <c>actor_user_id</c>, <c>acting_scope</c> e <c>view_mode</c> = NONE,
/// <c>allowed_tenants</c> vazio e um <c>correlation_id</c> novo por execução. Rodar de novo é inofensivo.
/// </summary>
public sealed class EmpresaEstadoCarga
{
    /// <summary>Chave própria da trava consultiva da carga (diferente das do bootstrap).</summary>
    public const long LockKey = 0x1D3A71_E06CA0A6;

    public const int BatchSize = 100;

    private const string Savepoint = "empresa_estado_carga";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EmpresaEstadoCarga> _logger;

    public EmpresaEstadoCarga(IServiceScopeFactory scopeFactory, ILogger<EmpresaEstadoCarga> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<EmpresaEstadoCargaResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.CreateVersion7();
        int published = 0, skipped = 0, failed = 0;
        var last = Guid.Empty;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var scope = _scopeFactory.CreateScope();
            var provider = scope.ServiceProvider;

            // Contexto explícito, sem token: sem tenants, sem bypass e sem usuário (o RlsConnectionInterceptor aplica
            // SET ROLE identity_app). Os cabeçalhos do EV-06 saem com initiator_user_id = tenant_id e acting_scope NONE.
            var authContext = (AuthContext)provider.GetRequiredService<IAuthContext>();
            authContext.BypassTenantFilter = false;
            authContext.IsAuthenticated = false;
            authContext.AllowedTenants = [];
            authContext.CorrelationId = correlationId;

            var db = provider.GetRequiredService<IdentityDbContext>();
            var reader = provider.GetRequiredService<ITenantStateReader>();
            var outbox = provider.GetRequiredService<IEventOutbox>();

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            // Trava bloqueante: a outra instância pode segurá-la por um lote inteiro, mais que o timeout de comando. Só este
            // comando espera sem limite (a parada do serviço ainda o cancela); os demais seguem com o timeout normal.
            var commandTimeout = db.Database.GetCommandTimeout();
            db.Database.SetCommandTimeout(0);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [LockKey], cancellationToken);
            db.Database.SetCommandTimeout(commandTimeout);
            await db.Database.ExecuteSqlRawAsync("SELECT set_config('app.auth_flow', 'true', true)", cancellationToken);

            var ids = await db.Database
                .SqlQuery<Guid>($"SELECT id AS \"Value\" FROM tenant WHERE id > {last} ORDER BY id LIMIT {BatchSize}")
                .ToListAsync(cancellationToken);

            foreach (var tenantId in ids)
            {
                await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
                try
                {
                    if (await HasSameVersionAsync(db, tenantId, cancellationToken))
                    {
                        skipped++;
                    }
                    else
                    {
                        var state = await reader.GetTenantStateAsync(tenantId, cancellationToken);
                        if (state is null)
                        {
                            skipped++;
                        }
                        else
                        {
                            outbox.EnqueueTenantState(state);
                            await db.SaveChangesAsync(cancellationToken);
                            published++;
                        }
                    }

                    await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    await transaction.RollbackToSavepointAsync(Savepoint, cancellationToken);
                    db.ChangeTracker.Clear();
                    failed++;
                    _logger.LogWarning(
                        "Carga inicial do EV-06: o tenant {TenantId} falhou (SQLSTATE {SqlState}) e será tentado na próxima execução; a carga segue, correlation_id {CorrelationId}.",
                        tenantId, SqlStateOf(ex), correlationId);
                }
            }

            await transaction.CommitAsync(cancellationToken);

            if (ids.Count < BatchSize)
            {
                break;
            }

            last = ids[^1];
        }

        _logger.LogInformation(
            "Carga inicial do EV-06 terminada: {Published} publicados, {Skipped} ignorados, {Failed} com erro, correlation_id {CorrelationId}.",
            published, skipped, failed, correlationId);
        return new EmpresaEstadoCargaResult(published, skipped, failed);
    }

    // Idempotência sem tabela nova: a outbox guarda as linhas publicadas. A comparação é como data, porque o texto do
    // payload (formato "O", 7 casas) difere do texto do timestamptz (6 casas) mesmo quando o instante é o mesmo.
    private static Task<bool> HasSameVersionAsync(IdentityDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1
                FROM outbox_message o
                JOIN tenant t ON t.id = {tenantId}
                WHERE o.topic = 'empresa_atualizada'
                  AND o.partition_key = {tenantId.ToString("D")}
                  AND (o.payload->>'updated_at')::timestamptz = t.updated_at
                  AND o.status <> 'FAILED') AS "Value"
            """).SingleAsync(cancellationToken);

    private static string SqlStateOf(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres.SqlState;
            }
        }

        return ex.GetType().Name;
    }
}
