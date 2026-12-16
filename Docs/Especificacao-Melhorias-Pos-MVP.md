# Especificação das Melhorias Pós-MVP — Identity-Service B2B

> **Estado:** Aprovado para construção · **Data:** 2026-11-16 · **Situação em 2026-12-14:** tudo construído e publicado, exceto a NEW-11 (encerrada); ver o §9 e o [relatório técnico da versão estável](Relatorio-Tecnico-Versao-Estavel.md)
> **Origem:** [Guia-Onboarding-e-Matriz-Melhorias.md](Guia-Onboarding-e-Matriz-Melhorias.md) (Parte 1) e [Relatorio-Analise-e-Melhorias-Identity.md](Relatorio-Analise-e-Melhorias-Identity.md)
> **Relação com a spec v2:** a especificação congelada em `Etapa2/spec-v2/` (Gate 4, `spec.sha256`) **não é alterada**. Este documento é a adenda viva que estende os contratos `40` e os dados `30` para as melhorias abaixo (seis construídas, a NEW-08 construída na branch e a NEW-09 com requisitos propostos e construção pendente); a rastreabilidade para o registo está em `Etapa2/spec-v2/90-registo.md` §12.

Ordem de construção: **da menor para a maior complexidade**. Cada melhoria é uma unidade de trabalho (UT) com um PR próprio e só é aceite depois dos três gates do §8.

| # | ID | Melhoria | Complexidade | Esforço | Novos contratos | Migração de BD |
|---|---|---|---|---|---|---|
| 1 | QW-02 | `GET /api/v1/auth/me` | Muito baixa | 1–2 h | EP-11 | Não |
| 2 | QW-03 | SDKs de verificação em `Docs/sdks/` | Baixa | 2–3 h | Nenhum (documentação executável) | Não |
| 3 | QW-04 | OpenAPI 3.1 + Swagger UI | Baixa | 2–3 h | EP-13, EP-14 | Não |
| 4 | QW-01 | Auto-contexto no login | Baixa | 3–4 h | Extensão opt-in do EP-01 | Não |
| 5 | NEW-06 | Client Credentials (M2M) | Média | 1–2 d | EP-12, ENT-11 | **Sim** |
| 6 | NEW-07 | Métricas e tracing OpenTelemetry | Média | 1–2 d | Nenhum contrato HTTP | Não |
| 7 | NEW-08 | Cadastro de usuário (`user_account`) — **construída na branch `feat/ma/cadastro-usuario` (PR #29)** | Média | 1–2 d | EP-15, EP-16, EP-17, EV-05 | **Sim** (`AddUserProvisioning`) |
| 8 | NEW-09 | Observabilidade no padrão da infraestrutura (`/metrics`, X-Ray, `traceparent`, logs JSON) — **requisitos propostos** | Média | 1 d | EP-18 (`GET /metrics`), header `traceparent` nos eventos | Não |

Fora de âmbito (postergado para depois do MVP, sem alteração): EST-02 (MFA/Passkeys) e EST-04 (auditoria com encadeamento criptográfico).

Convenções herdadas e inegociáveis em todas as UT: RS256 com emissor único, erros RFC 9457 (`type`, `title`, `status`, `code`, `detail`, `correlation_id`), RLS do PostgreSQL, denylist Redis fail-closed, `Cache-Control: no-store` em respostas com tokens ou identidade, `dotnet build --warnaserror` limpo.

---

## 1. QW-02 — Inspeção de identidade (`GET /api/v1/auth/me`)

**Objetivo.** Devolver o contexto ativo do portador do token sem obrigar o cliente a decodificar Base64Url. É uma projeção pura do `IAuthContext` (IF-08): não lê base de dados nem escreve em cache.

### 1.1 Contrato (EP-11, dono: M-01)

| Campo | Valor |
|---|---|
| Método e path | `GET /api/v1/auth/me` |
| Autenticação | `Authorization: Bearer <access_token>` obrigatório. Aceita tokens `view_mode = NONE` (pré-contexto), contextualizados e de impersonation |
| Corpo do pedido | Nenhum |
| Sucesso | `200 OK`, `application/json`, `Cache-Control: no-store` |

```json
{
  "sub": "01900000-0000-7000-8000-000000000101",
  "platform_role": "NONE",
  "view_mode": "SINGLE",
  "group_id": "01900000-0000-7000-8000-000000000001",
  "tenant_id": "01900000-0000-7000-8000-000000000010",
  "allowed_tenants": ["01900000-0000-7000-8000-000000000010"],
  "active_scope": "TENANT_ADMIN",
  "roles": ["GROUP_MANAGER"],
  "permissions": ["mapa:visualizar", "membro:listar", "membro:vincular", "tenant:criar", "tenant:listar", "usuario:suspender"],
  "act": null,
  "jti": "019a4d3e-…",
  "iat": 1794866400,
  "exp": 1794867300
}
```

`act` é `null` ou `{ "sub": "<uuid do agente>", "ticket_id": "SUP-123" }` quando o token é de impersonation (RFC 8693). Em `view_mode = NONE`, `group_id`, `tenant_id` e `active_scope` são `null` e as listas vêm vazias.

| Erro | Quando |
|---|---|
| `401 ERR-AUTH-002` | Token ausente, malformado, expirado, com assinatura inválida ou `jti` na denylist |
| `403 ERR-AUTH-004` | Utilizador (ou agente de impersonation) suspenso ou revogado globalmente |
| `403 ERR-CTX-002` | Algum tenant de `allowed_tenants` bloqueado |
| `405 ERR-REQ-002` | Método diferente de `GET` |

### 1.2 Regras

- **RN-QW02.1** A resposta reflete exatamente as claims validadas pelo middleware (RG-06 a RG-08); nenhuma revalidação em BD.
- **RN-QW02.2** A rota entra em `IsTokenRequiredEndpoint`: sem `Authorization` responde `401 ERR-AUTH-002`.
- **RN-QW02.3** Ordenação das listas igual à do token (RN-97, ordinal ascendente).

### 1.3 Critérios de aceitação

| CA | Dado / Quando / Então |
|---|---|
| CA-QW02.1 | Token `SINGLE` válido → `200` com todas as claims iguais às do token e `Cache-Control: no-store` |
| CA-QW02.2 | Token `NONE` → `200` com `view_mode = NONE`, nulos e listas vazias |
| CA-QW02.3 | Token de impersonation → `200` com `act.sub` e `act.ticket_id` |
| CA-QW02.4 | Sem `Authorization` → `401 ERR-AUTH-002` em `application/problem+json` |
| CA-QW02.5 | `jti` revogado (logout) → `401 ERR-AUTH-002` |

### 1.4 Tarefas

- [x] `Modules/M01Login/MeEndpoint.cs` + `MapGet` em `MapM01Login`
- [x] `AuthContextMiddleware.IsTokenRequiredEndpoint`: incluir `/api/v1/auth/me`
- [x] Testes: `tests/IdentityService.Tests/AuthMeTests.cs` (CA-QW02.1 a .5)
- [x] Docs: `Alinhamento` §3.12, `Guia-Consumo` passo 3-B, Postman (pasta 3.1), `pages/js/catalog.js` (A14)

---

## 2. QW-03 — SDKs de verificação de token (`Docs/sdks/`)

**Objetivo.** Eliminar a barreira de entrada dos grupos consumidores: quatro ficheiros independentes, copiáveis, que validam o JWT offline via JWKS e expõem um contexto tipado e guardas de permissão.

### 2.1 Entregáveis

| Ficheiro | Stack | Dependências |
|---|---|---|
| `Docs/sdks/b2b_auth_fastapi.py` | Python / FastAPI | `PyJWT[crypto]` |
| `Docs/sdks/B2bAuthMiddleware.cs` | ASP.NET Core | `Microsoft.AspNetCore.Authentication.JwtBearer` |
| `Docs/sdks/auth-middleware.ts` | Node.js / Express | `jose` |
| `Docs/sdks/jwt_validator.go` | Go `net/http` | `github.com/golang-jwt/jwt/v5` |
| `Docs/sdks/README.md` | — | Instalação, uso e limites |

### 2.2 Regras (iguais nos quatro)

- **RN-QW03.1** Só `RS256`; `iss = identity-service`; `aud = b2b-platform`; tolerância de relógio ≤ 60 s.
- **RN-QW03.2** JWKS de `{IDENTITY_BASE_URL}/.well-known/jwks.json` com cache local (~1 h, alinhado ao `Cache-Control`) e um único refetch em `kid` desconhecido.
- **RN-QW03.3** Token `view_mode = NONE` é rejeitado por omissão (`403 ERR-CTX-007`), com flag de opt-out.
- **RN-QW03.4** Falhas respondem RFC 9457: `401 ERR-AUTH-002` (token) e `403 ERR-CTX-007` (permissão, escopo ou contexto), propagando `X-Correlation-Id`.
- **RN-QW03.5** Cada ficheiro expõe: verificação → contexto tipado; guarda de permissão; guarda de escopo.
- **RN-QW03.6** Limite documentado: a validação offline não vê a denylist; logout e suspensão produzem efeito em até 15 min (vida do token).

### 2.3 Critérios de aceitação

| CA | Verificação |
|---|---|
| CA-QW03.1 | Os quatro ficheiros existem, não são compilados por nenhum `.csproj` do repositório e não contêm segredos |
| CA-QW03.2 | `python -m py_compile` passa; os restantes são revistos contra o contrato (sem toolchain obrigatória no CI) |
| CA-QW03.3 | O README mostra instalação e exemplo mínimo por linguagem e a tabela de claims |

### 2.4 Tarefas

- [x] Quatro ficheiros + README em `Docs/sdks/`
- [x] `Alinhamento` §3.3: apontar para `Docs/sdks/` como caminho recomendado
- [x] `Guia-Consumo` §4-B: secção "Validar o token no seu microsserviço"

Estado da verificação (CA-QW03.2): Python com autoteste embutido a passar; C# compilado em .NET 10 com avisos como erros e exercitado contra um JWKS local; TypeScript e Go **revistos mas não compilados** (sem `tsc` nem `go` no ambiente de construção) — o README instrui quem copia a correr `tsc --noEmit` e `go vet`.

---

## 3. QW-04 — OpenAPI 3.1 e Swagger UI

**Objetivo.** Publicar o contrato HTTP completo num documento importável (Postman, Insomnia) e navegável no browser.

**Decisão de desenho.** O documento é **escrito à mão e versionado** (`openapi.json`, recurso embebido). Os handlers leem o corpo cru (`HttpContext`) e devolvem tipos anónimos, por isso a geração automática do `Microsoft.AspNetCore.OpenApi` produziria um documento sem schemas de pedido, resposta e erro. Um teste de deriva garante que o ficheiro não se afasta das rotas reais.

### 3.1 Contrato (dono: M-15 Documentação)

| ID | Método e path | Resposta |
|---|---|---|
| EP-13 | `GET /openapi.json` | `200`, `application/json`, documento OpenAPI **3.1.0**; `Cache-Control: public, max-age=300` |
| EP-14 | `GET /swagger` | `200`, `text/html`, Swagger UI (versão fixa via CDN) a apontar para `/openapi.json` |

Ambas anónimas. Com `OPENAPI_ENABLED=false` as duas rotas não são mapeadas (`404 ERR-REQ-001`). Por omissão estão ativas.

### 3.2 Regras

- **RN-QW04.1** Todas as rotas mapeadas na aplicação (exceto `/openapi.json` e `/swagger`) constam em `paths` com o método correto, e vice-versa.
- **RN-QW04.2** Schema `Problem` (RFC 9457) reutilizado em todas as respostas de erro; `components.securitySchemes.bearerAuth` (`http`, `bearer`, `JWT`).
- **RN-QW04.3** Cada operação tem `operationId`, `tags`, exemplo de pedido com os dados do seed de demonstração e os códigos `ERR-*` possíveis.
- **RN-QW04.4** `servers`: URL pública de homologação e `http://localhost:8080`.

### 3.3 Critérios de aceitação

| CA | Dado / Quando / Então |
|---|---|
| CA-QW04.1 | `GET /openapi.json` → `200`, JSON válido com `openapi` a começar por `3.1` |
| CA-QW04.2 | Deriva: conjunto `{método, path}` do `EndpointDataSource` = conjunto do documento |
| CA-QW04.3 | `GET /swagger` → `200 text/html` contendo a referência a `/openapi.json` |
| CA-QW04.4 | `OPENAPI_ENABLED=false` → ambas `404 ERR-REQ-001` |

### 3.4 Tarefas

- [x] `Modules/M15Docs/openapi.json` (embebido), `ModuleRegistration.cs` (`MapM15Docs`)
- [x] Middleware de autenticação: rotas anónimas (um `Authorization` inválido não as quebra). A validação de transporte não precisou de exceção: `GET` sem corpo já passa
- [x] Testes: `M15DocsTests.cs` (CA-QW04.1 a .4), contra o `Program` real
- [x] Docs: `Alinhamento` §3.13, `Guia-Consumo` §5 (importar `openapi.json`), `catalog.js` (A15)
- [ ] **Regra permanente:** toda UT posterior que crie ou altere rota atualiza `openapi.json` (o CA-QW04.2 falha caso contrário)

---

## 4. QW-01 — Auto-contexto no login

**Objetivo.** Permitir que clientes automatizados obtenham um token já contextualizado numa única chamada, sem alterar o comportamento por omissão.

### 4.1 Contrato (extensão opt-in do EP-01, `POST /api/v1/auth/login`)

Campos novos e **opcionais** no corpo:

| Campo | Tipo | Regra |
|---|---|---|
| `auto_context` | boolean | Se `true` e o utilizador tiver **exatamente um** contexto disponível com **exatamente um** escopo, ativa-o (`SINGLE`) |
| `target_tenant_id` | string UUID (`D`) | Ativa esse tenant em `SINGLE`. Exige `target_scope` |
| `target_scope` | `BUYER` \| `SUPPLIER` \| `CARRIER` \| `TENANT_ADMIN` | Exige `target_tenant_id` |

Resposta `200`: a mesma do EP-01; quando um contexto é ativado, `access_token` já vem contextualizado e é acrescentado o objeto `context`, com a mesma forma do EP-02:

```json
{
  "access_token": "…", "token_type": "Bearer", "expires_in": 900,
  "refresh_token": "…", "refresh_expires_in": 604800,
  "user": { "id": "…", "email": "…", "name": "…", "platform_role": "NONE" },
  "available_contexts": [ … ],
  "context": {
    "sub": "…", "group_id": "…", "tenant_id": "…",
    "allowed_tenants": ["…"], "view_mode": "SINGLE",
    "active_scope": "TENANT_ADMIN", "roles": ["…"], "permissions": ["…"]
  }
}
```

Sem os campos novos, a resposta é byte a byte a de hoje (`view_mode: NONE`, sem `context`).

### 4.2 Regras

- **RN-QW01.1** Retrocompatibilidade: pedido só com `email` e `password` mantém validação, resposta e efeitos atuais.
- **RN-QW01.2** `target_tenant_id` e `target_scope` vêm os dois ou nenhum; tipos errados, UUID fora do formato `D`, escopo desconhecido ou `auto_context` não booleano → `400 ERR-VAL-001`. Chaves desconhecidas continuam a ser rejeitadas.
- **RN-QW01.3** Alvo explícito tem precedência sobre `auto_context`.
- **RN-QW01.4** A resolução do contexto usa as **mesmas** verificações do EP-02 em `SINGLE` (existência e estado do tenant, vínculo, escopo e papéis) e devolve os mesmos erros: `403 ERR-CTX-001`, `ERR-CTX-002`, `ERR-CTX-003`. A lógica é partilhada, não duplicada.
- **RN-QW01.5** Com alvo explícito inválido o login **falha por inteiro**: nenhuma sessão é criada e nada é persistido. As credenciais são sempre validadas primeiro, por isso credenciais erradas continuam a responder `401 ERR-AUTH-001` sem revelar nada sobre o tenant.
- **RN-QW01.6** `auto_context: true` sem alvo e com ambiguidade (0 contextos, mais de 1 contexto, ou mais de 1 escopo) **não é erro**: devolve o login padrão `NONE`.
- **RN-QW01.7** Quando ativa contexto, a família de refresh nasce já com o contexto (`refresh_token.view_mode = SINGLE`), e a auditoria regista `LOGIN_SUCCESS` e `CONTEXT_SWITCHED` na mesma transação.
- **RN-QW01.8** `MACRO_GROUP` não é suportado no login; continua exclusivo do EP-02.

### 4.3 Critérios de aceitação

| CA | Dado / Quando / Então |
|---|---|
| CA-QW01.1 | Corpo só com `email` e `password` → resposta sem `context` e token `NONE` (regressão) |
| CA-QW01.2 | `target_tenant_id` + `target_scope` válidos → token `SINGLE` com papéis e permissões; `context` presente; refresh subsequente mantém o contexto |
| CA-QW01.3 | `auto_context: true`, utilizador com 1 contexto e 1 escopo → token `SINGLE` |
| CA-QW01.4 | `auto_context: true`, utilizador multi-tenant → token `NONE`, sem `context`, `200` |
| CA-QW01.5 | Alvo sem vínculo → `403 ERR-CTX-001` e nenhuma linha nova em `refresh_token` |
| CA-QW01.6 | Só `target_scope`, ou `auto_context: "true"` (string) → `400 ERR-VAL-001` |
| CA-QW01.7 | Palavra-passe errada com alvo válido → `401 ERR-AUTH-001` |

### 4.4 Tarefas

- [x] `M03Contexto`: resolução `SINGLE` extraída para `SingleContextResolver`, usado por EP-02 e EP-01
- [x] `ISessionStore.CreateFamilyAsync`: contexto inicial opcional (`InitialSingleContext`)
- [x] `LoginEndpoint`: parsing dos campos novos, ramo de auto-contexto, resposta
- [x] Testes: `AuthLoginAutoContextTests` (CA-QW01.1 a .7; 13 casos), contra PostgreSQL e Redis reais, incluindo o refresh a herdar o contexto. Não foi criada uma classe separada no projeto de aceitação: os cenários ponta a ponta já estão cobertos aqui
- [x] Docs: `Alinhamento` §3.4-C, `Guia-Consumo` (passo 2-B), Postman, `catalog.js` (A16), `openapi.json`

---

## 5. NEW-06 — Autenticação máquina a máquina (Client Credentials)

**Objetivo.** Dar identidade própria a serviços (rotinas batch, workers, chamadas serviço a serviço) sem utilizador humano, com o mesmo formato de token que os consumidores já validam.

### 5.1 Dados (ENT-11 `service_account`, dono: M-16)

| Coluna | Tipo | Regra |
|---|---|---|
| `id` | `uuid` PK | `sub` do token |
| `client_id` | `varchar(64)` único | `^[a-z0-9][a-z0-9-]{2,63}$` |
| `client_secret_hash` | `varchar(255)` | Argon2id, mesmos parâmetros de `user_account` |
| `tenant_id` | `uuid` FK `tenant` | Tenant em nome do qual o serviço atua |
| `role_id` | `uuid` FK `role` | Papel único; dele derivam `active_scope` e `permissions` |
| `status` | `varchar(16)` | `ACTIVE` \| `SUSPENDED` |
| `created_at`, `updated_at` | `timestamptz` | — |

RLS ativo e forçado, com a mesma política das tabelas com `tenant_id` (`app.auth_flow = 'true'` ou tenant em `app.allowed_tenants`). `auth_audit_log.event_type` passa a aceitar `SERVICE_TOKEN_ISSUED`. Migração EF nova; o `InitialCreate` não é tocado.

### 5.2 Contrato (EP-12, `POST /api/v1/auth/token`, RFC 6749 §4.4)

| Campo | Valor |
|---|---|
| Autenticação do cliente | `client_id` e `client_secret` no corpo **ou** `Authorization: Basic base64(client_id:client_secret)` |
| `Content-Type` | `application/x-www-form-urlencoded` (padrão OAuth) ou `application/json` |
| Corpo | `grant_type=client_credentials` (obrigatório) |
| Sucesso | `200`, `Cache-Control: no-store`, `Pragma: no-cache` |

```json
{ "access_token": "<JWT RS256>", "token_type": "Bearer", "expires_in": 900 }
```

Sem refresh token (RFC 6749 §4.4.3): o serviço pede outro token quando faltar pouco para expirar.

Claims do token de serviço: as mesmas de um token `SINGLE` (`iss`, `aud`, `jti`, `iat`, `exp`, `sub` = `service_account.id`, `platform_role = NONE`, `view_mode = SINGLE`, `group_id`, `tenant_id`, `allowed_tenants = [tenant_id]`, `active_scope`, `roles`, `permissions`), **mais** `client_id` e `token_use = "service"`, e **sem** `fid` nem `act`.

| Erro | Quando |
|---|---|
| `400 ERR-VAL-001` | `grant_type` ausente ou diferente de `client_credentials`; credenciais ausentes; corpo malformado |
| `401 ERR-AUTH-001` | `client_id` desconhecido, segredo errado ou conta `SUSPENDED` (resposta indistinguível, verificação com tempo constante) |
| `403 ERR-CTX-002` | Tenant ou grupo da conta suspenso |
| `403 ERR-CTX-003` | Escopo do papel inativo no tenant |
| `415 ERR-REQ-004` | `Content-Type` não suportado |

### 5.3 Regras

- **RN-NEW06.1** Os erros seguem o padrão RFC 9457 da plataforma, não o formato `{"error": …}` do OAuth; é um desvio deliberado e documentado, para que os consumidores tratem um único formato.
- **RN-NEW06.2** Sem bloqueio por tentativas: o segredo tem ≥ 256 bits de entropia e um bloqueio daria a terceiros um vetor de negação de serviço sobre integrações.
- **RN-NEW06.3** Tokens de serviço **não** são aceites pelos endpoints do próprio Identity (sem `fid` nem `act` → `401 ERR-AUTH-002`, invariante RN-96 inalterada). Servem para os microsserviços de negócio.
- **RN-NEW06.4** Consumidores distinguem humano de serviço pela claim `token_use`; a ausência equivale a utilizador.
- **RN-NEW06.5** Revogação: suspender a conta impede novas emissões; tokens já emitidos expiram em ≤ 15 min; suspender o tenant aciona `denylist:tenant` e invalida de imediato nos serviços que consultam a denylist.
- **RN-NEW06.6** Auditoria `SERVICE_TOKEN_ISSUED` com `tenant_id`, `group_id` e `metadata.client_id` (o `user_id` fica nulo: a conta não é um `user_account`).
- **RN-NEW06.7** Provisionamento por seed ou SQL administrativo. Um endpoint de gestão de contas de serviço fica **fora desta UT**.

### 5.4 Critérios de aceitação

| CA | Dado / Quando / Então |
|---|---|
| CA-NEW06.1 | Credenciais válidas em form-urlencoded → `200`, JWT RS256 validável pelo JWKS, com `token_use = service`, `client_id`, sem `fid` |
| CA-NEW06.2 | Mesmas credenciais via `Authorization: Basic` e via JSON → `200` |
| CA-NEW06.3 | Segredo errado, `client_id` inexistente e conta suspensa → `401 ERR-AUTH-001` idênticos |
| CA-NEW06.4 | `grant_type=password` → `400 ERR-VAL-001` |
| CA-NEW06.5 | Tenant suspenso → `403 ERR-CTX-002` |
| CA-NEW06.6 | Token de serviço em `POST /api/v1/auth/switch-context` → `401 ERR-AUTH-002` |
| CA-NEW06.7 | `POST /api/v1/auth/introspect` com token de serviço → `active: true` |
| CA-NEW06.8 | Emissão grava `SERVICE_TOKEN_ISSUED` em `auth_audit_log` |
| CA-NEW06.9 | Migração aplica em base existente e RLS impede leitura de `service_account` fora do fluxo de autenticação |

### 5.5 Tarefas

- [x] Entidade `ServiceAccount`, mapeamento, migração `AddServiceAccount` (tabela, RLS, grant só de leitura, check de auditoria)
- [x] `AccessTokenClaims`/`TokenIssuer`: variante de serviço (`client_id`, `token_use`, sem `fid`), com invariante própria
- [x] `Modules/M16ContasServico/TokenEndpoint.cs` + registo; middlewares (rota anónima, form-urlencoded)
- [x] `seed-demo.sql`: `order-service` e `catalog-service`
- [x] Testes: `M16ContasServicoTests.cs` (CA-NEW06.1 a .9, invariante do emissor e aplicação do seed; 17 casos), contra PostgreSQL e Redis reais
- [x] Docs: `Alinhamento` §3.14, `Guia-Consumo` (passo 7), Postman (pasta 3.2), `catalog.js` (A17), `openapi.json`, README dos SDKs (`token_use`, `client_id`)

---

## 6. NEW-07 — Métricas e tracing OpenTelemetry

**Objetivo.** Dar visibilidade operacional (latência, erros por código, emissão de tokens, denylist, outbox) usando as APIs nativas do .NET e exportação OTLP.

### 6.1 Desenho

- **Instrumentação:** `System.Diagnostics.Metrics.Meter` com o nome `IdentityService`, num único ponto (`M00Transversal/Telemetry`). Não há `ActivitySource` próprio: os traces vêm da instrumentação do ASP.NET Core e do Npgsql.
- **Exportação:** OTLP (gRPC) para um OpenTelemetry Collector, ativada **apenas** quando `OTEL_EXPORTER_OTLP_ENDPOINT` está definida. Sem a variável não há exportador nem custo (caso dos testes e do desenvolvimento local).
- **Sinais:** métricas e traces. Os logs continuam em stdout (recolhidos pela plataforma).
- **Recurso:** `service.name` = `OTEL_SERVICE_NAME` quando definido; senão, `identity-service`. Mais `service.version`. (Alterado em 2026-12-06 pela NEW-09, ADR-14: antes era fixo em `identity-service`. Na AWS, a infraestrutura injeta `usuarios-service`.) Atributos adicionais, como `deployment.environment`, entram por `OTEL_RESOURCE_ATTRIBUTES`.
- **Amostragem de traces:** definida só por variáveis de ambiente (`OTEL_TRACES_SAMPLER`, `OTEL_TRACES_SAMPLER_ARG`). O código não fixa valor por omissão; o `docker-compose.yml` define `parentbased_traceidratio` com razão `0.1`.

### 6.2 Catálogo de métricas

| Instrumento | Tipo | Etiquetas | Fonte |
|---|---|---|---|
| `http.server.request.duration` | histograma | rota, método, status | ASP.NET Core (nativa) |
| `identity.tokens.issued` | contador | `kind` = `user` \| `impersonation` \| `service`; `view_mode` | `TokenIssuer` |
| `identity.problems` | contador | `code` (`ERR-*`), `status` | `GlobalExceptionHandlerMiddleware` |
| `identity.denylist.hits` | contador | `kind` = `jti` \| `user` \| `tenant` | `AuthContextMiddleware` |
| `identity.jwks.requests` | contador | — | EP-10 |
| `identity.outbox.published` | contador | `topic` | `OutboxPublisherWorker` |
| `identity.outbox.failures` | contador | `topic`, `final` (`true` quando esgota as 5 tentativas) | `OutboxPublisherWorker` |
| Runtime .NET (`dotnet.*`) | várias | — | Instrumentação de runtime |

Taxa de 401/403 = `identity.problems` filtrado por `status`. Cardinalidade limitada: nenhuma etiqueta leva identificadores de utilizador, tenant ou token.

### 6.3 Tracing

- Um span de servidor por pedido HTTP (ASP.NET Core), com o atributo `correlation.id` igual ao `X-Correlation-Id`.
- Spans de cliente para PostgreSQL (Npgsql). O serviço não faz chamadas HTTP de saída, por isso não há instrumentação de `HttpClient`.
- `/health/*` excluídos de traces.

### 6.4 Regras

- **RN-NEW07.1** Telemetria nunca altera o resultado de um pedido: falha de exportação é silenciosa.
- **RN-NEW07.2** Nenhum dado pessoal, segredo, token ou `jti` em etiquetas, atributos ou nomes de span.
- **RN-NEW07.3** Sem `OTEL_EXPORTER_OTLP_ENDPOINT`, o comportamento e as respostas são idênticos aos atuais.

### 6.5 Critérios de aceitação

| CA | Verificação |
|---|---|
| CA-NEW07.1 | `MeterListener` em teste: emitir tokens pelo `TokenIssuer` incrementa `identity.tokens.issued` com `kind` = `user`, `impersonation` e `service` |
| CA-NEW07.2 | Pedido sem token a rota protegida incrementa `identity.problems{code=ERR-AUTH-002,status=401}` |
| CA-NEW07.3 | `jti` revogado incrementa `identity.denylist.hits{kind=jti}` |
| CA-NEW07.4 | Aplicação arranca e responde sem `OTEL_EXPORTER_OTLP_ENDPOINT` (suíte inteira verde) e também com o endpoint a apontar para um collector inacessível: o JWKS devolve 200 e `identity.jwks.requests` incrementa |
| CA-NEW07.5 | Em homologação, com o endpoint configurado, as séries `identity_*` aparecem no backend de métricas e há traces do serviço |

### 6.6 Tarefas

- [x] Pacotes OpenTelemetry (hosting, ASP.NET Core, runtime, OTLP) + `Npgsql.OpenTelemetry`
- [x] `M00Transversal/Telemetry/IdentityTelemetry.cs` e registo em `AddM00Transversal`
- [x] Pontos de instrumentação do §6.2; `correlation.id` no span
- [x] `docker-compose.yml`: variáveis `OTEL_*` e rede do collector
- [x] Testes: `TelemetryTests.cs` (CA-NEW07.1 a .4)
- [x] Docs: `Docs/Observabilidade.md` (catálogo, consultas, alertas sugeridos) e README

---

## 6A. NEW-08 — Cadastro de usuário (`user_account`)

> **Estado: requisitos aprovados pelo PO em 2026-12-03 (D-29, `90` §3) e desenho decidido no RFC-001 (`.aracne/spec/001-cadastro-usuario/rfc-001.md`, aprovado na mesma data, incluindo a §11), registado no ADR-12 (`.aracne/spec/001-cadastro-usuario/adr-012.md`) e detalhado no TDD (`.aracne/spec/001-cadastro-usuario/tdd.md`); construída na branch `feat/ma/cadastro-usuario` (T-001 a T-012; suíte 520/520 verde em 2026-12-03), PR #29.** Revoga em parte PRS-13/D-03: só a **criação** de `user_account` e a **troca de senha obrigatória** de quem acabou de ser cadastrado; `economic_group` continua criado fora. Pendências que restam: 6A.5.

**Problema.** Não existe forma de cadastrar uma pessoa no Identity-Service: os usuários só nascem por seed ou SQL administrativo, e o EP-07 exige um `user_id` que já exista. Outra equipe do ecossistema apontou a lacuna ao integrar (`Docs/Alinhamento-Respostas-Equipes.md` §3.5). Efeito esperado `[PREMISSA]`, sem medição: integrar e homologar sem acesso direto ao banco.

**Objetivo.** Permitir que um administrador cadastre um usuário já vinculado ao tenant, com senha temporária gerada pelo serviço que a pessoa é obrigada a trocar no primeiro acesso.

### 6A.1 Decisões do PO (D-29, 2026-12-03)

| # | Tema | Decisão |
|---|---|---|
| 1 | Quem cadastra | `TENANT_ADMIN` com a permissão `usuario:criar` (concedida ao `GROUP_MANAGER`) e `PLATFORM_ADMIN`, como no EP-07 (confirmado na aprovação do RFC-001) |
| 2 | Vínculo | O cadastro **sempre** vincula ao tenant do path, na mesma operação atômica (como o EP-07) |
| 3 | Senha | Senha temporária com troca obrigatória entra primeiro; o convite por e-mail fica para depois; o desenho é extensível (`credential_mode`) |
| 4 | Evento | Publicar EV-05 `usuario_cadastrado` pela Outbox, com `context_jws` |
| 5 | Dados pessoais | Só nome e e-mail (decisão do PO em 2026-12-03, Q-173; LGPD: só o necessário). Separar usuário e pessoa (`user` e `person`) **não** entra nesta UT |

**Dependências explícitas:** (a) a troca de senha obrigatória exige o EP-16 e a reemissão da senha temporária, o EP-17; ambos entram no escopo mínimo desta UT e só atendem contas com troca pendente (a D-29 amplia a exclusão de `10` §2.2 apenas nesse ponto); (b) o convite por e-mail exige um meio de envio que não existe na stack e fica para uma UT futura, com `EMAIL_INVITE` reservado; (c) a permissão `usuario:criar` passa o catálogo de 17 para 18 permissões por migração, sem editar `30` §6; (d) pendência externa: a regra do ALB da AWS para `/api/v1/tenants/*` não está no repositório (confirmar com a infraestrutura).

### 6A.2 Contrato (EP-15, EP-16 e EP-17)

**EP-15 — `POST /api/v1/tenants/{tenant_id}/users` (dono: M-05).** O M-05 aplica a autorização e a validação do EP-07 e cria a conta pelo M-01 via IF-02.2, na mesma transação do vínculo. Autorização: `PLATFORM_ADMIN` **ou** `active_scope = TENANT_ADMIN` com `usuario:criar` e `tenant_id` do path em `allowed_tenants`. Token de impersonation (com `act`) → `403 ERR-CTX-007`.

| Campo | Valor |
|---|---|
| Corpo | `email` (5 a 320 caracteres, formato válido), `name` (2 a 160 após `trim()`), `credential_mode` (`TEMPORARY_PASSWORD`; `EMAIL_INVITE` reservado → `400 ERR-VAL-001`), `role_ids`, `is_owner`, `can_view_group` (como no EP-07). Sem campo de senha. Campo desconhecido → `400 ERR-VAL-001` |
| Sucesso | `201`, `Cache-Control: no-store`: `user_id`, `email` (normalizado), `name`, `status = ACTIVE`, `platform_role = NONE`, `must_change_password = true`, `temporary_password` (gerada pelo serviço, devolvida **uma única vez**), `temporary_password_expires_at` (72 h), `member_id`, `tenant_id`, `roles`, `created_at` |
| Erros | `400 ERR-VAL-001`, `401 ERR-AUTH-002`, `403 ERR-CTX-007`, `404 ERR-CTX-008` (tenant só para `PLATFORM_ADMIN`; papel), `409 ERR-CTX-005` (e-mail já cadastrado), `422 ERR-VAL-003` (formato de e-mail), `422 ERR-CTX-006` (regras de vínculo do EP-07) |

**EP-16 — `POST /api/v1/auth/change-password` (dono: M-01).** Anônimo, sob `/api/v1/auth/`. Corpo: `email`, `current_password`, `new_password`. Só atende contas com `must_change_password = true`; para as demais responde `401 ERR-AUTH-001`. Sucesso `204`, `Cache-Control: no-store`. Mesma resposta indistinguível, mesmo hash fictício e mesmo contador de bloqueio de 5 tentativas do login. Ao trocar: limpa `must_change_password` e a validade e revoga todas as famílias de sessão do usuário. Erros: `400 ERR-VAL-001`, `401 ERR-AUTH-001` (senha atual errada, conta sem troca obrigatória ou senha temporária vencida), `422 ERR-VAL-003` (nova senha fora da política **ou igual à senha atual**; a comparação é feita antes de consultar o banco). Conta `SUSPENDED` com a senha atual certa → `403 ERR-AUTH-004`, como no login. Conta sem troca pendente ou com senha temporária vencida, mas com a senha atual certa → `401 ERR-AUTH-001` **sem incrementar o contador**. A troca só grava se o hash ainda for o lido (uma reemissão concorrente → `401 ERR-AUTH-001`, nada muda).

**Efeito no login (EP-01).** As verificações atuais vêm primeiro e mantêm os seus erros: e-mail inexistente ou senha errada → `401 ERR-AUTH-001` (com contador e bloqueio); conta `LOCKED` dentro do prazo → `401 ERR-AUTH-001`; senha certa e conta `SUSPENDED` → `403 ERR-AUTH-004`. Só depois, para conta com troca obrigatória: senha temporária vencida → `401 ERR-AUTH-001`, sem incrementar o contador; dentro da validade → `403 ERR-AUTH-011` (troca de senha obrigatória), **sem emitir token**, com o contador zerado. Os dois casos gravam `LOGIN_FAILED` com `metadata = {}`, como hoje (ENT-09 inalterada). Para contas sem troca obrigatória o EP-01 não muda. A validade padrão de 72 h pode ser alterada por `TEMP_PASSWORD_TTL_HOURS` (inteiro de 1 a 168; valor inválido impede a subida do serviço), conforme a Q-177.

**EP-17 — `POST /api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password` (dono: M-05; ADR-12).** Decisão do PO de 2026-12-03, repassada pelo Maestro; desenho no ADR-12. O M-05 autoriza e chama o M-01 pela IF-02.3, que reemite com gravação condicional (só se a troca ainda estiver pendente).

| Campo | Valor |
|---|---|
| Autorização (C17) | C15 do EP-15 (`PLATFORM_ADMIN` **ou** `TENANT_ADMIN` com `usuario:criar` e `tenant_id` do path em `allowed_tenants`; token com `act` → `403 ERR-CTX-007`) **e**, para `TENANT_ADMIN`: o alvo tem vínculo `ACTIVE` no tenant do path, `platform_role = NONE` e **todos** os seus vínculos (em qualquer estado) estão em tenants do mesmo `group_id` do token, lidos sem filtro de tenant (IF-11.3). Se não → `403 ERR-CTX-007`; só `PLATFORM_ADMIN` reemite para pessoa com vínculo noutro grupo |
| Corpo | Objeto vazio `{}`; qualquer chave → `400 ERR-VAL-001` |
| Sucesso | `200`, `Cache-Control: no-store`: `user_id`, `must_change_password = true`, `temporary_password` (gerada pelo serviço, devolvida **uma única vez**), `temporary_password_expires_at` (72 h a partir da reemissão). A senha anterior deixa de valer. Conta `LOCKED` com troca pendente volta a `ACTIVE`, com o contador zerado |
| Erros | `400 ERR-VAL-001`; `401 ERR-AUTH-002`; `403 ERR-CTX-007` (C17 falsa; conta sem troca pendente; conta `SUSPENDED`, que se reativa antes pelo EP-09; alvo sem vínculo no tenant, para `TENANT_ADMIN`); `404 ERR-CTX-008` (tenant ou alvo inexistente, só para `PLATFORM_ADMIN`) |
| Auditoria | `TEMP_PASSWORD_REISSUED` com `user_id` do alvo, `actor_user_id`, `tenant_id` e `group_id`; sem senha em `metadata`. Sem evento Kafka e sem limite novo |

**Evento EV-05 `usuario_cadastrado` (M-14, chave `user_id`).** Payload: `event_id`, `user_id`, `tenant_id`, `group_id`, `created_by_user_id`, `created_at`. Sem e-mail, nome nem senha. Mesmo envelope e `context_jws` dos EV-01 a EV-04.

### 6A.3 Regras

- **RN-NEW08.1** Usuário, vínculo, auditoria e evento nascem na mesma transação; se o vínculo falhar, o usuário não é criado.
- **RN-NEW08.2** `status = ACTIVE` e `platform_role = NONE` no cadastro; o corpo não escolhe nenhum dos dois (sem escalada de privilégio).
- **RN-NEW08.3** E-mail normalizado (minúsculas, sem espaços nas pontas) antes da unicidade (PRS-11).
- **RN-NEW08.4** A senha temporária é gerada pelo serviço, cumpre a política do login, é guardada com Argon2id nos mesmos parâmetros (RNF-01) e nunca é registrada em log, auditoria nem evento. A entrega à pessoa é feita por quem cadastrou, fora do sistema. A validade padrão é de 72 h, configurável pela variável de ambiente `TEMP_PASSWORD_TTL_HOURS` (inteiro de 1 a 168; valor inválido impede a aplicação de subir; Q-177).
- **RN-NEW08.5** `credential_mode` é um enum extensível: acrescentar `EMAIL_INVITE` ou outro modo não muda o contrato do EP-15.
- **RN-NEW08.6** Auditoria em `auth_audit_log`: `USER_CREATED` e `MEMBER_ADDED` no cadastro; `PASSWORD_CHANGED` na troca; `TEMP_PASSWORD_REISSUED` na reemissão. Com `actor_user_id`, `user_id`, `tenant_id` e `group_id`, sem e-mail, nome nem senha em `metadata`.
- **RN-NEW08.7** O EV-05 sai pela Outbox, na mesma transação do cadastro.
- **RN-NEW08.8** Continuam fora: editar ou remover usuário, registo público, recuperação de senha esquecida, troca de senha de contas sem troca obrigatória, listagem de usuários, criação de `economic_group`, envio de e-mail, vincular conta já existente pelo e-mail (Q-175: mantém-se o 409).
  - *Adenda (D-38, 2026-12-08):* "recuperação de senha esquecida" e "envio de e-mail" saíram desta lista **só** para a recuperação por código no e-mail e o aviso de senha alterada (NEW-13, §6G). Os demais itens continuam fora, inclusive a troca de senha autenticada.
- **RN-NEW08.9** Catálogo de erros: reutiliza os códigos existentes, com **uma única exceção aprovada pelo PO: `ERR-AUTH-011`** (403, troca de senha obrigatória).
- **RN-NEW08.10** Migração única `AddUserProvisioning`: duas colunas em `user_account` (`must_change_password` e `temporary_password_expires_at`, com CHECK de coerência), `USER_CREATED`, `PASSWORD_CHANGED` e `TEMP_PASSWORD_REISSUED` no check de `auth_audit_log.event_type`, `usuario_cadastrado` no check de tópico da Outbox e `usuario:criar` no `GROUP_MANAGER`. Não toca `InitialCreate` nem `AddServiceAccount`; na AWS os DBAs aplicam o script idempotente gerado dela.
- **RN-NEW08.11** Reemissão (EP-17): só para conta com troca pendente; a nova senha segue a RN-NEW08.4 (gerada pelo serviço, nunca em log, auditoria ou evento) e invalida a anterior; a validade de 72 h conta da reemissão.

### 6A.4 Critérios de aceitação

| CA | Dado / Quando / Então |
|---|---|
| CA-NEW08.1 | `TENANT_ADMIN` com `usuario:criar` cadastra no próprio tenant → `201` com `status = ACTIVE`, `platform_role = NONE`, `must_change_password = true` e `temporary_password` presente; nenhum hash na resposta |
| CA-NEW08.2 | O usuário criado aparece como membro do tenant do path com os papéis pedidos |
| CA-NEW08.3 | Falha ao vincular (papel inexistente) → erro do EP-07 e nenhum `user_account` criado |
| CA-NEW08.4 | `PLATFORM_ADMIN` cadastra em qualquer tenant existente → `201`; tenant inexistente → `404 ERR-CTX-008` |
| CA-NEW08.5 | `TENANT_ADMIN` sem `usuario:criar`, ou de outro tenant, ou `BUYER`, ou token com `act` → `403 ERR-CTX-007` |
| CA-NEW08.6 | Sem token → `401 ERR-AUTH-002` |
| CA-NEW08.7 | E-mail já cadastrado, inclusive com maiúsculas → `409 ERR-CTX-005` |
| CA-NEW08.8 | E-mail malformado → `422 ERR-VAL-003` |
| CA-NEW08.9 | Corpo com `platform_role`, `status`, `password` ou campo desconhecido, `credential_mode = EMAIL_INVITE`, ou `name` fora de 2 a 160 caracteres após `trim()` → `400 ERR-VAL-001` e nada criado |
| CA-NEW08.10 | Login com a senha temporária dentro da validade → `403 ERR-AUTH-011` sem token; vencida → `401 ERR-AUTH-001` |
| CA-NEW08.11 | EP-16 com senha atual correta e nova senha válida → `204`; o login seguinte com a senha nova autentica e a temporária deixa de valer |
| CA-NEW08.12 | EP-16 com senha atual errada → `401 ERR-AUTH-001`, contando no bloqueio de 5 tentativas; conta sem troca obrigatória → `401 ERR-AUTH-001` |
| CA-NEW08.13 | Cada cadastro grava EV-05 na Outbox, com `context_jws` e sem e-mail, nome ou senha no payload |
| CA-NEW08.14 | Cadastro grava `USER_CREATED` e `MEMBER_ADDED`, e a troca grava `PASSWORD_CHANGED`, sem dados pessoais em `metadata` |
| CA-NEW08.15 | A migração `AddUserProvisioning` aplica em base existente sem alterar as anteriores e concede `usuario:criar` ao `GROUP_MANAGER` |
| CA-NEW08.16 | `TENANT_ADMIN` com `usuario:criar` no tenant, ou `PLATFORM_ADMIN`, reemite para conta com troca pendente → nova senha temporária devolvida uma única vez, válida por 72 h a partir da reemissão |
| CA-NEW08.17 | Após a reemissão, a senha temporária anterior deixa de valer no login e no EP-16 |
| CA-NEW08.18 | Reemissão para conta sem troca pendente ou `SUSPENDED` → `403 ERR-CTX-007` e nada muda |
| CA-NEW08.19 | Reemissão sem `usuario:criar`, de outro tenant ou com token com `act` → `403 ERR-CTX-007`; sem token → `401 ERR-AUTH-002` |
| CA-NEW08.20 | Pessoa P cadastrada no tenant A (grupo X), com troca pendente, e depois vinculada pelo EP-07 ao tenant B (grupo Y): o `TENANT_ADMIN` de B chama o EP-17 em B → `403 ERR-CTX-007` e nada muda (a senha temporária entregue por A continua valendo); o `TENANT_ADMIN` de A também recebe `403`; o `PLATFORM_ADMIN` recebe `200` |
| CA-NEW08.21 | Mesmo cenário do CA-NEW08.20 com P em `LOCKED` → `403` para os dois `TENANT_ADMIN` e P continua `LOCKED` |

### 6A.5 Pendências

- Pendência externa: confirmar que a regra do ALB da AWS encaminha `/api/v1/tenants/*` (o Nginx está confirmado em `Docs/Alinhamento-Ecossistema-B2B.md`); a regra não está no repositório.
- Pendência externa: os DBAs da AWS aplicam o script da migração (o usuário da aplicação não aplica DDL lá).
- Fechado: EP-17 (path, corpo, erros, C17, auditoria e dono) no ADR-12; ordem das verificações no login e código do caso "senha nova igual à atual" no TDD.

### 6A.6 Tarefas

Detalhadas em `tasks.md` (C-005), a partir do TDD (C-004). Resumo: migração `AddUserProvisioning`; IF-02.2 e IF-02.3 no M-01; EP-15 e EP-17 no M-05; EP-16 e ajuste do login (`ERR-AUTH-011`) no M-01; EV-05 (IF-07.6); testes CA-NEW08.1 a .21; script para os DBAs; docs G2. **Concluídas** (T-001 a T-012): 43 testes novos, suíte em 520.

---

## 6B. NEW-09 — Observabilidade no padrão da infraestrutura (`/metrics`, X-Ray, `traceparent`, logs JSON)

> **Estado: requisitos propostos (2026-12-06); decisões técnicas no ADR-14 (§6B.5); implementada e publicada (C-026, C-030 e C-033).** Origem: a infraestrutura pediu que o Identity siga o `docs/GUIA-OBSERVABILIDADE-GRUPOS.md` do kit de infraestrutura do ecossistema. Este texto usa o que o pedido repassou do guia; o que só o guia define está marcado `[PRECISA CLAREZA]`. Desvio registrado: o `traceparent` nos eventos Kafka contraria a frase "Nenhum outro header" de `40` §6 (D-30, `90` §3, decisão da pessoa de 2026-12-06).

**Problema.** A observabilidade atual (NEW-07) só exporta por OTLP quando `OTEL_EXPORTER_OTLP_ENDPOINT` existe; não há rota que o Prometheus da infraestrutura possa raspar, os IDs de trace não seguem o formato do X-Ray da AWS, os eventos Kafka não carregam o contexto de trace e os logs saem em texto. Sem isso o serviço fica fora dos painéis e dos traces ponta a ponta do ecossistema. Efeito esperado `[PREMISSA]`, sem medição: o serviço aparece nos painéis do Prometheus e os traces cruzam o Kafka.

**Objetivo.** Expor `GET /metrics` em formato Prometheus, gerar IDs de trace compatíveis com o X-Ray, propagar o `traceparent` W3C nos eventos Kafka e emitir logs em JSON com `correlationId`, **tudo por interruptores desligados por padrão**, de modo que sem configuração nada muda (RN-NEW07.3 preservada).

### 6B.1 Contrato

**Rota de métricas (EP-18 proposto, dono: M-00 Transversal, tema Telemetria).**

| Campo | Valor |
|---|---|
| Método e path | `GET /metrics` |
| Porta | A mesma porta do app (o guia raspa `http://<serviço>:<porta do serviço>/metrics`): `8101` na AWS, via `PORT`, **depois da correção de porta da prontidão para a AWS (C-023)**. A imagem `aspnet` define `ASPNETCORE_HTTP_PORTS=8080`, que hoje faz o `PORT` ser ignorado (ADR-14) |
| Autenticação | Nenhuma (rota anônima, para o raspador). O guia faz o scrape pelo sidecar ADOT Collector, na rede do compose, a cada 60 s, publicando em `PortalB2B/<env>`. Fica **fora** do ALB e do gateway, que só encaminham os prefixos `/api/v1/...` e o JWKS; a infraestrutura só confirma (Q-182) |
| Interruptor | `METRICS_ENABLED`: ausente, vazio ou `false` → a rota **não existe** (`404`, igual a qualquer rota desconhecida); `true` → ativa. Valor presente e que não seja `true`/`false` → a aplicação não sobe. Desligado por padrão (RN-NEW09.2); **na AWS, a infraestrutura define `METRICS_ENABLED=true` no bloco do `usuarios-service`** (pedido à parte) |
| Sucesso | `200`, `Content-Type: text/plain; version=0.0.4; charset=utf-8` (formato de texto do Prometheus), `Cache-Control: no-store` |

Métricas do guia (nomes e etiquetas fixos):

| Métrica | Tipo | Etiquetas |
|---|---|---|
| `http_requests_total` | contador | `service`, `method`, `path`, `status_code` |
| `http_request_duration_seconds` | histograma | `service`, `method`, `path` |

- `service` = `usuarios-service`, o nome do serviço no ecossistema, como no exemplo do guia (`SERVICE_NAME`). Vem de `OTEL_SERVICE_NAME`, que a infraestrutura injeta, com `usuarios-service` como padrão. O `service.name` do OTel passa a respeitar `OTEL_SERVICE_NAME` quando definido (padrão `identity-service`; ver §6.1 da NEW-07 e ADR-14): na AWS, os dois coincidem em `usuarios-service`.
- `path` = o **template da rota** (por exemplo `/api/v1/tenants/{tenant_id}/members`), nunca o caminho real. Pedido sem rota casada usa o valor fixo `unmatched`.
- `method` em maiúsculas; `status_code` em texto numérico (`200`, `401`).
- `/metrics` é rota de infraestrutura e não é contada nessas métricas.
- As métricas `identity.*` da NEW-07 aparecem na mesma rota (`identity_*` no Prometheus) `[PREMISSA]`: não se acrescenta etiqueta nova a elas.

**Header de evento `traceparent` (extensão de `40` §6, EV-01 a EV-05).**

| Campo | Valor |
|---|---|
| Header Kafka | `traceparent`, texto UTF-8, formato W3C Trace Context: `00-<32 hex>-<16 hex>-<2 hex>` |
| Origem | O trace ativo no momento em que o evento é gravado na Outbox, na mesma transação do fato gerador |
| Ausência | Sem trace ativo, o header fica **ausente** (nunca `""`), como manda a PRS-56 para os demais. O guia aceita: o exemplo dele injeta o contexto, que só existe com trace ativo. Na AWS, o OTLP está sempre configurado, então o header sai |
| Persistência | Entra em `outbox_message.headers` junto com os demais (ENT-10); nenhuma coluna nova |
| Eventos já gravados | Mensagens `PENDING` anteriores ao deploy saem sem o header |

**Logs JSON.** Interruptor `LOG_FORMAT`: ausente ou `text` → como hoje; `json` → uma linha JSON por registro no stdout. Campos do guia:
- `timestamp`: ISO 8601 com fuso, por exemplo `2026-11-30T14:00:00.000000+00:00`;
- `level`: em **maiúsculas**, `TRACE`, `DEBUG`, `INFO`, `WARN`, `ERROR` ou `CRITICAL`;
- `service`: o mesmo valor da etiqueta de métrica;
- `correlationId`: o mesmo valor do `X-Correlation-Id` do pedido; fora de um pedido, o campo é omitido;
- `message`.

Além desses, entram `category` e, quando houver, `exception` (tipo e mensagem). Valor diferente de `text`/`json` → a aplicação não sobe.

**IDs de trace no formato X-Ray.** Quando a exportação OTLP estiver ativa, os IDs de trace novos seguem o formato do X-Ray (`AwsXRayIdGenerator`: os 32 hex começam com o carimbo de tempo em segundos). A propagação é só W3C Trace Context (`traceparent`). O guia **não exige** o propagador X-Ray (`X-Amzn-Trace-Id`). Sem OTLP, nada muda.

### 6B.2 Regras

- **RN-NEW09.1** Sem nenhuma das variáveis novas (`METRICS_ENABLED`, `LOG_FORMAT`) e sem `OTEL_EXPORTER_OTLP_ENDPOINT`, o comportamento e as respostas são idênticos aos atuais: não existe `/metrics`, os logs continuam em texto, os eventos não ganham `traceparent` e os IDs de trace não mudam. Estende a RN-NEW07.3.
- **RN-NEW09.2** Cada recurso tem o seu interruptor e funciona sozinho: `/metrics` por `METRICS_ENABLED`; logs JSON por `LOG_FORMAT`; IDs X-Ray e `traceparent` acompanham a exportação OTLP já existente (sem trace ativo, não há `traceparent`).
- **RN-NEW09.3** Cardinalidade: nenhuma etiqueta leva identificador de usuário, de tenant, de token, `jti`, e-mail ou `correlation_id`. `path` é só o template da rota; o conjunto de valores das etiquetas é limitado pelas rotas mapeadas mais `unmatched`.
- **RN-NEW09.4** Privacidade: nem a rota `/metrics`, nem os logs JSON, nem o `traceparent` carregam dado pessoal (e-mail, nome, CPF/CNPJ), senha, token, `jti` ou chave. Os logs em JSON seguem a mesma regra do texto: nunca corpo de pedido ou de resposta (a senha temporária da NEW-08 não pode aparecer).
- **RN-NEW09.5** Telemetria nunca altera o resultado de um pedido (RN-NEW07.1): falha ao montar métrica, log ou header não vira erro HTTP nem impede a gravação do evento.
- **RN-NEW09.6** Valor inválido em `METRICS_ENABLED` ou `LOG_FORMAT` impede a aplicação de subir (falha rápida), em vez de assumir outro comportamento em silêncio.
- **RN-NEW09.7** A rota `/metrics` não entra no OpenAPI e é excluída do teste de deriva `CA_QW04_2`, como `GET /openapi.json` e `GET /swagger`. Justificativa: é rota de infraestrutura para o raspador, não parte do contrato de negócio dos consumidores; documentá-la no OpenAPI a anunciaria a quem não deve usá-la. O contrato dela fica neste documento e em `Docs/Observabilidade.md`.
- **RN-NEW09.8** `traceparent` é o único header novo nos eventos (D-30). Os headers atuais e o `context_jws` não mudam, e nenhum consumidor existente precisa mudar para continuar funcionando.
- **RN-NEW09.9** `/health/*` e `/metrics` não geram traces nem contam nas métricas HTTP.

### 6B.3 Critérios de aceitação

| CA | Dado / Quando / Então |
|---|---|
| CA-NEW09.1 | Sem `METRICS_ENABLED`, `GET /metrics` → `404` e a suíte atual continua verde (RN-NEW09.1) |
| CA-NEW09.2 | Com `METRICS_ENABLED=true`, `GET /metrics` sem token → `200`, `text/plain; version=0.0.4`, `Cache-Control: no-store` |
| CA-NEW09.3 | Depois de um `GET /.well-known/jwks.json`, `/metrics` traz `http_requests_total{service="usuarios-service",method="GET",path="/.well-known/jwks.json",status_code="200"}` com valor ≥ 1 |
| CA-NEW09.4 | Dois pedidos a `POST /api/v1/tenants/{tenant_id}/members` com UUIDs diferentes geram uma única série, com `path` igual ao template, sem o UUID |
| CA-NEW09.5 | Um pedido a rota inexistente gera `path="unmatched"` e não cria série nova por caminho |
| CA-NEW09.6 | `/metrics` traz `http_request_duration_seconds` (histograma) com as etiquetas `service`, `method` e `path` |
| CA-NEW09.7 | Depois de login, troca de contexto e chamada a rota protegida, nenhuma linha de `/metrics` contém e-mail, `user_id`, `tenant_id`, `jti` nem pedaço de token |
| CA-NEW09.8 | `METRICS_ENABLED=abc` → a aplicação não sobe |
| CA-NEW09.9 | Com a exportação OTLP ativa: sem `OTEL_SERVICE_NAME`, o `service.name` do recurso OTel é `identity-service`; com `OTEL_SERVICE_NAME=usuarios-service`, é `usuarios-service`. A etiqueta `service` das métricas não depende do OTLP |
| CA-NEW09.10 | `CA_QW04_2` continua verde com `/metrics` mapeada e o `openapi.json` sem o path `/metrics` |
| CA-NEW09.11 | Com trace ativo, o evento gravado na Outbox leva o header `traceparent` no formato `00-<32 hex>-<16 hex>-<2 hex>`, e o `trace-id` é o do pedido que o originou |
| CA-NEW09.12 | Sem trace ativo, o evento sai sem o header `traceparent` (ausente, não vazio) e com os demais headers iguais aos de hoje |
| CA-NEW09.13 | Com `LOG_FORMAT=json`, cada linha do log é um JSON válido e traz `correlationId` igual ao `X-Correlation-Id` devolvido ao cliente |
| CA-NEW09.14 | Com `LOG_FORMAT=json`, um login com senha errada não grava e-mail, senha nem token em nenhuma linha |
| CA-NEW09.15 | Sem `LOG_FORMAT`, os logs continuam em texto (regressão) |
| CA-NEW09.16 | Com a exportação OTLP ativa, os IDs de trace novos têm o carimbo de tempo do X-Ray nos 8 primeiros hex |
| CA-NEW09.17 | Falha no coletor OTLP ou no formatador de métricas não altera a resposta nem impede o evento de ser gravado (RN-NEW09.5) |

### 6B.4 Pendências e perguntas ao Maestro

Respondidas pelo guia de observabilidade da infraestrutura (ADR-14, 2026-12-06):
- **Porta:** a mesma do app, `8101` na AWS via `PORT`, depois da correção de porta da C-023 (Q-180, fechada).
- **Etiqueta `service`:** `usuarios-service`. **Campos do log JSON:** `timestamp` (ISO com fuso), `level` (maiúsculas), `service`, `correlationId` e `message` (Q-181, fechada).
- **Propagador:** o guia pede só o `AwsXRayIdGenerator` e o W3C Trace Context; o `X-Amzn-Trace-Id` não é exigido (Q-181, fechada).
- **`traceparent`:** só com trace ativo, o que o guia aceita; não é decisão de produto.
- **`/metrics` na AWS:** precisa de `METRICS_ENABLED=true` no bloco do `usuarios-service`, a ser pedido à infraestrutura.

Ainda em aberto:
- Pendência externa: a infraestrutura confirma que `/metrics` só é alcançável pela rede interna (o scrape é pelo sidecar ADOT; o ALB e o gateway não a encaminham) (Q-182).
- Compatibilidade com consumidores: o header novo não quebra quem ignora headers desconhecidos; os consumidores que validam o conjunto exato de headers (a `40` §6 dizia "nenhum outro") precisam ser avisados no `Alinhamento`.

### 6B.5 Decisões técnicas (ADR-14, 2026-12-06)

Registradas em `.aracne/spec/adrs/adr-14-observabilidade-new09.md`. Não mudam as decisões do PO (D-30). A única regra alterada é o Recurso da NEW-07 (§6.1, `service.name`), com o CA-NEW09.9, por decisão técnica do Maestro de 2026-12-06.

| Tema | Decisão |
|---|---|
| Biblioteca de `/metrics` | `prometheus-net` + `prometheus-net.AspNetCore` (escolha do PO em 2026-12-06). Independe do SDK do OpenTelemetry: a RN-NEW07.3 fica intacta. O adaptador de métricas .NET fica restrito ao meter `IdentityService` (as `identity.*` saem como `identity_*`); coletores padrão de processo e de event counters desligados |
| Nomes do guia | Middleware próprio do M-00, antes do tratador global de erros: `path` = `RouteEndpoint.RoutePattern.RawText` depois de `next()`, ou `unmatched`; `method` em maiúsculas; `status_code` final; `service` = `OTEL_SERVICE_NAME`, com padrão `usuarios-service`. Não conta `/metrics` nem `/health/*`. Baldes padrão do histograma |
| Interruptores | `METRICS_ENABLED` (`true`/`false`; ausente = `false`) e `LOG_FORMAT` (`text`/`json`; ausente = `text`); outro valor impede a subida. IDs X-Ray e `traceparent` só com OTLP ativo. Na AWS: `METRICS_ENABLED=true` pedido à infraestrutura |
| IDs X-Ray | `OpenTelemetry.Extensions.AWS` (gerador de IDs X-Ray) dentro do bloco OTLP existente. Propagador só W3C Trace Context; o guia não exige o propagador X-Ray |
| `service.name` do OTel | Passa a respeitar `OTEL_SERVICE_NAME` quando definido; padrão `identity-service` (decisão do Maestro de 2026-12-06; altera o Recurso da NEW-07 em §6.1 e o CA-NEW09.9) |
| `traceparent` | Capturado no `EventOutbox`, ao montar os headers (mesma transação do fato gerador), de `Activity.Current.Id` em formato W3C e só com OTLP ativo; senão, header ausente. O worker já copia os headers e não muda; sem span de publicação nesta UT |
| Logs JSON | `ConsoleFormatter` próprio, sem biblioteca nova: objeto plano com `timestamp` (ISO 8601 com fuso), `level` em maiúsculas (`TRACE`/`DEBUG`/`INFO`/`WARN`/`ERROR`/`CRITICAL`), `service`, `category`, `message`, `correlationId` (do escopo `correlation_id`; omitido fora de pedido) e `exception`. Não despeja os demais valores do escopo nem corpos de pedido/resposta |
| Teste de deriva | `CA_QW04_2` exclui `GET /metrics` como já exclui `/openapi.json` e `/swagger`; `/metrics` fora do `openapi.json` |
| `/metrics` e autenticação | Entra na lista de rotas anônimas do middleware de autenticação |

**Porta (Q-180):** o `/metrics` fica na mesma porta do app, `8101` na AWS via `PORT`. Isso depende da correção da prontidão para a AWS (C-023). A imagem oficial `aspnet` define `ASPNETCORE_HTTP_PORTS=8080`, e o código só usa `PORT` quando essa variável está vazia; sem a correção, o serviço escuta na 8080. A correção é esvaziar `ASPNETCORE_HTTP_PORTS` na imagem ou dar prioridade ao `PORT`.

### 6B.6 Tarefas

Detalhadas no `tasks.md` da feature (cartão de tarefas), depois do desenho técnico. Resumo: interruptores e validação de configuração; `/metrics` com as duas métricas do guia; `path` por template; gerador de IDs X-Ray; `traceparent` na Outbox; logs JSON com `correlationId`; ajuste do teste de deriva; testes CA-NEW09.1 a .17; docs G2 (`Docs/Observabilidade.md`, `Alinhamento`, README, `docker-compose.yml`).

---

## 6C. Desvio D-31 — timeout de entrega do produtor Kafka (RN-167 / PRS-63)

> **Estado: decidido e implementado (2026-12-06, D-31).** Origem: achado A-01 do QA E2E (`Docs/Relatorio-QA-E2E-2026-12-06.md`): com o Kafka fora por cerca de 60 s, um evento FAILED chegou duas vezes ao tópico e outro nunca chegou.

**O que o texto congelado diz.** A RN-167 (M-14) e a PRS-63 (`10-nucleo`, linha do produtor Kafka) fixam o produtor Confluent.Kafka com `MessageTimeoutMs = 3000` e `Acks = All`. Essas frases **não são editadas**.

**O desvio.**

| Item | Antes | Agora |
|---|---|---|
| `MessageTimeoutMs` | 3000 ms fixo | `KAFKA_MESSAGE_TIMEOUT_MS`, padrão **30000 ms**, inteiro de 1000 a 300000; valor inválido impede a subida; pode voltar a 3000 |
| `Acks` | `All` | `All` (inalterado) |
| Idempotência | ligada | ligada, com `MaxInFlight = 5` |
| Espera do lote | uma mensagem por vez | o lote é enfileirado e as confirmações são aguardadas juntas |

**O que não muda.** A RF-14: até 5 tentativas, `retry_count`, FAILED terminal na quinta falha; o CA-14.8 (o lote inteiro gasta uma tentativa com o broker fora). Só passa a valer que uma tentativa conta como falha quando o produtor desistiu de entregar, e não 3 s depois do envio.

**Semântica de entrega.** *At-least-once*, como já declarado aos consumidores. Se o produtor desistir de uma mensagem que o broker chegou a gravar, o reenvio da outbox pode duplicá-la; consumidores **deduplicam pelo header `event_id`**. Com o padrão de 30 s isso fica bem mais raro. Um evento ainda vai a FAILED se o broker ficar fora por mais que 5 tentativas de `KAFKA_MESSAGE_TIMEOUT_MS`.

**Rastreabilidade.** D-31 (`Etapa2/spec-v2/90-registo.md` §3); testes `QaOutboxTests` (`A01_*`).

---

## 6D. NEW-10 — Primeiro admin da plataforma criado na subida e carga das contas de teste pela API

> **Estado: decidido (2026-12-07).** Mecanismo do primeiro admin: D-32 e ADR-15. Rotas de grupo econômico e de equipe da plataforma: D-33 e ADR-15 §7 (Q-183 e Q-184 respondidas). Requisitos: PRD `.aracne/spec/002-bootstrap-admin-api/prd.md` (C-040). Decisão técnica: `.aracne/spec/002-bootstrap-admin-api/adr-015.md`.

**O que o texto congelado diz.** A PRS-13 e a D-03 (`10` §2.2) deixam a criação de contas fora do serviço; a D-29 já abriu a exceção do EP-15. Essas frases **não são editadas**.

**O desvio.** Na subida, se não existir nenhuma conta com `platform_role = PLATFORM_ADMIN` e as variáveis estiverem definidas, o serviço cria **uma** conta `PLATFORM_ADMIN`, sem tenant. Todo o resto da carga usa a API existente (EP-06, EP-15, EP-07 e EP-16), e assim o EV-01 sai com `context_jws` válido.

| Item | Regra (ADR-15) |
|---|---|
| Variáveis | `PLATFORM_ADMIN_BOOTSTRAP_EMAIL` e `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH` (obrigatórias para criar); `PLATFORM_ADMIN_BOOTSTRAP_NAME` (opcional, padrão `Administrador da plataforma`) |
| Hash | Argon2id em PHC, `$argon2id$v=19$m=19456,t=2,p=1$<sal>$<hash>`, o mesmo formato do `CHECK` de `password_hash`. É gerado pelo subcomando `hash-password` da imagem, que lê a senha da entrada padrão. Senha em texto nunca entra no ambiente |
| Quando roda | Depois da verificação ou aplicação de migrações e antes de aceitar tráfego. Não executa DDL |
| Duas instâncias | `pg_advisory_xact_lock` próprio e nova verificação dentro da transação; o índice único de e-mail é a segunda barreira (`23505` vira "já existe") |
| RLS | `identity_app` pelo `RlsConnectionInterceptor`, sem tenants. `user_account` e `auth_audit_log` não têm RLS; nenhum privilégio novo |
| Conta | `ACTIVE`, `PLATFORM_ADMIN`, sem troca obrigatória de senha, sem vínculo a tenant |
| Inválido | Fora de `Development` e `Testing`, a subida falha (saída 1) com o nome da variável e sem o valor. Em `Development` e `Testing`, só alerta. Com admin já existente, não falha e alerta para remover as variáveis. O e-mail de uma conta existente nunca é elevado a admin |
| Auditoria | `USER_CREATED` com `actor_user_id` nulo, `ip_address = 0.0.0.0`, `correlation_id` novo e `metadata = {"origin":"bootstrap"}`; sem migração |
| Log e eventos | Só `user_id` e o desfecho; nunca e-mail, nome ou hash. Nenhum evento |
| Segredos | AWS: escritos pela equipe por SSM (workflow `identity-bootstrap-env`) num bloco temporário do `.env.usuarios` do `usuarios-service` (mecanismo confirmado, Q-185 respondida: o `.env.usuarios` é lido por `env_file` do docker compose e a equipe escreve um bloco temporário por SSM; README, "Escrever e remover as variáveis na AWS"). VPS: `.env` do servidor, fora do Git. Nos dois casos, remover depois do primeiro admin; valores com `$` vão entre aspas simples |

**Modelo de operação aprovado (D-33).** O admin geral entra, cria a equipe da plataforma (EP-20), cadastra os grupos econômicos (EP-19) e os tenants (EP-06). Em cada tenant, cria o primeiro usuário com `GROUP_MANAGER` (EP-15), e daí o próprio tenant cadastra os seus.

### 6D.1 Contratos das rotas novas

As três rotas exigem JWT de `PLATFORM_ADMIN` sem `act` e podem ser usadas por **qualquer** `PLATFORM_ADMIN`. `SUPPORT_AGENT`, `NONE` e token de impersonation recebem 403 `ERR-CTX-007`, como no EP-15. As rotas não usam o contexto ativo e não exigem vínculo a tenant. **Nenhuma precisa de migração:** a `identity_app` já tem `SELECT, INSERT, UPDATE` em `economic_group` e `user_account`, as duas tabelas não têm RLS, e os `CHECK` já aceitam os valores. Erros vêm do catálogo existente (RFC 9457); não há código novo.

**EP-19 — `POST /api/v1/economic-groups`** (dono: M-04, que passa a ser o escritor de `economic_group`)

| Item | Regra |
|---|---|
| Corpo | `name` texto, obrigatório: `trim()`, de 2 a 160 caracteres. Propriedade desconhecida → 400 |
| Efeito | Cria `economic_group` com `id` UUID gerado pelo serviço, `status = ACTIVE`, `created_at = updated_at = agora` |
| Unicidade | Nome duplicado, comparado sem diferenciar maiúsculas e depois do `trim()`, → 409 `ERR-CTX-005`. A verificação é feita no serviço, porque não há índice único e criar um exigiria migração. Uma corrida entre dois pedidos iguais é aceita como risco baixo (só `PLATFORM_ADMIN` cria) |
| 201 | `group_id`, `name`, `status` (`ACTIVE`), `created_at` |
| Erros | 400 `ERR-VAL-001`; 401 `ERR-AUTH-002`; 403 `ERR-CTX-007` (não é `PLATFORM_ADMIN` ou é token com `act`); 409 `ERR-CTX-005` |
| Auditoria | `TENANT_CREATED` (tipo existente, sem migração) com `tenant_id` nulo, `group_id` = grupo novo e `metadata = {"entity":"economic_group"}` |
| Evento | **Nenhum.** Não existe evento de grupo, e nenhum serviço consome grupo sem tenant. Os consumidores conhecem o `group_id` pelo EV-01 do primeiro tenant do grupo. EV-01 a EV-05 inalterados |

**EP-20 — `POST /api/v1/platform/users`** (dono: M-01, dono de `user_account`; reaproveita o `UserAccountProvisioner`, IF-02.2)

| Item | Regra |
|---|---|
| Corpo | `email` (mesma regra do EP-15: `trim()`, minúsculas, 5 a 320, `MailAddress`); `name` (`trim()`, 2 a 160); `platform_role` (`PLATFORM_ADMIN` ou `SUPPORT_AGENT`; `NONE` → 400). Propriedade desconhecida → 400 |
| Efeito | Cria `user_account` com o `platform_role` pedido, `status = ACTIVE`, **sem vínculo a tenant**, `must_change_password = true` e `temporary_password_expires_at = agora + TEMP_PASSWORD_TTL_HOURS` (72 h por padrão). A senha temporária é gerada pelo serviço como no EP-15 |
| 201 | `user_id`, `email`, `name`, `platform_role`, `must_change_password` (`true`), `temporary_password` (devolvida **uma única vez**, nunca logada), `temporary_password_expires_at`. `Cache-Control: no-store` |
| Primeiro acesso | O login devolve `ERR-AUTH-011` enquanto a troca estiver pendente; a troca é pelo EP-16, que já não depende de tenant |
| Erros | 400 `ERR-VAL-001` (corpo malformado, propriedade desconhecida, `name` ou `platform_role` inválidos); 401 `ERR-AUTH-002`; 403 `ERR-CTX-007`; 409 `ERR-CTX-005` (e-mail já existe; nenhuma conta é promovida); 422 `ERR-VAL-003` (formato de e-mail, como no EP-15 e no catálogo) |
| Auditoria | `USER_CREATED` com `actor_user_id` = chamador, `tenant_id` e `group_id` nulos e `metadata = {"platform_role":"<valor>"}`; sem e-mail, nome nem senha |
| Evento | **Nenhum.** O EV-05 é de cadastro em tenant, e a equipe da plataforma não interessa aos outros serviços |

**EP-21 — `POST /api/v1/platform/users/{user_id}/temporary-password`** (dono: M-01; reaproveita a reemissão do EP-17, IF-02.3)

Complemento técnico do EP-20. O EP-17 exige tenant e grupo (C17), então uma conta da plataforma cuja senha temporária vencesse ficaria sem saída. Esta rota reemite a senha nas mesmas regras do EP-17:
- só para conta **sem vínculo a tenant**, com `platform_role` diferente de `NONE` e troca pendente;
- nova senha devolvida uma vez e válida pelo TTL, com `Cache-Control: no-store`; a anterior deixa de valer.

Erros, como no EP-17:
- 404 `ERR-CTX-008`: conta inexistente, com vínculo a tenant ou com `platform_role = NONE`;
- 403 `ERR-CTX-007`: sem troca pendente ou conta suspensa;
- 400 `ERR-VAL-001`: `user_id` malformado.

Auditoria: `TEMP_PASSWORD_REISSUED`, com `tenant_id` e `group_id` nulos. Evento: nenhum.

**Contas de serviço da carga (D-35, que revê a D-2 da D-34).** Exceção à NEW-06 (RN-NEW06.7), só no ambiente "integracao" da AWS. As 2 contas de serviço são criadas **pelo próprio serviço, na subida**, sem rota nova, migração nem evento, e a aplicação em execução continua só lendo `service_account`.

| Item | Regra (ADR-15 §8) |
|---|---|
| Variáveis | `SERVICE_ACCOUNT_BOOTSTRAP_<n>_CLIENT_ID`, `_TENANT_ID`, `_ROLE_ID` e `_SECRET_HASH`, com `<n>` a partir de 1. Um `<n>` incompleto é inválido. O hash é Argon2id no formato do banco, gerado com `hash-password` a partir de um segredo aleatório longo |
| Ordem | Duas rodadas. Rodada 1: admin e carga pela API, que criam os tenants. Rodada 2: as variáveis das contas, com os ids reais, e um reinício. Depois, remover as variáveis |
| Gravação | Conexão da role de login (`svc_usuarios` na AWS), sem `SET ROLE identity_app`. Uma transação por conta, com trava consultiva própria e `app.allowed_tenants`/`app.write_tenants` = tenant da conta; nunca `app.auth_flow` |
| Conferências | `client_id` existente → nada muda (idempotente). O tenant e o grupo precisam estar `ACTIVE`, e o escopo do papel ativo no tenant |
| Guarda de RLS | Antes de gravar, a rotina confere que a role não é superusuária, não tem `BYPASSRLS` e não é dona de `service_account`. Se for, não grava ("role ignora a RLS") e a subida segue. Isso cobre a VPS e o compose local, onde o usuário do contêiner é superusuário e dono: tem `INSERT` e ignora a RLS |
| Falhas | Sem permissão de `INSERT` (por exemplo depois do `REVOKE`) → só um erro no log, e a subida segue. Um `client_id` que exista noutro tenant (`23505`) tem desfecho próprio e nada muda. Configuração inválida → a mesma regra do primeiro admin (falha fora de `Development`/`Testing`) |
| Auditoria e log | `USER_CREATED` com `metadata = {"origin":"bootstrap","entity":"service_account","client_id":"<valor>"}`; log só com o `client_id` e o desfecho; nunca o hash |
| Depois | Pedido único aos DBAs, que não trava a entrega: `REVOKE INSERT, UPDATE ON usuarios.service_account FROM svc_usuarios` |
| Quem executa | A equipe, depois da confirmação final da pessoa; segredos e senhas só num arquivo local fora do repositório |

**Risco conhecido, aceito pela pessoa (D-35).** A política `p_service_account_isolation` não tem `WITH CHECK` próprio. No caminho da aplicação não há escrita (`SET ROLE identity_app`, só `SELECT`). Na AWS, a role de login `svc_usuarios` tem `SELECT, INSERT, UPDATE` em todas as tabelas do schema, e a rotina acima usa isso de propósito, limitada à subida e ao tenant da conta.

O risco se materializa numa conexão direta com essa credencial (vazamento ou sessão manual), que define as próprias variáveis `app.*`, ou num código futuro que grave sem o interceptor. Ele se fecha com o `REVOKE` pedido depois da carga; um `WITH CHECK` com `app.write_tenants` fica para quando a escrita pela aplicação for liberada.

Detalhes no ADR-15 §7 e §8.

**Documentação e gateway.** As três rotas entram no `openapi.json` (o teste de deriva CA-QW04.2 cobre). `/api/v1/economic-groups` e `/api/v1/platform/` são prefixos novos: precisam de regra no Nginx da VPS e no ALB ou gateway da AWS.

**O que não muda.** Eventos EV-01 a EV-05; esquema e privilégios do banco; nenhum SQL direto em produção. Continuam fora: editar, suspender ou listar grupos; promover conta existente; editar ou remover usuários. Os ids das personas passam a ser gerados pelo serviço.

**Rastreabilidade.** D-32 e D-33 (`Etapa2/spec-v2/90-registo.md` §3); Q-183 e Q-184 (respondidas), Q-185 (respondida); ADR-15 (§2 e §7); tarefas no C-042.

**Tarefas** (`specs/002-bootstrap-admin-api/tasks.md`; estado do quadro):
- [x] T-001 Linha de base e branch
- [x] T-002 Analisador de hash e subcomando `hash-password`
- [x] T-003 Leitura e validação das variáveis do primeiro admin
- [x] T-004 Criação do primeiro admin na subida, com trava e auditoria
- [x] T-005 Configuração inválida e logs sem segredo
- [x] T-006 EP-19 `POST /api/v1/economic-groups`
- [x] T-007 EP-20 `POST /api/v1/platform/users`
- [x] T-008 EP-21 `POST /api/v1/platform/users/{user_id}/temporary-password`
- [x] T-009 OpenAPI e teste de deriva
- [x] T-010 Teste da carga das personas pela API
- [x] T-011 Coleção do Postman da carga
- [x] T-012 Documentação de operação e do gate G2
- [x] T-013 Fecho: suíte inteira, contagem canônica e quadro §9
- [ ] T-014 Operação, rodada 1 (equipe, depois da confirmação final da pessoa)
- [x] T-015 Contas de serviço criadas na subida (`SERVICE_ACCOUNT_BOOTSTRAP_<n>_*`)
- [ ] T-016 Regra de rota no Nginx da VPS e no gateway da AWS (equipe, depois da confirmação final da pessoa)
- [x] T-017 Documentação do procedimento em duas rodadas e das variáveis das contas de serviço
- [ ] T-018 Operação, rodada 2: contas de serviço, remoção das variáveis, ids publicados e pedido do `REVOKE` (equipe, depois da confirmação final da pessoa)

O procedimento completo em duas rodadas e as variáveis das contas de serviço estão no README, seção "Contas de serviço criadas na subida".

---

## 6E. NEW-11 — O Identity grava `public.empresa` e `public.empresa_perfil` por sincronização em segundo plano

> **Estado: REVOGADA (2026-12-07, D-37; ADR-16 substituído pelo ADR-17).** O Identity não escreve no schema de outros serviços. A feature 003 foi parada sem publicação, e o texto abaixo fica como histórico. O substituto está na §6F (NEW-12).
>
> **Encerrada (2026-12-10, D-39).** A BDSD#27 foi fechada: Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`. A NEW-11 fica encerrada sem publicação (T-001 a T-005 feitas só na branch local; T-006 a T-012 canceladas), substituída pelo EV-06 `empresa_atualizada` da NEW-12, que Fornecimentos usa para se manter atualizada.
>
> Estado anterior: decidido (2026-12-07, D-36 e ADR-16). Requisitos: PRD `.aracne/spec/003-empresa-public-sync/prd.md` (C-051). Decisão técnica: `.aracne/spec/003-empresa-public-sync/adr-016.md`. Origem: issue #40 do Identity; BDSD#25.

**O que muda.** Um trabalhador em segundo plano do M-04 compara, a cada `EMPRESA_SYNC_INTERVAL_SECONDS` (padrão 30), o estado de `usuarios.tenant` e `tenant_scope` com `public.empresa` e `public.empresa_perfil` e faz upsert só do que difere, numa transação própria. Nada muda no EP-06, no EP-08, nos eventos nem nas tabelas do Identity.

| Item | Regra (ADR-16) |
|---|---|
| Interruptor | `EMPRESA_SYNC_ENABLED`, desligado por padrão; valor inválido falha a subida. Ligado só na AWS "integracao" |
| Trava | `pg_try_advisory_xact_lock` por ciclo; sem a trava, o ciclo é pulado |
| Role | `identity_app`; leitura de `tenant_scope` com `app.auth_flow` local à transação; sem privilégio novo nos dados do Identity |
| Mapeamento | `id` = id do tenant; `cnpj`; `razao_social` = primeiros 150 caracteres; `ACTIVE`/`SUSPENDED` → `ATIVA`/`SUSPENSA`; `BUYER`/`SUPPLIER`/`CARRIER` → `COMPRADOR`/`FORNECEDOR`/`TRANSPORTADORA` (por `public.perfil.nome`); `TENANT_ADMIN` fora; `ativo` = `is_active` |
| Empresa nova | `email = <tenant_id>@identity.invalid`, `senha_hash = !IDENTITY_MANAGED!`; numa empresa existente, esses dois nunca são alterados |
| Falhas | Erro numa linha → `SAVEPOINT` desfeito, aviso com id do tenant e SQLSTATE (sem CNPJ nem razão social), as demais seguem e a linha volta no próximo ciclo. Destino ausente ou sem permissão → um aviso por ciclo e o serviço segue |
| Métricas e log | `identity.empresa_sync.rows{result}` e `identity.empresa_sync.cycles{outcome}`; um log por ciclo com as quantidades |
| Fora | `DELETE`, cidade, UF e endereço, evento novo, migração no Identity |

**Permissões (DBAs, issue #40):** `USAGE ON SCHEMA public`; `SELECT, INSERT, UPDATE ON public.empresa, public.empresa_perfil`; e `SELECT ON public.perfil` (falta pedir). Todas para a `identity_app`, sem `DELETE` nem `BYPASSRLS`.

**Exceções declaradas.** ADR-10: o Identity escreve fora do schema `usuarios` só nessas duas tabelas. BDSD#15: o pedido de o serviço não acessar o `public` fica revisto só para esses privilégios.

**Rastreabilidade.** D-36 (`Etapa2/spec-v2/90-registo.md` §3); ADR-16; PRD `003-empresa-public-sync`.

---

## 6F. NEW-12 — Evento de estado completo da empresa (EV-06 `empresa_atualizada`, modelo próximo de CDC)

> **Estado: decidido (2026-12-08, D-37 e ADR-17).** Requisitos: PRD `.aracne/spec/004-empresa-evento-cdc/prd.md` (C-058). Decisão técnica: `.aracne/spec/004-empresa-evento-cdc/adr-017.md`. Substitui a NEW-11 (§6E, revogada). Decisão publicada na BDSD#27. As decisões D-1 a D-7 do PRD foram **confirmadas pela pessoa em 2026-12-07**, inclusive a D-4 (o EV-06 só sai quando o status muda), assim como o `tasks.md` da 004.

**O que o texto congelado diz.** `40` §3 lista os eventos EV-01 a EV-05, e `30` fixa os 5 valores de `ck_outbox_message_topic`. Essas frases **não são editadas**; o acréscimo vive aqui.

**Contrato do EV-06** (aditivo; EV-01 a EV-05 inalterados):

| Item | Regra |
|---|---|
| Tópico e chave | `empresa_atualizada`, chave `tenant_id`; tópico compactado (`cleanup.policy=compact`) criado pela infra |
| Versão do contrato | `schema_version = 1` |
| Payload | `event_id`, `tenant_id`, `group_id`, `cnpj`, `legal_name` (completo), `branch_type`, `geo_lat`, `geo_lng`, `status` (`ACTIVE`/`SUSPENDED`), `scopes` (lista completa, com `TENANT_ADMIN` e inativos: `{scope, is_active, isActive}`), `updated_at` (versão do estado = `tenant.updated_at`), `occurred_at`, nas grafias snake_case e camelCase |
| Cabeçalhos | Os de `40` §6, com `context_jws` (como o EV-01), mais o `traceparent` quando houver trace (D-30); nenhum novo |
| Quando sai | EP-06 (criação); EP-08 na suspensão e na **reativação**, só quando o status muda de fato; toda mudança futura de dados ou escopos, que avança `updated_at` |
| Interface | IF-07.7 `EnqueueTenantState` (M-14; não confundir com a IF-07.6, que é o EV-05 da NEW-08); IF-10.x `GetTenantStateAsync` (M-04). O comentário do código ainda diz "IF-07.6 do ADR-17", e o fecho (T-010) ajusta |
| Interruptor | `EMPRESA_EVENT_ENABLED`, desligado por padrão; valor inválido falha a subida |
| Carga inicial | `EMPRESA_EVENT_INITIAL_LOAD=true`: um EV-06 por tenant existente, em lotes de até 100 com trava consultiva por lote. Idempotente pela versão já presente na outbox, comparada como data; erro num tenant não para os demais |
| Banco | Migração aditiva `AddEmpresaAtualizadaTopic` (6 valores em `ck_outbox_message_topic`) e `Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql`, idempotente, para os DBAs, aplicado **antes** da imagem nova |
| Métricas | `identity.outbox.published` e `identity.outbox.failures` com `topic = empresa_atualizada`; um log por carga inicial |

**Para os consumidores.** Upsert por `tenant_id`. Descartar `updated_at` menor que o já guardado e repetições por `event_id`. Empate: `updated_at` igual pode ser ignorado, porque o Identity não repete o evento sem mudança. A versão é a gravada no banco, em microssegundos. A entrega é pelo menos uma vez, sem ordem garantida. Um consumidor novo lê o tópico desde o início. O mapeamento sugerido para o modelo do professor está no ADR-17 §2.

**Ordem de operação** (equipe, depois da confirmação final da pessoa, só na AWS "integracao"): DDL dos DBAs → imagem nova → tópico compactado → `EMPRESA_EVENT_ENABLED=true` → carga inicial.

**Nenhuma escrita fora do schema `usuarios`.** O `REVOKE` do `GRANT` da migration 015 da BDSD foi pedido na BDSD#27.

**Rastreabilidade.** D-37 (`Etapa2/spec-v2/90-registo.md` §3); ADR-17; PRD `004-empresa-evento-cdc`.

---

## 6G. NEW-13 — Recuperação de senha esquecida por e-mail (Resend)

> **Estado: construída na branch `feat/ma/esqueci-senha-email` (2026-12-08); operação (T-014) pendente da confirmação explícita da pessoa.** Desenho: D-38 e ADR-18 v1.1. Confirmadas pela pessoa em 2026-12-08: D-1 (código, não link), D-2 (remetente `nao-responda@matheus-alves.dev`, por configuração), D-3, D-5, D-6, D-8, D-9, Q-2 (aviso de senha alterada ativo) e **D-4 (textos dos e-mails aprovados sem mudanças; `Docs/Textos-Email-Esqueci-Senha.md`)**. O teto global de 200/h é decisão técnica, configurável. Risco sem verificação em duas etapas **aceito pela pessoa em 2026-12-08**; a verificação em duas etapas fica para depois. Requisitos: PRD `.aracne/spec/005-esqueci-senha-email/prd.md` (C-064). Decisão técnica: `.aracne/spec/005-esqueci-senha-email/adr-018.md`. Operação: `Docs/Esqueci-Senha-Operacao.md`.

**O que o texto congelado diz.** O `10` §2.2 deixa "alterar palavra-passe" fora, e a RN-NEW08.8 deixa fora a recuperação de senha esquecida e o envio de e-mail. A exclusão fica revogada **só para esses dois itens** (adenda na RN-NEW08.8); a troca autenticada continua fora.

| Item | Regra (ADR-18) |
|---|---|
| EP-24 `POST /api/v1/auth/password-reset/request` | Anônima; `{email}`. `400 ERR-VAL-001` (corpo), `422 ERR-VAL-003` (formato); qualquer outro caso → `202` com o mesmo corpo fixo, sem revelar a conta. Busca da conta, código e envio só em segundo plano (fila em memória de 100 itens) |
| EP-25 `POST /api/v1/auth/password-reset/confirm` | Anônima; `{email, code, new_password}`. `204` no sucesso; `422 ERR-VAL-003` (formato ou política antes de consultar; senha igual sem consumir o código); `401 ERR-AUTH-001` genérico para código errado, vencido, usado, esgotado, conta inexistente ou inelegível, desligado ou limite, com tempo igualado por verificação fictícia |
| Código | 8 caracteres Crockford base32 (40 bits), exibido `XXXX-XXXX`; hash **Argon2id** no Redis por `user_id`, com TTL de 30 min; 5 tentativas por código; uso único por apagar-se-igual atômico; novo pedido substitui o anterior; troca de senha por qualquer caminho invalida, pela impressão do hash atual |
| Limites (Redis, falha fechada) | 3/h por e-mail (hash), 10/h por IP, 20/15 min por IP no EP-25, 5 tentativas por código, 200/h global (técnico, configurável); sem `Retry-After` |
| Elegibilidade | `ACTIVE` sem troca pendente e `LOCKED` (desbloqueia); `SUSPENDED` e troca pendente não recebem |
| Redefinição | Transação: novo hash, contadores zerados, `LOCKED`→`ACTIVE`, sessões revogadas, auditoria e denylist do usuário antes do commit; depois, e-mail de aviso "sua senha foi alterada" em segundo plano (Q-2), com a falha isolada do `204` |
| Resend | Cliente nomeado da `IHttpClientFactory` (base `https://api.resend.com`), timeout de 5 s, sem retentativa, `Idempotency-Key` por envio; falha só em log (e-mail mascarado) e métrica; e-mails em pt-BR sem o nome, sem link, HTML e texto |
| Configuração | `PASSWORD_RESET_ENABLED` (desligada por padrão; desligada, nada muda), `RESEND_API_KEY`, `PASSWORD_RESET_EMAIL_FROM` (remetente por configuração), TTL, máximo de tentativas e limites |
| Segredos | VPS: `.env` do servidor. AWS: Secrets Manager mais `aws-sync-env.sh` (pedido à infra), nunca o bloco temporário |
| Auditoria | **Sem migração**, com tipos existentes: conclusão = `PASSWORD_CHANGED` com `origin = reset`; código rejeitado com conta conhecida = `LOGIN_FAILED` com `origin = reset` (sem mexer no bloqueio de login); pedido sem linha de auditoria, só log estruturado com `user_id` e métrica; sem dado pessoal |
| Métricas | `identity.password_reset.requests{result}`, `.emails{kind,result}`, `.confirms{result}`, só etiquetas fixas |
| Fora | Evento novo, código de erro novo, troca autenticada, MFA, página de front-end |

**Tarefas** (`specs/005-esqueci-senha-email/tasks.md`; a T-003 original, da migração, foi retirada):

- [x] T-001 Branch do tronco, worktrees e linha de base (663)
- [x] T-002 Configuração, interruptor e contratos
- [x] T-004 Código `XXXX-XXXX`, hash e armazenamento no Redis
- [x] T-005 Limites de tentativas (Redis, falha fechada)
- [x] T-006 EP-24: pedido do código
- [x] T-007 EP-25: redefinição
- [x] T-008 Cliente do Resend com dublê nos testes
- [x] T-009 Modelos dos e-mails e textos aprovados (D-4)
- [x] T-010 Aviso de "senha alterada"
- [x] T-011 Métricas
- [x] T-012 OpenAPI e documentação de operação
- [x] T-013 Fecho: suíte inteira (771), contagem canônica, quadro §9 e registro
- [ ] T-014 Operação: chave do Resend, publicar, ligar e testar (só com confirmação explícita da pessoa)

**Rastreabilidade.** D-38 (`Etapa2/spec-v2/90-registo.md` §3); ADR-18; PRD `005-esqueci-senha-email`.

---

## 6H. Gestão de usuários (spec 006)

Entrega em três fases (alta, média e baixa) sobre o mesmo esquema, com a documentação completa das rotas em `src/IdentityService/Modules/M15Docs/openapi.json` (Swagger UI em `/swagger`). **Papéis personalizados (REQ-013, EP-48 a EP-50) estão adiados e não fazem parte desta entrega**; o catálogo de papéis (`GET /api/v1/roles`) segue só com os papéis globais.

| Rota | Quem pode | Resumo |
|---|---|---|
| `DELETE /api/v1/tenants/{tenant_id}/members/{member_id}` | `PLATFORM_ADMIN` ou `membro:remover` no tenant | Remove o vínculo; derruba as sessões do usuário no tenant. Último dono/administrador → `409 ERR-CTX-009`. |
| `PUT .../members/{member_id}/roles` | `PLATFORM_ADMIN` ou `membro:editar` | Substitui os papéis; sem escalar além dos papéis do chamador. |
| `DELETE /api/v1/users/{user_id}` e `POST .../restore` | `PLATFORM_ADMIN` | Exclusão lógica e restauração, que devolve o **status anterior à exclusão** (ADR-26); conta anonimizada → `409 ERR-CTX-009`. |
| `PATCH .../members/{member_id}` e `.../status` | `membro:editar` / `usuario:suspender` | Edita `is_owner`/`can_view_group`; suspende ou reativa o vínculo no tenant. |
| `PATCH /api/v1/users/{user_id}` | titular ou `PLATFORM_ADMIN` | Edita o nome. |
| `POST .../email-change` e `.../email-change/confirm` | titular (pedido: ou `PLATFORM_ADMIN`) | Troca de e-mail por código enviado ao novo endereço (3 pedidos/hora → `429 ERR-REQ-005`; envio desligado → `503`). **Depois da confirmação todas as sessões caem e o titular entra de novo com o e-mail novo.** |
| `POST .../unlock` | `PLATFORM_ADMIN` ou `usuario:suspender` no alcance | Destrava conta `LOCKED`. |
| `GET .../sessions`, `DELETE .../sessions`, `DELETE .../sessions/{session_id}` | titular, `PLATFORM_ADMIN`, `TENANT_ADMIN` com `membro:editar` no alcance | Lista e revoga sessões; o `TENANT_ADMIN` não vê o IP; sessão alheia → `404`. |
| `GET .../audit-events` | `PLATFORM_ADMIN` ou `TENANT_ADMIN` com `auditoria:ler` | Histórico do usuário com chaves permitidas por tipo; IP só para `PLATFORM_ADMIN`. |
| `POST /api/v1/tenants/{tenant_id}/users` com `credential_mode: INVITE`, `POST .../users/{user_id}/invite`, `POST /api/v1/auth/invite/accept` | admin do tenant / anônima | Convite por e-mail com código; reenvio troca código e prazo; aceite define a senha (`401` genérico para qualquer recusa). |
| `GET .../data-export`, `POST .../anonymization-request`, `POST .../anonymize` | titular / `PLATFORM_ADMIN` | Exportação dos dados, pedido do titular e anonimização manual feita pelo administrador da plataforma (sem prazo automático; o e-mail de conta excluída fica reservado até a anonimização). |

Efeitos a conhecer:

- **Suspensão por grupo** (`PATCH /api/v1/users/{user_id}/status`, `scope: GROUP`): passa a derrubar também o access token do usuário (denylist), além do refresh nos tenants do grupo. O contrato da rota não mudou.
- **Token validado offline**: serviços que só conferem a assinatura enxergam a revogação com atraso de até **15 minutos** (a vida do access token); o Identity e o `introspect` recusam na hora.
- **Erros**: `ERR-CTX-009` (409) protege o último administrador, dono ou `PLATFORM_ADMIN` ativo, a auto-exclusão e a restauração de conta anonimizada; `ERR-REQ-005` (429) limita pedidos; `ERR-SYS-002` (503) indica Redis, fila ou envio de e-mail indisponíveis, com a operação desfeita.
- **Auditoria**: a lista de tipos passa a **36** (acrescenta, entre outros, `SESSIONS_LISTED`, `SESSION_REVOKED`, `INVITE_SENT`, `INVITE_ACCEPTED`, `USER_ANONYMIZED`, `DATA_EXPORTED`). A anonimização troca o IP das linhas da pessoa por `0.0.0.0` e remove as chaves pessoais, sem apagar linha (ADR-25; a pergunta Q-1, se o IP pode ficar, segue aberta).
- Escritas aceitas só sem `act` (suporte); leituras aceitam `act`.

## 7. Impacto consolidado nos contratos

| ID | Método e path | Módulo | UT |
|---|---|---|---|
| EP-01 (estendido) | `POST /api/v1/auth/login` (+ `auto_context`, `target_tenant_id`, `target_scope`) | M-01 | QW-01 |
| EP-11 | `GET /api/v1/auth/me` | M-01 | QW-02 |
| EP-12 | `POST /api/v1/auth/token` | M-16 | NEW-06 |
| EP-13 | `GET /openapi.json` | M-15 | QW-04 |
| EP-14 | `GET /swagger` | M-15 | QW-04 |
| ENT-11 | `service_account` | M-16 | NEW-06 |
| EP-15 | `POST /api/v1/tenants/{tenant_id}/users` | M-05 (conta criada pelo M-01 via IF-02.2) | NEW-08 |
| EP-16 | `POST /api/v1/auth/change-password` (anônimo) | M-01 | NEW-08 |
| EP-17 | `POST /api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password` | M-05 (reemissão pelo M-01 via IF-02.3; ADR-12) | NEW-08 |
| EV-05 | evento `usuario_cadastrado` | M-14 | NEW-08 |
| EP-18 (proposto) | `GET /metrics` (anônimo, interno, atrás de `METRICS_ENABLED`; fora do OpenAPI) | M-00 | NEW-09 |
| `traceparent` (proposto) | header Kafka em EV-01 a EV-05 (extensão de `40` §6; D-30) | M-14 | NEW-09 |
| EP-19 | `POST /api/v1/economic-groups` (só `PLATFORM_ADMIN`; sem evento; D-33) | M-04 | NEW-10 |
| EP-20 | `POST /api/v1/platform/users` (só `PLATFORM_ADMIN`; senha temporária; sem evento; D-33) | M-01 | NEW-10 |
| EP-21 | `POST /api/v1/platform/users/{user_id}/temporary-password` (reemissão para contas da plataforma; D-33) | M-01 | NEW-10 |
| EV-06 | evento `empresa_atualizada` (estado completo da empresa, tópico compactado; D-37) | M-14 (publicado por M-04 e M-12) | NEW-12 |
| EP-24 | `POST /api/v1/auth/password-reset/request` (anônima; D-38) | M-01 | NEW-13 |
| EP-25 | `POST /api/v1/auth/password-reset/confirm` (anônima; D-38) | M-01 | NEW-13 |

O EP-15 e o EP-17 estão sob `/api/v1/tenants/` e o EP-16 sob `/api/v1/auth/`, ambos já encaminhados pelo Nginx. Pendência externa: a regra do ALB da AWS para `/api/v1/tenants/*` não está no repositório e deve ser confirmada.

O `/metrics` (EP-18) não deve ser exposto pelo gateway nem pelo ALB: só a rede interna do raspador o alcança (pendência externa, 6B.4).

Para o gateway dos consumidores: `/api/v1/auth/me` e `/api/v1/auth/token` ficam sob o prefixo `/api/v1/auth/`, já encaminhado; `/openapi.json` e `/swagger` precisam de regra própria apenas se forem expostos pelo gateway.

Códigos de erro: reutiliza-se o catálogo existente (a NEW-08 usa `ERR-VAL-001`, `ERR-VAL-003`, `ERR-AUTH-001`, `ERR-AUTH-002`, `ERR-CTX-005`, `ERR-CTX-006`, `ERR-CTX-007`, `ERR-CTX-008`), com uma única exceção aprovada pelo PO: `ERR-AUTH-011`. Dados: ENT-04 `user_account` ganha `must_change_password` e `temporary_password_expires_at`, a permissão `usuario:criar` entra no catálogo (18 permissões), `auth_audit_log.event_type` aceita `USER_CREATED`, `PASSWORD_CHANGED` e `TEMP_PASSWORD_REISSUED` e o tópico `usuario_cadastrado` entra na Outbox, tudo na migração única `AddUserProvisioning`.

---

## 8. Gates por UT (definição de pronto)

| Gate | Verificação | Comando ou evidência |
|---|---|---|
| **G1 · Não-regressão** | Compila sem avisos e toda a suíte passa (unitários + aceitação), incluindo os testes novos da UT | `dotnet build --warnaserror` e `dotnet test` |
| **G2 · Documentação sincronizada** | `Alinhamento-Ecossistema-B2B.md`, `Guia-Consumo-Testes-B2B.md`, `postman-collection-b2b.json`, `pages/js/catalog.js` e, a partir da QW-04, `openapi.json` refletem a UT | Diff do PR + CA-QW04.2 |
| **G3 · Privacidade** | Commits, PR e documentos públicos sem nomes de organizações privadas nem detalhes de infraestrutura privada | Revisão do diff |

A contagem canónica de testes é atualizada no Guia a cada UT (linha de base: 419).

## 9. Quadro de acompanhamento

| UT | Branch | Estado | PR | Testes novos |
|---|---|---|---|---|
| Documentação (este ficheiro) | `docs/ma/onboarding-e-matriz-melhorias` | Concluída | #16 | — |
| QW-02 | `feat/ma/auth-me` | Concluída | #17 | 5 (`AuthMeTests`) → total 424 |
| QW-03 | `feat/ma/sdks-verificacao` | Concluída | #18 | Nenhum no repositório (ficheiros fora da solução) |
| QW-04 | `feat/ma/openapi-swagger` | Concluída | #19 | 4 (`M15DocsTests`) → total 428 |
| QW-01 | `feat/ma/login-auto-contexto` | Concluída | #20 | 13 (`AuthLoginAutoContextTests`) → total 441 |
| NEW-06 | `feat/ma/client-credentials` | Concluída | #21 | 17 (`M16ContasServicoTests`) → total 458 |
| NEW-07 | `feat/ma/opentelemetry` | Concluída | #22 | 4 (`TelemetryTests`) → total 462 |
| NEW-08 | `feat/ma/cadastro-usuario` | Concluída na branch; PR aberto (pendente de merge) | #29 | 43 (`M05CadastroUsuarioTests` 29, `M01TrocaSenhaTests` 14; cobrem CA-NEW08.1 a .21) → total 520 (309 + 211); o TDD previa cerca de 36 |
| NEW-09 | `feat/ma/observabilidade-infra` | Requisitos propostos (D-30 registrada); desenho pendente | — | 17 previstos (CA-NEW09.1 a .17) |
| NEW-10 | `feat/ma/bootstrap-admin` | Construída na branch (T-001 a T-013, T-015, T-017 e o workflow manual da C-048); sem PR aberto; operação na AWS (T-014, T-016, T-018) pendente da confirmação final da pessoa | — | 59 novos (`M01PlatformAdminBootstrapTests`, `M04GrupoEconomicoTests`, `M01ContasPlataformaTests`, `M16ContasServicoBootstrapTests`, `CargaContasTesteTests`, `M15DocsTests` e outros) → total 663 (452 + 211); a linha de base da T-001 era 604 (393 + 211) |
| NEW-11 | `feat/ma/empresa-public-sync` (só local, mantida como histórico) | **Encerrada sem publicação** (D-37; D-39 após o fecho da BDSD#27): T-001 a T-005 feitas só na branch, T-006 a T-012 canceladas; substituída pelo EV-06 da NEW-12 | — | — |
| NEW-12 | `feat/ma/empresa-evento-cdc` (trilhas `-a` e `-b` mescladas) | Concluída na branch (T-001 a T-010; EV-06 `empresa_atualizada`, migração `AddEmpresaAtualizadaTopic`, carga inicial, D-37/ADR-17); PR aberto (#55, merge só depois do DDL da BDSD#30); operação na AWS (T-011) autorizada pela pessoa em 2026-12-09, em andamento | #55 | 44 (`M04EmpresaEstadoTests` 25, `EmpresaEstadoCargaTests` 12, `M11EmpresaEstadoTopicoTests` 5, `EmpresaEstadoMetricasTests` 2) → total 707 (496 + 211); a linha de base da T-001 era 663 (452 + 211) |
| NEW-13 | `feat/ma/esqueci-senha-email` (trilhas `-a` e `-b`, mais `feat/ma/esqueci-senha-docs` e `feat/ma/esqueci-senha-metricas`, todas juntas no tronco) | Construída na branch (T-001 a T-013; sem migração); sem PR aberto; operação (T-014) pendente da confirmação explícita da pessoa | — | 108 novos (`PasswordResetPedidoTests` 23, `PasswordResetResendTests` 23, `PasswordResetConfirmaTests` 21, `PasswordResetLimitesTests` 10, `PasswordResetCodigoTests` 7 + 1 unitário, `PasswordResetAvisoTests` 5, `PasswordResetMetricasTests` 5, `PasswordResetModelosTests` 4, `PasswordResetSettingsTests` 4, `PasswordResetConfigTests` 3, `PasswordResetResendRegistroTests` 2) → total 771 (560 + 211); a linha de base da T-001 era 663 (452 + 211) |
| Gestão de usuários (spec 006) | `feat/ma/gestao-usuarios` (trilhas `-a`, `-b` e `-c` mescladas no tronco) | **Publicada** (fases 0 a 3; fase 4 de papéis personalizados adiada, C-134, trabalho futuro): na `main` pelo PR #70 e implantada na VPS; AWS desligada, então o Pedido 1 aos DBAs e o tópico à kit-infra (`Docs/GestaoUsuarios-Pacote-Pedidos.md`) não bloqueiam nada; registro D-40 e §6H | #70 | total 1222 (1011 + 211) na rodada do C-153; a linha de base da T-001 era 815 (604 + 211) |

**Estado em 2026-12-16 (cartões C-142 e C-154).** As linhas acima guardam a situação de quando foram escritas. Hoje todas as UTs desta tabela, incluindo a gestão de usuários (PR #70), menos a NEW-11 (encerrada), estão na `main` e publicadas: NEW-08 pelo PR #29, NEW-09 pelo #35, NEW-10 pelos #42 a #45, NEW-12 pelos #55, #64 e #65 (operação na AWS feita) e NEW-13 pelos #58, #62, #63, #67 e #68. A suíte da `main` tem 1.222 testes (211 de aceite e 1.011 de unidade e integração), sem falhas nem testes pulados, na rodada do C-153; eram 815 antes da gestão de usuários. A AWS foi desligada em 2026-12-16. O estado consolidado, com riscos e próximos passos, está em [`Relatorio-Tecnico-Versao-Estavel.md`](Relatorio-Tecnico-Versao-Estavel.md).
