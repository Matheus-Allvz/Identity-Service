# Guia de Consumo e Testes Ponta a Ponta - Identity Service B2B

## 1. Visão Geral da Arquitetura & Infraestrutura

O **Identity-Service B2B** é um serviço de identidade, autenticação e autorização projetado para plataformas comerciais corporativas multi-tenant com grupos econômicos, suporte a múltiplos escopos operacionais (`BUYER`, `SUPPLIER`, `CARRIER`, `TENANT_ADMIN`) e isolamento estrito de dados através de Row Level Security (RLS) e Redis denylist.

### Dados do Ambiente de Produção (VPS Privada):
- **URL Base Pública:** `https://identity.matheus-alves.dev`
- **Chaves Públicas (JWKS):** `https://identity.matheus-alves.dev/.well-known/jwks.json`
- **Algoritmo de Assinatura:** `RS256` (RSA 2048-bit, Key ID: `key-2026-01`)
- **Hash de Senha:** `Argon2id` ($m=19456, t=2, p=1$)
- **Reverse Proxy / TLS:** Caddy Web Server com certificados automatizados Let's Encrypt / ZeroSSL
- **Backing Services:** PostgreSQL 17, Redis 7.4, Apache Kafka 3.9 (KRaft mode)

---

## 2. Dados de Demonstração (Seed Provisionado)

### 2.1 Grupo Econômico
- **Nome:** `AgroBrasil Participações S.A.`
- **ID:** `01900000-0000-7000-8000-000000000001`

### 2.2 Tenants (Empresas / Unidades Operacionais)
| Tipo | Razão Social | CNPJ | ID | Escopos Habilitados |
|:---|:---|:---|:---|:---|
| **Matriz** | AgroBrasil Matriz e Exportadora S.A. | `11222333000181` | `01900000-0000-7000-8000-000000000010` | `BUYER`, `SUPPLIER`, `TENANT_ADMIN` |
| **Filial** | Cooperativa AgroBrasil Sul | `44555666000192` | `01900000-0000-7000-8000-000000000020` | `BUYER` |
| **Transportadora** | AgroLog Transportes e Cargas Ltda | `77888999000103` | `01900000-0000-7000-8000-000000000030` | `CARRIER` |

### 2.3 Usuários de Demonstração
> **Senha Padrão para Todos os Usuários:** `<senha-recebida-do-admin>`

| E-mail | Nome | Perfil / Papel | Vínculos de Tenant |
|:---|:---|:---|:---|
| `admin@agrobrasil.com.br` | Administrador AgroBrasil | `GROUP_MANAGER` | Matriz (Proprietário / Gestor do Grupo) |
| `fornecedor@agrobrasil.com.br` | Vendedor AgroBrasil Matriz | `SUPPLIER_SALES` | Matriz |
| `comprador@agrobrasil.com.br` | Comprador AgroBrasil Grupo | `BUYER_OPERATOR` | Matriz e Filial (Multi-Tenant) |
| `transportador@agrobrasil.com.br` | Despachante AgroLog | `CARRIER_DISPATCHER` | Transportadora AgroLog |

---

## 3. Fluxo de Vida Completo da Autenticação

```mermaid
sequenceDiagram
    autonumber
    actor Client as Cliente / Frontend
    participant API as Identity Service API
    participant DB as PostgreSQL 17
    participant Redis as Redis 7.4

    Client->>API: GET /.well-known/jwks.json
    API-->>Client: 200 OK (Chaves Públicas RSA)

    Client->>API: POST /api/v1/auth/login (email + password)
    API->>DB: Valida hash Argon2id & consulta tenants
    API->>DB: Registra Sessão & Refresh Token
    API-->>Client: 200 OK (tempToken, refreshToken, available_contexts)

    Client->>API: POST /api/v1/auth/switch-context (Bearer tempToken + target_tenant_id)
    API->>DB: Valida vínculos, roles e RLS
    API-->>Client: 200 OK (bearerToken contextualizado com active_scope)

    Client->>API: POST /api/v1/auth/refresh (refresh_token)
    API->>DB: Rotaciona token na família de sessões
    API-->>Client: 200 OK (novo access_token + novo refresh_token)

    Client->>API: POST /api/v1/auth/logout (Bearer bearerToken)
    API->>Redis: Adiciona JTI à Denylist
    API->>DB: Revoga família de refresh tokens
    API-->>Client: 204 No Content
```

---

## 4. Como Executar os Testes via `curl`

### Passo 1: Consulta do JWKS (Chaves Públicas)
```bash
curl -s https://identity.matheus-alves.dev/.well-known/jwks.json | jq .
```

### Passo 2: Login com Administrador
```bash
curl -s -X POST https://identity.matheus-alves.dev/api/v1/auth/login \
  -H "Content-Type: application/json" \
  -d '{
    "email": "admin@agrobrasil.com.br",
    "password": "<senha-recebida-do-admin>"
  }' | jq .
```
> O retorno contém `access_token` (token temporário), `refresh_token` e a lista `available_contexts` com os tenants vinculados.

### Passo 2-B (opcional): Login já Contextualizado numa Chamada
Para scripts e testes automatizados, o login aceita o alvo do contexto e dispensa o Passo 3:
```bash
curl -s -X POST https://identity.matheus-alves.dev/api/v1/auth/login \
  -H "Content-Type: application/json" \
  -d '{
    "email": "admin@agrobrasil.com.br",
    "password": "<senha-recebida-do-admin>",
    "target_tenant_id": "01900000-0000-7000-8000-000000000010",
    "target_scope": "TENANT_ADMIN"
  }' | jq .
```
> O `access_token` já vem com `tenant_id`, `active_scope`, `roles` e `permissions`, e a resposta inclui o objeto `context`. Quem tem um único vínculo com um único escopo (ex.: `transportador@agrobrasil.com.br`) pode enviar apenas `"auto_context": true`. Sem estes campos, o login continua a devolver o token temporário.
### Passo 3: Troca de Contexto para a Matriz (SINGLE - TENANT_ADMIN)
Substitua `<TEMP_TOKEN>` pelo valor recebido no passo anterior:
```bash
curl -s -X POST https://identity.matheus-alves.dev/api/v1/auth/switch-context \
  -H "Authorization: Bearer <TEMP_TOKEN>" \
  -H "Content-Type: application/json" \
  -d '{
    "view_mode": "SINGLE",
    "target_scope": "TENANT_ADMIN",
    "target_tenant_id": "01900000-0000-7000-8000-000000000010"
  }' | jq .
```
> O retorno contém o `access_token` final com claims de `tenant_id`, `active_scope`, `roles` e `permissions`.

### Passo 3-B: Conferir o Contexto Ativo (`/auth/me`)
Substitua `<BEARER_TOKEN>` pelo token recebido no passo anterior:
```bash
curl -s https://identity.matheus-alves.dev/api/v1/auth/me \
  -H "Authorization: Bearer <BEARER_TOKEN>" | jq .
```
> Devolve `sub`, `view_mode`, `tenant_id`, `active_scope`, `roles`, `permissions` e `act`, exatamente como estão no token. Dispensa decodificar o JWT no cliente. Sem token responde `401 ERR-AUTH-002`.
### Passo 4: Renovação de Token (Refresh Token Rotation)
Substitua `<REFRESH_TOKEN>` pelo refresh token ativo:
```bash
curl -s -X POST https://identity.matheus-alves.dev/api/v1/auth/refresh \
  -H "Content-Type: application/json" \
  -d '{
    "refresh_token": "<REFRESH_TOKEN>"
  }' | jq .
```

### Passo 5: Logout Seguro
Substitua `<BEARER_TOKEN>` pelo token contextualizado:
```bash
curl -s -i -X POST https://identity.matheus-alves.dev/api/v1/auth/logout \
  -H "Authorization: Bearer <BEARER_TOKEN>"
```
> Responde com `HTTP/2 204 No Content`.

### Passo 6: Diagnóstico de Token via Introspecção (Apenas Desenvolvimento)
```bash
curl -s -X POST https://identity.matheus-alves.dev/api/v1/auth/introspect \
  -H "Content-Type: application/json" \
  -d '{
    "token": "<BEARER_TOKEN>"
  }' | jq .
```
> ⚠️ **Nota:** A introspecção é uma ferramenta de diagnóstico para desenvolvimento local. Em microsserviços de produção, a validação de tokens **DEVE** ser feita localmente via chave pública JWKS (RS256) com cache em memória.

---

### Passo 7: Token de Serviço (Máquina a Máquina)
Para chamadas entre serviços ou rotinas sem utilizador, use Client Credentials:
```bash
curl -s -X POST https://identity.matheus-alves.dev/api/v1/auth/token \
  -d grant_type=client_credentials \
  -d client_id=order-service \
  -d client_secret='<senha-recebida-do-admin>' | jq .
```
> Devolve `access_token` (900 s), sem refresh token. O JWT traz `token_use: "service"` e `client_id`, além de `tenant_id`, `active_scope`, `roles` e `permissions` do papel da conta. Contas de demonstração: `order-service` (comprador da Matriz) e `catalog-service` (fornecedor da Matriz).

### Passo 8: Cadastrar um Usuário, Trocar a Senha Temporária e Reemitir (NEW-08)
Use a URL do ambiente (a mesma dos passos anteriores) em `IDENTITY_URL` e o token do **Passo 3** (admin da Matriz, `TENANT_ADMIN` com `usuario:criar`) em `ADMIN_TOKEN`.

**8.1 Cadastrar (EP-15):**
```bash
curl -s -X POST "$IDENTITY_URL/api/v1/tenants/01900000-0000-7000-8000-000000000010/users" \
  -H "Authorization: Bearer $ADMIN_TOKEN" -H "Content-Type: application/json" \
  -d '{
    "email": "novo.usuario@agrobrasil.com.br",
    "name": "Novo Usuário AgroBrasil",
    "credential_mode": "TEMPORARY_PASSWORD",
    "role_ids": ["01900000-0000-7000-8000-000000000001"],
    "is_owner": false,
    "can_view_group": false
  }' | jq .
```
> `201` com `temporary_password` (**só aparece nesta resposta**; guarde-a e entregue à pessoa por um canal seguro), `temporary_password_expires_at` (72 h) e `must_change_password: true`. O e-mail só pode ser cadastrado uma vez (`409 ERR-CTX-005` na repetição). Nada de `password`, `status` ou `platform_role` no corpo (`400 ERR-VAL-001`).

**8.2 Login com a senha temporária: `403 ERR-AUTH-011`:**
```bash
curl -s -X POST "$IDENTITY_URL/api/v1/auth/login" -H "Content-Type: application/json" \
  -d '{"email":"novo.usuario@agrobrasil.com.br","password":"<senha-temporaria>"}' | jq .
```
> Esperado: `403` com `code: "ERR-AUTH-011"` e **nenhum token**. Com a senha temporária vencida (72 h) o login devolve `401 ERR-AUTH-001`.

**8.3 Trocar a senha (EP-16, sem token):**
```bash
curl -s -o /dev/null -w "%{http_code}\n" -X POST "$IDENTITY_URL/api/v1/auth/change-password" \
  -H "Content-Type: application/json" \
  -d '{"email":"novo.usuario@agrobrasil.com.br","current_password":"<senha-temporaria>","new_password":"<nova-senha-forte>"}'
```
> `204` sem corpo. A nova senha precisa ter 12 a 128 caracteres com maiúscula, minúscula, dígito e especial, e ser diferente da atual (`422 ERR-VAL-003`). Senha atual errada → `401 ERR-AUTH-001` e conta no bloqueio de 5 tentativas.

**8.4 Login com a senha nova:** o mesmo `POST /api/v1/auth/login` do Passo 2 agora devolve `200` com os tokens.

**8.5 Reemitir a senha temporária (EP-17)**, para quem **ainda não trocou** a senha (esqueceu a temporária ou ela venceu):
```bash
curl -s -X POST "$IDENTITY_URL/api/v1/tenants/01900000-0000-7000-8000-000000000010/users/<user_id>/temporary-password" \
  -H "Authorization: Bearer $ADMIN_TOKEN" -H "Content-Type: application/json" -d '{}' | jq .
```
> `200` com nova `temporary_password` (72 h a partir de agora; a anterior deixa de valer). Os três casos de `403 ERR-CTX-007`:
> 1. **Sem permissão:** token sem `usuario:criar`, de outro tenant, escopo `BUYER` ou token de impersonation;
> 2. **Alvo fora do escopo:** a pessoa não tem vínculo ativo nesse tenant, ou tem vínculo em tenant de **outro grupo** (só o `PLATFORM_ADMIN` reemite nesse caso);
> 3. **Estado da conta:** já trocou a senha (nada a reemitir) ou está suspensa.
>
> O `PLATFORM_ADMIN` recebe `404 ERR-CTX-008` quando o tenant ou o vínculo não existem. Conta bloqueada por tentativas que cumpre as regras volta a `ACTIVE`.

> Cada cadastro publica o evento `usuario_cadastrado` no Kafka (sem e-mail, nome nem senha). Detalhes em `Alinhamento-Ecossistema-B2B.md` §3.15.

### Passo 9: Montar um Ambiente do Zero pela API (NEW-10: grupo, tenants, usuários e troca de senha)
Para criar um ambiente novo sem SQL, entre com o **primeiro admin** (conta `PLATFORM_ADMIN` criada na subida a partir das variáveis do `README.md`, seção "Primeiro admin da plataforma"). Use `IDENTITY_URL` e, em `PLATFORM_TOKEN`, o `access_token` do login desse admin (Passo 2, com o e-mail e a senha do admin). Os valores abaixo entre `<...>` são seus; **nada disto vai para arquivo versionado**.

**9.1 Grupo econômico (EP-19):**
```bash
curl -s -X POST "$IDENTITY_URL/api/v1/economic-groups" \
  -H "Authorization: Bearer $PLATFORM_TOKEN" -H "Content-Type: application/json" \
  -d '{"name":"<nome-do-grupo>"}' | jq .
```
> `201` com `group_id`. Nome repetido: `409 ERR-CTX-005`. Só `PLATFORM_ADMIN` (outro perfil: `403 ERR-CTX-007`).

**9.2 Tenants (EP-06):** um por empresa, com `group_id` do 9.1, `cnpj` com dígito verificador válido e ainda não usado, `branch_type` (`HQ` ou `BRANCH`) e `scopes` (ex.: `["BUYER","SUPPLIER","TENANT_ADMIN"]`):
```bash
curl -s -X POST "$IDENTITY_URL/api/v1/tenants" \
  -H "Authorization: Bearer $PLATFORM_TOKEN" -H "Content-Type: application/json" \
  -d '{"group_id":"<group_id>","cnpj":"<cnpj>","legal_name":"<razao-social>","branch_type":"HQ","geo_lat":-15.79,"geo_lng":-47.88,"scopes":["BUYER","SUPPLIER","TENANT_ADMIN"]}' | jq .
```
> `201` com o `id` do tenant e o evento `empresa_cadastrada` com `context_jws` válido.

**9.3 Usuários e vínculos (EP-15 e EP-07):** como no Passo 8.1, com o `role_ids` do papel desejado (os ids dos papéis vêm do catálogo de papéis do ambiente). Quem precisa de dois tenants (o comprador na matriz e na filial) é cadastrado no primeiro e vinculado ao segundo por `POST /api/v1/tenants/{tenant_id}/members` (EP-07; o EP-15 recusa e-mail repetido com `409`).

**9.4 Troca de senha (EP-16):** como no Passo 8.3, para cada usuário, com a `temporary_password` devolvida no cadastro.

**9.5 Conta da plataforma (EP-20) e reemissão (EP-21), opcionais:**
```bash
curl -s -X POST "$IDENTITY_URL/api/v1/platform/users" \
  -H "Authorization: Bearer $PLATFORM_TOKEN" -H "Content-Type: application/json" \
  -d '{"email":"<email>","name":"<nome>","platform_role":"SUPPORT_AGENT"}' | jq .

curl -s -X POST "$IDENTITY_URL/api/v1/platform/users/<user_id>/temporary-password" \
  -H "Authorization: Bearer $PLATFORM_TOKEN" -H "Content-Type: application/json" -d '{}' | jq .
```
> `201` e `200` com `temporary_password` (só nesta resposta). `platform_role`: `PLATFORM_ADMIN` ou `SUPPORT_AGENT`. A reemissão vale só para conta da plataforma que ainda não trocou a senha; sem vínculo a tenant, senão `404 ERR-CTX-008`.

> **Atalho:** a coleção `Docs/postman-carga-contas-teste.json` faz os passos 9.1 a 9.4 e o login de conferência, com **retomada** (cada id fica numa variável; passo com id preenchido é pulado) e parada com mensagem num `409` sem o id. As variáveis (e-mails, senhas, CNPJs, ids de papel) ficam num ambiente local do Postman, vazias no arquivo. As contas de serviço (`order-service`, `catalog-service`) **não** entram nesta carga: são criadas na subida (D-35), conforme a seção das contas de serviço do `README.md`. `produtos:criar` no `BUYER_OPERATOR` fica fora desta UT (D-34 / D-5).

---
## 4-B. Validar o Token no Seu Microsserviço (SDKs)

Não é preciso implementar criptografia RSA: copie o ficheiro da sua stack de [`Docs/sdks/`](sdks/README.md) e instale a dependência indicada.

| Stack | Ficheiro | Dependência |
|:---|:---|:---|
| Python / FastAPI | `b2b_auth_fastapi.py` | `pyjwt[crypto]` |
| ASP.NET Core | `B2bAuthMiddleware.cs` | `Microsoft.AspNetCore.Authentication.JwtBearer` |
| Node.js / Express | `auth-middleware.ts` | `jose` |
| Go `net/http` | `jwt_validator.go` | `github.com/golang-jwt/jwt/v5` |

Todos leem `IDENTITY_BASE_URL`, mantêm o JWKS em cache por 1 hora, recusam por omissão o token temporário (`view_mode: NONE`) e respondem `401 ERR-AUTH-002` ou `403 ERR-CTX-007` em `application/problem+json`. Exemplos de uso e limites (a validação offline não vê a denylist) estão no [README dos SDKs](sdks/README.md).

---

## 5. Como Importar e Usar no Postman

> **Alternativa pelo contrato OpenAPI:** no Postman ou no Insomnia, use *Import* → *Link* com `https://identity.matheus-alves.dev/openapi.json` para gerar todas as requisições a partir do contrato. Para explorar no navegador, abra `https://identity.matheus-alves.dev/swagger`. A coleção abaixo continua a ser a referência para os cenários encadeados e os testes automatizados.

1. Abra o Postman (ou Postman Web).
2. Clique no botão **Import** (canto superior esquerdo).
3. Selecione o arquivo `Docs/postman-collection-b2b.json` localizado neste repositório.
4. A coleção **Identity Service B2B API** será carregada com todas as variáveis predefinidas:
   - `baseUrl`: `https://identity.matheus-alves.dev`
   - Credenciais dos 4 usuários de demonstração
   - Variáveis dinâmicas: `tempToken`, `bearerToken`, `refreshToken`, que são atualizadas automaticamente via scripts de teste das requisições.
5. **Ordem recomendada de execução no Postman Runner:**
   1. `1. JWKS (Chaves Públicas)`
   2. `2. Autenticação (Login)` -> Requisição 1 (Admin Matriz)
   3. `3. Troca de Contexto` -> Requisição 1 (Matriz SINGLE - TENANT_ADMIN)
   4. `3.1 Inspeção de Identidade (Me)` -> Contexto ativo do Admin
   5. `4. Renovação de Sessão (Refresh)` -> Requisição 1 (Renovação Válida)
   6. `5. Governança de Tenants` -> Criar e Alterar Status
   7. `6. Governança de Usuários` -> Suspender e Reativar
   8. `7. Encerramento de Sessão (Logout)` -> Logout Ativo

---

## 6. Testes Automatizados via Newman CLI

Para rodar a coleção completa automaticamente em pipelines ou terminal:
```bash
npm install -g newman
newman run Docs/postman-collection-b2b.json --reporters cli
```
