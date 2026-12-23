using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IdentityService.Modules.M11Esquema.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PersonalInitial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "project",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_project", x => x.id);
                    table.CheckConstraint("ck_project_name", "name = btrim(name) AND char_length(name) >= 2");
                    table.CheckConstraint("ck_project_slug", "slug ~ '^[a-z0-9][a-z0-9-]{1,39}$'");
                    table.CheckConstraint("ck_project_status", "status IN ('ACTIVE','SUSPENDED')");
                    table.CheckConstraint("ck_project_url", "url ~ '^[Hh][Tt][Tt][Pp][Ss]://(\\[[0-9A-Fa-f:.]+\\]|[A-Za-z0-9._-]+)(:[0-9]{1,5})?([/?][^#[:space:]]*)?$'");
                });

            migrationBuilder.CreateTable(
                name: "user_account",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    password_hash = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "ACTIVE"),
                    platform_role = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false, defaultValue: "NONE"),
                    failed_login_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    login_failures = table.Column<string>(type: "jsonb", nullable: true),
                    locked_until = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    must_change_password = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    temporary_password_expires_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    deleted_by = table.Column<Guid>(type: "uuid", nullable: true),
                    anonymized_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    status_before_delete = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    totp_secret_enc = table.Column<byte[]>(type: "bytea", nullable: true),
                    mfa_enabled_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    last_totp_step = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_account", x => x.id);
                    table.CheckConstraint("ck_user_account_anonymized", "anonymized_at IS NULL OR status = 'DELETED'");
                    table.CheckConstraint("ck_user_account_deleted", "(status = 'DELETED') = (deleted_at IS NOT NULL)");
                    table.CheckConstraint("ck_user_account_deleted_state", "(status = 'DELETED') = (status_before_delete IS NOT NULL)");
                    table.CheckConstraint("ck_user_account_email", "email = lower(btrim(email)) AND char_length(email) >= 5");
                    table.CheckConstraint("ck_user_account_failed_login_attempts", "failed_login_attempts BETWEEN 0 AND 50");
                    table.CheckConstraint("ck_user_account_locked_until", "(status = 'LOCKED') = (locked_until IS NOT NULL)");
                    table.CheckConstraint("ck_user_account_mfa", "(mfa_enabled_at IS NULL) = (totp_secret_enc IS NULL)");
                    table.CheckConstraint("ck_user_account_name", "char_length(btrim(name)) >= 2");
                    table.CheckConstraint("ck_user_account_password_hash", "starts_with(password_hash, '$argon2id$v=19$m=19456,t=2,p=1$')");
                    table.CheckConstraint("ck_user_account_platform_role", "platform_role IN ('NONE','PLATFORM_ADMIN')");
                    table.CheckConstraint("ck_user_account_status", "status IN ('ACTIVE','LOCKED','SUSPENDED','DELETED')");
                    table.CheckConstraint("ck_user_account_status_before_delete", "status_before_delete IS NULL OR status_before_delete IN ('ACTIVE','SUSPENDED')");
                    table.CheckConstraint("ck_user_account_temporary_password", "must_change_password = (temporary_password_expires_at IS NOT NULL)");
                    table.ForeignKey(
                        name: "fk_user_account_deleted_by",
                        column: x => x.deleted_by,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "auth_audit_log",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    ip_address = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: false),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    metadata = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auth_audit_log", x => x.id);
                    table.CheckConstraint("ck_auth_audit_log_event_type", "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','USER_STATUS_CHANGED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED','USER_DELETED','USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED','SESSIONS_LISTED','INVITE_SENT','INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED','PROJECT_CREATED','PROJECT_UPDATED','PROJECT_STATUS_CHANGED','PROJECT_ACCESS_GRANTED','PROJECT_ACCESS_ROLE_CHANGED','PROJECT_ACCESS_REMOVED','MFA_ENABLED','MFA_DEVICE_CHANGED','MFA_DISABLED','MFA_RECOVERY_CODES_GENERATED','LOGIN_MFA_REQUIRED')");
                    table.CheckConstraint("ck_auth_audit_log_ip_address", "char_length(ip_address) BETWEEN 2 AND 45");
                    table.CheckConstraint("ck_auth_audit_log_metadata", "jsonb_typeof(metadata) = 'object'");
                    table.ForeignKey(
                        name: "fk_auth_audit_log_actor_user_id",
                        column: x => x.actor_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_auth_audit_log_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "project_access",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_project_access", x => new { x.user_id, x.project_id });
                    table.CheckConstraint("ck_project_access_role", "role IN ('USER','ADMIN')");
                    table.ForeignKey(
                        name: "fk_project_access_created_by",
                        column: x => x.created_by,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_project_access_project_id",
                        column: x => x.project_id,
                        principalTable: "project",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_project_access_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "recovery_code",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code_hash = table.Column<string>(type: "char(64)", nullable: false),
                    used_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_recovery_code", x => new { x.user_id, x.code_hash });
                    table.CheckConstraint("ck_recovery_code_code_hash", "code_hash ~ '^[0-9a-f]{64}$'");
                    table.ForeignKey(
                        name: "fk_recovery_code_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "refresh_token",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    family_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<string>(type: "char(64)", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "ACTIVE"),
                    replaced_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    consumed_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    origin_ip = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_refresh_token", x => x.id);
                    table.CheckConstraint("ck_refresh_token_expires_at", "expires_at > created_at");
                    table.CheckConstraint("ck_refresh_token_origin_ip", "origin_ip IS NULL OR char_length(origin_ip) BETWEEN 2 AND 45");
                    table.CheckConstraint("ck_refresh_token_status", "status IN ('ACTIVE','CONSUMED','REVOKED')");
                    table.CheckConstraint("ck_refresh_token_status_dates", "(status <> 'ACTIVE' OR (consumed_at IS NULL AND revoked_at IS NULL)) AND (status <> 'CONSUMED' OR (consumed_at IS NOT NULL AND revoked_at IS NULL)) AND (status <> 'REVOKED' OR revoked_at IS NOT NULL)");
                    table.CheckConstraint("ck_refresh_token_token_hash", "token_hash ~ '^[0-9a-f]{64}$'");
                    table.ForeignKey(
                        name: "fk_refresh_token_replaced_by_id",
                        column: x => x.replaced_by_id,
                        principalTable: "refresh_token",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_refresh_token_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_auth_audit_log_actor_user_id",
                table: "auth_audit_log",
                column: "actor_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_auth_audit_log_user_id_created_at",
                table: "auth_audit_log",
                columns: new[] { "user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "uq_project_slug",
                table: "project",
                column: "slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_project_access_created_by",
                table: "project_access",
                column: "created_by");

            migrationBuilder.CreateIndex(
                name: "ix_project_access_project_id",
                table: "project_access",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_token_replaced_by_id",
                table: "refresh_token",
                column: "replaced_by_id");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_token_user_id_status",
                table: "refresh_token",
                columns: new[] { "user_id", "status" });

            migrationBuilder.CreateIndex(
                name: "uq_refresh_token_family_active",
                table: "refresh_token",
                column: "family_id",
                unique: true,
                filter: "status = 'ACTIVE'");

            migrationBuilder.CreateIndex(
                name: "uq_refresh_token_token_hash",
                table: "refresh_token",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_account_deleted_by",
                table: "user_account",
                column: "deleted_by");

            migrationBuilder.CreateIndex(
                name: "uq_user_account_email",
                table: "user_account",
                column: "email",
                unique: true);

            // SQL escrito à mão: o modelo do EF não o conhece. Ao REGENERAR esta migração, leve este bloco e o do Down.

            // Papel da aplicação: sem DDL, DELETE só em project_access e recovery_code, e só insere e lê a auditoria. O USAGE é do schema em que a migração roda:
            // num schema próprio (DB_SCHEMA), sem ele o serviço sobe e nenhuma consulta funciona.
            migrationBuilder.Sql(@"
DO $$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'identity_app') THEN
    CREATE ROLE identity_app NOLOGIN;
  END IF;
END $$;
GRANT identity_app TO CURRENT_USER;
DO $$ BEGIN
  EXECUTE format('GRANT USAGE ON SCHEMA %I TO identity_app', current_schema());
END $$;
GRANT SELECT, INSERT, UPDATE ON user_account, refresh_token, project TO identity_app;
GRANT SELECT, INSERT, DELETE, UPDATE (role) ON project_access TO identity_app;
GRANT SELECT, INSERT, DELETE, UPDATE (used_at) ON recovery_code TO identity_app;
GRANT SELECT, INSERT ON auth_audit_log TO identity_app;
");

            // ADR-25: limpeza da auditoria na anonimização. SECURITY DEFINER (roda como o dono das tabelas, porque a
            // aplicação não tem UPDATE em auth_audit_log), search_path fixo, uma única instrução e sem SQL dinâmico no
            // corpo. O IP só é zerado nas linhas em que ele é da pessoa (ela agiu, ou a ação é dela mesma sem ator); as
            // chaves pessoais de metadata saem de todas as linhas em que ela aparece. Nenhuma linha é apagada.
            // O search_path da função é fixado no schema em que a migração roda (current_schema(): public, ou o
            // de DB_SCHEMA), e não num schema compartilhado: senão a função procuraria auth_audit_log no lugar errado
            // (42P01) e ficaria exposta a sequestro por nome. O format só monta este ALTER, nunca o corpo.
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION anonymize_user_audit(p_user_id uuid) RETURNS integer
LANGUAGE sql
SECURITY DEFINER
AS $fn$
  WITH touched AS (
    UPDATE auth_audit_log
       SET ip_address = CASE
             WHEN actor_user_id = p_user_id OR (user_id = p_user_id AND actor_user_id IS NULL) THEN '0.0.0.0'
             ELSE ip_address
           END,
           metadata = metadata - ARRAY['email','name','old_email','new_email','old_name','new_name','note']::text[]
     WHERE user_id = p_user_id OR actor_user_id = p_user_id
    RETURNING 1
  )
  SELECT count(*)::integer FROM touched;
$fn$;
DO $sp$
BEGIN
  EXECUTE format('ALTER FUNCTION anonymize_user_audit(uuid) SET search_path = %I, pg_temp', current_schema());
END
$sp$;
REVOKE ALL ON FUNCTION anonymize_user_audit(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION anonymize_user_audit(uuid) TO identity_app;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS anonymize_user_audit(uuid);");

            migrationBuilder.DropTable(
                name: "auth_audit_log");

            migrationBuilder.DropTable(
                name: "project_access");

            migrationBuilder.DropTable(
                name: "recovery_code");

            migrationBuilder.DropTable(
                name: "refresh_token");

            migrationBuilder.DropTable(
                name: "project");

            migrationBuilder.DropTable(
                name: "user_account");
        }
    }
}
