using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IdentityService.Modules.M11Esquema.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserManagement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_status",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message");

            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "anonymized_at",
                table: "user_account",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "deleted_at",
                table: "user_account",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "deleted_by",
                table: "user_account",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "status_before_delete",
                table: "user_account",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "origin_ip",
                table: "refresh_token",
                type: "character varying(45)",
                maxLength: 45,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_account_deleted_by",
                table: "user_account",
                column: "deleted_by");

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_anonymized",
                table: "user_account",
                sql: "anonymized_at IS NULL OR status = 'DELETED'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_deleted",
                table: "user_account",
                sql: "(status = 'DELETED') = (deleted_at IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_deleted_state",
                table: "user_account",
                sql: "(status = 'DELETED') = (status_before_delete IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_status",
                table: "user_account",
                sql: "status IN ('ACTIVE','LOCKED','SUSPENDED','DELETED')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_status_before_delete",
                table: "user_account",
                sql: "status_before_delete IS NULL OR status_before_delete IN ('ACTIVE','SUSPENDED')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_refresh_token_origin_ip",
                table: "refresh_token",
                sql: "origin_ip IS NULL OR char_length(origin_ip) BETWEEN 2 AND 45");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message",
                sql: "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado','empresa_atualizada','usuario_atualizado')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log",
                sql: "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','IMPERSONATION_STARTED','TENANT_CREATED','MEMBER_ADDED','TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','SERVICE_TOKEN_ISSUED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED','MEMBER_ROLES_CHANGED','MEMBER_REMOVED','MEMBER_UPDATED','MEMBER_STATUS_CHANGED','USER_DELETED','USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED','SESSIONS_LISTED','ROLE_CREATED','ROLE_UPDATED','ROLE_DELETED','INVITE_SENT','INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED','MEMBER_SESSIONS_REVOKED')");

            migrationBuilder.AddForeignKey(
                name: "fk_user_account_deleted_by",
                table: "user_account",
                column: "deleted_by",
                principalTable: "user_account",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // Gestão de usuários (Pedido 1, TDD §4.5): remoção de membro e de papel de membro (EP-28, EP-29).
            // auth_audit_log e user_account continuam sem DELETE para a aplicação.
            migrationBuilder.Sql("GRANT DELETE ON tenant_member, member_role TO identity_app;");

            // ADR-25: limpeza da auditoria na anonimização. SECURITY DEFINER (roda como o dono das tabelas, porque a
            // aplicação não tem UPDATE em auth_audit_log), search_path fixo, uma única instrução e sem SQL dinâmico no
            // corpo. O IP só é zerado nas linhas em que ele é da pessoa (ela agiu, ou a ação é dela mesma sem ator); as
            // chaves pessoais de metadata saem de todas as linhas em que ela aparece. Nenhuma linha é apagada.
            // O search_path da função é fixado no schema em que a migração roda (current_schema(): public localmente,
            // usuarios na AWS), e não num schema compartilhado: senão a função procuraria auth_audit_log no lugar errado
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

            // GROUP_MANAGER ganha as 4 permissões novas (array em ordem alfabética, UPDATE idempotente; padrão da AddUserProvisioning).
            migrationBuilder.Sql(@"
UPDATE role
   SET permissions = ARRAY(SELECT DISTINCT p FROM unnest(permissions || '{membro:editar,membro:remover,auditoria:ler,papel:gerenciar}'::text[]) AS p ORDER BY p)
 WHERE id = '01900000-0000-7000-8000-000000000004'
   AND NOT (permissions @> '{membro:editar,membro:remover,auditoria:ler,papel:gerenciar}'::text[]);
");
        }

        /// <inheritdoc />
        /// <remarks>
        /// ATENÇÃO: a volta FALHA se já existir conta com status = 'DELETED' ou linha de auditoria/outbox com um tipo ou
        /// tópico novo (as restrições antigas não os aceitam). Nesse caso a volta é só do código (TDD §9).
        /// </remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE role
   SET permissions = ARRAY(SELECT p FROM unnest(permissions) AS p
                            WHERE p <> ALL ('{membro:editar,membro:remover,auditoria:ler,papel:gerenciar}'::text[]) ORDER BY p)
 WHERE id = '01900000-0000-7000-8000-000000000004';
DROP FUNCTION IF EXISTS anonymize_user_audit(uuid);
REVOKE DELETE ON tenant_member, member_role FROM identity_app;
");

            migrationBuilder.DropForeignKey(
                name: "fk_user_account_deleted_by",
                table: "user_account");

            migrationBuilder.DropIndex(
                name: "ix_user_account_deleted_by",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_anonymized",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_deleted",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_deleted_state",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_status",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_user_account_status_before_delete",
                table: "user_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_refresh_token_origin_ip",
                table: "refresh_token");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message");

            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log");

            migrationBuilder.DropColumn(
                name: "anonymized_at",
                table: "user_account");

            migrationBuilder.DropColumn(
                name: "deleted_at",
                table: "user_account");

            migrationBuilder.DropColumn(
                name: "deleted_by",
                table: "user_account");

            migrationBuilder.DropColumn(
                name: "status_before_delete",
                table: "user_account");

            migrationBuilder.DropColumn(
                name: "origin_ip",
                table: "refresh_token");

            migrationBuilder.AddCheckConstraint(
                name: "ck_user_account_status",
                table: "user_account",
                sql: "status IN ('ACTIVE','LOCKED','SUSPENDED')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message",
                sql: "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado','empresa_atualizada')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log",
                sql: "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','IMPERSONATION_STARTED','TENANT_CREATED','MEMBER_ADDED','TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','SERVICE_TOKEN_ISSUED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED')");
        }
    }
}
