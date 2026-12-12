-- PEDIDO 1 AOS DBAs — Gestão de usuários (feature 006). DDL incremental e idempotente da migração EF
-- 20261212212541_AddUserManagement. Volta: Docs/DDL-AWS-GestaoUsuarios-Pedido1-Volta.sql.
--
-- Quando aplicar:
--   * O Pedido 1 vai ANTES da fase 0. O Pedido 2 (papéis personalizados, REQ-013) vai ANTES da fase 4.
--   * Nos dois casos, o script tem de estar aplicado e confirmado pelos DBAs ANTES do merge que leva a migração.
--     Com AUTO_MIGRATE=false, a imagem nova NÃO sobe com migração pendente; a linha em "__EFMigrationsHistory"
--     no fim deste script é o que libera a subida.
-- Onde: no schema do serviço (DB_SCHEMA; na AWS, usuarios), numa sessão em que ele é o primeiro do search_path
--   (por exemplo, SET search_path TO usuarios, public), com o usuário dono das tabelas (o mesmo das migrações
--   anteriores). A função anonymize_user_audit fica com esse dono (SECURITY DEFINER) e o script fixa o search_path
--   dela no schema corrente (current_schema()), sem ajuste à mão.
-- Pré-requisito: as migrações até 20261208101733_AddEmpresaAtualizadaTopic já aplicadas.
-- Aditivo: a versão atual do serviço continua funcionando com o esquema novo (colunas novas são nulas, os checks
--   antigos ficam mais largos, nada é removido).
--
-- O que muda (TDD §4.5):
--   user_account   status aceita 'DELETED'; colunas deleted_at, deleted_by (FK para user_account, com índice),
--                  anonymized_at, status_before_delete; checks ck_user_account_deleted, _anonymized,
--                  _status_before_delete e _deleted_state.
--   refresh_token  coluna origin_ip varchar(45) com o check ck_refresh_token_origin_ip.
--   auth_audit_log ck_auth_audit_log_event_type de 16 para 36 tipos (os 20 novos, inclusive SESSIONS_LISTED, o 36º).
--   outbox_message ck_outbox_message_topic ganha 'usuario_atualizado'.
--   identity_app   GRANT DELETE em tenant_member e member_role (auth_audit_log e user_account seguem sem DELETE).
--   função         anonymize_user_audit(uuid): SECURITY DEFINER, search_path fixo no schema do serviço, uma
--                  instrução, sem SQL dinâmico no corpo;
--                  REVOKE ALL FROM PUBLIC e EXECUTE só para identity_app. Altera só ip_address e metadata.
--   role           GROUP_MANAGER ganha membro:editar, membro:remover, auditoria:ler e papel:gerenciar.
--
-- Rodar duas vezes tem o mesmo efeito de rodar uma. Roda numa transação.
-- Atenção: ADD COLUMN e DROP/ADD CONSTRAINT pedem trava breve (ACCESS EXCLUSIVE) em user_account, refresh_token,
--   auth_audit_log e outbox_message; os checks novos validam as linhas existentes (todas passam: nenhuma conta
--   está DELETED antes deste pedido).

BEGIN;

-- user_account
ALTER TABLE user_account ADD COLUMN IF NOT EXISTS anonymized_at timestamptz NULL;
ALTER TABLE user_account ADD COLUMN IF NOT EXISTS deleted_at timestamptz NULL;
ALTER TABLE user_account ADD COLUMN IF NOT EXISTS deleted_by uuid NULL;
ALTER TABLE user_account ADD COLUMN IF NOT EXISTS status_before_delete character varying(16) NULL;
CREATE INDEX IF NOT EXISTS ix_user_account_deleted_by ON user_account (deleted_by);

ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_status;
ALTER TABLE user_account ADD CONSTRAINT ck_user_account_status
  CHECK (status IN ('ACTIVE','LOCKED','SUSPENDED','DELETED'));
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_anonymized;
ALTER TABLE user_account ADD CONSTRAINT ck_user_account_anonymized
  CHECK (anonymized_at IS NULL OR status = 'DELETED');
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_deleted;
ALTER TABLE user_account ADD CONSTRAINT ck_user_account_deleted
  CHECK ((status = 'DELETED') = (deleted_at IS NOT NULL));
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_deleted_state;
ALTER TABLE user_account ADD CONSTRAINT ck_user_account_deleted_state
  CHECK ((status = 'DELETED') = (status_before_delete IS NOT NULL));
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS ck_user_account_status_before_delete;
ALTER TABLE user_account ADD CONSTRAINT ck_user_account_status_before_delete
  CHECK (status_before_delete IS NULL OR status_before_delete IN ('ACTIVE','SUSPENDED'));
ALTER TABLE user_account DROP CONSTRAINT IF EXISTS fk_user_account_deleted_by;
ALTER TABLE user_account ADD CONSTRAINT fk_user_account_deleted_by
  FOREIGN KEY (deleted_by) REFERENCES user_account (id) ON DELETE RESTRICT;

-- refresh_token
ALTER TABLE refresh_token ADD COLUMN IF NOT EXISTS origin_ip character varying(45) NULL;
ALTER TABLE refresh_token DROP CONSTRAINT IF EXISTS ck_refresh_token_origin_ip;
ALTER TABLE refresh_token ADD CONSTRAINT ck_refresh_token_origin_ip
  CHECK (origin_ip IS NULL OR char_length(origin_ip) BETWEEN 2 AND 45);

-- auth_audit_log: 36 tipos (16 atuais + 20 novos)
ALTER TABLE auth_audit_log DROP CONSTRAINT IF EXISTS ck_auth_audit_log_event_type;
ALTER TABLE auth_audit_log ADD CONSTRAINT ck_auth_audit_log_event_type
  CHECK (event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED',
    'TOKEN_REUSE_DETECTED','LOGOUT','IMPERSONATION_STARTED','TENANT_CREATED','MEMBER_ADDED',
    'TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','SERVICE_TOKEN_ISSUED',
    'USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED',
    'MEMBER_ROLES_CHANGED','MEMBER_REMOVED','MEMBER_UPDATED','MEMBER_STATUS_CHANGED','USER_DELETED',
    'USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED',
    'SESSIONS_LISTED','ROLE_CREATED','ROLE_UPDATED','ROLE_DELETED','INVITE_SENT',
    'INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED','MEMBER_SESSIONS_REVOKED'));

-- outbox_message
ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic;
ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic
  CHECK (topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida',
    'usuario_cadastrado','empresa_atualizada','usuario_atualizado'));

-- Privilégios da aplicação (EP-28, EP-29)
GRANT DELETE ON tenant_member, member_role TO identity_app;

-- Função de limpeza da auditoria (ADR-25)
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
-- search_path da função = schema em que este script roda (nunca um schema compartilhado). O format só monta este
-- ALTER; o corpo da função continua estático.
DO $sp$
BEGIN
  EXECUTE format('ALTER FUNCTION anonymize_user_audit(uuid) SET search_path = %I, pg_temp', current_schema());
END
$sp$;
REVOKE ALL ON FUNCTION anonymize_user_audit(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION anonymize_user_audit(uuid) TO identity_app;

-- Permissões novas do GROUP_MANAGER (em ordem alfabética; idempotente)
UPDATE role
   SET permissions = ARRAY(SELECT DISTINCT p FROM unnest(permissions || '{membro:editar,membro:remover,auditoria:ler,papel:gerenciar}'::text[]) AS p ORDER BY p)
 WHERE id = '01900000-0000-7000-8000-000000000004'
   AND NOT (permissions @> '{membro:editar,membro:remover,auditoria:ler,papel:gerenciar}'::text[]);

INSERT INTO "__EFMigrationsHistory" (migration_id, product_version)
VALUES ('20261212212541_AddUserManagement', '10.0.13')
ON CONFLICT (migration_id) DO NOTHING;

COMMIT;
