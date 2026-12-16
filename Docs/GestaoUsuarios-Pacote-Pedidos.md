# Gestão de usuários (spec 006): pacote de pedidos, checklist de deploy e notas de fecho

> **Estado em 2026-12-16: HISTÓRICO.** Os pedidos foram abertos como BDSD#40 (DBAs) e kit-infra#20 (tópico), mas a AWS foi desligada e eles não bloqueiam mais a entrega; a gestão de usuários está na `main` (PR #70) e na VPS. O texto abaixo vale só se um ambiente com banco administrado por DBAs voltar. Escrito originalmente assim: nada deste documento tinha sido enviado, nenhuma issue aberta e nada aplicado em ambiente. O envio e a aplicação são da **T-051**, depois de 13/12/2026 e **só com a confirmação explícita da pessoa a cada passo**. Os textos abaixo são rascunhos prontos para copiar.
>
> **Fora desta entrega:** a fase 4 (papéis personalizados, REQ-013, EP-48 a EP-50) foi adiada (C-134). Por isso **não há Pedido 2** neste pacote.

Referências: TDD 007 §4.5, §4.7, §9, §11 e §12; ADR-19 a ADR-26; `specs/006-gestao-usuarios/tasks.md` (T-050, T-051); seção 6H de [`Especificacao-Melhorias-Pos-MVP.md`](Especificacao-Melhorias-Pos-MVP.md); contrato do EV-07 em [`Alinhamento-Ecossistema-B2B.md`](Alinhamento-Ecossistema-B2B.md) §3.18.

## 1. Pedido 1 aos DBAs (BDSD)

**Quando:** depois de 13/12/2026. Tem de estar **aplicado e confirmado antes do merge da fase 0 na `main`**: na AWS `AUTO_MIGRATE=false`, e com migração pendente o serviço não sobe (`SchemaMigrator`).

**Arquivos:** [`DDL-AWS-GestaoUsuarios-Pedido1.sql`](DDL-AWS-GestaoUsuarios-Pedido1.sql) (ida) e [`DDL-AWS-GestaoUsuarios-Pedido1-Volta.sql`](DDL-AWS-GestaoUsuarios-Pedido1-Volta.sql) (volta). São os mesmos da T-004, revisados pela Hopper; nada foi mudado aqui.

**Rascunho da issue (título):** `Identity: Pedido 1 da gestão de usuários (migração AddUserManagement), ambiente integracao`

**Rascunho da issue (corpo):**

> Pedimos a aplicação do script `Docs/DDL-AWS-GestaoUsuarios-Pedido1.sql` do repositório do Identity no schema `usuarios` do ambiente "integracao", numa sessão com `SET search_path TO usuarios, public` e com o usuário dono das tabelas (o mesmo das migrações anteriores). Pré-requisito: migrações até `20261208101733_AddEmpresaAtualizadaTopic` já aplicadas.
>
> O script é idempotente, roda numa transação e é aditivo (a versão atual do serviço continua funcionando). O que muda:
> - `user_account`: `status` passa a aceitar `DELETED`; colunas nulas `deleted_at`, `deleted_by` (FK para `user_account`, com índice), `anonymized_at` e `status_before_delete`; checks `ck_user_account_deleted`, `ck_user_account_anonymized`, `ck_user_account_status_before_delete` e `ck_user_account_deleted_state`.
> - `refresh_token`: coluna nula `origin_ip varchar(45)` com o check `ck_refresh_token_origin_ip`.
> - `auth_audit_log`: `ck_auth_audit_log_event_type` passa de 16 para **36** tipos. Os 20 novos: `MEMBER_ROLES_CHANGED`, `MEMBER_REMOVED`, `MEMBER_UPDATED`, `MEMBER_STATUS_CHANGED`, `USER_DELETED`, `USER_RESTORED`, `USER_UPDATED`, `EMAIL_CHANGE_REQUESTED`, `USER_UNLOCKED`, `SESSION_REVOKED`, `SESSIONS_LISTED`, `ROLE_CREATED`, `ROLE_UPDATED`, `ROLE_DELETED`, `INVITE_SENT`, `INVITE_ACCEPTED`, `ANONYMIZATION_REQUESTED`, `USER_ANONYMIZED`, `DATA_EXPORTED`, `MEMBER_SESSIONS_REVOKED`. (Os tipos de papel ficam reservados; a fase 4 está adiada, mas os tipos já entram agora para não exigir outro pedido.)
> - `outbox_message`: `ck_outbox_message_topic` ganha `usuario_atualizado`.
> - `identity_app`: `GRANT DELETE ON tenant_member, member_role`.
> - Função `anonymize_user_audit(uuid)`: `SECURITY DEFINER`, uma instrução, sem SQL dinâmico no corpo, `search_path` fixo no schema do serviço; `REVOKE ALL ... FROM PUBLIC` e `EXECUTE` só para `identity_app`. Altera só `ip_address` e `metadata`, nunca apaga linha. **Pede revisão de DBA.**
> - Papel `GROUP_MANAGER` ganha as permissões `membro:editar`, `membro:remover`, `auditoria:ler` e `papel:gerenciar`.
> - No fim, a linha da migração `20261212212541_AddUserManagement` em `__EFMigrationsHistory` (sem ela a subida continua bloqueada).
>
> **Volta:** `Docs/DDL-AWS-GestaoUsuarios-Pedido1-Volta.sql`, no mesmo schema e `search_path`. Ela se recusa a rodar se já houver conta `DELETED` ou tipo novo gravado; nesse caso a volta é só do código.
>
> Pedimos que confirmem na issue quando estiver aplicado, inclusive a linha em `__EFMigrationsHistory`. Só depois disso o Identity faz o merge que leva a migração.

**Pedido 2:** não faz parte deste pacote (fase 4 adiada). Se a fase 4 voltar, ele segue a mesma ordem: aplicado antes do merge da fase 4.

## 2. Tópico `usuario_atualizado` à kit-infra

**Quando:** antes de ligar `USUARIO_EVENT_ENABLED` em qualquer ambiente. Sem o tópico criado antes, o broker pode criá-lo sozinho **sem** compactação.

**Rascunho da issue (título):** `Identity: criar o tópico usuario_atualizado (compactado, como empresa_atualizada)`

**Rascunho da issue (corpo):**

> Pedimos a criação do tópico `usuario_atualizado` com a mesma configuração do `empresa_atualizada`: 3 partições, `cleanup.policy=compact`. Exemplo:
>
> ```bash
> rpk topic create usuario_atualizado -p 3 -r 3 -c cleanup.policy=compact
> ```
>
> E a entrada correspondente no `scripts/init_topics.sh`. É o evento EV-07 (estado da conta do usuário, sem dado pessoal); o contrato está no `Docs/Alinhamento-Ecossistema-B2B.md` §3.18 do Identity. A chave da mensagem é o `user_id`. O Identity só liga a publicação depois de o tópico existir no ambiente.

## 3. Aviso ao front (portal-b2b-UI-UX)

**Quando:** antes de as rotas da fase 1 subirem.

**Rascunho do aviso:**

> O Identity vai publicar a gestão de usuários (sem papéis personalizados, que ficaram para depois). Rotas novas, com autorização, erros e exemplos no `/swagger` e resumo na seção 6H de `Docs/Especificacao-Melhorias-Pos-MVP.md`:
> - Membros do tenant: `GET /api/v1/tenants/{tenant_id}/members`, `GET .../members/{member_id}`, `PUT .../members/{member_id}/roles`, `PATCH .../members/{member_id}`, `PATCH .../members/{member_id}/status`, `DELETE .../members/{member_id}`.
> - Conta: `PATCH /api/v1/users/{user_id}` (nome), `POST .../email-change` e `POST .../email-change/confirm`, `POST .../unlock`, `DELETE /api/v1/users/{user_id}` e `POST .../restore` (só `PLATFORM_ADMIN`).
> - Sessões: `GET /api/v1/users/{user_id}/sessions`, `DELETE .../sessions` e `DELETE .../sessions/{session_id}`.
> - Auditoria: `GET /api/v1/users/{user_id}/audit-events`.
> - Convite: `POST /api/v1/tenants/{tenant_id}/users` com `credential_mode: INVITE`, `POST .../users/{user_id}/invite` (reenvio) e `POST /api/v1/auth/invite/accept` (anônima).
> - Dados do titular: `GET .../data-export`, `POST .../anonymization-request`; `POST .../anonymize` só para `PLATFORM_ADMIN`.
> - Catálogo de papéis: `GET /api/v1/roles` (só papéis globais).
>
> Erros novos: `409 ERR-CTX-009` (proteção: último administrador, dono ou `PLATFORM_ADMIN` ativo, auto-exclusão, restaurar conta anonimizada) e `429 ERR-REQ-005` (limite de 3 pedidos de troca de e-mail por hora, sem `Retry-After`; mostre "tente mais tarde").
>
> Efeito importante: trocar papéis, remover ou suspender um membro, trocar o e-mail ou revogar sessões **derruba as sessões** do usuário (no tenant ou em todos). O próximo refresh responde `401`, e o access token também passa a ser recusado pelo Identity.
>
> **Pergunta para vocês (P2 do ADR-20, pergunta aberta 2 do TDD):** o portal renova o token sozinho ao receber `401` e, se o refresh também falhar, manda a pessoa ao login? Precisamos dessa confirmação antes de as rotas da fase 1 subirem.

## 4. Ordem de implantação (resumo da T-051)

Cada passo só com a confirmação explícita da pessoa.

1. Abrir o Pedido 1 na BDSD (§1).
2. DBAs aplicam e confirmam, inclusive a linha em `__EFMigrationsHistory`.
3. Só então merge da **fase 0 sozinha** na `main` (o merge dispara o deploy da AWS). Na VPS (`AUTO_MIGRATE=true`) a migração entra no deploy; a pessoa confere, só lendo, que ela consta no `__EFMigrationsHistory`.
4. Depois, as rotas da fase 1 (e seguintes).
5. Pedir o tópico à kit-infra (§2) e avisar o front (§3).
6. Ligar `USUARIO_EVENT_ENABLED=true` em cada ambiente só quando o tópico existir lá.

## 5. Checklist de deploy (variáveis chegam ao contêiner, lição do C-096)

Antes e depois de cada deploy, em cada ambiente:

- [ ] As variáveis novas estão no `docker-compose.yml`, com padrão seguro: `INVITE_CODE_TTL_HOURS` (padrão 72, faixa 1 a 168), `EMAIL_CHANGE_CODE_TTL_MINUTES` (padrão 30, faixa 5 a 120) e `USUARIO_EVENT_ENABLED` (padrão `false`).
- [ ] Os e-mails novos (convite, código de troca de e-mail, aviso de e-mail alterado) usam **o mesmo interruptor e remetente do esqueci-senha**: `PASSWORD_RESET_ENABLED`, `RESEND_API_KEY`, `PASSWORD_RESET_EMAIL_FROM`. Nenhuma variável de e-mail nova. Com o envio desligado, convite e troca de e-mail respondem `503`.
- [ ] Conferir no contêiner em execução que as variáveis chegaram, **pelo nome e sem mostrar valor**, por exemplo `docker exec <contêiner> printenv | cut -d= -f1 | grep -E 'INVITE_CODE_TTL_HOURS|EMAIL_CHANGE_CODE_TTL_MINUTES|USUARIO_EVENT_ENABLED|PASSWORD_RESET_ENABLED'`. Na AWS, a mesma conferência pela definição da tarefa ou pelo `aws-sync-env.sh` da infra.
- [ ] `USUARIO_EVENT_ENABLED` só vira `true` com o tópico `usuario_atualizado` já criado no ambiente.
- [ ] Na AWS, `__EFMigrationsHistory` tem `20261212212541_AddUserManagement` **antes** da imagem nova (senão ela não sobe).
- [ ] Depois da subida: `/health` saudável; login e refresh normais; `GET /api/v1/roles` com token responde `200`; um `GET /api/v1/tenants/{tenant_id}/members` sem token responde `401 ERR-AUTH-002` vindo do serviço (cabeçalho `X-Service-Name`), não do gateway.
- [ ] Métricas novas visíveis no `/metrics` (rede interna): `identity_member_change_total`, `identity_sessions_revoked_total`, `identity_user_lifecycle_total`, `identity_mail_enqueued_total`, `identity_mail_queue_full_total`, `identity_protection_refused_total`.
- [ ] Volta: código pelo blue/green; evento por `USUARIO_EVENT_ENABLED=false` e reinício; e-mails por `PASSWORD_RESET_ENABLED=false`; banco pelo script de volta, só se não houver conta `DELETED` nem tipo novo gravado (TDD §9).

## 6. Notas de fecho

- **Suíte inteira na T-049** (tronco `feat/ma/gestao-usuarios`, `7c3b285`): 1221 testes (1010 em `IdentityService.Tests` + 211 de aceitação), contra a linha de base de 815 da T-001. `dotnet build --warnaserror` limpo e nenhum arquivo congelado de `spec.sha256` alterado.
- **Dois testes falharam só com a suíte inteira e passaram sozinhos** (instabilidade sob carga, não regressão conhecida):
  - `M05ListarMembrosTests.Desempenho_EP26_P95Abaixo500msCom1000Membros`: medida de p95 do EP-26, sensível à carga da máquina.
  - `M04TenantsTests.CA_07_1_...`: corrida no status do outbox (`PENDING` em vez de `PUBLISHED`) quando o publicador ainda não rodou.
  Podem falhar de novo em execução carregada; se falharem, rodar de novo sozinhos antes de investigar.
- **Limite conhecido das métricas e do log por mutação:** são registrados no `AuditLog.Append`, que roda **pouco antes do commit**. Se a transação for desfeita depois desse ponto, a contagem inclui uma operação que não foi gravada. Contar depois do commit exigiria mexer em cada rota; ficou assim.
- **Perguntas ainda abertas:** jurídico sobre o IP na auditoria depois da anonimização (Q-1, ADR-25; não trava a entrega); confirmação do front sobre a renovação no `401` (§3).
- **Fase 4 (papéis personalizados) adiada:** EP-48 a EP-50, o EP-36 estendido e o Pedido 2 não fazem parte desta entrega.
