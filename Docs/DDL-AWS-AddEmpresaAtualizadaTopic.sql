-- DDL incremental e idempotente da migração EF 20261208101733_AddEmpresaAtualizadaTopic (NEW-12, evento EV-06 `empresa_atualizada`).
-- Para os DBAs: aplicar no schema do serviço (o search_path do DB_SCHEMA), ANTES de subir a imagem nova.
-- Com AUTO_MIGRATE=false a imagem nova NÃO sobe se esta migração estiver pendente; por isso este script vem primeiro.
-- Aditivo: a versão anterior do serviço continua funcionando com o esquema novo (os 5 tópicos antigos seguem aceitos).
-- Pré-requisito: as migrações até 20261204004614_AddUserProvisioning já aplicadas.
-- Só troca a restrição ck_outbox_message_topic de 5 para 6 tópicos. Não cria tabela, coluna, índice, papel nem privilégio,
-- e não faz GRANT: os privilégios atuais já cobrem a tabela outbox_message.
-- Rodar duas vezes tem o mesmo efeito de rodar uma. Roda numa transação.
-- Atenção: DROP/ADD CONSTRAINT pede trava breve (ACCESS EXCLUSIVE) em outbox_message.
--
-- Reversão: o Down da migração EF volta a restrição aos 5 tópicos antigos e FALHA se já existir alguma linha de
-- outbox_message com topic = 'empresa_atualizada' (a restrição antiga não a aceita). Antes de reverter, é preciso
-- tratar essas linhas; este script não tem reversão.

BEGIN;

ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic;
ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic
  CHECK (topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida',
    'usuario_cadastrado','empresa_atualizada'));

INSERT INTO "__EFMigrationsHistory" (migration_id, product_version)
VALUES ('20261208101733_AddEmpresaAtualizadaTopic', '10.0.13')
ON CONFLICT (migration_id) DO NOTHING;

COMMIT;
