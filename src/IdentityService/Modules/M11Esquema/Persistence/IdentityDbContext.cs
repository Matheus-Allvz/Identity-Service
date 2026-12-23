using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M11Esquema.Persistence;

public class IdentityDbContext : DbContext
{
    public DbSet<UserAccount> UserAccounts => Set<UserAccount>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<AuthAuditLog> AuthAuditLogs => Set<AuthAuditLog>();
    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectAccess> ProjectAccesses => Set<ProjectAccess>();

    public IdentityDbContext(DbContextOptions<IdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // ENT-04 user_account
        modelBuilder.Entity<UserAccount>(entity =>
        {
            entity.ToTable("user_account");
            entity.HasKey(e => e.Id).HasName("pk_user_account");
            entity.Property(e => e.Email).HasMaxLength(320).IsRequired();
            entity.Property(e => e.PasswordHash).HasMaxLength(255).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(160).IsRequired();
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(16).HasDefaultValue(UserStatus.ACTIVE).IsRequired();
            entity.Property(e => e.PlatformRole).HasConversion<string>().HasMaxLength(24).HasDefaultValue(PlatformRole.NONE).IsRequired();
            entity.Property(e => e.FailedLoginAttempts).HasDefaultValue(0).IsRequired();
            entity.Property(e => e.LoginFailures).HasColumnType("jsonb");
            entity.Property(e => e.LockedUntil).HasColumnType("timestamptz");
            entity.Property(e => e.MustChangePassword).HasDefaultValue(false).IsRequired();
            entity.Property(e => e.TemporaryPasswordExpiresAt).HasColumnType("timestamptz");
            entity.Property(e => e.DeletedAt).HasColumnType("timestamptz");
            entity.Property(e => e.DeletedBy);
            entity.Property(e => e.AnonymizedAt).HasColumnType("timestamptz");
            entity.Property(e => e.StatusBeforeDelete).HasConversion<string>().HasMaxLength(16);
            entity.Property(e => e.MfaEnabledAt).HasColumnType("timestamptz");
            entity.Property(e => e.LastTotpStep).HasDefaultValue(0L).IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz").IsRequired();
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamptz").IsRequired();

            entity.HasOne<UserAccount>()
                .WithMany()
                .HasForeignKey(e => e.DeletedBy)
                .HasConstraintName("fk_user_account_deleted_by")
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => e.Email).IsUnique().HasDatabaseName("uq_user_account_email");

            entity.ToTable(t =>
            {
                t.HasCheckConstraint("ck_user_account_email", "email = lower(btrim(email)) AND char_length(email) >= 5");
                t.HasCheckConstraint("ck_user_account_password_hash", "starts_with(password_hash, '$argon2id$v=19$m=19456,t=2,p=1$')");
                t.HasCheckConstraint("ck_user_account_name", "char_length(btrim(name)) >= 2");
                t.HasCheckConstraint("ck_user_account_status", "status IN ('ACTIVE','LOCKED','SUSPENDED','DELETED')");
                t.HasCheckConstraint("ck_user_account_platform_role", "platform_role IN ('NONE','PLATFORM_ADMIN')");
                t.HasCheckConstraint("ck_user_account_failed_login_attempts", "failed_login_attempts BETWEEN 0 AND 50");
                t.HasCheckConstraint("ck_user_account_locked_until", "(status = 'LOCKED') = (locked_until IS NOT NULL)");
                t.HasCheckConstraint("ck_user_account_temporary_password", "must_change_password = (temporary_password_expires_at IS NOT NULL)");
                // Gestão de usuários (Pedido 1, ADR-19 e ADR-26): exclusão lógica coerente no banco.
                t.HasCheckConstraint("ck_user_account_deleted", "(status = 'DELETED') = (deleted_at IS NOT NULL)");
                t.HasCheckConstraint("ck_user_account_anonymized", "anonymized_at IS NULL OR status = 'DELETED'");
                t.HasCheckConstraint("ck_user_account_status_before_delete", "status_before_delete IS NULL OR status_before_delete IN ('ACTIVE','SUSPENDED')");
                t.HasCheckConstraint("ck_user_account_deleted_state", "(status = 'DELETED') = (status_before_delete IS NOT NULL)");
                t.HasCheckConstraint("ck_user_account_mfa", "(mfa_enabled_at IS NULL) = (totp_secret_enc IS NULL)");
            });
        });

        // Códigos de recuperação do segundo fator (ADR-27 §2.6).
        modelBuilder.Entity<RecoveryCode>(entity =>
        {
            entity.ToTable("recovery_code");
            entity.HasKey(e => new { e.UserId, e.CodeHash }).HasName("pk_recovery_code");
            entity.Property(e => e.CodeHash).HasColumnType("char(64)").IsRequired();
            entity.Property(e => e.UsedAt).HasColumnType("timestamptz");

            entity.HasOne<UserAccount>().WithMany().HasForeignKey(e => e.UserId)
                .HasConstraintName("fk_recovery_code_user_id").OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(t => t.HasCheckConstraint("ck_recovery_code_code_hash", "code_hash ~ '^[0-9a-f]{64}$'"));
        });

        // ENT-08 refresh_token
        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.ToTable("refresh_token");
            entity.HasKey(e => e.Id).HasName("pk_refresh_token");
            entity.Property(e => e.FamilyId).IsRequired();
            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.TokenHash).HasColumnType("char(64)").IsRequired();
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(16).HasDefaultValue(RefreshTokenStatus.ACTIVE).IsRequired();
            entity.Property(e => e.ReplacedById);
            entity.Property(e => e.ExpiresAt).HasColumnType("timestamptz").IsRequired();
            entity.Property(e => e.ConsumedAt).HasColumnType("timestamptz");
            entity.Property(e => e.RevokedAt).HasColumnType("timestamptz");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz").IsRequired();
            entity.Property(e => e.OriginIp).HasMaxLength(45);

            entity.HasOne(e => e.User)
                .WithMany(u => u.RefreshTokens)
                .HasForeignKey(e => e.UserId)
                .HasConstraintName("fk_refresh_token_user_id")
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.ReplacedBy)
                .WithMany()
                .HasForeignKey(e => e.ReplacedById)
                .HasConstraintName("fk_refresh_token_replaced_by_id")
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => e.TokenHash).IsUnique().HasDatabaseName("uq_refresh_token_token_hash");
            entity.HasIndex(e => e.FamilyId).HasDatabaseName("ix_refresh_token_family_id");
            entity.HasIndex(e => new { e.UserId, e.Status }).HasDatabaseName("ix_refresh_token_user_id_status");
            entity.HasIndex(e => e.FamilyId)
                .IsUnique()
                .HasFilter("status = 'ACTIVE'")
                .HasDatabaseName("uq_refresh_token_family_active");

            entity.ToTable(t =>
            {
                t.HasCheckConstraint("ck_refresh_token_token_hash", "token_hash ~ '^[0-9a-f]{64}$'");
                t.HasCheckConstraint("ck_refresh_token_origin_ip", "origin_ip IS NULL OR char_length(origin_ip) BETWEEN 2 AND 45");
                t.HasCheckConstraint("ck_refresh_token_status", "status IN ('ACTIVE','CONSUMED','REVOKED')");
                t.HasCheckConstraint("ck_refresh_token_expires_at", "expires_at > created_at");
                t.HasCheckConstraint("ck_refresh_token_status_dates",
                    "(status <> 'ACTIVE' OR (consumed_at IS NULL AND revoked_at IS NULL)) " +
                    "AND (status <> 'CONSUMED' OR (consumed_at IS NOT NULL AND revoked_at IS NULL)) " +
                    "AND (status <> 'REVOKED' OR revoked_at IS NOT NULL)");
            });
        });

        // Projetos (ADR-27 §2.3); os limites são os da validação em ProjectEndpoints.
        modelBuilder.Entity<Project>(entity =>
        {
            entity.ToTable("project");
            entity.HasKey(e => e.Id).HasName("pk_project");
            entity.Property(e => e.Slug).HasMaxLength(40).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(160).IsRequired();
            entity.Property(e => e.Url).HasMaxLength(2048).IsRequired();
            entity.Property(e => e.Icon).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(e => e.SortOrder).IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz").IsRequired();
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamptz").IsRequired();

            entity.HasIndex(e => e.Slug).IsUnique().HasDatabaseName("uq_project_slug");

            entity.ToTable(t =>
            {
                t.HasCheckConstraint("ck_project_slug", "slug ~ '^[a-z0-9][a-z0-9-]{1,39}$'");
                t.HasCheckConstraint("ck_project_name", "name = btrim(name) AND char_length(name) >= 2");
                t.HasCheckConstraint("ck_project_url", @"url ~ '^[Hh][Tt][Tt][Pp][Ss]://(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9._-]+)(:[0-9]{1,5})?([/?][^#[:space:]]*)?$'");
                t.HasCheckConstraint("ck_project_status", "status IN ('ACTIVE','SUSPENDED')");
            });
        });

        // Quem entra em cada projeto (ADR-27 §2.3).
        modelBuilder.Entity<ProjectAccess>(entity =>
        {
            entity.ToTable("project_access");
            entity.HasKey(e => new { e.UserId, e.ProjectId }).HasName("pk_project_access");
            entity.Property(e => e.Role).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz").IsRequired();

            entity.HasOne<UserAccount>().WithMany().HasForeignKey(e => e.UserId)
                .HasConstraintName("fk_project_access_user_id").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .HasConstraintName("fk_project_access_project_id").OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<UserAccount>().WithMany().HasForeignKey(e => e.CreatedBy)
                .HasConstraintName("fk_project_access_created_by").OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(t => t.HasCheckConstraint("ck_project_access_role", "role IN ('USER','ADMIN')"));
        });

        // ENT-09 auth_audit_log
        modelBuilder.Entity<AuthAuditLog>(entity =>
        {
            entity.ToTable("auth_audit_log");
            entity.HasKey(e => e.Id).HasName("pk_auth_audit_log");
            entity.Property(e => e.EventType).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(e => e.UserId);
            entity.Property(e => e.ActorUserId);
            entity.Property(e => e.ProjectId);
            entity.Property(e => e.IpAddress).HasMaxLength(45).IsRequired();
            entity.Property(e => e.CorrelationId).IsRequired();
            entity.Property(e => e.Metadata).HasColumnType("jsonb").HasDefaultValue("{}").IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz").IsRequired();

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .HasConstraintName("fk_auth_audit_log_user_id")
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.ActorUser)
                .WithMany()
                .HasForeignKey(e => e.ActorUserId)
                .HasConstraintName("fk_auth_audit_log_actor_user_id")
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => new { e.UserId, e.CreatedAt }).HasDatabaseName("ix_auth_audit_log_user_id_created_at");

            entity.ToTable(t =>
            {
                t.HasCheckConstraint("ck_auth_audit_log_event_type", "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','USER_STATUS_CHANGED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED'," +
                    "'USER_DELETED','USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED'," +
                    "'SESSIONS_LISTED','INVITE_SENT','INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED'," +
                    "'PROJECT_CREATED','PROJECT_UPDATED','PROJECT_STATUS_CHANGED'," +
                    "'PROJECT_ACCESS_GRANTED','PROJECT_ACCESS_ROLE_CHANGED','PROJECT_ACCESS_REMOVED','MFA_ENABLED'," +
                    "'MFA_DEVICE_CHANGED','MFA_DISABLED','MFA_RECOVERY_CODES_GENERATED','LOGIN_MFA_REQUIRED')");
                t.HasCheckConstraint("ck_auth_audit_log_ip_address", "char_length(ip_address) BETWEEN 2 AND 45");
                t.HasCheckConstraint("ck_auth_audit_log_metadata", "jsonb_typeof(metadata) = 'object'");
            });
        });
    }
}
