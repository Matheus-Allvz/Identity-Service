-- VOLTA DO PEDIDO 1 — Gestão de usuários (feature 006). Desfaz Docs/DDL-AWS-GestaoUsuarios-Pedido1.sql
-- (migração EF 20261212212541_AddUserManagement) e devolve o esquema ao de 20261208101733_AddEmpresaAtualizadaTopic.
--
-- Só roda se NADA da feature tiver sido gravado: nenhuma conta com status 'DELETED', nenhuma linha de auditoria com
-- um dos 20 tipos novos e nenhuma linha de outbox com o tópico 'usuario_atualizado'. Se houver, o script para com
-- erro antes de alterar qualquer coisa (a transação é desfeita) e a volta é SÓ DO CÓDIGO (TDD §9): o esquema novo
-- fica, porque é aditivo e a versão anterior do serviço funciona com ele.
-- Antes de rodar: subir a versão anterior do serviço (a que não tem esta migração).
-- Se a volta falhar com erro de check (e não com "Volta recusada"), a versão nova gravou um dado novo durante a
--   volta; nada foi alterado (a transação é desfeita). Confirme que a versão anterior já está no ar e rode de novo.
-- Rodar no mesmo schema e search_path do Pedido 1 (DB_SCHEMA primeiro).
-- Remove a linha da migração em "__EFMigrationsHistory"; sem isso, uma nova subida da versão nova tentaria pular a
-- migração. Rodar duas vezes tem o mesmo efeito de rodar uma. Roda numa transação.
-- Atenção: apaga as colunas novas (deleted_at, deleted_by, anonymized_at, status_before_delete, origin_ip); os IPs
--   de origem já gravados em refresh_token se perdem.

BEGIN;

DO $guard$
BEGIN
  IF EXISTS (SELECT 1 FROM information_schema.columns
              WHERE table_schema = current_schema() AND table_name = 'user_account' AND column_name = 'deleted_at')
     AND EXISTS (SELECT 1 FROM user_account WHERE status = 'DELETED') THEN
    RAISE EXCEPTION 'Volta recusada: há conta com status DELETED. A volta é só do código (TDD §9).';
  END IF;
  IF EXISTS (SELECT 1 FROM auth_audit_log WHERE event_type IN (
       'MEMBER_ROLES_CHANGED','MEMBER_REMOVED','MEMBER_UPDATED','MEMBER_STATUS_CHANGED','USER_DELETED',
       'USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED',
       'SESSIONS_LISTED','ROLE_CREATED','ROLE_UPDATED','ROLE_DELETED','INVITE_SENT',
       'INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED','MEMBER_SESSIONS_REVOKED')) THEN
    RAISE EXCEPTION 'Volta recusada: há auditoria com tipo novo da gestão de usuários. A volta é só do código (TDD §9).';
  END IF;
  IF EXISTS (SELECT 1 FROM outbox_message WHERE topic = 'usuario_atualizado') THEN
    RAISE EXCEPTION 'Volta recusada: há outbox com o tópico usuario_atualizado. A volta é só do código (TDD §9).';
  END IF;
END
$guard$;

UPDATE role
   SET permissions = ARRAY(SELECT p FROM unnest(permissions) AS p
                            WHERE p <> ALL ('{membro:editar,membro:remover,auditoria:ler,papel:gerenciar}'::text[]) ORDER BY p)
 WHERE id = '01900000-0000-7000-8000-000000000004';

DROP FUNCTION IF EXISTS anonymize_user_audit(uuid);
REVOKE DELETE ON tenant_member, member_role FROM identity_app;

ALTER TABLE user_account DROP CONSTRAINT IF EXISTS fk_user_account_deleted_by;
DROP INDEX IF EXISTS ix_user_account_deleted_by;
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_anonymized;
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_deleted;
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_deleted_state;
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_status_before_delete;
ALTER TABLE refresh_token DROP CONSTRAINT IF EXISTS ck_refresh_token_origin_ip;

ALTER TABLE user_account DROP COLUMN IF EXISTS anonymized_at;
ALTER TABLE user_account DROP COLUMN IF EXISTS deleted_at;
ALTER TABLE user_account DROP COLUMN IF EXISTS deleted_by;
ALTER TABLE user_account DROP COLUMN IF EXISTS status_before_delete;
ALTER TABLE refresh_token DROP COLUMN IF EXISTS origin_ip;

ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_status;
ALTER TABLE user_account ADD CONSTRAINT ck_user_account_status
  CHECK (status IN ('ACTIVE','LOCKED','SUSPENDED'));

ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic;
ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic
  CHECK (topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida',
    'usuario_cadastrado','empresa_atualizada'));

ALTER TABLE auth_audit_log DROP CONSTRAINT IF EXISTS ck_auth_audit_log_event_type;
ALTER TABLE auth_audit_log ADD CONSTRAINT ck_auth_audit_log_event_type
  CHECK (event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED',
    'TOKEN_REUSE_DETECTED','LOGOUT','IMPERSONATION_STARTED','TENANT_CREATED','MEMBER_ADDED',
    'TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','SERVICE_TOKEN_ISSUED',
    'USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED'));

DELETE FROM "__EFMigrationsHistory" WHERE migration_id = '20261212212541_AddUserManagement';

COMMIT;
