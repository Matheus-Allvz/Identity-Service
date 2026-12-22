using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IdentityService.Modules.M11Esquema.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveImpersonationServiceAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "service_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_platform_role",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log");

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_platform_role",
                table: "user_account",
                sql: "platform_role IN ('NONE','PLATFORM_ADMIN')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log",
                sql: "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','TENANT_CREATED','MEMBER_ADDED','TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED','MEMBER_ROLES_CHANGED','MEMBER_REMOVED','MEMBER_UPDATED','MEMBER_STATUS_CHANGED','USER_DELETED','USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED','SESSIONS_LISTED','ROLE_CREATED','ROLE_UPDATED','ROLE_DELETED','INVITE_SENT','INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED','MEMBER_SESSIONS_REVOKED')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_platform_role",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log");

            migrationBuilder.CreateTable(
                name: "service_account",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    client_secret_hash = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "ACTIVE"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_service_account", x => x.id);
                    table.CheckConstraint("ck_service_account_client_id", "client_id ~ '^[a-z0-9][a-z0-9-]{2,63}$'");
                    table.CheckConstraint("ck_service_account_client_secret_hash", "starts_with(client_secret_hash, '$argon2id$v=19$m=19456,t=2,p=1$')");
                    table.CheckConstraint("ck_service_account_status", "status IN ('ACTIVE','SUSPENDED')");
                    table.ForeignKey(
                        name: "fk_service_account_role_id",
                        column: x => x.role_id,
                        principalTable: "role",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_service_account_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_platform_role",
                table: "user_account",
                sql: "platform_role IN ('NONE','SUPPORT_AGENT','PLATFORM_ADMIN')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log",
                sql: "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','IMPERSONATION_STARTED','TENANT_CREATED','MEMBER_ADDED','TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','SERVICE_TOKEN_ISSUED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED','MEMBER_ROLES_CHANGED','MEMBER_REMOVED','MEMBER_UPDATED','MEMBER_STATUS_CHANGED','USER_DELETED','USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED','SESSIONS_LISTED','ROLE_CREATED','ROLE_UPDATED','ROLE_DELETED','INVITE_SENT','INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED','MEMBER_SESSIONS_REVOKED')");

            migrationBuilder.CreateIndex(
                name: "ix_service_account_role_id",
                table: "service_account",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "ix_service_account_tenant_id",
                table: "service_account",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "uq_service_account_client_id",
                table: "service_account",
                column: "client_id",
                unique: true);
        }
    }
}
