# TDD — NEW-08 Cadastro de usuário: EP-15, EP-16, EP-17, dados, migração e testes

> **TDD** (*Technical Design Document*): o COMO da feature, escrito depois dos requisitos e das decisões e antes do código.

| Campo | Valor |
|---|---|
| Feature | `001-cadastro-usuario` (NEW-08, UT-6-07) |
| Autor | Turing (arquiteto) |
| Data | 2026-12-03 |
| Status | Pronto para revisão (C-004) |
| Satisfaz | RN-NEW08.1 a .11 e CA-NEW08.1 a .19 (`Docs/Especificacao-Melhorias-Pos-MVP.md` §6A); CA-NEW08.20 e .21 propostos no ADR-12; D-29 |
| Decisões | ADR-12 (`adr-012.md`), RFC-001 (`rfc-001.md`, inclusive a §11) |
| Tamanho | Médio/grande: 3 endpoints, 1 mudança no EP-01, 1 evento, 1 migração, mudança de esquema numa tabela existente |

Siglas usadas: **RLS** (*Row-Level Security*, filtro de linhas por tenant no PostgreSQL); **IF** (interface entre módulos, ADR-10); **DDL** (comandos que mudam a estrutura do banco); **DBA** (administrador do banco); **RFC 9457** (formato padrão de erro HTTP `application/problem+json`, já usado pela plataforma); **CA** (critério de aceitação); **LGPD** (Lei Geral de Proteção de Dados); **OWASP ASVS** (padrão de verificação de segurança de aplicações).

---

## 1. Contexto

Hoje (código em `main`, 462 testes):
- `user_account` (ENT-04, dono M-01) só nasce por SQL. O EP-07 (M-05, `AddMemberEndpoint`) vincula um `user_id` que já existe, com autorização C7, `AuthorizeTenantWrite` e validação de papéis e escopos (RN-70 a RN-74).
- O login (EP-01, M-01) aplica a política de senha no formato (12 a 128 caracteres, 4 classes), o bloqueio após 5 falhas (`LOCKED` por 900 s, `denylist:user`, revogação das famílias, EV-03 e `USER_LOCKED`) e o `ERR-AUTH-004` para conta suspensa com senha certa.
- A Outbox (M-14, `IEventOutbox`) grava o payload com chaves em camelCase e em snake_case e assina o `context_jws`. O tópico é restrito pelo CHECK `ck_outbox_message_topic`.
- As migrações EF são `InitialCreate` e `AddServiceAccount`, e as duas são intocáveis. O CHECK de `auth_audit_log.event_type` é recriado a cada tipo novo, como fez a `AddServiceAccount`.
- O documento OpenAPI é escrito à mão, e o teste de deriva `CA_QW04_2` compara as rotas do código com as `paths` do documento.

O que será tocado: M-05 (2 endpoints), M-01 (1 endpoint, ajuste no login, 2 operações de IF, gerador de senha), M-14 (1 operação de IF, 1 tópico), M-00 (1 código de erro, 1 rota anônima, 3 tipos de auditoria), M-11 (2 colunas, 1 CHECK, migração), M-15 (`openapi.json`).

## 2. Problema

1. Criar `user_account` + `tenant_member` + `member_role` + auditoria + evento numa transação só, por uma chamada HTTP. A conta é escrita pelo M-01 e o vínculo pelo M-05, sem que um módulo escreva nas tabelas do outro (ADR-10).
2. Impedir que uma conta com senha temporária obtenha qualquer token antes de trocar a senha, sem criar claim nova para os outros serviços.
3. Permitir trocar e reemitir a senha temporária sem abrir caminho para força bruta, enumeração ou tomada de conta entre grupos (CA-NEW08.20 e .21).
4. Evoluir o esquema em produção (VPS blue/green e AWS com DBAs) sem quebrar a versão anterior que ainda está rodando, e com script idempotente.

## 3. Escopo

**Dentro:** EP-15, EP-16, EP-17; ajuste do EP-01 (`ERR-AUTH-011`); IF-02.2, IF-02.3, IF-07.6; EV-05; permissão `usuario:criar`; migração `AddUserProvisioning` e script para os DBAs; `openapi.json`; testes CA-NEW08.1 a .21; documentos do gate G2.

**Fora** (casa com a RN-NEW08.8 e o ADR-12):
- convite por e-mail (`EMAIL_INVITE` reservado);
- troca de senha para contas sem troca pendente; recuperação de senha esquecida;
- editar, remover ou listar usuários;
- vincular conta já existente pelo e-mail (mantém-se o 409);
- `economic_group`;
- limite de taxa novo;
- consentimento no EP-07 (risco anterior a esta UT);
- bloquear impersonation de conta com troca pendente (o EP-05 continua como está).

## 4. Solução técnica

### 4.1 Arquitetura e responsabilidades

```mermaid
flowchart LR
  subgraph HTTP
    GW[Nginx / ALB] --> MW[M-00 Middlewares: transporte, JWT, denylist, rota anônima]
  end
  MW --> EP15[M-05 EP-15 Cadastrar]
  MW --> EP17[M-05 EP-17 Reemitir]
  MW --> EP16[M-01 EP-16 Trocar senha]
  MW --> EP01[M-01 EP-01 Login ajustado]
  EP15 -- IF-02.2 --> PROV[M-01 Provisionamento de credencial]
  EP17 -- IF-02.3 --> PROV
  PROV --> GEN[M-01 Gerador de senha temporária]
  PROV --> HASH[M-01 PasswordHasher Argon2id]
  EP16 --> FAIL[M-01 Rotina de falha de credencial, compartilhada com o login]
  EP01 --> FAIL
  EP16 -- IF-01.4 --> SESS[M-02 Sessões]
  EP15 -- IF-07.6 --> OUT[M-14 Outbox EV-05]
  EP15 -- IF-03 --> AUD[M-00 Auditoria]
  EP16 -- IF-03 --> AUD
  EP17 -- IF-03 --> AUD
  EP17 -- IF-11.3 --> ISO[M-13 ExecuteWithBypass]
  PROV --> DB[(user_account)]
  EP15 --> DB2[(tenant_member, member_role)]
```

| Componente | Módulo | Responsabilidade |
|---|---|---|
| Endpoint de cadastro (EP-15) | M-05 | Valida o pedido; autoriza (C15); valida tenant, papéis, unicidade de e-mail e escopos; abre a transação; chama IF-02.2, grava o vínculo, a auditoria e chama IF-07.6 |
| Endpoint de reemissão (EP-17) | M-05 | Valida; autoriza (C15 + C17, com leitura de vínculos sob bypass); chama IF-02.3; audita |
| Validação de vínculo compartilhada | M-05 | Leitura estrita do JSON, regras de `role_ids`, `is_owner`, `can_view_group` e checagens RN-72 a RN-74, extraídas do `AddMemberEndpoint` para uso pelo EP-07 e pelo EP-15, **sem mudar o comportamento do EP-07** |
| Provisionamento de credencial (IF-02.2, IF-02.3) | M-01 | Único escritor de `user_account`. Cria a conta com credencial temporária e reemite com compare-and-set |
| Gerador de senha temporária | M-01 | Gera senhas que cumprem a política, uma estratégia por `credential_mode`. Hoje só existe `TEMPORARY_PASSWORD` |
| Endpoint de troca (EP-16) | M-01 | Troca a senha de conta com troca pendente e revoga as famílias |
| Login ajustado (EP-01) | M-01 | `ERR-AUTH-011` / `ERR-AUTH-001` para conta com troca pendente |
| Rotina de falha de credencial | M-01 | Incremento do contador e bloqueio no 5.º erro (denylist, revogação, EV-03, `USER_LOCKED`). Extraída do login para o EP-16 reaproveitar **sem mudar o comportamento do login** |
| Outbox (IF-07.6) | M-14 | `EnqueueUserCreated`, tópico `usuario_cadastrado` |
| Transversal | M-00 | `ERR-AUTH-011` no catálogo; `/api/v1/auth/change-password` na lista de rotas anônimas; 3 valores novos de `AuditEventType` |
| Esquema | M-11 | 2 colunas e 1 CHECK em `user_account`; CHECKs de auditoria e de tópico; migração |
| Documentação da API | M-15 | 3 `paths` novos e a resposta 403 nova em `/api/v1/auth/login` |

### 4.2 Contratos entre módulos (IF)

| IF | Operação | Contrato | Chamador |
|---|---|---|---|
| IF-02.2 | Criar conta | **Entrada:** e-mail já normalizado, nome já aparado (`trim`), `credential_mode`. **Efeito:** adiciona um `user_account` ao contexto da transação do chamador, sem gravar nem fazer commit: `id` UUIDv7, `status = ACTIVE`, `platform_role = NONE`, `failed_login_attempts = 0`, `must_change_password = true`, `temporary_password_expires_at = agora + TTL`, hash Argon2id da senha gerada. **Saída:** `user_id`, senha temporária em claro (só em memória) e validade. **Erros:** modo não suportado → `ArgumentException`. A unicidade é garantida pelo índice: uma corrida vira `23505` → 409 global | M-05 (EP-15) |
| IF-02.3 | Reemitir senha temporária | **Entrada:** `user_id`. **Efeito:** uma atualização condicional (compare-and-set) só se a conta tiver `must_change_password = true` e `status ≠ SUSPENDED`: novo hash, nova validade (agora + TTL), `failed_login_attempts = 0`, `status = ACTIVE` e `locked_until = NULL` se estava `LOCKED`, `updated_at`. **Saída:** `Ok` (senha e validade), `NotPending`, `Suspended` ou `NotFound`. Nada muda fora do `Ok` | M-05 (EP-17) |
| IF-07.6 | `EnqueueUserCreated` | **Entrada:** `user_id`, `tenant_id`, `group_id`, `created_by_user_id`, `created_at`. **Efeito:** grava `outbox_message` com tópico `usuario_cadastrado`, chave `user_id`, headers comuns (`40` §6), `context_jws` do chamador, payload com chaves em camelCase e em snake_case como o EV-01. **Saída:** `event_id` | M-05 (EP-15) |
| IF-01.4 (existente) | Revogar famílias do usuário | Já existe (`RevokeByUserAsync`) | M-01 (EP-16) |
| IF-11.3 (existente) | Bypass controlado de RLS | Já existe (`ExecuteWithBypassAsync`) | M-05 (EP-17, leitura da C17) |

**TTL da senha temporária (Q-177, respondida: "72 h, configurável por variável de ambiente"):**
- Padrão de 72 h, numa constante do M-01, com override pela variável de ambiente `TEMP_PASSWORD_TTL_HOURS`.
- Aceita inteiros de 1 a 168 (uma semana).
- Valor ausente → 72.
- Valor presente, mas não inteiro ou fora da faixa → **a aplicação não sobe** (fail fast na configuração). Assim um erro de configuração não vira silenciosamente uma validade diferente da pretendida.
- A variável entra na documentação de configuração do serviço (README e `docker-compose`, sem valor sensível).

**Gerador:**
- 20 caracteres de um alfabeto sem caracteres ambíguos nem difíceis de copiar.
- Pelo menos 1 maiúscula, 1 minúscula, 1 dígito e 1 especial de um conjunto seguro (sem aspas, barra invertida nem espaço).
- Posições embaralhadas, tudo com gerador criptográfico.
- Cerca de 120 bits de entropia.
- Cumpre a política do login, para que a senha passe na validação de formato do EP-01 e do EP-16.

### 4.3 Contratos HTTP

Formato de erro: RFC 9457, catálogo existente, com `code` e `correlation_id`, como nos demais EP. Todas as respostas de sucesso que contêm senha levam `Cache-Control: no-store` e `Pragma: no-cache`.

#### EP-15 — `POST /api/v1/tenants/{tenant_id}/users` (M-05)

- **Autenticação:** JWT obrigatório. O prefixo `/api/v1/tenants` já está entre as rotas que exigem token no middleware, então não muda nada lá.
- **Pedido** (`application/json`), todas as chaves obrigatórias, sem chaves extras, duplicadas ou nulas, e sem `\0` em textos:

| Campo | Tipo | Regra | Erro |
|---|---|---|---|
| `email` | string | Após `trim`: 5 a 320 caracteres, endereço válido e igual ao endereço interpretado (mesma regra do login). Normalizado para minúsculas (PRS-11) | 422 `ERR-VAL-003` |
| `name` | string | 2 a 160 caracteres após `trim`; grava-se aparado | 400 `ERR-VAL-001` |
| `credential_mode` | string | `TEMPORARY_PASSWORD`. `EMAIL_INVITE` ou outro valor → recusa | 400 `ERR-VAL-001` |
| `role_ids` | array de UUID | 1 a 10, distintos (RN-70) | 400 `ERR-VAL-001` |
| `is_owner` | boolean | Como no EP-07 | 400 `ERR-VAL-001` |
| `can_view_group` | boolean | Como no EP-07 | 400 `ERR-VAL-001` |

- **Resposta `201`**, com `Location: /api/v1/tenants/{tenant_id}/members/{member_id}` (o mesmo padrão do EP-07): `user_id`, `email` (normalizado), `name`, `status = "ACTIVE"`, `platform_role = "NONE"`, `must_change_password = true`, `temporary_password`, `temporary_password_expires_at` (ISO 8601 UTC), `member_id`, `tenant_id`, `is_owner`, `can_view_group`, `roles` (nomes em ordem ordinal), `created_at`. Nunca devolve o hash.

- **Ordem de avaliação** (no estilo do M-05):
  1. Rota (404/405).
  2. Tamanho e tipo do corpo (413/415).
  3. Chave de assinatura e JWT (503/401 `ERR-AUTH-002`).
  4. Denylist de usuário e de tenant (403 `ERR-AUTH-004` / `ERR-CTX-002`).
  5. JSON, chaves, tipos, `tenant_id` do path em UUID, `name`, `credential_mode` (400 `ERR-VAL-001`).
  6. `role_ids` com 1 a 10 valores distintos (400).
  7. Formato do e-mail (422 `ERR-VAL-003`).
  8. Autorização: token com `act` → 403 `ERR-CTX-007`. Depois, `PLATFORM_ADMIN` ou C15 (`active_scope = TENANT_ADMIN`, `usuario:criar` em `permissions`, `tenant_id` em `allowed_tenants`), senão 403 `ERR-CTX-007`. Por fim, `AuthorizeTenantWrite(tenant_id)` antes da primeira consulta ao banco.
  9. Existência: tenant (404 `ERR-CTX-008`, que na prática só o `PLATFORM_ADMIN` alcança) e papéis (404 `ERR-CTX-008`).
  10. Unicidade do e-mail normalizado (409 `ERR-CTX-005`).
  11. Escopos ativos para os papéis (RN-74 → 422 `ERR-CTX-006`).
  12. Transação, nesta ordem: IF-02.2, `tenant_member`, `member_role`, auditoria `USER_CREATED` e `MEMBER_ADDED`, IF-07.6, commit.

  Qualquer falha desfaz tudo (RN-NEW08.1). O `23505` de uma corrida no e-mail vira 409 pelo tratamento global.

#### EP-16 — `POST /api/v1/auth/change-password` (M-01)

- **Autenticação:** nenhuma. Entra na lista de rotas anônimas do middleware, e o cabeçalho `Authorization` é ignorado, como no EP-01 e no EP-12. Está sob `/api/v1/auth/`, que é rota de bypass de tenant.
- **Pedido:** exatamente `email`, `current_password` e `new_password`, todos strings não nulas.
- **Resposta `204`**, com `Cache-Control: no-store`, sem corpo.

- **Ordem de avaliação:**
  1. Rota.
  2. Tamanho e tipo do corpo.
  3. JSON e chaves (400 `ERR-VAL-001`).
  4. Formato (422 `ERR-VAL-003`): e-mail com a regra do login; `current_password` e `new_password` com a política do login; **`new_password` igual a `current_password`** (este TDD fecha o código desse caso). Essa comparação é feita antes de consultar o banco e não revela nada sobre a conta.
  5. Busca pelo e-mail normalizado. Não encontrado → verificação com hash fictício, `LOGIN_FAILED`, 401 `ERR-AUTH-001`.
  6. `LOCKED` dentro do prazo → hash fictício, `LOGIN_FAILED`, 401. `LOCKED` vencido → desbloqueio automático, como no login.
  7. Verificação da `current_password`. Errada → rotina de falha compartilhada (contador; no 5.º erro, bloqueio com denylist, revogação, EV-03 e `USER_LOCKED`) → 401. Conta suspensa com senha errada → 401, sem mexer no contador, como no login.
  8. Senha certa e conta `SUSPENDED` → 403 `ERR-AUTH-004`.
  9. `must_change_password = false` → 401 `ERR-AUTH-001`, com `LOGIN_FAILED` e **sem incrementar o contador**, porque a senha está certa. Assim o EP-16 não vira um caminho de bloqueio usando a senha certa. O mesmo vale para o passo 10.
  10. Senha temporária vencida → 401 `ERR-AUTH-001`.
  11. Transação: atualização condicional pelo `id` com `must_change_password = true` e o **mesmo `password_hash` lido** no passo 7. Se nenhuma linha for afetada, uma reemissão aconteceu no meio do caminho → 401 `ERR-AUTH-001`. A atualização grava o novo hash, `must_change_password = false`, `temporary_password_expires_at = NULL`, `failed_login_attempts = 0` e `updated_at`. Depois vêm IF-01.4 (revoga todas as famílias), `PASSWORD_CHANGED` e o commit.

  O `LOGIN_FAILED` gravado pelo EP-16 mantém `metadata = {}`, como a spec congelada fixa (`30` ENT-09) e o login já grava. Não há extensão de ENT-09 nesta UT. A origem (login ou EP-16) fica distinguível pelo `correlation_id`, que liga ao pedido HTTP nos logs e no tracing.

#### EP-01 — mudança no login (M-01)

Depois do passo atual "senha certa e conta `SUSPENDED` → 403 `ERR-AUTH-004`" e **antes** de zerar o contador e emitir a sessão:
- `must_change_password = true` e validade vencida → `LOGIN_FAILED` (com `metadata = {}`, sem mudança em ENT-09), 401 `ERR-AUTH-001`. O contador **não** é incrementado, porque a senha está certa.
- `must_change_password = true` e dentro da validade → o contador é zerado (a senha provou-se certa), `LOGIN_FAILED` (com `metadata = {}`), 403 **`ERR-AUTH-011`** "Troca de palavra-passe obrigatória". Nenhuma família nem token é criado. O auto-contexto do QW-01 nem é avaliado.

As demais respostas do EP-01 não mudam. Para contas com `must_change_password = false`, o comportamento é idêntico ao de hoje.

#### EP-17 — `POST /api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password` (M-05)

- **Autenticação:** JWT obrigatório. O prefixo `/api/v1/tenants` já está no middleware.
- **Pedido:** objeto JSON vazio `{}`. Qualquer chave → 400 `ERR-VAL-001`.
- **Resposta `200`**, com `Cache-Control: no-store`: `user_id`, `must_change_password = true`, `temporary_password`, `temporary_password_expires_at`.

- **Ordem de avaliação:**
  1. Passos 1 a 4 iguais aos do EP-15.
  2. UUIDs do path e corpo `{}` (400).
  3. Autorização: `act` → 403. Depois, `PLATFORM_ADMIN` ou C15, senão 403 `ERR-CTX-007`.
  4. Existência: tenant; vínculo `ACTIVE` do alvo no tenant do path. Se faltar algum: 403 `ERR-CTX-007` para `TENANT_ADMIN`, 404 `ERR-CTX-008` para `PLATFORM_ADMIN`.
  5. **C17**, só para `TENANT_ADMIN`: o alvo tem `platform_role = NONE`, e **todos** os seus `tenant_member`, em qualquer estado, estão em tenants com `group_id` igual ao do token. Os vínculos são lidos sob `ExecuteWithBypassAsync`, porque a RLS esconde os tenants fora do token. Se falhar → 403 `ERR-CTX-007`.
  6. Transação: IF-02.3. `NotPending` ou `Suspended` → 403 `ERR-CTX-007`; `NotFound` → 404 (só o `PLATFORM_ADMIN` chega aqui). Em `Ok`: auditoria `TEMP_PASSWORD_REISSUED` (`user_id` do alvo, ator, `tenant_id`, `group_id` do tenant) e commit.

  Não há evento Kafka nem `AuthorizeTenantWrite`: nenhuma tabela com RLS é escrita.

#### EV-05 — `usuario_cadastrado` (M-14)

| Campo (snake_case / camelCase) | Valor |
|---|---|
| `event_id` / `eventId` | UUIDv7 do evento |
| `user_id` / `userId` | Conta criada (também é a chave da mensagem) |
| `tenant_id` / `tenantId` | Tenant do vínculo |
| `group_id` / `groupId` | Grupo do tenant |
| `created_by_user_id` / `createdByUserId` | `sub` do chamador |
| `created_at` / `createdAt` | ISO 8601 UTC |

Headers e `context_jws` como nos EV-01 a EV-04 (`40` §6). Sem e-mail, nome, senha nem papéis.

### 4.4 Dados

**`user_account` (ENT-04), duas colunas novas:**

| Coluna | Tipo | Nulo | Default | Restrição |
|---|---|---|---|---|
| `must_change_password` | `BOOLEAN` | NÃO | `false` | — |
| `temporary_password_expires_at` | `TIMESTAMPTZ` | SIM | `NULL` | `ck_user_account_temporary_password`: `must_change_password = (temporary_password_expires_at IS NOT NULL)` |

As contas existentes recebem `false`/`NULL` e continuam como estão. Não há índice novo: as buscas continuam por `id` e `email`.

**`auth_audit_log.event_type`:** `ck_auth_audit_log_event_type` passa a aceitar também `USER_CREATED`, `PASSWORD_CHANGED` e `TEMP_PASSWORD_REISSUED`, totalizando 16 valores.

**`outbox_message.topic`:** `ck_outbox_message_topic` passa a aceitar também `usuario_cadastrado` (5 valores).

**`role` (seed do `GROUP_MANAGER`, id `01900000-0000-7000-8000-000000000004`):** `usuario:criar` entra no array, **reordenado em ordem alfabética** para manter o padrão do seed: `{mapa:visualizar,membro:listar,membro:vincular,tenant:criar,tenant:listar,usuario:criar,usuario:suspender}`. O catálogo passa a ter 18 permissões. O CHECK de `role.permissions` (regex `dominio:acao`) aceita o valor sem mudança.

**Normalização de e-mail (PRS-11):** `trim` das pontas, depois `lower` invariante, antes da validação de unicidade e da gravação. O CHECK `ck_user_account_email` já garante isso no banco.

**Permissões no token:** `[PREMISSA]` as `permissions` do token vêm do papel no momento do login, da troca de contexto ou do refresh (IF-09). Um token emitido antes da migração só ganha `usuario:criar` depois de um desses eventos (no máximo 15 minutos de vida do access token).

### 4.5 Fluxo do cadastro (sequência)

```mermaid
sequenceDiagram
  participant C as Admin (cliente)
  participant MW as M-00 middlewares
  participant E as M-05 EP-15
  participant P as M-01 IF-02.2
  participant O as M-14 IF-07.6
  participant DB as PostgreSQL
  C->>MW: POST /api/v1/tenants/{t}/users
  MW->>E: token válido, sem denylist
  E->>E: JSON, e-mail, C15, AuthorizeTenantWrite(t)
  E->>DB: tenant, papéis, e-mail único, escopos
  E->>DB: BEGIN
  E->>P: criar conta (e-mail, nome, TEMPORARY_PASSWORD)
  P-->>E: user_id, senha temporária, validade
  E->>DB: tenant_member, member_role, USER_CREATED, MEMBER_ADDED
  E->>O: EnqueueUserCreated
  E->>DB: COMMIT
  E-->>C: 201 + temporary_password (no-store)
```

Depois do cadastro: o login com a senha temporária devolve 403 `ERR-AUTH-011`; a pessoa chama o EP-16 e recebe 204; o login seguinte devolve 200.

### 4.6 Migração `AddUserProvisioning` e script para os DBAs

**Migração EF única** (sem tocar na `InitialCreate` nem na `AddServiceAccount`).
- `Up`:
  1. adiciona as duas colunas e o CHECK de `user_account`;
  2. recria `ck_auth_audit_log_event_type` e `ck_outbox_message_topic` (drop + add, o padrão da `AddServiceAccount`);
  3. atualiza o array de permissões do `GROUP_MANAGER` com SQL idempotente.
- `Down`: reverte na ordem inversa (ver §9 sobre os limites do `Down`).
- O snapshot do modelo EF e o mapeamento de `user_account` passam a declarar as colunas e os CHECKs, para que a próxima migração não gere diferença.

**Compatibilidade com a versão anterior (blue/green):** a mudança é só aditiva. Colunas com default, listas de CHECK que contêm as anteriores, permissão a mais. A versão anterior continua funcionando com o esquema novo: não lê as colunas novas e não grava os tipos novos. Isso permite aplicar a migração antes de trocar o tráfego.

**Script para os DBAs da AWS:**
- Fonte de verdade: o script idempotente gerado pelo EF a partir da `AddServiceAccount` até a `AddUserProvisioning`.
- Ele deve ser **comparado com o DDL de referência abaixo** e entregue em `Docs/DDL-AWS-AddUserProvisioning.sql`, com instruções de uso no `Alinhamento-Respostas-Equipes.md`.
- Roda no schema do serviço (o `search_path` do `DB_SCHEMA`), sem qualificar nomes, em uma transação.
- Não cria `identity_app` nem faz `GRANT`: os privilégios atuais de `identity_app` já cobrem `user_account`, `role`, `outbox_message` e `auth_audit_log` (`30` §5).

**DDL de referência (incremental e idempotente).** Este texto define o contrato de dados que o script entregue tem de cumprir; não é código da aplicação.

```sql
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

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('<timestamp>_AddUserProvisioning', '<versão do EF da migração>')
ON CONFLICT ("MigrationId") DO NOTHING;

COMMIT;
```

Rodar o script duas vezes tem o mesmo efeito de rodar uma vez. Os `<...>` são preenchidos pelo implementador com o ID e a versão reais da migração. **O DROP e ADD do CHECK precisa de uma trava breve na tabela** (`ACCESS EXCLUSIVE`). O `ADD CONSTRAINT` valida as linhas existentes, o que é rápido nos volumes atuais. `[PREMISSA]` `auth_audit_log` tem volume baixo; se crescer, o DBA pode usar `NOT VALID` e depois `VALIDATE CONSTRAINT`.

### 4.7 Mudanças pontuais fora dos módulos de negócio

| Item | Mudança |
|---|---|
| Catálogo de erros (M-00) | `ERR-AUTH-011` → 403, "Troca de palavra-passe obrigatória" |
| Middleware de autenticação (M-00) | `/api/v1/auth/change-password` na lista de rotas anônimas. EP-15 e EP-17 já são cobertos pelo prefixo `/api/v1/tenants` |
| `AuditEventType` | + `USER_CREATED`, `PASSWORD_CHANGED`, `TEMP_PASSWORD_REISSUED` |
| `openapi.json` (M-15) | `paths` novos: `/api/v1/tenants/{tenant_id}/users`, `/api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password`, `/api/v1/auth/change-password`, com schemas de pedido e resposta e os erros. Em `/api/v1/auth/login`, a resposta `403` passa a citar também `ERR-AUTH-011`. O teste `CA_QW04_2` (deriva) passa a exigir os três paths novos |
| `seed-demo.sql` | **Sem mudança.** O `GROUP_MANAGER` do demo recebe `usuario:criar` pela migração, e o demo não terá conta com senha temporária, para não versionar uma senha conhecida |
| Fixtures de teste | Os testes planejados (§7) usam a **`TestcontainersFixture`** de `IdentityService.Tests`. Ela aplica todas as migrações (`MigrateDatabaseAsync`), inclusive a `AddUserProvisioning`, e o `TRUNCATE` entre testes não toca em `role`. Por isso o `GROUP_MANAGER` já tem `usuario:criar`, sem mudança nessa fixture. A **`AcceptanceEnvironmentFixture`** (`IdentityService.Acceptance`) recria `role` com um literal de 17 permissões. **Nesta UT, o literal do `GROUP_MANAGER` passa a ter `usuario:criar`**, na mesma ordem alfabética da migração, para a aceitação não divergir do esquema real. É arquivo de teste, não spec congelada |
| `Docs/Pipeline-Acoes-Test-Page.md` | Cita `POST /api/v1/users`, que nunca existiu: corrigir para os paths reais |

## 5. Rastreabilidade REQ → Componente

O projeto não usa REQ/AC com tags `[unit]`/`[e2e]` nos CA. Os testes do projeto são de integração HTTP contra PostgreSQL e Redis reais (Testcontainers), e é essa a tag carregada abaixo: **[e2e]** = teste de integração HTTP em `IdentityService.Tests`; **[unit]** = teste sem infraestrutura.

| Requisito | CA | Componente(s) / contrato | Tag |
|---|---|---|---|
| RN-NEW08.1 vínculo atômico | CA-NEW08.2, .3 | EP-15 (transação), validação de vínculo compartilhada | [e2e] |
| RN-NEW08.2 sem escalada | CA-NEW08.1, .9 | EP-15 (leitura estrita), IF-02.2 (valores fixos) | [e2e] |
| RN-NEW08.3 e-mail normalizado | CA-NEW08.7, .8 | EP-15 (passo 7 e 10) | [e2e] |
| RN-NEW08.4 senha temporária | CA-NEW08.1, .10 | Gerador, IF-02.2, PasswordHasher | [e2e] [unit] |
| RN-NEW08.5 modo extensível | CA-NEW08.9 | EP-15 (`credential_mode`), gerador por estratégia | [e2e] |
| RN-NEW08.6 auditoria | CA-NEW08.14 | EP-15, EP-16, EP-17, IF-03 | [e2e] |
| RN-NEW08.7 evento | CA-NEW08.13 | IF-07.6, EV-05 | [e2e] |
| RN-NEW08.9 `ERR-AUTH-011` | CA-NEW08.10 | Catálogo, EP-01 ajustado | [e2e] |
| RN-NEW08.10 migração | CA-NEW08.15 | `AddUserProvisioning`, script dos DBAs | [e2e] |
| RN-NEW08.11 reemissão | CA-NEW08.16, .17, .18 | EP-17, IF-02.3 (compare-and-set) | [e2e] |
| D-29 (1) autorização C15 | CA-NEW08.4, .5, .6, .19 | EP-15, EP-17 | [e2e] |
| EP-16 troca | CA-NEW08.11, .12 | EP-16, rotina de falha, IF-01.4 | [e2e] |
| ADR-12 C17 (tomada de conta) | CA-NEW08.20, .21 | EP-17 (C17 com bypass) | [e2e] |

## 6. Segurança

| Tema | Ameaça (OWASP ASVS / Top 10) | Controle |
|---|---|---|
| Controle de acesso (A01) | `TENANT_ADMIN` criar ou reemitir fora do próprio escopo; impersonation | C15 + `AuthorizeTenantWrite` + RLS de `tenant_member`/`member_role`; C17 por grupo com leitura sob bypass; `act` → 403 |
| Escalada de privilégio | Corpo escolher `platform_role`/`status` | Leitura estrita (chave desconhecida → 400); valores fixos na IF-02.2 |
| Armazenamento de credencial (ASVS V2.4) | Hash fraco | Argon2id com os parâmetros do CHECK atual; a senha em claro existe só em memória |
| Exposição do segredo (A02) | Senha temporária em log, cache ou evento | Sem log de corpo (confirmado pelo Hopper: não há `UseHttpLogging`/ResponseBody); `no-store`; fora da auditoria, do evento e da telemetria; testes conferem que a senha não aparece em `metadata` nem no payload |
| Força bruta (ASVS V2.2) | Adivinhar a senha atual no EP-16 | Mesmo contador e bloqueio do login, hash fictício para e-mail inexistente, resposta indistinguível |
| Enumeração | Descobrir e-mails | EP-16 indistinguível. EP-15 devolve 409 a chamador autenticado com `usuario:criar`: risco aceito no ADR-12 |
| Tomada de conta | Outro grupo reemitir, desbloquear ou trocar | C17; compare-and-set na troca e na reemissão |
| Token de conta com troca pendente | Uso nos outros serviços | Não há token: o login devolve 403 `ERR-AUTH-011` |
| Corridas | Reemissão concorrente com a troca | Atualizações condicionais (§4.2 e §4.3) |
| LGPD | Coleta excessiva | Só nome e e-mail, para autenticar e identificar a pessoa nos tenants (D-29 (5)). Nenhum dado pessoal em evento ou auditoria. A base legal do tratamento é do controlador `[PRECISA CLAREZA: PO/jurídico, fora deste TDD]` |

**Risco residual conhecido:** o EP-05 (impersonation) por `SUPPORT_AGENT`/`PLATFORM_ADMIN` continua funcionando contra conta com troca pendente. É o comportamento esperado do suporte e fica fora do escopo.

## 7. Testing strategy

Todos em `IdentityService.Tests`, contra PostgreSQL 17.6 e Redis 7.4.6 reais (Testcontainers, coleção compartilhada), com `TestTimeProvider` para a validade de 72 h. Os nomes começam pelo ID do CA, como nos testes atuais (`CA_QW04_2_...`).

**Arquivo `M05CadastroUsuarioTests`** (EP-15, EP-17, EV-05, migração):

| Teste | Verifica |
|---|---|
| `CA_NEW08_1_TenantAdminComPermissao_Cadastra201ComSenhaTemporaria` | 201, campos, `no-store`, sem hash; a senha devolvida cumpre a política |
| `CA_NEW08_2_UsuarioCriado_EhMembroComPapeisPedidos` | `tenant_member` e `member_role` gravados |
| `CA_NEW08_3_PapelInexistente_404ENenhumUsuarioCriado` | Atomicidade: conta inexistente após a falha |
| `CA_NEW08_3b_EscopoInativo_422ENenhumUsuarioCriado` | Atomicidade no RN-74 |
| `CA_NEW08_4_PlatformAdmin_CadastraEmQualquerTenant_E404TenantInexistente` | 201 e 404 |
| `CA_NEW08_5_SemPermissaoOutroTenantBuyerOuAct_403` | Teoria com os 4 casos |
| `CA_NEW08_6_SemToken_401` | 401 `ERR-AUTH-002` |
| `CA_NEW08_7_EmailRepetidoComMaiusculas_409` | 409 e nada criado |
| `CA_NEW08_8_EmailMalformado_422` | 422 `ERR-VAL-003` |
| `CA_NEW08_9_CamposProibidosModoConviteNomeForaDosLimites_400` | Teoria: `platform_role`, `status`, `password`, chave desconhecida, `EMAIL_INVITE`, nome com 1 e com 161 caracteres |
| `CA_NEW08_13_Cadastro_GravaEv05ComContextJwsSemDadosPessoais` | Tópico, chave, payload, assinatura; sem e-mail, nome nem senha |
| `CA_NEW08_14a_Cadastro_GravaUserCreatedEMemberAddedSemDadosPessoais` | Auditoria |
| `CA_NEW08_15_Migracao_AplicaEmBaseExistenteEConcedePermissao` | Base com as migrações anteriores e dados → aplica; colunas, CHECKs e array ordenado do `GROUP_MANAGER`; `InitialCreate` sem mudança |
| `CA_NEW08_15b_ScriptDba_EhIdempotente` | O DDL de referência roda duas vezes sem erro e sem diferença |
| `CA_NEW08_16_Reemissao_TenantAdminEPlatformAdmin_200NovaSenha72h` | 200, validade = agora da reemissão + 72 h |
| `CA_NEW08_17_Reemissao_InvalidaSenhaAnteriorNoLoginENoEp16` | Senha antiga → 401 nos dois |
| `CA_NEW08_18_Reemissao_ContaSemTrocaPendenteOuSuspensa_403NadaMuda` | Hash e colunas iguais |
| `CA_NEW08_19_Reemissao_SemPermissaoOutroTenantAct_403_SemToken_401` | Teoria |
| `CA_NEW08_20_Reemissao_PessoaComVinculoEmOutroGrupo_403ParaAdmins_200PlatformAdmin` | Cenário de tomada de conta do ADR-12 |
| `CA_NEW08_21_Reemissao_ContaLockedComVinculoEmOutroGrupo_403ContinuaLocked` | Desbloqueio protegido |
| `NEW08_Reemissao_ContaLockedDoProprioGrupo_VoltaActive` | Comportamento do LOCKED com C17 satisfeita |
| `NEW08_Reemissao_Auditoria_TempPasswordReissuedSemSenha` | Auditoria da reemissão |

**Arquivo `M01TrocaSenhaTests`** (EP-01 ajustado, EP-16, gerador):

| Teste | Verifica |
|---|---|
| `CA_NEW08_10_Login_SenhaTemporariaValida403Err011_Vencida401` | Sem família criada; contador zerado no 403, intacto no 401 |
| `CA_NEW08_10b_Login_ContaLockedOuSuspensaComTrocaPendente_ErroDoEstado` | `LOCKED` → 401; `SUSPENDED` → 403 `ERR-AUTH-004` (ordem do ADR-12) |
| `CA_NEW08_11_Ep16_Troca204_LoginSeguinteAutentica_TemporariaDeixaDeValer` | Fluxo completo; famílias revogadas |
| `CA_NEW08_12_Ep16_SenhaAtualErrada401ContaNoBloqueio_ContaSemTroca401` | 5.º erro → `LOCKED` |
| `CA_NEW08_14b_Ep16_GravaPasswordChangedSemDadosPessoais` | Auditoria |
| `NEW08_Ep16_NovaSenhaIgualAtualOuForaDaPolitica_422` | 422 `ERR-VAL-003` |
| `NEW08_Ep16_EmailInexistente_401Indistinguivel` | Mesmo corpo de erro do caso de senha errada |
| `NEW08_Ep16_IgnoraAuthorizationInvalido` | Rota anônima |
| `NEW08_Ep16_ReemissaoConcorrente_401SemTrocar` | Compare-and-set pelo hash lido |
| `NEW08_GeradorSenhaTemporaria_CumprePoliticaEVaria` [unit] | 1000 amostras: política cumprida, sem repetição |
| `NEW08_TtlSenhaTemporaria_PadraoOverrideEValorInvalido` | Sem variável → 72 h; `TEMP_PASSWORD_TTL_HOURS=24` → 24 h; `0`, `169` ou `abc` → a aplicação não sobe |
| `NEW08_Ep16_SenhaCertaSemTrocaPendente_401NaoIncrementaContador` | O contador fica igual |
| `NEW08_LoginFailed_MetadataContinuaVazio` | `metadata = {}` nos novos caminhos de `LOGIN_FAILED` |
| `NEW08_Login_ContaSemTrocaPendente_ComportamentoInalterado` | Regressão do EP-01 |

**Existentes que devem continuar verdes:** toda a suíte (linha de base de 462), em especial `M05MembrosTests` (o EP-07 após a extração da validação), `M01LoginTests` (após a extração da rotina de falha), `M11EsquemaTests` e `CA_QW04_2` (deriva, com os 3 paths novos). Previsão: cerca de 36 testes novos.

## 8. Observabilidade

- Sem métrica nova. O contador existente de problemas por código (`identity.problems`) passa a mostrar `ERR-AUTH-011`, e a taxa de troca pendente sai dele.
- Os spans de tracing atuais (NEW-07) cobrem as rotas novas automaticamente. **Não pôr senha nem e-mail em atributos de span.**
- Auditoria: `USER_CREATED`, `PASSWORD_CHANGED`, `TEMP_PASSWORD_REISSUED` e `LOGIN_FAILED` (com `metadata = {}`, ligado ao pedido pelo `correlation_id`) são a trilha de investigação.
- Alerta sugerido (operação, fora do código): muitos `TEMP_PASSWORD_REISSUED` para o mesmo `user_id` em pouco tempo.

## 9. Rollback

- **Código:** voltar para a versão anterior (blue/green) é seguro, porque o esquema é só aditivo e a versão anterior ignora as colunas novas.
- **Efeito colateral do rollback de código:** contas com `must_change_password = true` passam a entrar com a senha temporária, sem troca forçada, porque o login antigo não conhece a flag. A senha continua secreta e com 120 bits. Risco aceito durante a janela de rollback, mas registre-o na nota de deploy.
- **Esquema:** o `Down` da migração **só é seguro se nenhuma linha usa os valores novos**. `auth_audit_log` não aceita `DELETE` (PRS-19), então, depois do primeiro `USER_CREATED`, recriar o CHECK antigo falha. A estratégia é manter o esquema e reverter só o código. O `Down` serve para ambientes sem uso (desenvolvimento e teste).
- **AWS:** se o script falhar no meio, a transação desfaz tudo; como é idempotente, pode ser reaplicado depois de corrigir a causa.

## 10. Riscos

| # | Risco | Impacto | Probabilidade | Mitigação |
|---|---|---|---|---|
| R1 | Extrair a validação do EP-07 e a rotina de falha do login muda sem querer o comportamento atual | Alto | Média | Extração sem mudar regra; `M05MembrosTests` e `M01LoginTests` inalterados e verdes antes de acrescentar código novo (fase 2) |
| R2 | A regra do ALB da AWS não encaminha `/api/v1/tenants/*` | Alto, na AWS | Baixa | Pendência externa da §6A; conferir antes do deploy na AWS |
| R3 | `Down` da migração impossível depois do uso (append-only) | Médio | Média | Estratégia "manter esquema, reverter código" (§9) |
| R4 | O script entregue aos DBAs diverge da migração EF, e o histórico fica inconsistente | Alto | Baixa | Script gerado pelo EF e comparado com o DDL de referência; teste de idempotência (`CA_NEW08_15b`) |
| R5 | A senha temporária vaza por log, telemetria ou proxy | Alto | Baixa | `no-store`; nada de corpo em log; testes de ausência na auditoria e no evento; instrução nos documentos do G2 para repassá-la por canal seguro |
| R6 | O 403 `ERR-CTX-007` do EP-17 confunde o cliente (sem permissão × sem troca pendente × outro grupo) | Baixo | Média | Documentar os três casos no `Guia-Consumo` e no `openapi.json` |
| R7 | A fixture de aceitação recria `role` sem `usuario:criar` | Médio | Média | O literal da fixture recebe `usuario:criar` nesta UT (§4.7); os testes da NEW-08 usam a `TestcontainersFixture`, que aplica a migração |
| R8 | Outro grupo vincular a pessoa pelo EP-07 só para bloquear a reemissão | Baixo | Baixa | O `PLATFORM_ADMIN` reemite; o consentimento no EP-07 fica para uma UT futura (ADR-12) |

## 11. Plano de implementação (fases)

1. **Esquema:** entidade e mapeamento, enum de auditoria, migração `AddUserProvisioning` e o DDL de referência. O teste de migração entra junto.
2. **Refatorações sem mudar comportamento:** extrair a validação de vínculo do EP-07 (M-05) e a rotina de falha de credencial do login (M-01). Gate: suíte atual verde.
3. **M-01:** gerador, IF-02.2, IF-02.3, `ERR-AUTH-011`, ajuste do EP-01, EP-16 e rota anônima.
4. **M-14:** IF-07.6 e EV-05.
5. **M-05:** EP-15 e EP-17 (com C17).
6. **Documentação da API:** `openapi.json` (deriva verde).
7. **Gate G2 (documentos)** e entrega do script aos DBAs.

## 12. Documentos do gate G2

| Documento | O que muda |
|---|---|
| `src/IdentityService/Modules/M15Docs/openapi.json` | 3 paths novos, schemas e erros; 403 `ERR-AUTH-011` no login |
| `Docs/Alinhamento-Ecossistema-B2B.md` | Contratos EP-15, EP-16 e EP-17; EV-05 para os consumidores Kafka (tópico, chave, payload, sem dados pessoais); resposta nova do EP-01 |
| `Docs/Alinhamento-Respostas-Equipes.md` | §3.5: resposta à equipe que pediu (como cadastrar) e instruções do script aos DBAs da AWS |
| `Docs/Guia-Consumo-Testes-B2B.md` | Passo novo: cadastrar → login 403 `ERR-AUTH-011` → trocar senha → login; reemissão; os três casos de 403 do EP-17 |
| `Docs/postman-collection-b2b.json` | Pasta nova com EP-15, EP-16 e EP-17 e testes de status |
| `pages/js/catalog.js` | Ações novas (A18 cadastrar, A19 trocar senha, A20 reemitir), seguindo a A17 |
| `Docs/DDL-AWS-AddUserProvisioning.sql` (novo) | Script idempotente para os DBAs |
| `Docs/sdks/*/README.md` | Só se citarem os erros do EP-01: incluir `ERR-AUTH-011` |
| `Docs/Pipeline-Acoes-Test-Page.md` | Corrigir o `POST /api/v1/users` inexistente |
| `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` e §9 da adenda | Contagem de testes e estado da UT |

## 13. Alinhamentos na §6A (aplicados por Turing no C-004, a pedido do Maestro)

O cartão pedia este detalhe "na NEW-08". O design completo fica neste arquivo, e a §6A aponta para ele. Os itens abaixo e os do cabeçalho do ADR-12 **já foram aplicados** na §6A e na §7 da adenda em 2026-12-03; a Curie confere a consistência no C-005:
- EP-16: o caso "nova senha igual à atual" usa 422 `ERR-VAL-003`.
- EP-17: path, corpo `{}`, resposta 200, erros e C17.
- Tipo de auditoria `TEMP_PASSWORD_REISSUED` na RN-NEW08.10.
- CA-NEW08.20 e .21.
- TTL de 72 h por padrão, com override por `TEMP_PASSWORD_TTL_HOURS` (1 a 168; valor inválido impede a subida), como a Q-177.
- EP-01: o 403 `ERR-AUTH-011` zera o contador de falhas, e a senha temporária vencida (401) não o incrementa.
- EP-16: conta sem troca pendente ou com senha temporária vencida, mas com a senha certa → 401 sem incrementar o contador.
- `LOGIN_FAILED` continua com `metadata = {}` no login e no EP-16 (sem extensão de ENT-09).

---

## Rastreabilidade

- **Consome:** RN-NEW08.1 a .11, CA-NEW08.1 a .19 (§6A); CA-NEW08.20 e .21 (ADR-12); D-29; ADR-12; RFC-001; ADR-10; `30` §1.1, §5 e §6; `40` §5 e §6; `50-modulos/M-05` (ordem de avaliação do EP-07).
- **Emite:** o mapa da §5 (requisito → componente → tag); os contratos HTTP da §4.3; as IF-02.2, IF-02.3 e IF-07.6 da §4.2; o esquema e o DDL de referência da §4.4 e §4.6; o plano de testes da §7; a lista de documentos do G2 da §12. Tudo isso vai para o `tasks.md` (C-005).

## Constitution check

O projeto não tem `constitution.md`. Princípios aplicados:
- ADR-10 respeitado: `user_account` é escrito só pelo M-01, e o vínculo só pelo M-05.
- Spec congelada intacta: nenhum dos 23 arquivos do `spec.sha256` muda. Um único desvio de contrato congelado, declarado na adenda: o EP-01 ganha a resposta 403 `ERR-AUTH-011` (só para contas com troca pendente). Os contratos de dados congelados de ENT-09 continuam como estão (`LOGIN_FAILED` com `metadata = {}`); as extensões de esquema (2 colunas, CHECKs e permissão) estão declaradas na adenda (RN-NEW08.10).
- Catálogo de erros: uma exceção aprovada (`ERR-AUTH-011`).
- `InitialCreate` e `AddServiceAccount` não são tocadas.
- Sem `DELETE` nem `UPDATE` em `auth_audit_log` (PRS-19).

## Próximo passo

Skill `spec` (C-005, Curie): transformar este TDD em `tasks.md` com tarefas `T-xxx`, seguindo as fases da §11. Carrega adiante o mapa da §5, as tags, os contratos e o DDL.
