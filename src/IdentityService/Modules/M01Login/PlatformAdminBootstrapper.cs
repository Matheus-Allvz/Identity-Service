using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IdentityService.Modules.M01Login;

public enum PlatformAdminBootstrapOutcome
{
    /// <summary>Sem as variáveis do primeiro admin: nada a fazer.</summary>
    NotConfigured,

    /// <summary>A conta foi criada agora.</summary>
    Created,

    /// <summary>Já existe um PLATFORM_ADMIN (qualquer status): nada foi criado nem alterado.</summary>
    AlreadyExists,

    /// <summary>Configuração inválida, ou e-mail que já pertence a outra conta (a conta não é elevada).</summary>
    Invalid
}

public sealed record PlatformAdminBootstrapResult(PlatformAdminBootstrapOutcome Outcome, Guid? UserId, string? Detail);

/// <summary>
/// NEW-10: cria o primeiro PLATFORM_ADMIN na subida, depois das migrações e antes de aceitar tráfego, a partir das
/// variáveis <c>PLATFORM_ADMIN_BOOTSTRAP_*</c>. Trava consultiva (<c>pg_advisory_xact_lock</c>) entre instâncias, sem
/// DDL, sem evento na Outbox. Escreve com o usuário de aplicação via <c>SET ROLE identity_app</c> (sem BYPASSRLS).
/// Nada de e-mail, nome, hash ou senha vai para log ou auditoria.
/// </summary>
public static class PlatformAdminBootstrapper
{
    // Chave própria, distinta da MigrationLockKey do SchemaMigrator.
    private const long BootstrapLockKey = 0x1D3A71_B007AD41;

    private const int MaxAttempts = 3;

    /// <param name="afterChecks">Gancho de teste: roda depois das verificações e antes da gravação.</param>
    public static async Task<PlatformAdminBootstrapResult> RunAsync(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        Func<Task>? afterChecks = null,
        CancellationToken cancellationToken = default)
    {
        var settings = PlatformAdminBootstrapSettings.Resolve(configuration);
        if (settings.Status == PlatformAdminBootstrapStatus.NotConfigured)
        {
            return new PlatformAdminBootstrapResult(PlatformAdminBootstrapOutcome.NotConfigured, null, null);
        }

        if (settings.Status == PlatformAdminBootstrapStatus.Invalid)
        {
            return new PlatformAdminBootstrapResult(PlatformAdminBootstrapOutcome.Invalid, null, settings.Describe());
        }

        PlatformAdminBootstrapResult result = new(PlatformAdminBootstrapOutcome.AlreadyExists, null, null);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                // Cada tentativa usa um escopo (e uma transação) novos: um 23505 aborta a transação do Postgres.
                result = await TryCreateAsync(services, settings, afterChecks, cancellationToken);
                break;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Outro processo gravou antes: refaz a verificação (agora verá o admin, ou a conta dona do e-mail).
                afterChecks = null;
                result = new PlatformAdminBootstrapResult(PlatformAdminBootstrapOutcome.AlreadyExists, null, null);
            }
        }

        switch (result.Outcome)
        {
            case PlatformAdminBootstrapOutcome.Created:
                logger.LogInformation("Primeiro admin da plataforma: criado (user_id {UserId}).", result.UserId);
                break;
            case PlatformAdminBootstrapOutcome.AlreadyExists:
                logger.LogInformation("Primeiro admin da plataforma: já existe.");
                break;
            case PlatformAdminBootstrapOutcome.Invalid:
                logger.LogWarning("Primeiro admin da plataforma: inválido ({Detail}).", result.Detail);
                break;
        }

        return result;
    }

    private static async Task<PlatformAdminBootstrapResult> TryCreateAsync(
        IServiceProvider services,
        PlatformAdminBootstrapSettings settings,
        Func<Task>? afterChecks,
        CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;

        // Contexto explícito da subida: sem tenants e sem bypass, para o RlsConnectionInterceptor aplicar
        // SET ROLE identity_app e app.auth_flow = false. Não depende do fallback do IdentityDbContext (que faz bypass).
        var authContext = (AuthContext)provider.GetRequiredService<IAuthContext>();
        authContext.BypassTenantFilter = false;
        authContext.IsAuthenticated = false;
        authContext.AllowedTenants = [];
        authContext.CorrelationId = Guid.CreateVersion7();
        authContext.IpAddress = "0.0.0.0";

        var db = provider.GetRequiredService<IdentityDbContext>();
        var timeProvider = provider.GetRequiredService<TimeProvider>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [BootstrapLockKey], cancellationToken);

        // (1) Já existe um PLATFORM_ADMIN (qualquer status): não faz nada.
        if (await db.UserAccounts.AsNoTracking().AnyAsync(u => u.PlatformRole == PlatformRole.PLATFORM_ADMIN, cancellationToken))
        {
            return new PlatformAdminBootstrapResult(PlatformAdminBootstrapOutcome.AlreadyExists, null, null);
        }

        // (2) O e-mail já pertence a outra conta: configuração inválida; a conta não é elevada.
        if (await db.UserAccounts.AsNoTracking().AnyAsync(u => u.Email == settings.Email, cancellationToken))
        {
            return new PlatformAdminBootstrapResult(
                PlatformAdminBootstrapOutcome.Invalid,
                null,
                $"{PlatformAdminBootstrapSettings.EmailVariable}: o e-mail já pertence a outra conta");
        }

        if (afterChecks != null)
        {
            await afterChecks();
        }

        // (3) Insere a conta e a auditoria.
        var now = timeProvider.GetUtcNow();
        var userId = Guid.CreateVersion7(now);
        db.UserAccounts.Add(new UserAccount
        {
            Id = userId,
            Email = settings.Email!,
            Name = settings.Name!,
            PasswordHash = settings.PasswordHash!,
            Status = UserStatus.ACTIVE,
            PlatformRole = PlatformRole.PLATFORM_ADMIN,
            FailedLoginAttempts = 0,
            LockedUntil = null,
            MustChangePassword = false,
            TemporaryPasswordExpiresAt = null,
            CreatedAt = now,
            UpdatedAt = now
        });

        provider.GetRequiredService<IAuditLog>().Append(
            AuditEventType.USER_CREATED, userId, null, null, null, null, new { origin = "bootstrap" });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new PlatformAdminBootstrapResult(PlatformAdminBootstrapOutcome.Created, userId, null);
    }
}
