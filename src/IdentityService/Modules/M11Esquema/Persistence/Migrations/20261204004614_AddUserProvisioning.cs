using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IdentityService.Modules.M11Esquema.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserProvisioning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message");

            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log");

            migrationBuilder.AddColumn<bool>(
                name: "must_change_password",
                table: "user_account",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "temporary_password_expires_at",
                table: "user_account",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_temporary_password",
                table: "user_account",
                sql: "must_change_password = (temporary_password_expires_at IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message",
                sql: "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log",
                sql: "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','IMPERSONATION_STARTED','TENANT_CREATED','MEMBER_ADDED','TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','SERVICE_TOKEN_ISSUED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED')");

            // NEW-08: GROUP_MANAGER passa a ter usuario:criar (array em ordem alfabética, UPDATE idempotente).
            migrationBuilder.Sql(@"
UPDATE role
   SET permissions = ARRAY(SELECT DISTINCT p FROM unnest(permissions || '{usuario:criar}'::text[]) AS p ORDER BY p)
 WHERE id = '01900000-0000-7000-8000-000000000004'
   AND NOT ('usuario:criar' = ANY (permissions));
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE role
   SET permissions = array_remove(permissions, 'usuario:criar')
 WHERE id = '01900000-0000-7000-8000-000000000004';
");

            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_temporary_password",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message");

            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log");

            migrationBuilder.DropColumn(
                name: "must_change_password",
                table: "user_account");

            migrationBuilder.DropColumn(
                name: "temporary_password_expires_at",
                table: "user_account");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message",
                sql: "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log",
                sql: "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','IMPERSONATION_STARTED','TENANT_CREATED','MEMBER_ADDED','TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','SERVICE_TOKEN_ISSUED')");
        }
    }
}
