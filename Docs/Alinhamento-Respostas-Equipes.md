# Alinhamento Técnico Inter-Equipes: Respostas, Contratos e Diagramas
## Identity-Service B2B Multi-Tenant (.NET 10, RS256, RLS, Redis Denylist, RFC 9457)

> **Documento Oficial de Alinhamento Técnico e Resolução de Pendências**  
> **Serviço Responsável:** `Identity-Service` (Autoridade de Autenticação e Multi-Tenancy)  
> **Destinatários:**  
> - **Grupo 2 (Produtos e Fornecimentos):** `davicalvarenga/Sistema-MicServ-SD` (Issues #2 e #13)  
> - **Equipe 9 (Infraestrutura e DevOps):** `Printf-PedroCardoso/portal-b2b-kit-infra`  
> - **Grupo 8 (QA e Testes de Aceitação):** `AmandaBfa/AED---Processo-e-Artefato-SD-`  
> **Data:** 2026-11-09 · **Status:** Homologado  

---

## 1. Diagrama Entidade-Relacionamento (MER) do Identity-Service

O modelo de dados relacional foi concebido sob **PostgreSQL 17** com particionamento lógico estanque (*Schema-per-Service* no schema `usuarios`), chaves primárias em **UUIDv7** ordenadas temporalmente, integridade referencial rigorosa e suporte a **Row-Level Security (RLS)**.

```mermaid
erDiagram
    ECONOMIC_GROUP ||--o{ TENANT : "possui"
    TENANT ||--o{ TENANT_SCOPE : "habilita"
    TENANT ||--o{ TENANT_MEMBER : "vincula"
    USER_ACCOUNT ||--o{ TENANT_MEMBER : "pertence"
    TENANT_MEMBER ||--o{ MEMBER_ROLE : "possui"
    ROLE ||--o{ MEMBER_ROLE : "atribuído_a"
    USER_ACCOUNT ||--o{ REFRESH_TOKEN : "gera_sessao"
    TENANT ||--o{ OUTBOX_MESSAGE : "origina_evento"
    TENANT ||--o{ AUTH_AUDIT_LOG : "registra_auditoria"

    ECONOMIC_GROUP {
        uuid id PK "UUIDv7"
        varchar name "Razão social da holding/grupo"
        varchar status "ACTIVE, SUSPENDED"
        timestamptz created_at
        timestamptz updated_at
    }

    TENANT {
        uuid id PK "UUIDv7"
        uuid group_id FK "Referência ao grupo econômico"
        varchar cnpj UK "14 dígitos sem formatação"
        varchar legal_name "Razão Social da empresa"
        varchar branch_type "HQ (Matriz) ou BRANCH (Filial)"
        numeric geo_lat "Latitude geográfica WGS84"
        numeric geo_lng "Longitude geográfica WGS84"
        varchar status "ACTIVE, SUSPENDED, BLOCKED"
        timestamptz created_at
        timestamptz updated_at
    }

    TENANT_SCOPE {
        uuid id PK "UUIDv7"
        uuid tenant_id FK "Vínculo ao tenant"
        varchar scope "BUYER, SUPPLIER, CARRIER, TENANT_ADMIN"
        boolean is_active "Indicador de ativação do escopo"
        timestamptz created_at
    }

    USER_ACCOUNT {
        uuid id PK "UUIDv7"
        varchar email UK "E-mail normalizado único"
        varchar password_hash "Argon2id (m=19456, t=2, p=1)"
        varchar name "Nome de exibição do usuário"
        varchar status "ACTIVE, SUSPENDED, LOCKED"
        varchar platform_role "Papel global (NONE, SUPPORT, ADMIN)"
        int failed_login_attempts "Contador para lockout"
        timestamptz locked_until "Bloqueio temporário por brute-force"
        timestamptz created_at
        timestamptz updated_at
    }

    TENANT_MEMBER {
        uuid id PK "UUIDv7"
        uuid tenant_id FK "Tenant do vínculo"
        uuid user_id FK "Usuário associado"
        boolean is_owner "Proprietário do tenant (acesso irrestrito)"
        boolean can_view_group "Permissão de visão consolidada"
        varchar status "ACTIVE, SUSPENDED, REVOKED"
        timestamptz created_at
        timestamptz updated_at
    }

    ROLE {
        uuid id PK "UUIDv7"
        varchar name UK "BUYER_OPERATOR, SUPPLIER_SALES, etc."
        varchar description "Descrição operacional"
        varchar scope "Escopo vinculado (BUYER, SUPPLIER, etc.)"
        boolean is_system "Papel protegido do sistema"
        timestamptz created_at
    }

    MEMBER_ROLE {
        uuid id PK "UUIDv7"
        uuid tenant_id FK "Contexto do tenant"
        uuid tenant_member_id FK "Vínculo do membro"
        uuid role_id FK "Papel atribuído"
        timestamptz created_at
    }

    REFRESH_TOKEN {
        uuid id PK "UUIDv7"
        uuid user_id FK "Usuário detentor da sessão"
        uuid session_family_id "Identificador de árvore de rotação"
        varchar token_hash "Hash SHA-256 do refresh token"
        timestamptz expires_at "Expiração (padrão: 8h)"
        boolean is_revoked "Marcador de consumo (Single-Use)"
        timestamptz created_at
    }

    OUTBOX_MESSAGE {
        uuid id PK "UUIDv7"
        varchar event_type "empresa_cadastrada, tenant_bloqueado, etc."
        uuid aggregate_id "ID do aggregate raiz (tenant_id)"
        text payload "Payload JSON do evento de domínio"
        timestamptz created_at
        timestamptz processed_at "Timestamp de publicação no Kafka"
        varchar status "PENDING, PUBLISHED, FAILED"
        int retry_count "Contador de retentativas"
    }

    AUTH_AUDIT_LOG {
        uuid id PK "UUIDv7"
        varchar event_type "LOGIN_SUCCESS, CONTEXT_SWITCH, LOGOUT"
        uuid user_id "ID do usuário (nulo em credenciais inválidas)"
        uuid tenant_id "ID do tenant se contextualizado"
        varchar ip_address "Endereço IP remoto de origem"
        uuid correlation_id "Rastreamento distribuído X-Correlation-Id"
        timestamptz timestamp "Momento do registro"
        text details "Metadados adicionais em JSON"
    }
```

---

## 2. Diagrama de Operação do Sistema (Arquitetura e Fluxos)

O diagrama abaixo demonstra o fluxo de autenticação em dois passos, a validação descentralizada (*stateless*) via JWKS pelos microsserviços de domínio, a revogação instantânea via Redis Denylist e a mensageria leste-oeste via Transactional Outbox.

```mermaid
sequenceDiagram
    autonumber
    actor User as Usuário / Frontend
    participant GW as API Gateway (Nginx :8080)
    participant ID as Identity-Service (.NET 10 :8081/8082)
    participant DB as PostgreSQL 17 (RLS)
    participant RD as Redis 7.4 (Denylist & Sessões)
    participant KF as Apache Kafka / Redpanda (:19092)
    participant MS as Microsserviço de Domínio (ex: Produtos :8102)

    %% 1. LOGIN
    rect rgb(240, 245, 255)
    Note over User,ID: Fase 1: Autenticação de Credenciais (Login Global)
    User->>GW: POST /api/v1/auth/login { email, password }
    GW->>ID: Proxy reverso com X-Correlation-Id
    ID->>DB: Busca user_account e verifica Argon2id
    ID->>DB: Consulta vínculos em tenant_member e escopos em tenant_scope
    ID-->>User: HTTP 200 OK { tempToken, available_contexts, view_mode: "NONE" }
    end

    %% 2. SWITCH CONTEXT
    rect rgb(245, 255, 240)
    Note over User,ID: Fase 2: Seleção de Contexto B2B Ativo (Matriz/Filial/Escopo)
    User->>GW: POST /api/v1/auth/switch-context { target_tenant_id, target_scope: "SUPPLIER" }
    GW->>ID: Proxy com Authorization: Bearer <tempToken>
    ID->>DB: Valida se o usuário tem vínculo ativo com target_tenant_id e target_scope
    ID->>RD: Registra sessão ativa e chaves de validação rápida
    ID->>ID: Assina Access Token RS256 com claims (tenant_id, active_scope, roles, permissions)
    ID->>DB: Salva novo Refresh Token (Single-Use)
    ID-->>User: HTTP 200 OK { access_token (RS256), refresh_token, active_context }
    end

    %% 3. CONSUMO STATELESS EM MICROSSERVIÇOS
    rect rgb(255, 250, 240)
    Note over User,MS: Fase 3: Consumo de APIs de Domínio (Validação Stateless via JWKS)
    User->>GW: GET /api/v1/produtos [Authorization: Bearer <access_token>]
    GW->>MS: Proxy para produtos-service:8102
    opt Cache local de chaves vazio ou expirado (1h)
        MS->>GW: GET /.well-known/jwks.json
        GW->>ID: Proxy para /.well-known/jwks.json
        ID-->>MS: Retorna conjunto JWKS { keys: [{ kid, alg: "RS256", n, e }] }
        MS->>MS: Armazena chaves públicas RSA em cache local (PyJWKClient)
    end
    MS->>MS: Valida assinatura RS256 localmente (sem chamar Identity!)
    MS->>MS: Checa expiração (exp) e escopo exigido: active_scope == "SUPPLIER"
    MS-->>User: HTTP 200 OK { produtos: [...] }
    end

    %% 4. EVENTOS ASSÍNCRONOS
    rect rgb(250, 240, 255)
    Note over ID,KF: Fase 4: Governança & Transactional Outbox (Assíncrono)
    User->>ID: POST /api/v1/tenants (Cadastra nova empresa)
    ID->>DB: Transação atômica: insere tenant + insere outbox_message
    ID-->>User: HTTP 201 Created
    ID->>DB: OutboxWorker (SELECT ... FOR UPDATE SKIP LOCKED)
    ID->>KF: Publica no tópico "empresa_cadastrada" com context_jws em header
    KF->>MS: Consumidor do produtos-service atualiza empresas_conhecidas
    end

    %% 5. LOGOUT E REVOGAÇÃO
    rect rgb(255, 240, 240)
    Note over User,RD: Fase 5: Logout Seguro & Revogação Imediata
    User->>GW: POST /api/v1/auth/logout [Authorization: Bearer <access_token>]
    GW->>ID: Proxy para logout
    ID->>RD: Insere jti do token na denylist com TTL = exp restante
    ID-->>User: HTTP 204 No Content
    Note over User,ID: Tentativa de reuso do token revogado:
    User->>GW: POST /api/v1/auth/switch-context [Authorization: Bearer <revoked_token>]
    GW->>ID: Proxy
    ID->>RD: Verifica jti na denylist (latência < 1ms) -> Encontrado!
    ID-->>User: HTTP 401 Unauthorized (RFC 9457: ERR-AUTH-002)
    end
```

---

## 3. Respostas Técnicas para as Outras Equipes

### 3.1 Grupo 2 (`davicalvarenga/Sistema-MicServ-SD` — Produtos e Fornecimentos)
**Referência:** Issues #2, #13, #23, #27, #28, #29, #30, #31, #32, #33, #34 e #35.

#### A. Como validar o token JWT RS256 (Substituição de HS256) e Códigos Oficiais de Erro (Issue #31)
O uso de HS256 exigia compartilhar o segredo `JWT_SECRET_KEY` entre todos os serviços, violando a integridade do sistema. O Identity-Service emite tokens assinados com **RS256** (RSA-2048) e disponibiliza as chaves públicas em `/.well-known/jwks.json`.

Conforme o catálogo canônico de erros da RFC 9457 adotado pela plataforma:
- **HTTP 401 Unauthorized:** Retorna o código oficial `ERR-AUTH-002` ("Token de acesso ausente, inválido, expirado ou revogado") em caso de ausência de cabeçalho, token malformado, chave não reconhecida ou assinatura expirada.
- **HTTP 403 Forbidden:** Retorna o código oficial `ERR-CTX-007` ("Violação de isolamento de contexto ou permissão insuficiente") quando o escopo ativo ou permissão do usuário não autoriza o acesso ao recurso.

**Solução Pronta em Python/FastAPI (`services/common/auth.py`):**
```python
import os
import logging
from typing import Any, Dict, List
import jwt
from jwt import PyJWKClient, InvalidTokenError, PyJWKClientError
from fastapi import HTTPException, Security, status
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer

logger = logging.getLogger("auth_middleware")

# JWKS URL: via Gateway oficial ou direto no serviço
JWKS_URL = os.getenv("AUTH_JWKS_URL", "http://gateway:8080/.well-known/jwks.json")

# Cliente com cache local em memória (elimina chamadas de rede repetidas)
jwks_client = PyJWKClient(
    JWKS_URL,
    cache_keys=True,
    max_cached_keys=10,
    cache_jwk_set=True,
    lifespan=3600,  # 1 hora de retenção de chaves públicas
    headers={"User-Agent": "PortalB2B-Client/1.0"}
)

security = HTTPBearer()

def get_current_token_payload(credentials: HTTPAuthorizationCredentials = Security(security)) -> Dict[str, Any]:
    """
    Decodifica e valida o Access Token RS256 do cabeçalho Authorization: Bearer.
    Lança HTTPException 401 (ERR-AUTH-002) caso o token esteja ausente, adulterado ou expirado.
    """
    token = credentials.credentials
    try:
        signing_key = jwks_client.get_signing_key_from_jwt(token)
        payload = jwt.decode(
            token,
            signing_key.key,
            algorithms=["RS256"],
            audience="b2b-platform",
            leeway=60,
            options={
                "verify_signature": True,
                "verify_exp": True,
                "verify_iat": True,
                "require": ["exp", "iat", "sub", "tenant_id", "active_scope"]
            }
        )
        return payload
    except jwt.ExpiredSignatureError:
        logger.warning("Token de acesso expirado.")
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail={"code": "ERR-AUTH-002", "message": "Token de acesso expirado."},
            headers={"WWW-Authenticate": 'Bearer error="invalid_token", error_description="Token has expired"'}
        )
    except (PyJWKClientError, InvalidTokenError) as err:
        logger.warning(f"Falha na validação do token JWT: {err}")
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail={"code": "ERR-AUTH-002", "message": "Token ausente, inválido ou assinatura não reconhecida."},
            headers={"WWW-Authenticate": 'Bearer error="invalid_token"'}
        )

def require_scope(allowed_scopes: List[str]):
    """
    Dependency do FastAPI para garantir que a requisição opera no escopo exigido.
    Exemplo: @app.post("/produtos", dependencies=[Depends(require_scope(["SUPPLIER", "BUYER"]))])
    """
    def scope_checker(payload: Dict[str, Any] = Security(get_current_token_payload)):
        active_scope = payload.get("active_scope")
        if active_scope not in allowed_scopes:
            raise HTTPException(
                status_code=status.HTTP_403_FORBIDDEN,
                detail={"code": "ERR-CTX-007", "message": f"Escopo ativo '{active_scope}' não autorizado para este recurso."}
            )
        return payload
    return scope_checker
```

> [!NOTE]
> **SDK Oficial e Completo:** Um SDK pronto para produção, com tipagem estrita (`AuthContext`), suporte completo ao catálogo de erros RFC 9457 (`ERR-AUTH-002` para 401 e `ERR-CTX-007` para 403), verificador de permissões (`require_permission`), decoradores e tratamento de `view_mode` já está disponível no repositório em [`Docs/sdks/b2b_auth_fastapi.py`](sdks/b2b_auth_fastapi.py). Recomendamos importar e utilizar diretamente o arquivo do SDK em vez de reimplementar a lógica manualmente.

#### B. Mapeamento de Claims e Resolução da Questão P-31 (Múltiplos Perfis) e Issue #27 (Escopo de Produtos)
Na vida real, uma empresa agrícola é fornecedora, compradora e contratante de frete simultaneamente. No Identity-Service:
1. O cadastro permite múltiplos escopos por CNPJ na tabela `tenant_scope`.
2. No login, o usuário recebe a lista de empresas e escopos disponíveis.
3. Para operar, o usuário chama `POST /api/v1/auth/switch-context` indicando o `target_scope` (`SUPPLIER`, `BUYER` ou `CARRIER`).
4. O token emitido traz:
   - `sub`: ID do usuário autenticado.
   - `tenant_id`: ID da empresa ativa (ex: `01900000-0000-7000-8000-000000000010`).
   - `active_scope`: Escopo ativo (`SUPPLIER`, `BUYER`, `CARRIER`, `TENANT_ADMIN`).
   - `roles`: Papéis atribuídos (ex: `["SUPPLIER_SALES"]` para fornecedor; ou `["BUYER_OPERATOR"]` para comprador).
   - `permissions`: Permissões granulares do escopo ativo:
     - Exemplo em fornecedores (`SUPPLIER_SALES` ou `SUPPLIER_OPERATOR`): `["produtos:criar", "fornecimento:publicar"]`.
     - Exemplo em compradores (`BUYER_OPERATOR`): `["demanda:criar", "demanda:listar", "leilao:participar", "pedido:visualizar", "produtos:criar"]`. Conforme alinhamento oficial do professor em 12/11/2026 (orientações F14 / P-30) e retificação da **Issue #27**, o endpoint `POST /api/v1/produtos` aceita tanto `["SUPPLIER"]` quanto `["BUYER"]` (`require_scope(["SUPPLIER", "BUYER"])`), enquanto `CARRIER` e `TENANT_ADMIN` são rejeitados com `403` (`PERFIL_NAO_PERMITIDO`).

#### C. Contrato do Evento Kafka `empresa_cadastrada` emitido pelo Outbox (Arquitetura Híbrida - Issues #28 e #29)

O `Identity-Service` publica eventos através do padrão Transactional Outbox (`EventOutbox.cs`), gravando transacionalmente com o cadastro da empresa e despachando para o tópico `empresa_cadastrada` utilizando a **Arquitetura Híbrida de Máxima Interoperabilidade**:

**Chave da Mensagem (Kafka Key):** String do `tenant_id` (UUID formatado com hífens).

**Corpo da Mensagem (Payload JSON - Envelope Híbrido com camelCase e Fallback Direto):**
Para conciliar o padrão oficial do Kit de Infraestrutura da turma (`camelCase`) com a simplicidade de consumo direto, o payload é emitido no envelope canônico com o objeto `payload`, contendo também espelhamento dos campos na raiz para compatibilidade total:
```json
{
  "eventId": "01900000-0000-7000-9000-000000000001",
  "eventType": "empresa_cadastrada",
  "eventVersion": "1.0",
  "timestamp": "2026-11-09T20:00:00Z",
  "source": "identity-service",
  "correlationId": "01900000-0000-7000-9000-000000000099",
  "aggregateId": "01900000-0000-7000-8000-000000000010",
  "payload": {
    "tenantId": "01900000-0000-7000-8000-000000000010",
    "groupId": "01900000-0000-7000-8000-000000000001",
    "cnpj": "11222333000181",
    "legalName": "AgroBrasil Matriz e Exportadora S.A.",
    "branchType": "HQ",
    "geoLat": -15.794229,
    "geoLng": -47.882166,
    "status": "ACTIVE",
    "scopes": ["BUYER", "SUPPLIER", "TENANT_ADMIN"],
    "createdAt": "2026-11-09T20:00:00Z"
  },
  "tenant_id": "01900000-0000-7000-8000-000000000010",
  "group_id": "01900000-0000-7000-8000-000000000001",
  "cnpj": "11222333000181",
  "legal_name": "AgroBrasil Matriz e Exportadora S.A.",
  "branch_type": "HQ",
  "status": "ACTIVE"
}
```

> **Enum `branch_type` (Issue #29):** O campo `branch_type` assume os valores canônicos `"HQ"` (matriz) e `"BRANCH"` (filial), de acordo com o enum `BranchType.cs` e a constraint relacional do banco. A denominação `"HEADQUARTERS"` não é utilizada.

**Cabeçalhos da Mensagem (Kafka Headers de Rastreabilidade):**
Todos os metadados de governança, correlação e integridade são enviados nos cabeçalhos nativos do Kafka:
- `event_id`: UUIDv7 único do evento.
- `tenant_id`: UUID do tenant cadastrado.
- `group_id`: UUID do grupo econômico.
- `initiator_user_id`: UUID do usuário que executou a operação.
- `actor_user_id`: UUID do operador em casos de suporte/impersonation (opcional).
- `acting_scope`: Escopo operacional da ação (`TENANT_ADMIN` ou `PLATFORM_ADMIN`).
- `correlation_id`: Identificador de correlação ponta a ponta (`X-Correlation-Id`).
- `context_jws`: Assinatura criptográfica JWS compacta (RS256) emitida pelo Identity-Service com claims de contexto, verificável via JWKS.

**Orientação para Consumidores:**
- **Consumo via Kit da Turma:** Acesse diretamente `msg.value["payload"]["tenantId"]` ou mapeie o DTO do kit.
- **Consumo Direto:** Leia as propriedades do objeto diretamente sem necessidade de tratar o envelope.

#### D. Matriz Canônica de Respostas Técnicas Formais às Issues #23 a #35 (Homologação Inter-Serviços)

Em resposta à bateria de alinhamentos e revisões técnicas abertas pelo Grupo 2 no repositório `davicalvarenga/Sistema-MicServ-SD`, consolidamos abaixo as resoluções técnicas formais, decisões de arquitetura e orientações de interoperabilidade do `Identity-Service`:

##### 1. Issue #23: Confirmação de `iss`, `aud`, JWKS e Acesso ao Repositório
- **Claims Canônicas:** Confirmamos que os valores emitidos nos tokens JWT pelo Identity-Service são estritamente `iss = "identity-service"` e `aud = "b2b-platform"`.
- **Token Pré-Contexto no Login:** Confirmamos que o token emitido no `POST /api/v1/auth/login` (quando não utilizado o auto-contexto) carrega `tenant_id = null`, `active_scope = null` e `view_mode = "NONE"`. Elogiamos e validamos integralmente a postura técnica do `Produtos-Service` em recusar requisições de negócio com esse token retornando `HTTP 403 Forbidden` (`CONTEXTO_NAO_SELECIONADO`), pois nenhuma operação comercial ou de catálogo pode ser admitida sem a definição explícita do tenant e escopo de atuação do usuário.
- **Repositório Público:** O repositório oficial do serviço é [`https://github.com/Matheus-Allvz/Identity-Service`](https://github.com/Matheus-Allvz/Identity-Service), encontrando-se 100% público e acessível para consulta de código-fonte, contratos e documentações.
- **Disponibilidade do JWKS:** A rota `GET /.well-known/jwks.json` está plenamente operacional, servindo o conjunto de chaves públicas ativas com o identificador `kid: key-2026-01` e cabeçalho `Cache-Control: public, max-age=3600`, viabilizando cache público em gateways e validações offline de altíssimo desempenho.

##### 2. Issue #27: Escopo de Cadastro de Produtos (`SUPPLIER` e `BUYER` - Decisão Pedagógica Oficial do Professor em 12/11/2026)
- **Regra de Negócio Oficial (F14/RF-01/RN-08/P-30):** Em 12/11/2026, o professor chancelou a diretriz pedagógica oficial do ecossistema: **tanto o escopo `SUPPLIER` quanto o escopo `BUYER`** podem cadastrar e gerenciar produtos (`POST`, `PUT`, `DELETE /api/v1/produtos`), uma vez que produtores, cooperativas e indústrias necessitam catalogar insumos e itens de demanda. Escopos restritos como `CARRIER` e `TENANT_ADMIN` devem receber `HTTP 403 Forbidden` com código `PERFIL_NAO_PERMITIDO` (ou RFC 9457 `ERR-CTX-007`).
- **Retificação Realizada:** O papel `BUYER_OPERATOR` teve a permissão `produtos:criar` restaurada no `seed-demo.sql`, e a diretriz D-ECO-11 em `Docs/Alinhamento-Ecossistema-B2B.md` foi atualizada para formalizar a aceitação de `require_scope(["SUPPLIER", "BUYER"])`.

##### 3. Issue #28: Arquitetura de Eventos Kafka e Formato de `empresa_cadastrada`
- **Padrão Transactional Outbox:** O Identity-Service adota arquitetura de mensageria baseada em Outbox Transacional com separação estrita de camadas. Todos os metadados de governança, correlação e auditoria criptográfica (`event_id`, `tenant_id`, `group_id`, `initiator_user_id`, `correlation_id`, `context_jws`) trafegam nos **Kafka Headers** nativos. O corpo da mensagem (`body`) trafega em JSON com nomenclatura `snake_case`, espelhando o schema relacional do banco de dados e otimizando a serialização.
- **Interoperabilidade:** O formato foi formalmente documentado na seção 3.5 do `Docs/Alinhamento-Ecossistema-B2B.md` (PR #23). Para consumidores que utilizam classes internas acopladas a envelopes padrão de kit (`eventId`, `eventType`, `payload`), recomendamos deserializar o payload diretamente dos dados de domínio ou extrair os metadados a partir dos headers nativos da mensagem Kafka.

##### 4. Issue #29: Enum `branch_type` (`HQ` vs `HEADQUARTERS`)
- **Valor Canônico:** Confirmamos que os valores válidos e canônicos no banco de dados e no evento `empresa_cadastrada` são estritamente **`HQ`** (Matriz) e **`BRANCH`** (Filial), conforme definido na entidade e no enum `BranchType.cs`.
- **Retificação Documental:** O exemplo de payload na documentação que continha `HEADQUARTERS` foi corrigido para `"branch_type": "HQ"` no **PR #23 (commit `3cc4cce`)**.

##### 5. Issue #30: Formato do Corpo de Erro (RFC 9457 vs Padrão do Kit)
- **Adoção do Padrão Internacional RFC 9457:** O Identity-Service padronizou suas respostas de erro sob a norma **RFC 9457 (`application/problem+json`)** da IETF, expondo os atributos estruturados `type`, `title`, `status`, `code`, `detail` e `correlation_id`.
- **Compatibilidade e Convergência:** Compreendemos a adoção do padrão do kit (`codigo` e `correlationId`) pelos demais serviços. Para assegurar interoperabilidade sem exigir retrabalho abrupto de contratos, recomendamos que os componentes clientes/gateways adotem tolerância ou fallback transparente em seus deserializadores. Mantemo-nos totalmente à disposição para colaborar com a equipe de Infraestrutura e QA na unificação formal dos contratos de erro da plataforma.

##### 6. Issue #31: Códigos de Erro no Exemplo FastAPI e SDK Oficial
- **Alinhamento com o Catálogo:** Agradecemos o apontamento técnico. Os códigos de erro exibidos no exemplo da seção 3.1 foram retificados para os códigos oficiais da plataforma: `ERR-AUTH-002` (401 Unauthorized / Token ausente, inválido, expirado ou revogado) e `ERR-CTX-007` (403 Forbidden / Violação de isolamento de contexto ou escopo insuficiente).
- **Disponibilidade do SDK:** O SDK oficial pronto para uso, devidamente validado e testado, encontra-se disponível em [`Docs/sdks/b2b_auth_fastapi.py`](sdks/b2b_auth_fastapi.py), contendo todas as tipagens, verificadores e mapeamentos RFC 9457 prontos para integração.

##### 7. Issue #32: Tolerância de Relógio na Validação do JWT (Clock Skew / Leeway)
- **Justificativa da Recomendação:** A sugestão de `leeway=60` no SDK foi concebida como salvaguarda operacional em ambientes distribuídos heterogêneos para evitar o descarte prematuro de tokens legítimos por milissegundos de dessincronização entre contêineres Docker.
- **Validação do Modelo Estrito:** Apoiamos integralmente a decisão do Grupo 2: caso os nós e contêineres do ambiente possuam sincronização de relógio rigorosa via NTP, manter `leeway=0` é seguro, restritivo e perfeitamente aceito pelo Identity-Service.

##### 8. Issue #33: Tratamento de Tokens com Visão de Grupo Econômico (`MACRO_GROUP`)
- **Validação da Proposta Técnica:** Parabenizamos o Grupo 2 pela proposta arquitetural, a qual consideramos excelente e totalmente aderente ao modelo multi-tenant:
  - **Consultas (Catálogo e Vitrine):** Devem aceitar tokens em visão `MACRO_GROUP`, permitindo à holding consolidar a visualização de produtos e ofertas de todas as empresas do grupo.
  - **Mutações (Cadastro e Alteração de Produtos e Ofertas):** Devem recusar tokens em visão `MACRO_GROUP` com `403 Forbidden` (código semântico sugerido: `CONTEXTO_DE_GRUPO_NAO_PERMITIDO` ou `ERR-CTX-007`), orientando o usuário a realizar o `switch-context` para uma filial específica (`SINGLE`), já que cada produto ou fornecimento exige responsabilidade fiscal, estoque e CNPJ proprietário estrito.

##### 9. Issue #34: Revogação Imediata de Tokens e Modelo de Validação Descentralizado
- **Tradeoff de Arquitetura:** A validação offline de tokens via chaves públicas (JWKS) foi intencionalmente priorizada para garantir **latência submilisegundo e zero dependência de rede inter-serviços**. Por projeto, tokens JWT possuem tempo de vida curto (TTL máximo de 15 minutos).
- **Estratégias de Revogação Imediata:** Para situações emergenciais que demandem bloqueio antes do término natural do TTL:
  1. **Consumo de Eventos de Bloqueio (Recomendado):** Os serviços podem subscrever o tópico Kafka `tenant_bloqueado` (ou `usuario_bloqueado`) emitido pelo Identity-Service, atualizando uma tabela local em memória de entidades suspensas.
  2. **Introspecção Síncrona via Redis (Alta Criticidade):** Para rotas de extrema sensibilidade financeira, os microsserviços podem invocar o endpoint síncrono `POST /api/v1/auth/introspect` (RFC 7662), que consulta em tempo real a denylist atômica do Redis no Identity-Service.

##### 10. Issue #35: Prevenção de Auto-Negociação (Self-Dealing) e Propagação de `grupoId`
- **Apoio à Inclusão de `grupoId`:** Apoiamos com entusiasmo a proposta do Grupo 2 de incluir o campo `grupoId` (extraído da claim `group_id` do token do fornecedor) no evento `fornecimento_criado` e persistência correspondente.
- **Separação de Responsabilidades:** Concordamos integralmente que as regras de matching, validação de regras antitruste e trava transacional de auto-negociação (impedindo que empresas do mesmo grupo econômico comprem e vendam entre si) pertencem estritamente aos microsserviços de Negociação, Leilão e Mercado, cabendo ao Identity-Service e ao Produtos-Service fornecer a rastreabilidade cadastral e a propagação confiável dos identificadores de grupo.

---

### 3.2 Equipe 9 (`Printf-PedroCardoso/portal-b2b-kit-infra` — Infraestrutura e DevOps)
**Solicitação:** Ajustes no Gateway Nginx, inclusão de container Redis, provisionamento de tópicos e correção de permissões no banco.

#### A. Ajuste em `gateway/nginx.conf`
```nginx
upstream usuarios_backend {
    server app1-usuarios:8080 max_fails=3 fail_timeout=10s;
    server app2-usuarios:8080 max_fails=3 fail_timeout=10s;
    keepalive 32;
}
```

#### B. Ajuste em `gateway/common_routes.conf`
```nginx
# 1. Autenticação, Sessão, Troca de Contexto e Logout
location /api/v1/auth/ {
    proxy_pass http://usuarios_backend;
    proxy_http_version 1.1;
    proxy_set_header Connection "";
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_set_header X-Correlation-Id $correlation_id;
    proxy_set_header Authorization $http_authorization;
}

# 2. Governança de Tenants e Membros
location /api/v1/tenants {
    proxy_pass http://usuarios_backend;
    proxy_http_version 1.1;
    proxy_set_header Connection "";
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_set_header X-Correlation-Id $correlation_id;
    proxy_set_header Authorization $http_authorization;
}

# 3. Governança de Usuários
location /api/v1/users/ {
    proxy_pass http://usuarios_backend;
    proxy_http_version 1.1;
    proxy_set_header Connection "";
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_set_header X-Correlation-Id $correlation_id;
    proxy_set_header Authorization $http_authorization;
}

# 4. Exposição de Chaves Públicas para Validação Stateless (JWKS)
location = /.well-known/jwks.json {
    proxy_pass http://usuarios_backend;
    proxy_http_version 1.1;
    proxy_set_header Connection "";
    proxy_set_header Host $host;
    proxy_set_header X-Correlation-Id $correlation_id;
    proxy_cache_valid 200 1h;
}
```

#### C. Container Redis no `docker-compose.yml`
```yaml
  redis:
    image: redis:7.4.6-alpine
    container_name: portal_b2b_redis
    restart: unless-stopped
    ports:
      - "6379:6379"
    command: redis-server --appendonly yes --maxmemory 256mb --maxmemory-policy volatile-lru
    networks:
      - portal_b2b_net
    healthcheck:
      test: ["CMD", "redis-cli", "ping"]
      interval: 5s
      timeout: 3s
      retries: 5
```

#### D. Tópicos no `scripts/init_topics.sh`
```bash
TOPICOS_IDENTITY=(
    "empresa_cadastrada"
    "tenant_bloqueado"
    "usuario_bloqueado"
    "sessao_comprometida"
)

for topico in "${TOPICOS_IDENTITY[@]}"; do
    rpk topic create "$topico" -p 3 -r 1 --brokers localhost:19092 2>/dev/null || true
    echo "Tópico $topico provisionado com sucesso."
done
```

#### E. Correção do Bug K1 no PostgreSQL (`database/01-init.sql`)
```sql
-- Garante que tabelas criadas nas migrações herdem privilégios para a role do serviço
ALTER DEFAULT PRIVILEGES IN SCHEMA usuarios
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO svc_usuarios;

ALTER DEFAULT PRIVILEGES IN SCHEMA usuarios
    GRANT USAGE, SELECT ON SEQUENCES TO svc_usuarios;
```

#### F. Adaptação para o Ambiente AWS de Integração (`portal-b2b-kit-infra`)
Para compatibilidade integral com o pipeline de integração AWS da Equipe 9 mantendo 100% de retrocompatibilidade com a VPS Blue/Green (`docker-compose.yml` / `.github/workflows/deploy-vps.yml`):

1. **Workflow CI/CD AWS:** Adicionado `.github/workflows/deploy.yml` baseado em `docs/templates/deploy-microservico.yml` com `SERVICE_NAME: usuarios-service` (build ECR + deploy via AWS SSM em `app1`/`app2`).
2. **Porta Dinâmica (`PORT`):** O Kestrel escuta automaticamente em `0.0.0.0:{PORT}` (ex.: `8101` na AWS) quando `PORT` é um inteiro válido e `ASPNETCORE_URLS`/`ASPNETCORE_HTTP_PORTS` não foram explicitamente definidos, preservando `8080` como padrão.
3. **Health Check `GET /health`:** Adicionado endpoint `GET /health` retornando `200 OK` (`{"status":"UP"}`), mantendo `/health/live` e `/health/ready` intactos.
4. **Resolução Flexível de Conexões (`EnvironmentConfigResolver`):**
   - **PostgreSQL:** Prioridade `DB_CONNECTION_STRING` > `DB_HOST` (`DB_PORT`, `DB_NAME`, `DB_USER`, `DB_PASSWORD`, `DB_SCHEMA` via `Search Path={DB_SCHEMA},public`) > `DATABASE_URL` (`postgres://` / `postgresql://`, também com suporte a `DB_SCHEMA`).
   - **Redis:** Prioridade `REDIS_CONNECTION_STRING` > `REDIS_HOST` (`REDIS_PORT`, `REDIS_PASSWORD`) > `REDIS_URL` (`redis://` / `rediss://` com `ssl=true`).
5. **Chave RSA PEM:** `SigningKeyProvider` normaliza quebras de linha escapadas (`\\n` / `\\r\\n`) em `JWT_RSA_PRIVATE_KEY_PEM` antes de `RSA.ImportFromPem`.
6. **Ressalva RDS (`identity_app` / RLS):** A migration `20261103011650_InitialCreate.cs` (já aplicada em produção na VPS e preservada sem alteração de hash) executa `CREATE ROLE identity_app NOLOGIN; GRANT identity_app TO CURRENT_USER;` e o `RlsConnectionInterceptor` executa `SET ROLE identity_app;` em cada conexão. Em ambientes Amazon RDS onde o usuário da aplicação não possua privilégio `CREATEROLE`, a role `identity_app` deve ser pré-provisionada (e concedida ao usuário da aplicação) antes da execução das migrações.

---

### 3.3 Grupo 8 (`AmandaBfa/AED---Processo-e-Artefato-SD-` — QA e Testes de Aceitação)
**Solicitação:** Orientações para a suíte de testes automatizados do Identity-Service.

1. **Fluxo de Autenticação em 2 Passos Obrigatório:**
   - Requisição 1: `POST /api/v1/auth/login` com email e senha. Retorna `tempToken` e lista `available_contexts`.
   - Requisição 2: `POST /api/v1/auth/switch-context` enviando no body `target_tenant_id` e `target_scope` e no cabeçalho `Authorization: Bearer <tempToken>`. Retorna o `access_token` contextualizado definitivo.
2. **Rastreabilidade por Correlation ID:**
   - Enviar cabeçalho `X-Correlation-Id` no formato UUID canônico de 36 caracteres com hífens (ex: `01900000-0000-7000-9000-000000000099`). O serviço reflete o mesmo valor na resposta.
3. **Asserções de Erro RFC 9457:**
   - O Content-Type de erro é estritamente `application/problem+json`.
   - Asserções devem validar os campos: `type`, `title`, `status`, `code`, `detail`, `correlation_id`.
4. **Recursos Prontos para Testes:**
   - Coleção Postman com variáveis dinâmicas e testes encadeados: [`Docs/postman-collection-b2b.json`](file:///c:/Users/ACT/Documents/Personal/Identity-Service/Docs/postman-collection-b2b.json)
   - Execução via Newman CLI em pipelines de CI:
     ```bash
     npm install -g newman
     newman run Docs/postman-collection-b2b.json --reporters cli
     ```
   - Playground Web Interativo em tempo real: [**`https://pages-identity.matheus-alves.dev`**](https://pages-identity.matheus-alves.dev)

---

### 3.4 Grupo de Mercado, Negociação e Pedidos (`brunnoalexcson/portal-b2b-mercado-negociacao-pedidos`)
**Referência:** Issue #4 (`Pedidos × Autenticação: iss, aud, JWKS, escopos e formato de erro`).

Em resposta formal à consulta técnica de Daniel Junio (@dev-danielJunio) sobre a especificação ESP-PED-001 v2.1 do `pedidos-service`, consolidamos as seguintes diretrizes de integração homologadas:

1. **Valores Canônicos de `iss`, `aud`, `kid` e JWKS:**
   - `iss`: `"identity-service"` (configurável via `JWT_ISSUER`).
   - `aud`: `"b2b-platform"` (configurável via `JWT_AUDIENCE`).
   - `kid`: `"key-2026-01"` (algoritmo RS256 / RSA-2048 assimétrico).
   - Endpoint de Produção: `https://identity.matheus-alves.dev/.well-known/jwks.json` (`Cache-Control: public, max-age=3600`).
   - Endpoint Docker Compose: `http://app1-usuarios:8080/.well-known/jwks.json` (ou via gateway `http://gateway:8080/.well-known/jwks.json` após atualização do Nginx pela Equipe 9).
2. **Validação de Claims e Escopos Operacionais em Pedidos:**
   - Claims validadas: `sub` (usuário), `tenant_id` (empresa), `active_scope`.
   - Tokens pré-contexto (emitidos no `/login` tradicional sem `auto_context`, com `tenant_id: null` e `active_scope: null`): **Devem ser rejeitados com `HTTP 403 Forbidden` (`CONTEXTO_NAO_SELECIONADO`)**, conforme adotado por Produtos e Logística.
   - Escopos autorizados: `BUYER`, `SUPPLIER` e `TENANT_ADMIN`.
   - Escopo restrito: `CARRIER` opera na Logística e não fecha pedidos comerciais, devendo receber `HTTP 403 Forbidden` (`PERFIL_NAO_PERMITIDO` / `ERR-CTX-007`).
3. **Perfil de Suporte da Plataforma (`platform_role = "PLATFORM_ADMIN"`):**
   - Válido exclusivamente para consultas de suporte e auditoria técnica transversal sem exigência de `tenant_id`. Mutações de negócio (criação, confirmação de pedido, aceite, cancelamento) exigem o contexto de `BUYER` ou `SUPPLIER` titular.
4. **Exigência do Modo de Visão `view_mode == "SINGLE"`:**
   - Mutações transacionais em pedidos exigem a responsabilidade jurídica e tributária de um CNPJ único (`SINGLE`). Tokens fora do modo `SINGLE` em operações de escrita devem ser rejeitados com `403 CONTEXTO_NAO_SELECIONADO`.
5. **Tolerância de Relógio (`leeway = 0 s`):**
   - Homologado `leeway = 0 s` na validação de expiração do JWT para contêineres sincronizados com NTP.
6. **Convivência de Formatos de Erro:**
   - Coexistência pacífica via fallback transparente nos consumidores: `codigo = data.get("codigo") or data.get("code")` e `correlationId = data.get("correlationId") or data.get("correlation_id")`.
7. **Recursos de Aceleração para Pedidos:**
   - **Auto-Contexto no Login (`auto_context=true` / QW-01):** Permite obter o token contextualizado definitivo (`SINGLE`) e `refresh_token` em 1 única requisição HTTP para testes automatizados.
   - **Inspeção de Identidade (`GET /api/v1/auth/me` / QW-02):** Rota autenticada que retorna o contexto ativo decodificado.
   - **SDK Python para FastAPI:** Disponível em [`Docs/sdks/b2b_auth_fastapi.py`](file:///c:/Users/ACT/Documents/Personal/Identity-Service/Docs/sdks/b2b_auth_fastapi.py).

---

### 3.5 Pedido de cadastro de usuário (`user_account`)
**Origem:** consulta de outra equipe do ecossistema durante a integração.

**Pedido:** não existe forma de cadastrar uma pessoa no Identity-Service. Hoje os usuários só nascem por seed ou SQL administrativo, e o `POST /api/v1/tenants/{tenant_id}/members` (EP-07) exige um `user_id` já existente.

**Resposta:**
1. **Procede.** A criação de `user_account` fora da API foi uma exclusão deliberada do MVP (PRS-13 / D-03); a decisão do PO de 2026-12-03 (D-29) revoga essa exclusão só quanto à **criação**.
2. **Implementado:** UT NEW-08 em `Docs/Especificacao-Melhorias-Pos-MVP.md` §6A. Contrato (também em `/openapi.json` e em `Alinhamento-Ecossistema-B2B.md` §3.15): `POST /api/v1/tenants/{tenant_id}/users` (EP-15), que cria o usuário **e** o vincula ao tenant na mesma operação, `POST /api/v1/auth/change-password` (EP-16) e `POST /api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password` (EP-17, reemissão).
3. **Quem cadastra:** `TENANT_ADMIN` com a permissão de criar usuário (`usuario:criar`, concedida ao papel `GROUP_MANAGER`); `PLATFORM_ADMIN` também.
4. **Credencial inicial:** senha temporária com troca obrigatória no primeiro acesso. O convite por e-mail virá depois, quando houver meio de envio; o desenho prevê outros modos.
5. **Evento:** `usuario_cadastrado` (EV-05) pela Outbox, com `context_jws` e sem dados pessoais no payload; a Equipe 9 cria o tópico (`Alinhamento-Ecossistema-B2B.md` §3.5 e §3.15).
6. **Mudança no login:** conta cadastrada com senha temporária recebe `403 ERR-AUTH-011` (sem token) até trocar a senha pelo EP-16; com a senha temporária vencida, `401 ERR-AUTH-001`. É o único código novo do catálogo.
7. **Configuração:** `TEMP_PASSWORD_TTL_HOURS` (1 a 168 horas; padrão 72; valor inválido impede a subida).
8. **Instruções ao script dos DBAs (ambiente AWS):** a migração `AddUserProvisioning` não é aplicada pela aplicação lá. Aplicar `Docs/DDL-AWS-AddUserProvisioning.sql` **antes** de subir a versão nova:
   - roda no schema do serviço (o `search_path` do `DB_SCHEMA`), numa transação; nomes sem qualificar;
   - é idempotente: rodar duas vezes termina sem erro e sem diferença de esquema (`IF NOT EXISTS`, `DROP CONSTRAINT IF EXISTS` e `ON CONFLICT DO NOTHING` no `__EFMigrationsHistory`);
   - não cria `identity_app` nem faz `GRANT`: os privilégios atuais já cobrem as tabelas alteradas;
   - o que faz: duas colunas em `user_account` com o CHECK de coerência, três tipos novos em `auth_audit_log.event_type`, o tópico `usuario_cadastrado` em `outbox_message.topic` e a permissão `usuario:criar` no papel `GROUP_MANAGER`;
   - o `DROP`/`ADD` dos CHECKs pede uma trava breve nas tabelas; em tabela de auditoria muito grande, usar `NOT VALID` e depois `VALIDATE CONSTRAINT`;
   - conferência: `SELECT permissions FROM role WHERE name = 'GROUP_MANAGER'` deve conter `usuario:criar`, e `__EFMigrationsHistory` deve ter a linha `..._AddUserProvisioning`.
9. **Pendência de infraestrutura:** confirmar que a regra do ALB da AWS encaminha `/api/v1/tenants/*` (o novo EP-15 está sob esse prefixo). Efeito de reverter o código depois do esquema novo: conta com troca pendente entra sem troca forçada.
10. **Fora do escopo:** edição, remoção, recuperação de senha esquecida, registo público e criação de grupos econômicos (esta última passou a existir na NEW-10, §3.6).

### 3.6 Carga das contas de teste pela API e contas de serviço criadas na subida (NEW-10)
**Origem:** pedido de carga das personas de teste no ambiente de integração sem SQL manual pelos DBAs.

**Resposta:**
1. **Primeiro admin (D-32):** na subida, se não existir `PLATFORM_ADMIN` e as variáveis `PLATFORM_ADMIN_BOOTSTRAP_EMAIL` e `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH` (opcional: `PLATFORM_ADMIN_BOOTSTRAP_NAME`) estiverem definidas, o serviço cria uma conta `PLATFORM_ADMIN`. O hash vem do subcomando `hash-password` da imagem (`docker run --rm -i <imagem> hash-password`, senha pela entrada padrão). **Só o ambiente "integracao" da AWS liga o admin**; a equipe escreve as variáveis por SSM (workflow `identity-bootstrap-env`) num bloco temporário do `.env.usuarios` do `usuarios-service` (mecanismo confirmado, Q-185 respondida no registo: `env_file` do docker compose e bloco temporário por SSM; README, "Escrever e remover as variáveis na AWS") e **elas são removidas depois de confirmar o admin**. Valores com `$` vão entre aspas simples. Nenhum valor real em arquivo versionado.
2. **Rotas novas (D-33):** `POST /api/v1/economic-groups` (EP-19), `POST /api/v1/platform/users` (EP-20) e `POST /api/v1/platform/users/{user_id}/temporary-password` (EP-21), só `PLATFORM_ADMIN`, sem evento e sem migração (contratos em `/openapi.json` e em `Alinhamento-Ecossistema-B2B.md` §3.16).
3. **Carga das personas:** só por API, na ordem grupo (EP-19), tenants (EP-06), usuários (EP-15), vínculo do comprador na filial (EP-07) e troca de senha (EP-16). Existe a coleção `Docs/postman-carga-contas-teste.json`, com retomada por variáveis do Postman e parada com mensagem num `409` sem o id; e-mails, senhas e ids ficam em variáveis locais vazias no arquivo. Os ids das personas passam a ser gerados pelo serviço, não são mais os do seed.
4. **Contas de serviço (D-35, revê a D-2 da D-34):** não há rota. As contas `order-service` e `catalog-service` são criadas pelo próprio serviço **na subida**, a partir de `SERVICE_ACCOUNT_BOOTSTRAP_<n>_*`, só no ambiente "integracao" da AWS, depois da carga (os ids reais de tenant só existem depois). Aos DBAs fica um pedido único de `REVOKE` depois do uso. Variáveis: `SERVICE_ACCOUNT_BOOTSTRAP_<n>_CLIENT_ID`, `_TENANT_ID`, `_ROLE_ID` e `_SECRET_HASH` (`<n>` a partir de 1; hash Argon2id gerado com `hash-password`). Procedimento resumido, executado pela equipe depois da confirmação final da pessoa (detalhes no README, "Contas de serviço criadas na subida"):
   1. rodada 1: variáveis do admin e subida;
   2. rodada 1: carga pela API, guardando os ids reais de grupo e tenants;
   3. rodada 2: variáveis das contas com os ids reais de tenant e de papel, e reinício (o log mostra `criada` para cada `client_id`);
   4. conferência pelo `POST /api/v1/auth/token` com cada segredo;
   5. remoção de todas as variáveis de bootstrap;
   6. pedido aos DBAs: `REVOKE INSERT, UPDATE ON usuarios.service_account FROM svc_usuarios`.

   A rotina grava com a role de login, limitada ao tenant de cada conta. Sem permissão de `INSERT`, ou com uma role que ignora a RLS (superusuária ou dona das tabelas, como na VPS e no compose local), ela só registra o desfecho e o serviço sobe, sem criar nada. **O que as outras equipes recebem:** o `client_id` e o tenant de cada conta, publicados aqui depois da rodada 2; **nunca o segredo nem o hash**, que ficam só no arquivo local da equipe. Nenhum valor real neste documento.
5. **`produtos:criar` no `BUYER_OPERATOR` (D-34 / D-5):** **fica fora desta UT**, decidido pela pessoa. Nenhum papel muda. A equipe de Produtos continua com o contrato do §3.1.
6. **O que a carga deixa de fora:** contas de suporte (`SUPPORT_AGENT`; o fornecedor entra só como `SUPPLIER_SALES`), editar, suspender ou listar grupos, promover conta existente, editar ou remover usuários e criar contas de serviço pela API.
7. **Roteamento no gateway:** a regra dos prefixos `/api/v1/economic-groups` e `/api/v1/platform/` foi aplicada pela infraestrutura nos dois gateways e conferida na AWS (`Alinhamento-Ecossistema-B2B.md` §3.16).
8. **Ids publicados do ambiente de integração (AWS), criados em 2026-12-07.** Só identificadores; nenhum segredo, hash, senha nem dado pessoal. Os ids das personas são gerados pelo serviço e **não** são os do seed-demo: use estes.

   | Item | Valor |
   |---|---|
   | Grupo econômico | `01a252e8-8ec3-7171-9a0d-95d2c351492c` |
   | Tenant matriz (`BUYER`, `SUPPLIER`, `TENANT_ADMIN`) | `01a252e8-916d-744b-b6bf-d228c4f2a53e` |
   | Tenant filial (`BUYER`) | `01a252e8-941f-778c-a344-2ad17f8dd09e` |
   | Tenant transportadora (`CARRIER`) | `01a252e8-96bc-7a41-af46-0a68654a42ab` |
   | Papel `BUYER_OPERATOR` | `01900000-0000-7000-8000-000000000001` |
   | Papel `SUPPLIER_SALES` | `01900000-0000-7000-8000-000000000002` |
   | Papel `CARRIER_DISPATCHER` | `01900000-0000-7000-8000-000000000003` |
   | Papel `GROUP_MANAGER` | `01900000-0000-7000-8000-000000000004` |

   **Contas de serviço** (token pelo `POST /api/v1/auth/token`, `grant_type=client_credentials`; o segredo é entregue por canal privado, **nunca aqui**):

   | `client_id` | Tenant | Papel | Escopo ativo no token |
   |---|---|---|---|
   | `order-service` | matriz (`01a252e8-916d-744b-b6bf-d228c4f2a53e`) | `BUYER_OPERATOR` | `BUYER` |
   | `catalog-service` | matriz (`01a252e8-916d-744b-b6bf-d228c4f2a53e`) | `SUPPLIER_SALES` | `SUPPLIER` |

   As contas foram criadas pela rotina da subida (log `criada` nos dois `client_id`) e conferidas com um token de 900 s (`token_use=service`, sem refresh token). As variáveis de bootstrap (admin e contas) já foram removidas do ambiente e o serviço sobe sem elas. Os e-mails de função das personas de teste (administrador, vendedor, comprador e transportador) existem no grupo acima, com senha definitiva guardada só com a equipe; a empresa em `public.empresa` segue na #40.

### 3.7 Empresas para os outros serviços por evento de estado completo (NEW-12, EV-06 `empresa_atualizada`)
**Origem:** Identity#40 e BDSD#25/#27: os serviços com FK para `public.empresa` precisam da empresa, e a tabela está vazia.

**Resposta:**
1. **Decisão (D-37, revoga a D-36):** o `Identity-Service` **não escreve no schema de nenhum outro serviço**. A sincronização para `public.empresa` (feature 003, ADR-16) foi abandonada sem publicação; o `REVOKE` do `GRANT` da migration 015 foi pedido na BDSD#27.
2. **O que o Identity entrega:** o evento **EV-06 `empresa_atualizada`**, com o estado completo do tenant (id, grupo, CNPJ, razão social completa, tipo, coordenadas, status e todos os escopos com `is_active`), publicado na criação, na suspensão e na **reativação** (que antes não tinha evento), e uma **carga inicial** com um evento por tenant existente. Contrato completo, regras de consumo (upsert por `tenant_id`, versão por `updated_at`, deduplicação por `event_id`, ordem não garantida, `context_jws` de 300 s tratado como estado) e o mapeamento sugerido para `empresa`/`empresa_perfil` em `Alinhamento-Ecossistema-B2B.md` §3.17.
3. **Quem forma a cópia:** um serviço consumidor, do lado de quem tem o schema `public`. A escolha do consumidor dono está perguntada na BDSD#27; o Identity não cria consumidor. EV-01 e EV-02 seguem iguais para quem já os consome.
4. **Operação:** executada pela equipe do Identity, só no ambiente "integracao" da AWS e só depois da confirmação final da pessoa (D-35), na ordem obrigatória: (1) DDL dos DBAs; (2) imagem nova com `EMPRESA_EVENT_ENABLED` desligado; (3) tópico compactado criado pela infraestrutura; (4) `EMPRESA_EVENT_ENABLED=true`; (5) carga inicial uma vez (`EMPRESA_EVENT_INITIAL_LOAD=true`) e remoção da variável.

**Texto-base do pedido à infraestrutura** (issue do kit de infraestrutura; publicar só depois da confirmação final da pessoa):

> O `Identity-Service` vai publicar um evento novo, `empresa_atualizada` (EV-06), com o estado completo de cada empresa, chave `tenant_id`. Pedimos a criação do tópico **compactado por chave**, nos ambientes onde o Identity publica (AWS "integracao" primeiro), **antes** de ligarmos a publicação:
>
> ```bash
> rpk topic create empresa_atualizada -p 3 -r 3 -c cleanup.policy=compact
> ```
>
> (No ambiente local de uma réplica, `-r 1`.) Se o tópico não existir quando ligarmos, o broker pode criá-lo sozinho **sem** compactação, e um consumidor novo deixaria de ver o último estado de cada empresa. Por favor, também acrescentem a linha ao `scripts/init_topics.sh`. Avisem nesta issue quando estiver criado; só então ligamos o evento.

**Texto-base do pedido aos DBAs** (BDSD; publicar só depois da confirmação final da pessoa):

> Pedimos a aplicação do script `Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql` do `Identity-Service` no schema `usuarios` da AWS "integracao", **antes** do deploy da versão nova (com `AUTO_MIGRATE=false`, uma migração pendente impede a subida). O script é idempotente e roda numa transação: só troca a restrição `ck_outbox_message_topic` da tabela `outbox_message` para aceitar o tópico `empresa_atualizada` (6 valores no total) e registra a migração `AddEmpresaAtualizadaTopic` no `__EFMigrationsHistory`. Nenhuma tabela, coluna ou privilégio novo; rodar duas vezes é seguro. Avisem quando aplicado.

### 3.3 Observação de Execução da Suíte de Testes (QA §4.2)

- **Requisitos para `dotnet test --configuration Release`:** A suíte de testes de integração e aceitação utiliza **Testcontainers** (PostgreSQL e Redis), exigindo o CLI `docker` acessível no `PATH` e o daemon Docker ativo.
- **Execução limpa de portas:** Caso a variável `ASPNETCORE_HTTP_PORTS` esteja exportada no shell (por exemplo em sessões compartilhadas), limpe-a antes de rodar os testes (`unset ASPNETCORE_HTTP_PORTS` no Linux/macOS ou `Remove-Item Env:ASPNETCORE_HTTP_PORTS -ErrorAction SilentlyContinue` no PowerShell) para evitar conflito de porta no `WebApplication` embutido dos testes.

