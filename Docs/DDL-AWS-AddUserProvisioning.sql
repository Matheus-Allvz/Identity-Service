-- DDL incremental e idempotente da migração EF 20261204004614_AddUserProvisioning (NEW-08, cadastro de usuário).
-- Para os DBAs: aplicar no schema do serviço (o search_path do DB_SCHEMA), ANTES de trocar o tráfego para a versão nova.
-- Aditivo: a versão anterior continua funcionando com o esquema novo.
-- Pré-requisito: as migrações até 20261117001520_AddServiceAccount já aplicadas.
-- Não cria identity_app e não faz GRANT: os privilégios atuais já cobrem as tabelas alteradas.
-- Rodar duas vezes tem o mesmo efeito de rodar uma. Roda numa transação.
-- Atenção: DROP/ADD CONSTRAINT pede trava breve (ACCESS EXCLUSIVE) em user_account, auth_audit_log e outbox_message.

BEGIN;

ALTER TABLE user_account ADD COLUMN IF NOT EXISTS must_change_password boolean NOT NULL DEFAULT false;
ALTER TABLE user_account ADD COLUMN IF NOT EXISTS temporary_password_expires_at timestamptz NULL;
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_temporary_password;
ALTER TABLE user_account ADD CONSTRAINT ck_user_account_temporary_password
  CHECK (must_change_password = (temporary_password_expires_at IS NOT NULL));

ALTER TABLE auth_audit_log DROP CONSTRAINT IF EXISTS ck_auth_audit_log_event_type;
ALTER TABLE auth_audit_log ADD CONSTRAINT ck_auth_audit_log_event_type
  CHECK (event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED',
    'TOKEN_REUSE_DETECTED','LOGOUT','IMPERSONATION_STARTED','TENANT_CREATED','MEMBER_ADDED',
    'TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','SERVICE_TOKEN_ISSUED',
    'USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED'));

ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic;
ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic
  CHECK (topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida',
    'usuario_cadastrado'));

UPDATE role
   SET permissions = ARRAY(SELECT DISTINCT p FROM unnest(permissions || '{usuario:criar}'::text[]) AS p ORDER BY p)
 WHERE id = '01900000-0000-7000-8000-000000000004'
   AND NOT ('usuario:criar' = ANY (permissions));

INSERT INTO "__EFMigrationsHistory" (migration_id, product_version)
VALUES ('20261204004614_AddUserProvisioning', '10.0.13')
ON CONFLICT (migration_id) DO NOTHING;

COMMIT;
