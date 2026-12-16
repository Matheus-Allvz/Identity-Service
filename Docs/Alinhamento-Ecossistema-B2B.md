# Diretriz de Alinhamento e Contratos do Ecossistema B2B: Identity-Service e Microsserviços

> **Documento Oficial de Arquitetura e Contratos Inter-Equipes**  
> **Serviço Responsável:** `Identity-Service` (Grupo 1 / Equipe A — Autenticação e Multi-Tenancy)  
> **Destinatários:**  
> - **Equipe 9 (Infraestrutura e DevOps):** `Printf-PedroCardoso/portal-b2b-kit-infra`  
> - **Grupo 2 (Produtos e Fornecimentos):** `davicalvarenga/Sistema-MicServ-SD`  
> - **Grupo 8 (QA e Negociação):** `AmandaBfa/AED---Processo-e-Artefato-SD-`  
> - Demais equipes de microsserviços de domínio (`Demanda`, `Mercado`, `Pedidos`, `Logística`, `Transportadoras`)  
> **Data de Emissão:** 2026-11-02 · **Estado:** Homologado pelo PO (Matheus Alves)

---

## 1. Princípio Diretor de Alinhamento Arquitetural

O Portal de Comércio B2B constitui uma plataforma distribuída de alta criticidade orientada a eventos e microsserviços integrados via API Gateway (tráfego síncrono norte-sul) e Apache Kafka / Redpanda (tráfego assíncrono leste-oeste). Neste ecossistema, o **`Identity-Service`** atua como a autoridade central de identidade, autenticação, controle de acesso e governança de organizações multi-tenant.

A diretriz estabelecida pela liderança técnica e pelo Product Owner (**Matheus Alves**) define o seguinte princípio orientador:

> *"Preservaremos integralmente o modelo arquitetural e os contratos especificados para o `Identity-Service`, solicitando a adaptação correspondente aos projetos parceiros de infraestrutura e serviços de domínio, exceto nos pontos onde a decisão tomada pelo ecossistema configure aperfeiçoamento técnico ou correção justificada."*

### 1.1. Por que o modelo do `Identity-Service` é preservado como o padrão oficial

O modelo arquitetural do `Identity-Service` não representa uma escolha arbitrária, mas a solução robusta para requisitos complexos de comércio B2B que os protótipos iniciais do kit de infraestrutura não cobriam:

1. **Assinatura Assimétrica (RS256) e JWKS (`/.well-known/jwks.json`):**
   O uso de chaves simétricas (HMAC-SHA256) com segredo compartilhado (`JWT_SECRET_KEY`), adotado preliminarmente no `portal-b2b-kit-infra`, viola as premissas fundamentais de segurança em microsserviços. Como apontado pelo próprio Grupo 2 no seu **ADR-012**, qualquer serviço em posse do segredo simétrico pode forjar tokens JWT arbitrários com privilégios de qualquer empresa ou usuário. A criptografia assimétrica RSA-2048 (RS256) com publicação de chave pública via JWKS elimina o compartilhamento de segredos de escrita, permitindo validação stateless irrefutável em todos os nós da rede.

2. **Hierarquia Multi-CNPJ e Modelagem de Grupo Econômico:**
   Grandes participantes do agronegócio e atacado operam sob holdings e grupos econômicos que controlam múltiplas filiais e subsidiárias com CNPJs distintos. O `Identity-Service` modela essa realidade através da hierarquia `economic_group` $\rightarrow$ `tenant` (CNPJ) $\rightarrow$ `tenant_scope`, permitindo gestão consolidada sem duplicação de cadastros de operadores.

3. **Resolução da Pendência P-31 / Issue #13 (Múltiplos Perfis Simultâneos):**
   O Grupo 2 formalizou a **Pendência P-31** (`docs/relatorio-tecnico.md`), alertando que no banco de dados do kit de infraestrutura as tabelas `empresa` e `usuario` suportavam apenas um único `tipo` e um único `perfil` (`comprador`, `fornecedor` ou `transportadora`). Na operação real do Portal B2B, uma cooperativa agrícola ou grande distribuidor atua **simultaneamente como compradora de insumos, fornecedora de grãos e prestadora de frete**. O `Identity-Service` resolve essa pendência estrutural através de múltiplos registros em `tenant_scope` e da mecânica de **troca explícita de contexto (`POST /api/v1/auth/switch-context`)**, onde o usuário seleciona em qual escopo operacional ativo (`BUYER`, `SUPPLIER`, `CARRIER`, `TENANT_ADMIN`) deseja emitir ordens.

4. **Isolamento de Dados em 4 Camadas e PostgreSQL RLS:**
   O `Identity-Service` garante que o acesso a dados multi-tenant seja restringido não apenas na aplicação, mas diretamente no SGBD PostgreSQL através de *Row-Level Security* (`FORCE ROW LEVEL SECURITY`) executado sob a role restrita `identity_app`, prevenindo vazamentos lógicos entre concorrentes de mercado.

5. **Revogação Imediata via Denylist em Redis:**
   O desacoplamento *stateless* do JWT é complementado por uma denylist distribuída em Redis (`denylist:jti`, `denylist:user`, `denylist:tenant`), garantindo que suspensões judiciais de CNPJs ou comprometimentos de credenciais encerrem o acesso imediatamente em todos os serviços consumidores sem sobrecarregar a base relacional.

6. **Resolução da Pendência P-12 / Issue #2 (Contrato do Evento `empresa_cadastrada` e `context_jws`):**
   O Grupo 2 e os serviços consumidores necessitam de dados completos da empresa para suas projeções locais (`empresas_conhecidas`). O `Identity-Service` formaliza o payload de `EV-01: empresa_cadastrada` e propaga nos cabeçalhos Kafka a assinatura criptográfica `context_jws`, assegurando proveniência e integridade leste-oeste auditável.

---

## 2. Matriz de Decisões Técnicas sobre as 12 Divergências do Ecossistema

A tabela a seguir consolida o posicionamento oficial para cada uma das 12 divergências identificadas entre o `Identity-Service` e o ecossistema (`portal-b2b-kit-infra`, `Sistema-MicServ-SD` e `AED---Processo-e-Artefato-SD-`):

| ID | Área Técnica | Especificação `Identity-Service` | Padrão Inicial do Ecossistema | Decisão Arquitetural | Ação Requerida das Equipes |
|---|---|---|---|---|---|
| **D-ECO-01** | Roteamento no API Gateway | Rotas `/api/v1/auth/*`, `/api/v1/tenants/*`, `/api/v1/users/*`, `/.well-known/jwks.json` na porta 8080. | Nginx só roteava `/api/v1/usuarios/*` para `app1/2-usuarios:8101`. | **Preservar Identity + Solicitar Nginx.** O Gateway DEVE rotear as URLs padronizadas do Identity. | **Equipe 9:** Atualizar `gateway/common_routes.conf` e `nginx.conf`. |
| **D-ECO-02** | Cache e Denylist (Redis) | Dependência mandatória de Redis 7.4.6 para revogação imediata (*fail-closed*). | Sem container Redis no `docker-compose.yml` da infraestrutura. | **Preservar Identity + Solicitar Container.** O ecossistema adota Redis para revogação distribuída. | **Equipe 9:** Adicionar container `redis:7.4.6-alpine` ao Compose oficial. |
| **D-ECO-03** | Algoritmo de Assinatura JWT | Assinatura assimétrica RS256 com exposição de chaves via JWKS. | Segredo simétrico compartilhado HS256 (`JWT_SECRET_KEY`). | **Preservar Identity + Fornecer Validador.** Elimina o risco de forja de tokens apontado no ADR-012 do Grupo 2. | **Equipes 2, 8 e 9:** Atualizar `services/common/auth.py` com snippet JWKS fornecido. |
| **D-ECO-04** | Claims JWT e Multi-Perfil (P-31) | Claims `sub`, `tenant_id`, `group_id`, `active_scope`, `view_mode`, `roles`, `permissions`, `act`. | Claims `sub`, `empresaId`, `perfil`, `type`. Apenas 1 perfil fixo. | **Preservar Identity + Mapear Equivalências.** O ecossistema adota o fluxo de `switch-context` e consome as claims oficiais. | **Grupos 2 e 8:** Mapear claims do token no middleware de autorização dos serviços. |
| **D-ECO-05** | Eventos Kafka e `context_jws` (P-12) | 4 tópicos (`empresa_cadastrada`, `tenant_bloqueado`, `usuario_bloqueado`, `sessao_comprometida`) com `context_jws` em header. | Somente `empresa_cadastrada` provisionado no `init_topics.sh`. Payload sem perfis múltiplos. | **Preservar Identity + Provisionar Tópicos.** Formalizar o contrato de `empresa_cadastrada` e criar tópicos de segurança. | **Equipe 9:** Atualizar `init_topics.sh`. **Grupo 2:** Consumir payload rico de `empresa_cadastrada`. |
| **D-ECO-06** | Banco de Dados e Bug K1 | PostgreSQL com schema gerenciado pelo Identity, role `identity_app` e RLS ativa. | `01-init.sql` com bug K1 (`GRANT` antes de `CREATE TABLE`) e permissão negada. | **Preservar Identity + Orientar Correção K1.** O Identity aplica suas migrações e instrui o fix no kit. | **Equipe 9:** Corrigir `01-init.sql` com `ALTER DEFAULT PRIVILEGES`. |
| **D-ECO-07** | Formato de Erro HTTP | RFC 9457 com 6 campos canônicos (`type`, `title`, `status`, `code`, `detail`, `correlation_id`). | RFC 7807 heterogênea (`codigo`, `correlationId`, `timestamp`). | **Preservar RFC 9457.** RFC 9457 é a evolução oficial da RFC 7807 (IETF standard). | **Todas as equipes:** Alinhar tratamento de exceções em `application/problem+json`. |
| **D-ECO-08** | Formato do `X-Correlation-Id` | Exige formato UUID canônico de 36 caracteres com hífens (`Guid.TryParseExact(val, "D")`). | Nginx gerava `$request_id` (32 caracteres hexadecimais sem hífens). | **Solicitar Ajuste no Gateway / Clientes.** Garantir envio de UUID formatado para preservar rastreabilidade. | **Equipe 9:** Configurar Nginx para preservar header enviado ou gerar UUID com hífens. |
| **D-ECO-09** | Endpoints de Identidade vs CRUD | Foco em Autenticação, Contexto, Governança de Tenants e Membros. | Boilerplate com endpoints CRUD básicos `/api/v1/usuarios/usuarios`. | **Preservar Identity.** O gerenciamento de membros ocorre via `POST /api/v1/tenants/{id}/members`. | **Frontend / QA:** Adequar jornadas de teste ao fluxo corporativo do Identity. |
| **D-ECO-10** | Endpoints de Observabilidade | Núcleo focado no domínio; métricas e readiness expostas na camada de hosting. | Endpoints `/health`, `/health/ready`, `/metrics` exigidos no container. | **Melhoria Incorporada.** O Identity expõe endpoints operacionais no pipeline de hosting. | **Equipe 1 (Identity):** Garantir `GET /health` e `/metrics` no runtime de implantação. |
| **D-ECO-11** | Pool de Conexões no PostgreSQL | Npgsql com connection pooling configurável. | Limite estrito de 5 conexões por réplica (cota global de 100). | **Melhoria Incorporada.** Fixar `Maximum Pool Size=5` na string de conexão do serviço. | **Equipe 1 (Identity):** Configurar `Maximum Pool Size=5` no perfil de produção. |
| **D-ECO-12** | Modelo de Dados Relacional | 10 tabelas relacionais (`UUIDv7`, integridade referencial, histórico). | 4 tabelas simples com chave `VARCHAR(64)` no schema `usuarios`. | **Preservar Identity.** Isolamento *Schema-per-Service* garante autonomia das tabelas internas. | **Equipe 9:** Assegurar que o schema `usuarios` seja de posse exclusiva do Identity. |

---

## 3. Especificação Detalhada das Solicitações e Contratos Inter-Equipes

### 3.1. D-ECO-01: Rotas e Roteamento no Nginx Gateway (`portal-b2b-kit-infra`)

O API Gateway oficial Nginx atualmente intercepta apenas `/api/v1/usuarios/*`. Para habilitar a comunicação dos frontends e testes com a autoridade de autenticação, a **Equipe 9** deve aplicar o seguinte ajuste nos arquivos de configuração do Gateway:

#### A. Ajuste em `gateway/nginx.conf`
Definir o bloco upstream apontando para as réplicas do `Identity-Service` (porta padrão `8080`):

```nginx
upstream usuarios_backend {
    server app1-usuarios:8080 max_fails=3 fail_timeout=10s;
    server app2-usuarios:8080 max_fails=3 fail_timeout=10s;
    keepalive 32;
}
```

#### B. Ajuste em `gateway/common_routes.conf`
Adicionar os blocos de proxy para as rotas canônicas do serviço:

```nginx
# ==============================================================================
# Roteamento Oficial: Identity-Service (Autenticação, Governança e JWKS)
# ==============================================================================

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

# 3. Governança de Estado de Usuários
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

---

### 3.2. D-ECO-02: Container Redis no `docker-compose.yml` (`portal-b2b-kit-infra`)

Para suportar o mecanismo de revogação imediata de tokens (*Token Denylist*) e bloqueio distribuído de sessões, a **Equipe 9** deve incluir o serviço Redis no `docker-compose.yml` principal:

```yaml
  redis:
    image: redis:7.4.6-alpine
    container_name: portal-b2b-redis
    restart: unless-stopped
    ports:
      - "6379:6379"
    command: >
      redis-server 
      --appendonly yes 
      --maxmemory 256mb 
      --maxmemory-policy volatile-lru
    volumes:
      - redis_data:/data
    networks:
      - portal-b2b-network
    healthcheck:
      test: ["CMD", "redis-cli", "ping"]
      interval: 5s
      timeout: 3s
      retries: 5
      start_period: 5s

volumes:
  redis_data:
    driver: local
```

*Configuração das Aplicações:* Disponibilizar para o `Identity-Service` e demais serviços a variável de ambiente:
```env
REDIS_CONNECTION_STRING=redis:6379
```

---

### 3.3. D-ECO-03: Validação de Tokens JWT via RS256 e JWKS

Para erradicar a vulnerabilidade de tokens forjados (**ADR-012** do Grupo 2), todos os microsserviços do ecossistema devem validar o JWT utilizando a chave pública disponibilizada em `GET /.well-known/jwks.json`.

> **Caminho recomendado (QW-03):** use os validadores prontos em [`Docs/sdks/`](sdks/README.md) — `b2b_auth_fastapi.py` (Python/FastAPI), `B2bAuthMiddleware.cs` (ASP.NET Core), `auth-middleware.ts` (Node/Express) e `jwt_validator.go` (Go). Cada um é um ficheiro único que valida RS256 + `iss` + `aud` + `exp` com cache de JWKS, expõe o contexto tipado e guardas de permissão e escopo, e responde erros em RFC 9457 com os códigos reais do catálogo (`ERR-AUTH-002` e `ERR-CTX-007`). O exemplo abaixo fica como referência histórica do raciocínio; em caso de divergência, vale o SDK.

Abaixo apresenta-se a implementação em Python com `PyJWKClient` / `PyJWT`, pronta para ser incorporada ao arquivo `services/common/auth.py` do boilerplate oficial:

```python
"""
Módulo de Validação Criptográfica de Tokens JWT (RS256 + JWKS)
Substitui a validação simétrica HS256 por verificação assimétrica oficial.
Compatível com portal-b2b-kit-infra e serviços de domínio (Python 3.12 / FastAPI).
"""

import os
import logging
from typing import Dict, Any, List, Optional
import jwt
from jwt import PyJWKClient, PyJWKClientError, InvalidTokenError
from fastapi import HTTPException, Security, status
from fastapi.security import HTTPBearer, HTTPAuthorizationCredentials

logger = logging.getLogger("auth_middleware")

# Endereço interno do JWKS via Gateway ou direto no serviço de identidade
JWKS_URL = os.getenv("AUTH_JWKS_URL", "http://gateway:8080/.well-known/jwks.json")

# Cliente PyJWK com cache local automático de chaves públicas
jwks_client = PyJWKClient(
    JWKS_URL,
    cache_keys=True,
    max_cached_keys=10,
    cache_jwk_set=True,
    lifespan=3600,  # 1 hora de retenção em cache local
    headers={"User-Agent": "PortalB2B-Client/1.0"}
)

security = HTTPBearer()

def get_current_token_payload(credentials: HTTPAuthorizationCredentials = Security(security)) -> Dict[str, Any]:
    """
    Decodifica e valida o Access Token RS256 extraído do cabeçalho Authorization: Bearer.
    Lança HTTPException 401 caso o token seja inválido, esteja expirado ou tenha sido adulterado.
    """
    token = credentials.credentials
    try:
        # Recupera a chave pública RSA adequada com base no header 'kid' do token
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
            headers={"WWW-Authenticate": "Bearer error=\"invalid_token\", error_description=\"Token has expired\""}
        )
    except (PyJWKClientError, InvalidTokenError) as err:
        logger.error(f"Falha na validação do token JWT: {str(err)}")
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail={"code": "ERR-AUTH-002", "message": "Token ausente, inválido ou assinatura não reconhecida."},
            headers={"WWW-Authenticate": "Bearer error=\"invalid_token\""}
        )

def require_scope(allowed_scopes: List[str]):
    """
    Dependency do FastAPI para garantir que a requisição opera no escopo exigido.
    Exemplo: @app.post("/fornecimentos", dependencies=[Depends(require_scope(["SUPPLIER"]))])
    """
    def scope_checker(payload: Dict[str, Any] = Security(get_current_token_payload)):
        active_scope = payload.get("active_scope")
        if active_scope not in allowed_scopes:
            logger.warning(f"Acesso negado: escopo ativo '{active_scope}' não está em {allowed_scopes}")
            raise HTTPException(
                status_code=status.HTTP_403_FORBIDDEN,
                detail={"code": "ERR-CTX-007", "message": f"Escopo ativo '{active_scope}' não autorizado para este recurso."}
            )
        return payload
    return scope_checker
```

> [!NOTE]
> **SDK Oficial Pronto:** Para evitar código duplicado em cada serviço, utilize o SDK oficial pronto e testado em [`Docs/sdks/b2b_auth_fastapi.py`](sdks/b2b_auth_fastapi.py), que já encapsula a tipagem do contexto (`AuthContext`), validações de escopo e os códigos de erro canônicos da RFC 9457 (`ERR-AUTH-002` e `ERR-CTX-007`).

---

### 3.4. D-ECO-04: Estrutura de Claims JWT e Fluxo Multi-Escopo (Resolução P-31)

Para suportar empresas com múltiplos perfis simultâneos sem inconsistências de autorização, o `Identity-Service` adota a autenticação orientada a contexto ativo:

#### A. Tabela de Mapeamento de Claims para os Consumidores

| Claim JWT | Tipo | Significado no `Identity-Service` | Equivalente nos Consumidores | Observações para os Desenvolvedores |
|---|---|---|---|---|
| `sub` | `string (UUID)` | ID do Usuário Autenticado | `usuario_id` / `sub` | Identificador único do indivíduo no sistema. |
| `tenant_id` | `string (UUID)` | ID do Tenant (CNPJ ativo) | `empresaId` / `empresa_id` | **Atenção:** Consumidores que liam `empresaId` devem mapear a partir de `tenant_id`. |
| `group_id` | `string (UUID)` | ID do Grupo Econômico | `grupo_economico_id` | Identifica a holding/matriz à qual o CNPJ pertence. |
| `active_scope` | `string` | Escopo Operacional Ativo | `perfil` | Valores padronizados: `BUYER`, `SUPPLIER`, `CARRIER`, `TENANT_ADMIN`. |
| `view_mode` | `string` | Modo de Visão Operacional | — | `SINGLE` (opera sobre 1 CNPJ) ou `MACRO_GROUP` (visão consolidada de holding). |
| `allowed_tenants` | `array[UUID]` | Tenants aos quais o token tem acesso | `empresas_autorizadas` | No modo `SINGLE`, contém `[tenant_id]`. No modo `MACRO_GROUP`, contém os CNPJs do grupo. |
| `roles` | `array[string]` | Papéis de negócio no escopo ativo | `perfis_detalhados` | Papéis funcionais (ex.: `COMMERCIAL_OFFICER`, `PURCHASING_ANALYST`). |
| `permissions` | `array[string]` | Permissões granulares | `permissoes` | Códigos canônicos no formato `<dominio>:<recurso>:<acao>` (ex.: `supply:offer:write`). |
| `act` | `object` | Contexto de Impersonation (RFC 8693) | — | Presente apenas em sessões de suporte/auditoria (`act.sub` = agente de suporte). |

#### B. Mecânica da Troca de Contexto (`POST /api/v1/auth/switch-context`)

1. **Passo 1 (Login Inicial):**  
   Ao chamar `POST /api/v1/auth/login`, o usuário autentica suas credenciais. O token inicial é emitido com `view_mode: "NONE"`, contendo na resposta a lista de todos os grupos econômicos, CNPJs e escopos autorizados para aquele operador. Esse token inicial **não possui permissão de escrita em microsserviços de negócio**, protegendo contra operações acidentais no CNPJ incorreto.
2. **Passo 2 (Seleção de CNPJ e Escopo Ativo):**  
   O frontend apresenta ao usuário a seleção de empresa e perfil. A aplicação chama `POST /api/v1/auth/switch-context` enviando:
   ```json
   {
     "target_tenant_id": "0194eb82-7000-7000-a000-000000000001",
     "target_scope": "SUPPLIER",
     "view_mode": "SINGLE"
   }
   ```
   O serviço valida se o usuário possui vínculo ativo com aquele CNPJ para o escopo `SUPPLIER`, revoga o `jti` anterior e emite um novo token pronto para uso contendo `tenant_id` e `active_scope: "SUPPLIER"`.
3. **Alternância Dinâmica:**  
   Se o mesmo usuário precisar emitir um lance de frete ou comprar insumos pela mesma empresa, basta invocar novamente o `switch-context` alternando para `CARRIER` ou `BUYER`. Não há necessidade de deslogar ou manter cadastros duplicados.

---

#### C. Login já contextualizado (opt-in, QW-01)

Clientes automatizados (suítes de QA, scripts de integração, frontends de tenant único) podem obter o token contextualizado **numa única chamada**. O `POST /api/v1/auth/login` aceita três campos opcionais:

| Campo | Tipo | Efeito |
| :--- | :--- | :--- |
| `target_tenant_id` + `target_scope` | UUID + escopo | Ativa esse tenant e escopo em `SINGLE`. Os dois vêm juntos ou nenhum |
| `auto_context` | boolean | Se `true` e o utilizador tiver exatamente um vínculo com exatamente um escopo, ativa-o. Com ambiguidade, **não é erro**: o login devolve o token padrão (`NONE`) |

```json
{
  "email": "admin@agrobrasil.com.br",
  "password": "<senha-recebida-do-admin>",
  "target_tenant_id": "01900000-0000-7000-8000-000000000010",
  "target_scope": "TENANT_ADMIN"
}
```

- **Resposta:** a mesma do login, com o `access_token` já em `view_mode: SINGLE` e um objeto `context` de forma idêntica ao do `switch-context`. O refresh token herda o contexto.
- **Retrocompatibilidade:** sem os campos novos, pedido e resposta são exatamente os de antes (`view_mode: NONE`, sem `context`). Nenhum cliente existente precisa de mudar.
- **Segurança:** as verificações são as mesmas do `switch-context` (vínculo, estado do tenant, escopo e papéis) e os erros também (`403 ERR-CTX-001`, `ERR-CTX-002`, `ERR-CTX-003`). As credenciais são sempre validadas primeiro. Com alvo explícito inválido o login falha por inteiro e nenhuma sessão é criada.
- **Limite:** `MACRO_GROUP` continua exclusivo do `switch-context`.

---
### 3.5. D-ECO-05: Contrato de Eventos Kafka e Assinatura `context_jws` (Resolução P-12)

#### A. Provisionamento de Tópicos em `scripts/init_topics.sh` (`portal-b2b-kit-infra`)
A Equipe 9 deve adicionar a criação dos 5 tópicos de governança emitidos pelo `Identity-Service` (o 5.º, `usuario_cadastrado`, vem da NEW-08, §3.15):

```bash
# ==============================================================================
# Tópicos de Identidade, Governança e Segurança (Identity-Service)
# ==============================================================================
rpk topic create empresa_cadastrada -p 3 -r 3
rpk topic create tenant_bloqueado -p 3 -r 3
rpk topic create usuario_bloqueado -p 3 -r 3
rpk topic create sessao_comprometida -p 3 -r 3
rpk topic create usuario_cadastrado -p 3 -r 3
```

#### B. Contrato Canônico Híbrido de `EV-01: empresa_cadastrada` (Resolução das Issues #28 e #29 do Grupo 2)
Quando uma nova empresa/filial é cadastrada via `POST /api/v1/tenants`, o evento publicado em `empresa_cadastrada` é gravado transacionalmente na tabela `outbox_message` pelo `EventOutbox.cs` e despachado ao barramento Kafka utilizando a **Arquitetura Híbrida de Máxima Interoperabilidade**:

**Chave da Mensagem (Kafka Key):** String do `tenant_id` em formato UUID canônico com hífens (ex.: `"0194eb82-7000-7000-a000-000000000001"`).

**Corpo da Mensagem (Payload JSON - Envelope Híbrido):**
O corpo da mensagem implementa o envelope canônico do Kit de Infraestrutura da turma (`camelCase`) contendo o objeto `payload`, além de manter compatibilidade direta com consumidores que leem propriedades no nível raiz:
```json
{
  "eventId": "0194eb82-7000-7000-b000-000000000001",
  "eventType": "empresa_cadastrada",
  "eventVersion": "1.0",
  "timestamp": "2026-11-18T12:00:00Z",
  "source": "identity-service",
  "correlationId": "0194eb82-7000-7000-9000-000000000099",
  "aggregateId": "0194eb82-7000-7000-a000-000000000001",
  "payload": {
    "tenantId": "0194eb82-7000-7000-a000-000000000001",
    "groupId": "0194eb82-7000-7000-9000-000000000001",
    "cnpj": "11222333000181",
    "legalName": "AgroBrasil Insumos e Fornecimentos S.A.",
    "branchType": "HQ",
    "geoLat": -12.971400,
    "geoLng": -38.501400,
    "status": "ACTIVE",
    "scopes": ["BUYER", "SUPPLIER", "TENANT_ADMIN"],
    "createdAt": "2026-11-18T12:00:00Z"
  },
  "tenant_id": "0194eb82-7000-7000-a000-000000000001",
  "group_id": "0194eb82-7000-7000-9000-000000000001",
  "cnpj": "11222333000181",
  "legal_name": "AgroBrasil Insumos e Fornecimentos S.A.",
  "branch_type": "HQ",
  "status": "ACTIVE"
}
```

> **Alinhamento do Enum `branch_type` (Issue #29):**
> O valor emitido para matriz é estritamente `"HQ"` (e `"BRANCH"` para filial), alinhando 1:1 com o enum C# `BranchType.cs` (`HQ`, `BRANCH`) e com a constraint relacional do banco (`CHECK (branch_type IN ('HQ', 'BRANCH'))`). A denominação `"HEADQUARTERS"` não é utilizada.

**Cabeçalhos da Mensagem (Kafka Headers de Rastreabilidade e Governança):**
Concomitantemente ao envelope JSON, os metadados de auditoria e segurança são transportados nos cabeçalhos nativos do Kafka:
- `event_id`: Identificador único do evento (UUIDv7).
- `tenant_id`: ID da empresa/tenant criada.
- `group_id`: ID da holding/grupo econômico.
- `initiator_user_id`: ID do usuário autenticado que originou a criação.
- `actor_user_id`: ID do operador em caso de suporte/impersonation (ou ausente).
- `acting_scope`: Escopo operacional do autor (`TENANT_ADMIN` ou `PLATFORM_ADMIN`).
- `correlation_id`: Identificador de correlação (`X-Correlation-Id`).
- `context_jws`: Assinatura criptográfica JWS RS256 de não-repúdio verificável via JWKS.

**Como Consumir (Interoperabilidade Total):**
- **Microsserviços que usam o Kit da Turma:** Leem diretamente `msg.value["payload"]["tenantId"]` ou mapeiam no DTO do kit com `camelCase`.
- **Microsserviços que usam Desserialização Plana:** Podem ler as propriedades diretas (`tenant_id`, `status`).
- **Roteadores e Tracing:** Acessam os cabeçalhos Kafka (`headers["correlation_id"]`, `headers["context_jws"]`) sem custo de parsing do corpo.
- `group_id`: ID do grupo econômico associado.
- `initiator_user_id`: ID do usuário que solicitou o cadastro.
- `actor_user_id`: ID do operador que realizou a ação (em caso de impersonation).
- `acting_scope`: Escopo em que a ação ocorreu (`TENANT_ADMIN` ou `PLATFORM_ADMIN`).
- `correlation_id`: Identificador de correlação ponta a ponta da transação HTTP original (`X-Correlation-Id`).
- `context_jws`: **Assinatura criptográfica JWS compacta (RS256)** gerada pelo `Identity-Service`, contendo os claims de contexto do evento. Os consumidores podem validar o `context_jws` com a chave pública do JWKS para garantir que a mensagem foi genuinamente emitida pelo serviço de identidade e não foi adulterada no barramento.

**Orientação para Consumidores que Utilizam Padrão Envelope (Issue #28):**
O `Identity-Service` publica o payload de negócio diretamente no corpo da mensagem Kafka (modelo *flat payload*), mantendo metadados de transporte nos headers nativos do Kafka. Consumidores que adotam um modelo interno baseado em envelope genérico (ex.: `{"eventId": ..., "payload": {...}}`):
1. **Consumo Direto (Recomendado):** Deserializar o corpo da mensagem diretamente na classe/modelo representativo do Tenant (`event_id`, `tenant_id`, `cnpj`, etc.).
2. **Adaptação de Envelope:** Caso o framework consumidor exija um envelope de eventos, preencha o envelope atribuindo a mensagem deserializada ao campo `payload` e lendo os metadados de rastreabilidade (`eventId`, `correlationId`) diretamente dos cabeçalhos do Kafka (`headers["event_id"]`, `headers["correlation_id"]`).

---

### 3.6. D-ECO-06: Isolamento de Banco de Dados, Role `identity_app` e Correção do Bug K1

O `Identity-Service` opera em conformidade com o padrão *Schema-per-Service* do ecossistema, isolando suas tabelas no PostgreSQL.

#### A. Modelo de Execução com Role `identity_app` e RLS
Ao inicializar a conexão no pool, a aplicação executa `SET ROLE identity_app` e injeta via `set_config`:
- `app.allowed_tenants`: Lista de tenants permitidos para leitura.
- `app.write_tenants`: Lista de tenants permitidos para inserção/atualização.

As políticas `FORCE ROW LEVEL SECURITY` ativas no PostgreSQL impedem que requisições malformadas ou falhas na aplicação acessem dados de outras organizações.

**Para os demais domínios (ADR-13, 2026-12-05):** o mesmo modelo vale para os bancos das outras equipes. O serviço valida o JWT e repassa as claims por transação (`SET LOCAL ROLE` + `set_config(..., true)`), e o banco aplica RLS por tenant. O banco não valida o token. Contrato de variáveis, modelos de role e de política, padrão de transação e testes: [`Guia-RLS-Contexto-Banco.md`](Guia-RLS-Contexto-Banco.md).

#### B. Orientação de Correção do Bug K1 no `01-init.sql` do Kit (`portal-b2b-kit-infra`)
O Grupo 2 relatou no achado **K1 / P-32** que os containers de serviço recebiam `permission denied` ao conectar no PostgreSQL. A causa raiz foi identificada no `database/01-init.sql` do kit de infraestrutura: os privilégios foram concedidos com `GRANT ALL ON ALL TABLES` **antes** que as tabelas fossem criadas pela role `portal_ddl`.

Para sanar este problema em todos os microsserviços, a Equipe 9 deve configurar os privilégios padrão (`ALTER DEFAULT PRIVILEGES`) para a role dona do schema DDL:

```sql
-- Correção definitiva no database/01-init.sql da infraestrutura:
ALTER DEFAULT PRIVILEGES FOR ROLE portal_ddl IN SCHEMA usuarios
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO svc_usuarios;

ALTER DEFAULT PRIVILEGES FOR ROLE portal_ddl IN SCHEMA usuarios
    GRANT USAGE, SELECT ON SEQUENCES TO svc_usuarios;
```

---

### 3.7. D-ECO-07: Padrão Oficial de Erros HTTP (RFC 9457)

O `Identity-Service` adota formalmente a **RFC 9457** (*Problem Details for HTTP APIs*, evolução normativa da RFC 7807) como o padrão estrito de comunicação de erros, utilizando o content-type `application/problem+json`.

Todas as respostas de erro contêm exatamente os 6 campos canônicos:

```json
{
  "type": "https://api.portalb2b.com.br/errors/ERR-AUTH-001",
  "title": "Credenciais inválidas",
  "status": 401,
  "code": "ERR-AUTH-001",
  "detail": "Credenciais inválidas",
  "correlation_id": "0194eb82-7000-7000-8000-000000000001"
}
```

*Recomendação para os Consumidores:* Os demais microsserviços e gateways devem interoperar tratando respostas de erro com deserialização estruturada deste envelope, utilizando o campo `code` para decisões programáticas e `correlation_id` para investigação em logs centralizados (Loki/Jaeger).

---

### 3.8. D-ECO-08: Rastreabilidade Distribuída e Formato do `X-Correlation-Id`

O `Identity-Service` valida e propaga o cabeçalho `X-Correlation-Id` utilizando a convenção canônica UUID de 36 caracteres com hífens (`Guid.TryParseExact(val, "D")`), registrando este identificador em todas as linhas de log estruturado, eventos de auditoria e mensagens do Kafka.

Solicita-se à **Equipe 9** que na configuração do Nginx Gateway:
1. Caso o cliente ou teste envie `X-Correlation-Id`, o Nginx preserve e repasse o valor exato recebido.
2. Caso o header esteja ausente, os testes integrados das equipes enviem sempre o cabeçalho preenchido no formato UUID com hífens (`00000000-0000-0000-0000-000000000000`) — caso contrário, o `Identity-Service` gerará um novo UUID v7 automaticamente (`PRS-52`).

---

### 3.9. D-ECO-09: Cache-Control HTTP e Política de Consulta ao JWKS

O endpoint público `/.well-known/jwks.json` expõe a chave pública RSA-2048 com cabeçalhos de cache agressivos para evitar sobrecarga na rede e garantir alta disponibilidade:
```http
Cache-Control: public, max-age=3600, stale-while-revalidate=86400
```
- **TTL Canônico:** 1 hora (`max-age=3600`), com tolerância de até 24 horas em caso de falha de conexão (`stale-while-revalidate=86400`).
- **Diretriz Arquitetural:** Os microsserviços consumidores **DEVEM** utilizar clientes com cache em memória (como o `PyJWKClient` com `lifespan=3600`), consultando o endpoint apenas na inicialização ou após expiração do TTL. Chamadas síncronas a cada requisição de usuário são consideradas anti-padrão grave.

---

### 3.10. D-ECO-10: Ferramenta de Diagnóstico de Token (`POST /api/v1/auth/introspect`)

Para auxiliar as equipes parceiras na depuração de JWTs durante o desenvolvimento local sem depender de bibliotecas externas complexas, o `Identity-Service` disponibiliza um endpoint de introspecção (RFC 7662):
- **URL:** `POST /api/v1/auth/introspect`
- **Cabeçalho de Aviso:** `X-B2B-Notice: Diagnostic-Only; Local JWKS caching required for production microservices`
- **Payload de Entrada:** `{"token": "<access_token>"}`
- **Diretriz de Uso:** Este endpoint é **exclusivo para diagnóstico e testes manuais**. Em microsserviços de produção e sob carga, a validação de tokens **DEVE** ocorrer obrigatoriamente de forma offline/local via assinatura RS256 e cache do JWKS.

---

### 3.11. D-ECO-11: Escopo e Permissões de Negócio para Gestão de Produtos (SUPPLIER e BUYER - F14/RF-01/RN-08/P-30 e Issue #27)

Conforme alinhamento pedagógico oficial chancelado pelo professor em 12/11/2026 (orientações F14 / RF-01 / RN-08 / P-30) e acordado com o Grupo 2 (`davicalvarenga/Sistema-MicServ-SD`):
- As rotas de mutação de catálogo (`POST`, `PUT`, `DELETE /api/v1/produtos`) aceitam **tanto o escopo `SUPPLIER` quanto o escopo `BUYER`** (`require_scope(["SUPPLIER", "BUYER"])`):
  - No ecossistema B2B, empresas atuando tanto como fornecedoras (produtores rurais, indústrias) quanto como compradoras (agroindústrias, cooperativas) possuem prerrogativa de cadastrar e gerenciar especificações de produtos.
  - O papel `BUYER_OPERATOR` (escopo `BUYER`) tem a permissão `produtos:criar` assegurada (além de `demanda:criar`, `demanda:listar`, `leilao:participar`, `pedido:visualizar`), habilitando o cadastro em `POST /api/v1/produtos`.
  - O papel `SUPPLIER_SALES` (escopo `SUPPLIER`) mantém a gestão de produtos e ofertas (`produtos:criar`, `fornecimento:publicar`, etc.).
- **Escopos Restritos:** Requisições de mutação em produtos originadas por escopos operacionais não autorizados retornam `HTTP 403 Forbidden` com código de erro semântico `PERFIL_NAO_PERMITIDO` (ou canônico RFC 9457 `ERR-CTX-007`):
  - `CARRIER`: Transportadoras operam estritamente fretes e logística, não cadastrando produtos no catálogo.
  - `TENANT_ADMIN`: Administradores de tenant exercem governança cadastral e de membros, não operando o catálogo de produtos diretamente.

---

### 3.12. D-ECO-12: Inspeção de Identidade (`GET /api/v1/auth/me`)

Para que frontends e microsserviços confirmem o contexto ativo sem decodificar Base64Url no cliente, o `Identity-Service` expõe uma rota de leitura pura, protegida por Bearer token:
- **URL:** `GET /api/v1/auth/me` (já coberta pelo prefixo `/api/v1/auth/` do gateway).
- **Entrada:** apenas `Authorization: Bearer <access_token>`. Aceita o token temporário (`view_mode: NONE`), o contextualizado e o de impersonation.
- **Saída (`200`, `Cache-Control: no-store`):**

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
  "jti": "019a4d3e-0000-7000-8000-000000000001",
  "iat": 1794866400,
  "exp": 1794867300
}
```

- **Erros:** `401 ERR-AUTH-002` (token ausente, inválido, expirado ou revogado), `403 ERR-AUTH-004` (utilizador suspenso), `403 ERR-CTX-002` (tenant bloqueado).
- **Diferença para o `introspect`:** `/auth/me` responde sobre o **próprio** token apresentado e passa pelas mesmas verificações de denylist das rotas protegidas; o `introspect` recebe um token de terceiros no corpo e é só para diagnóstico.
- **Diretriz de Uso:** adequado a frontends e a verificações pontuais. Microsserviços sob carga continuam a validar o token localmente via JWKS; não chame `/auth/me` a cada pedido.

---
### 3.13. D-ECO-13: Contrato OpenAPI 3.1 e Swagger UI

O contrato HTTP completo do `Identity-Service` está publicado em formato de máquina e navegável:
- **`GET /openapi.json`** — documento **OpenAPI 3.1.0** com todas as rotas, schemas de pedido e resposta, o schema `Problem` (RFC 9457) e os códigos `ERR-*` de cada operação. Importável com um clique no Postman e no Insomnia.
- **`GET /swagger`** — Swagger UI sobre o mesmo documento, com botão *Authorize* para colar o Bearer token.
- Ambas as rotas são anónimas. Podem ser desligadas num ambiente com `OPENAPI_ENABLED=false`.
- **Garantia de fidelidade:** um teste automatizado compara o conjunto `{método, path}` do documento com as rotas realmente mapeadas na aplicação e falha em qualquer divergência. O documento não fica desatualizado em silêncio.
- **Gateway:** as duas rotas ficam fora do prefixo `/api/v1/`. Só precisam de regra no gateway se a equipa quiser expô-las por ele; para consulta, basta o endereço público do serviço.

---
### 3.14. D-ECO-14: Autenticação Máquina a Máquina (`POST /api/v1/auth/token`)

Chamadas sem utilizador humano (um serviço a chamar outro, workers assíncronos, rotinas batch) usam o fluxo **OAuth 2.0 Client Credentials** (RFC 6749 §4.4). Cada serviço tem uma **conta de serviço** com `client_id`, segredo, um tenant e um papel.

```bash
curl -s -X POST https://identity.matheus-alves.dev/api/v1/auth/token \
  -d grant_type=client_credentials \
  -d client_id=order-service \
  -d client_secret='<segredo>'
```

```json
{ "access_token": "<JWT RS256>", "token_type": "Bearer", "expires_in": 900 }
```

- **Formas de envio:** `application/x-www-form-urlencoded` (padrão OAuth) ou `application/json`; credenciais no corpo ou em `Authorization: Basic base64(client_id:client_secret)`.
- **Sem refresh token:** o serviço guarda o token em memória e pede outro pouco antes dos 900 s. Não peça um token por requisição.
- **Claims:** as mesmas de um token `SINGLE` (`tenant_id`, `group_id`, `allowed_tenants`, `active_scope`, `roles`, `permissions`), com `sub` = id da conta de serviço, **mais** `client_id` e `token_use: "service"`, e **sem** `fid` nem `act`.
- **Validação nos consumidores:** nada muda. O token é RS256 com os mesmos `iss`, `aud` e JWKS, por isso os SDKs de [`Docs/sdks/`](sdks/README.md) já o aceitam. Para distinguir humano de serviço, leia `token_use` (ausente = utilizador).
- **Autorização:** o serviço recebe exatamente as permissões do papel configurado na conta. Não há permissão implícita por ser serviço.
- **Erros (RFC 9457, não o formato `{"error": ...}` do OAuth):** `400 ERR-VAL-001` (`grant_type` inválido ou credenciais ausentes), `401 ERR-AUTH-001` (cliente desconhecido, segredo errado ou conta suspensa, indistinguíveis), `403 ERR-CTX-002` (tenant suspenso), `403 ERR-CTX-003` (escopo inativo).
- **Limite deliberado:** o token de serviço **não** é aceite pelos endpoints protegidos do próprio `Identity-Service` (gestão de tenants, membros, troca de contexto). Serve para os microsserviços de negócio.
- **Revogação:** suspender a conta impede novas emissões e os tokens já emitidos expiram em até 15 minutos; suspender o tenant bloqueia de imediato pela denylist.
- **Provisionamento:** as contas são criadas administrativamente. No ambiente de demonstração existem `order-service` (papel `BUYER_OPERATOR` na Matriz) e `catalog-service` (papel `SUPPLIER_SALES` na Matriz), com o segredo igual à senha padrão das personas. Para uma conta do seu serviço, peça à equipa de identidade informando tenant e papel.

### 3.15. D-ECO-15: Cadastro de Usuário, Troca de Senha Obrigatória e Evento `usuario_cadastrado` (NEW-08)

Até aqui não havia forma de cadastrar uma pessoa pela API (usuários nasciam por seed ou SQL). A NEW-08 acrescenta três endpoints, um evento e **uma resposta nova no login**. Contratos completos em `GET /openapi.json`.

#### A. Endpoints novos

| Endpoint | Quem chama | Resumo |
|---|---|---|
| `POST /api/v1/tenants/{tenant_id}/users` (EP-15) | `PLATFORM_ADMIN`, ou `TENANT_ADMIN` com a permissão `usuario:criar` no tenant do path | Cria a conta **e** o vínculo ao tenant na mesma transação. `201` com `Location`, `Cache-Control: no-store` e a **senha temporária devolvida uma única vez** |
| `POST /api/v1/auth/change-password` (EP-16) | Anônimo (o `Authorization` é ignorado) | Troca a senha temporária por uma definitiva (`204`). Revoga todas as sessões da pessoa |
| `POST /api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password` (EP-17) | `PLATFORM_ADMIN`, ou `TENANT_ADMIN` com `usuario:criar` | Reemite a senha temporária de quem ainda não trocou (`200`, `no-store`). A anterior deixa de valer |

```bash
# EP-15: cadastrar (token TENANT_ADMIN do tenant)
curl -s -X POST "$IDENTITY_URL/api/v1/tenants/01900000-0000-7000-8000-000000000010/users" \
  -H "Authorization: Bearer $ADMIN_TOKEN" -H "Content-Type: application/json" \
  -d '{"email":"novo.usuario@agrobrasil.com.br","name":"Novo Usuário AgroBrasil","credential_mode":"TEMPORARY_PASSWORD","role_ids":["01900000-0000-7000-8000-000000000001"],"is_owner":false,"can_view_group":false}'
```

```json
{ "user_id": "<uuid>", "email": "novo.usuario@agrobrasil.com.br", "name": "Novo Usuário AgroBrasil", "status": "ACTIVE",
  "platform_role": "NONE", "must_change_password": true, "temporary_password": "<senha-temporaria>",
  "temporary_password_expires_at": "<ISO 8601 UTC, 72 h>", "member_id": "<uuid>", "tenant_id": "<uuid>",
  "is_owner": false, "can_view_group": false, "roles": ["BUYER_OPERATOR"], "created_at": "<ISO 8601 UTC>" }
```

- **Corpo do EP-15:** exatamente `email`, `name`, `credential_mode` (só `TEMPORARY_PASSWORD`; `EMAIL_INVITE` é reservado e recusado), `role_ids`, `is_owner`, `can_view_group`. Qualquer outra chave (inclusive `password`, `status`, `platform_role`) → `400 ERR-VAL-001`. O e-mail é aparado e normalizado para minúsculas.
- **A senha temporária** tem 20 caracteres, vale **72 horas** (configurável, ver §3.15.D) e é entregue à pessoa por quem cadastrou, por um canal seguro. O serviço não envia e-mail. A senha não aparece em log, auditoria nem evento.
- **Erros do EP-15:** `400 ERR-VAL-001`, `401 ERR-AUTH-002`, `403 ERR-CTX-007` (sem `usuario:criar`, outro tenant, escopo `BUYER` ou token de impersonation), `404 ERR-CTX-008` (tenant ou papel), `409 ERR-CTX-005` (e-mail já cadastrado), `422 ERR-VAL-003` (e-mail inválido) e `422 ERR-CTX-006` (papel incompatível com os escopos ativos do tenant). Nada é criado se qualquer passo falhar.
- **EP-16:** corpo exato `email`, `current_password`, `new_password` (política: 12 a 128 caracteres, com maiúscula, minúscula, dígito e especial; diferente da atual → senão `422 ERR-VAL-003`). Senha atual errada → `401 ERR-AUTH-001` e **conta no bloqueio de 5 tentativas**. Conta sem troca pendente ou com senha temporária vencida → `401 ERR-AUTH-001`, sem incrementar o contador. Conta suspensa com a senha certa → `403 ERR-AUTH-004`.
- **EP-17, os três casos de `403 ERR-CTX-007`:** (1) sem `usuario:criar`, de outro tenant, `BUYER` ou token de impersonation; (2) o alvo não tem vínculo ativo no tenant do path **ou tem vínculo em tenant de outro grupo** (o `TENANT_ADMIN` só reemite para quem pertence apenas ao seu grupo; o `PLATFORM_ADMIN` não tem essa restrição); (3) conta que já trocou a senha, ou suspensa. O `PLATFORM_ADMIN` recebe `404 ERR-CTX-008` quando tenant ou vínculo não existem. Conta `LOCKED` que cumpre as regras volta a `ACTIVE`.

#### B. Mudança no login (`POST /api/v1/auth/login`): `403 ERR-AUTH-011`

Quem foi cadastrado com senha temporária **não recebe token** até trocar a senha. Com a senha temporária **dentro da validade**, o login responde:

```json
{ "type": "https://identity.b2b.local/errors/ERR-AUTH-011", "title": "Troca de palavra-passe obrigatória",
  "status": 403, "code": "ERR-AUTH-011", "detail": "Troca de palavra-passe obrigatória", "correlation_id": "<uuid>" }
```

O cliente deve levar a pessoa ao `POST /api/v1/auth/change-password` e repetir o login. Com a senha temporária **vencida** a resposta é `401 ERR-AUTH-001` (peça a reemissão ao administrador). `ERR-AUTH-011` é o único código novo do catálogo. As demais respostas do login não mudam e contas já existentes não são afetadas.

Fluxo completo: **cadastrar (EP-15) → login `403 ERR-AUTH-011` → trocar a senha (EP-16, `204`) → login `200`**. Reemissão: EP-17 → a senha nova substitui a anterior.

#### C. Evento `usuario_cadastrado` (EV-05)

Publicado pela Outbox, na mesma transação do cadastro, no tópico **`usuario_cadastrado`** (3 partições, como os demais). Chave da mensagem: `user_id`. Mesmo envelope híbrido do EV-01 (§3.5): cada campo em `snake_case` na raiz e em `camelCase` (na raiz e dentro de `payload`), headers `event_id`, `tenant_id`, `group_id`, `initiator_user_id`, `acting_scope`, `correlation_id` e `context_jws` (RS256, verificável pelo JWKS).

| Campo (`snake_case` / `camelCase`) | Valor |
|---|---|
| `event_id` / `eventId` | UUIDv7 do evento |
| `user_id` / `userId` | Conta criada (também a chave da mensagem) |
| `tenant_id` / `tenantId` | Tenant do vínculo |
| `group_id` / `groupId` | Grupo do tenant |
| `created_by_user_id` / `createdByUserId` | Quem cadastrou |
| `created_at` / `createdAt` | ISO 8601 UTC |

**Sem e-mail, nome, senha nem papéis**: o consumidor que precisar de dados da pessoa consulta o `Identity-Service`. A entrega é *at-least-once*: deduplique por `event_id`. Consumir o evento é opcional.

#### D. Configuração e operação

- **`TEMP_PASSWORD_TTL_HOURS`** (variável de ambiente do `Identity-Service`): validade da senha temporária em horas, inteiro de **1 a 168**; ausente = **72**. Valor presente e inválido (`0`, `169`, texto, vazio) **impede a aplicação de subir**.
- **Permissão `usuario:criar`:** passa a existir no papel `GROUP_MANAGER` (catálogo de 18 permissões). Um token emitido antes da migração só ganha a permissão após novo login, troca de contexto ou refresh (no máximo 15 minutos).
- **Migração do banco:** na VPS (blue/green) a migração `AddUserProvisioning` é aplicada na subida do serviço e é só aditiva: a versão anterior continua funcionando com o esquema novo, então a migração pode ser aplicada antes de trocar o tráfego. **No ambiente AWS os DBAs aplicam o DDL**: entregar o script [`Docs/DDL-AWS-AddUserProvisioning.sql`](DDL-AWS-AddUserProvisioning.sql) (idempotente, em transação, no schema do serviço, sem `GRANT` nem criação de papel; rodar duas vezes é seguro). Aplicar **antes** de subir a versão nova.
- **`AUTO_MIGRATE` (migração na subida):** padrão `true` (aplica migrações pendentes ao subir: dev, testes, `docker-compose` e VPS). **No ambiente AWS use `AUTO_MIGRATE=false`**: o usuário da aplicação só tem DML e os DBAs aplicam o DDL. Com `false` o serviço nunca aplica migração: se o histórico (`__EFMigrationsHistory`) já cobre todas as migrações, sobe normalmente; se houver migração pendente ou o histórico não existir, **falha na subida** com mensagem listando as pendentes, sem tentar DDL. Com o esquema já migrado, nenhum DDL roda na subida em nenhum dos modos (a verificação é só de leitura). Valor diferente de `true`/`false`/`1`/`0` impede a subida.
- **Observabilidade no padrão da infraestrutura (NEW-09, interruptores desligados por padrão):** `METRICS_ENABLED=true` cria `GET /metrics` (anônima, **só rede interna**; não deve ser exposta pelo gateway nem pelo ALB) com `http_requests_total{service,method,path,status_code}` e `http_request_duration_seconds{service,method,path}` (`path` = template da rota, `unmatched` sem rota; `service` = `OTEL_SERVICE_NAME` (padrão `usuarios-service`)); `LOG_FORMAT=json` emite logs JSON com `correlationId`; com `OTEL_EXPORTER_OTLP_ENDPOINT` os IDs de trace seguem o formato do X-Ray. A rota fica fora do OpenAPI (RN-NEW09.7). Detalhes: `Docs/Observabilidade.md` §5.
- **Aviso às equipes consumidoras de eventos (D-30):** os eventos Kafka EV-01 a EV-05 passam a poder levar o header **`traceparent`** (W3C Trace Context, `00-<32 hex>-<16 hex>-<2 hex>`), presente só quando há trace ativo (exportação OTLP configurada) e ausente caso contrário. **É o único header novo**; os demais e o `context_jws` não mudam. Consumidores que validam o conjunto *exato* de headers (o texto original de `40` §6 dizia "nenhum outro") precisam aceitar `traceparent`; quem ignora headers desconhecidos não muda nada. Quem quiser continuar o trace pode usar esse valor como contexto pai.
- **Prontidão AWS (infra de 2026-12-06):** (a) *Health check*: a imagem inclui o script `healthcheck`, exposto também como `curl` e `wget` (GET `http://` simples, sai com `0` só em 2xx; sem pacote novo, portanto sem nova superfície para o Trivy), para o teste de `/health` de dentro do container. (b) *Kafka*: `KAFKA_SECURITY_PROTOCOL` (`PLAINTEXT`|`SSL`|`SASL_PLAINTEXT`|`SASL_SSL`), `KAFKA_SASL_MECHANISM` (`PLAIN`|`SCRAM-SHA-256`|`SCRAM-SHA-512`), `KAFKA_SASL_USERNAME`, `KAFKA_SASL_PASSWORD` e `KAFKA_SSL_CAFILE` (ex.: `/etc/portal-certs/ca.crt`); sem as variáveis nada muda, valor inválido ou combinação incompleta impede a subida, e a senha nunca vai para log. (c) *Banco*: `DB_SSLMODE` (ou `PGSSLMODE`) é respeitado no caminho `DB_HOST`. (d) *Schema*: com `DB_SCHEMA` definido e o schema inexistente, o serviço encerra na subida com `schema 'usuarios' não existe; aplicar o DDL dos DBAs`, sem tentar DDL.
- **Efeito do rollback de código:** se a versão anterior voltar com o esquema novo, a versão antiga ignora a troca pendente: uma conta cadastrada com senha temporária **entra normalmente, sem troca forçada**. Evite reverter o código depois de cadastrar pessoas, ou reemita as senhas depois.
- **Pendência de infraestrutura:** o Nginx já encaminha `/api/v1/auth`, `/api/v1/tenants` e `/api/v1/users` (§3.1). A regra do ALB da AWS para `/api/v1/tenants/*` **não está neste repositório** e precisa ser confirmada pela infraestrutura, porque o `POST /api/v1/tenants/{tenant_id}/users` está sob esse prefixo.

### 3.16. D-ECO-16: Primeiro Admin da Plataforma, Grupo Econômico e Contas da Plataforma (NEW-10)

Até aqui não havia forma de criar um grupo econômico nem uma conta `PLATFORM_ADMIN` pela API. A NEW-10 acrescenta **três rotas**, todas só para `PLATFORM_ADMIN`, e a criação do **primeiro admin na subida do serviço**. Nenhuma publica evento (EV-01 a EV-05 inalterados) e nenhuma exige migração. Contratos completos em `GET /openapi.json`.

| Endpoint | Quem chama | Resumo |
|---|---|---|
| `POST /api/v1/economic-groups` (EP-19) | `PLATFORM_ADMIN` | Cria o grupo (`name`, 2 a 160 caracteres). `201` com `group_id`. Nome repetido (sem diferenciar maiúsculas): `409 ERR-CTX-005` |
| `POST /api/v1/platform/users` (EP-20) | `PLATFORM_ADMIN` | Cria uma conta `PLATFORM_ADMIN` ou `SUPPORT_AGENT`, sem tenant, com senha temporária devolvida **uma única vez** (`201`, `no-store`). E-mail repetido: `409 ERR-CTX-005`; formato inválido: `422 ERR-VAL-003` |
| `POST /api/v1/platform/users/{user_id}/temporary-password` (EP-21) | `PLATFORM_ADMIN` | Reemite a senha temporária de conta da plataforma que ainda não trocou a senha (`200`, `no-store`). `404 ERR-CTX-008` se a conta não existe ou tem vínculo a tenant; `403 ERR-CTX-007` se já trocou ou está suspensa |

- **Quem pode chamar:** token de `PLATFORM_ADMIN` sem `act`. `SUPPORT_AGENT`, usuário comum e token de impersonation recebem `403 ERR-CTX-007`; sem token, `401 ERR-AUTH-002`. A troca da senha temporária de conta da plataforma usa o EP-16, que não depende de tenant.
- **Primeiro admin:** criado na subida a partir de variáveis de ambiente (e-mail e hash Argon2id da senha), só quando não há nenhum `PLATFORM_ADMIN` e só no ambiente "integracao" da AWS. As variáveis são removidas depois. Detalhes e comando de geração do hash em `README.md` ("Primeiro admin da plataforma").
- **Modelo de operação (D-33):** o admin geral cria a equipe da plataforma (EP-20), os grupos (EP-19) e os tenants (EP-06); em cada tenant cria o primeiro usuário com `GROUP_MANAGER` (EP-15), e daí o próprio tenant cadastra os seus.
- **Fora desta UT:** `produtos:criar` no papel `BUYER_OPERATOR` (D-34 / D-5, decidido pela pessoa; nenhum papel muda); evento de grupo; editar, suspender ou listar grupos; promover conta existente.
- **Contas de serviço da carga (D-35):** não há rota; são criadas pelo próprio serviço na subida, só no ambiente "integracao" da AWS. O procedimento em duas rodadas fica na documentação própria das contas de serviço (T-017).

**Regra de rota dos prefixos novos (infraestrutura; aplicada em 2026-12-07).** `/api/v1/economic-groups` e `/api/v1/platform/` não casavam com nenhuma regra do gateway e caíam no `location /`, que devolvia `200 "Portal B2B Gateway Ativo"`: as rotas novas não chegavam ao serviço fora do contêiner. A infraestrutura aplicou as regras no kit de infraestrutura (commit `471169f`, issue #2), nos dois gateways: `gateway/nginx.aws.conf` (AWS) e `gateway/common_routes.conf` (VPS e local). Pontos que **não podem mudar**:
- `/api/v1/economic-groups` é **caminho exato, sem barra no fim** (`location = /api/v1/economic-groups`). Um prefixo com barra faria o Nginx responder `301` à rota sem barra (o mesmo cuidado de `location /api/v1/users/`, ADR-12).
- `/api/v1/platform/` é **prefixo com barra no fim** e cobre `POST /api/v1/platform/users` e `POST /api/v1/platform/users/{user_id}/temporary-password`.

Texto da regra, no padrão das demais rotas do Identity (o do `gateway/common_routes.conf`; no `nginx.aws.conf` o `proxy_pass` usa `$upstream_usuarios`, como as vizinhas):

```nginx
# Grupos econômicos e equipe da plataforma (NEW-10, só PLATFORM_ADMIN)
location = /api/v1/economic-groups {
    proxy_pass http://usuarios_backend;
    proxy_hide_header X-Service-Name;
    add_header X-Service-Name "usuarios-service" always;
    add_header X-Correlation-Id $correlation_id_final always;
    add_header X-Served-By $upstream_addr always;
}

location /api/v1/platform/ {
    proxy_pass http://usuarios_backend;
    proxy_hide_header X-Service-Name;
    add_header X-Service-Name "usuarios-service" always;
    add_header X-Correlation-Id $correlation_id_final always;
    add_header X-Served-By $upstream_addr always;
}
```

**Como conferir.** Um `POST` sem token em cada caminho novo deve responder `401 ERR-AUTH-002` vindo do serviço (header `X-Service-Name: usuarios-service`), e não o `200` do gateway nem um `404`. Conferido em 2026-12-07 pelo gateway público da AWS (integração): as três rotas deram `401 ERR-AUTH-002`, e o login do admin, a criação do grupo, dos tenants e dos usuários de teste passaram por elas. O gateway do Nginx da VPS usa o mesmo texto no `common_routes.conf`; a conferência por ele depende do endereço público desse gateway (a infraestrutura confirma na issue #2).

### 3.17. D-ECO-17: Evento de estado completo da empresa, `empresa_atualizada` (EV-06, NEW-12)

O `Identity-Service` **não escreve no schema de nenhum outro serviço** (D-37, ADR-17). Quem precisa da empresa (id, CNPJ, razão social, status e escopos) forma a **própria cópia** consumindo o EV-06, um evento de **estado completo** do tenant. O EV-01 (`empresa_cadastrada`) e o EV-02 (`tenant_bloqueado`) continuam **iguais** (payload, tópico, chave e cabeçalhos) para quem já os consome; **consumidores novos usam só o EV-06**.

#### A. Quando sai

| Situação | EV-06 | Observação |
|---|---|---|
| Cadastro do tenant (EP-06) | Sim, `status = ACTIVE` | Sai junto com o EV-01, na mesma transação |
| Suspensão (EP-08, `ACTIVE` → `SUSPENDED`) | Sim, `status = SUSPENDED` | Sai junto com o EV-02 |
| Reativação (EP-08, `SUSPENDED` → `ACTIVE`) | Sim, `status = ACTIVE` | Antes não havia evento nenhum; continua sem EV-01 e sem EV-02 |
| Pedido que repete o status atual | **Não** | Só há evento quando o estado muda de fato (o EV-02 repetido segue como hoje) |
| Carga inicial (operação, uma vez) | Um por tenant existente | Para quem chega agora ter todos os tenants |

O evento é gravado na mesma transação da mudança, pela Outbox: se a mudança for desfeita, não há evento.

#### B. Mensagem

- **Tópico:** `empresa_atualizada`, **compactado por chave** (`cleanup.policy=compact`). Guarda o último estado de cada tenant; sem *tombstones* (o Identity não remove tenants).
- **Chave da mensagem:** `tenant_id` (UUID canônico com hífens), a mesma do EV-01 e do EV-02.
- **Cabeçalhos:** os mesmos do EV-01 (§3.5): `event_id`, `tenant_id`, `group_id`, `initiator_user_id`, `actor_user_id` (quando houver), `acting_scope`, `correlation_id`, `context_jws` (RS256, JWKS) e `traceparent` quando houver trace (D-30). **Nenhum cabeçalho novo.** Na carga inicial, sem usuário: `initiator_user_id` = `tenant_id` e `acting_scope = NONE`.
- **Corpo:** o mesmo envelope híbrido do EV-01 (`eventId`, `eventType = "empresa_atualizada"`, `timestamp`, `source`, `correlationId`, `aggregateId` e `payload`), com cada campo também na raiz. Valores abaixo são **ilustrativos**:

```json
{
  "eventId": "<uuid v7 do evento>",
  "eventType": "empresa_atualizada",
  "eventVersion": "1.0",
  "timestamp": "2026-12-08T12:00:00.0000000+00:00",
  "source": "identity-service",
  "correlationId": "<uuid>",
  "aggregateId": "<tenant_id>",
  "payload": {
    "schemaVersion": 1,
    "tenantId": "<tenant_id>",
    "groupId": "<group_id>",
    "cnpj": "<14 dígitos>",
    "legalName": "<razão social completa>",
    "branchType": "HQ",
    "geoLat": -15.79,
    "geoLng": -47.88,
    "status": "ACTIVE",
    "scopes": [
      { "scope": "BUYER", "is_active": true, "isActive": true },
      { "scope": "TENANT_ADMIN", "is_active": true, "isActive": true }
    ],
    "updatedAt": "2026-12-08T12:00:00.123456+00:00",
    "occurredAt": "2026-12-08T12:00:00.2000000+00:00"
  },
  "schema_version": 1,
  "event_id": "<uuid v7 do evento>",
  "tenant_id": "<tenant_id>",
  "group_id": "<group_id>",
  "legal_name": "<razão social completa>",
  "branch_type": "HQ",
  "geo_lat": -15.79,
  "geo_lng": -47.88,
  "updated_at": "2026-12-08T12:00:00.123456+00:00",
  "occurred_at": "2026-12-08T12:00:00.2000000+00:00"
}
```

| Campo (`snake_case` / `camelCase`) | Valor |
|---|---|
| `schema_version` / `schemaVersion` | `1`. Mudança que quebre compatibilidade vira **versão 2**, nunca edição silenciosa |
| `tenant_id` / `tenantId` | Id do tenant (também a chave da mensagem) |
| `group_id` / `groupId` | Grupo econômico |
| `cnpj` | 14 dígitos |
| `legal_name` / `legalName` | Razão social **completa**, sem corte |
| `branch_type` / `branchType` | `HQ` ou `BRANCH` |
| `geo_lat`, `geo_lng` / `geoLat`, `geoLng` | Coordenadas |
| `status` | `ACTIVE` ou `SUSPENDED` |
| `scopes` | Lista **completa**, inclusive `TENANT_ADMIN` e os inativos, com itens `{scope, is_active, isActive}` |
| `updated_at` / `updatedAt` | **Versão do estado**: o `updated_at` do tenant como gravado no banco (ISO 8601 com fuso, até microssegundos) |
| `occurred_at` / `occurredAt` | Instante em que o evento foi gravado |

Sem dado de usuário, senha ou token.

#### C. O que cabe a quem consome

1. **Aplicar por `tenant_id` (upsert):** cada evento traz o estado inteiro; não há "diferença" a somar.
2. **Versão = `updated_at`:** descarte o evento com `updated_at` **menor** que o que você já tem. Compare como data, não como texto.
3. **Empate:** evento com `updated_at` **igual** ao guardado pode ser ignorado. O Identity não repete evento sem mudança, então versão igual significa estado idêntico; a carga inicial e a reentrega caem aqui.
4. **Repetição:** a entrega é **pelo menos uma vez**; descarte o repetido por `event_id`.
5. **Ordem não garantida:** use a regra de versão acima, não a ordem de chegada.
6. **Consumidor novo:** leia o tópico **desde o início** (`auto.offset.reset=earliest`); o tópico compactado entrega o último estado de cada tenant.
7. **`context_jws` expira em 300 s.** Ele prova a origem no momento da publicação. Um evento atrasado (broker parado, consumidor parado) ou lido do tópico compactado tempos depois deve ser tratado como **estado**: não o recuse só porque o `exp` do `context_jws` passou. Se validar a assinatura, valide-a contra o JWKS **sem exigir que o token esteja dentro da validade**.

**Mapeamento sugerido para o modelo da disciplina (`empresa` / `empresa_perfil`), feito do lado de quem consome:**

| No EV-06 | Na cópia |
|---|---|
| `tenant_id` | `empresa.id` |
| `legal_name` | `razao_social`, cortada em 150 caracteres **só na cópia** |
| `cnpj` | `cnpj` |
| `status` `ACTIVE` / `SUSPENDED` | `ATIVA` / `SUSPENSA` |
| `scopes`: `BUYER` / `SUPPLIER` / `CARRIER` | perfis `COMPRADOR` / `FORNECEDOR` / `TRANSPORTADORA`, com `ativo` = `is_active` |
| `scopes`: `TENANT_ADMIN` | **sem perfil** |
| (não vem no evento) | `email` e `senha_hash` fixos, sem uso para login (por exemplo `<tenant_id>@identity.invalid` e um valor que não seja hash válido) |

#### D. Pedidos externos e ordem de deploy

- **Infraestrutura:** criar o tópico `empresa_atualizada` **compactado** antes de ligar a publicação (texto em `Docs/Alinhamento-Respostas-Equipes.md` §3.7):

```bash
rpk topic create empresa_atualizada -p 3 -r 3 -c cleanup.policy=compact
```

- **DBAs (AWS):** aplicar o script [`Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql`](DDL-AWS-AddEmpresaAtualizadaTopic.sql) (idempotente, numa transação, no schema `usuarios`): só troca a restrição `ck_outbox_message_topic` para aceitar o 6.º tópico. Nenhuma tabela, coluna ou privilégio novo.
- **Ordem obrigatória:** (1) DDL dos DBAs, antes da imagem nova, porque com `AUTO_MIGRATE=false` uma migração pendente **impede a subida**; (2) imagem nova com `EMPRESA_EVENT_ENABLED` desligado; (3) tópico compactado criado pela infraestrutura (sem ele, o broker pode criá-lo sozinho **sem** compactação); (4) `EMPRESA_EVENT_ENABLED=true`; (5) carga inicial uma vez (`EMPRESA_EVENT_INITIAL_LOAD=true`), depois a variável é removida.
- **Variáveis** (do `Identity-Service`, desligadas por padrão): `EMPRESA_EVENT_ENABLED` liga a publicação; `EMPRESA_EVENT_INITIAL_LOAD` dispara a carga inicial, só com a publicação ligada. Aceitam `true/false/1/0`; outro valor impede a subida. Detalhes em `README.md`.
- **Quem executa:** a equipe do Identity, só no ambiente "integracao" da AWS e depois da confirmação final da pessoa (D-35).

### 3.18. D-ECO-18: Gestão de usuários, evento `usuario_atualizado` (EV-07) e `ERR-CTX-009`

A gestão de usuários (spec 006, D-40) traz rotas novas de membros, conta, sessões, auditoria, convite e dados do titular, todas sob prefixos já encaminhados (`/api/v1/tenants/`, `/api/v1/users/`, `/api/v1/auth/`, `/api/v1/roles`). A lista, a autorização e os erros estão no `/swagger` e na seção 6H de `Docs/Especificacao-Melhorias-Pos-MVP.md`. Papéis personalizados (EP-48 a EP-50) estão adiados e não fazem parte desta entrega.

#### A. Evento `usuario_atualizado` (EV-07)

Avisa que a conta de um usuário mudou de estado, **sem nenhum dado pessoal** (nem nome, nem e-mail; ADR-24). Quem precisa do nome ou do e-mail consulta o Identity pela API.

| Item | Valor |
|---|---|
| Tópico | `usuario_atualizado`, 3 partições, **compactado** (`cleanup.policy=compact`), mesma configuração do `empresa_atualizada` |
| Chave | `user_id` (UUID canônico com hífens) |
| Cabeçalhos | os mesmos do EV-01 (§3.5), inclusive `context_jws` e `traceparent` quando houver trace. Nenhum cabeçalho novo |
| Corpo | o mesmo envelope híbrido do EV-06 (§3.17), com `eventType = "usuario_atualizado"` |
| Interruptor | `USUARIO_EVENT_ENABLED`, desligado por padrão; desligado, nada é gravado na outbox |
| Gravação | na outbox, na mesma transação da mudança: mudança desfeita, nenhum evento |

Campos do `payload` (valores ilustrativos):

```json
{
  "schemaVersion": 1,
  "userId": "<user_id>",
  "status": "SUSPENDED",
  "change": "RESTORED",
  "occurredAt": "2026-12-14T12:00:00.0000000+00:00",
  "schema_version": 1,
  "event_id": "<uuid v7 do evento>",
  "user_id": "<user_id>",
  "occurred_at": "2026-12-14T12:00:00.0000000+00:00"
}
```

| Campo | Valor |
|---|---|
| `schema_version` / `schemaVersion` | `1`. Mudança que quebre compatibilidade vira versão 2 |
| `user_id` / `userId` | Id da conta (também a chave da mensagem) |
| `status` | `ACTIVE`, `LOCKED`, `SUSPENDED`, `DELETED` ou `ANONYMIZED` (`ANONYMIZED` = conta excluída e anonimizada) |
| `change` | o que motivou: `DELETED`, `RESTORED`, `ANONYMIZED` ou `PROFILE_UPDATED` (nome ou e-mail mudou; o novo valor **não** vem no evento) |
| `occurred_at` / `occurredAt` | instante em que o evento foi gravado |

**Restauração (`change = RESTORED`, ADR-26):** a conta volta ao status que tinha **antes** da exclusão, e o campo `status` traz esse status restaurado: `ACTIVE` ou `SUSPENDED` (uma conta suspensa que foi excluída e restaurada continua suspensa; uma conta `LOCKED` volta `ACTIVE`). Não trate `RESTORED` como "ativa": use o `status`.

**O que cabe a quem consome:** aplicar por `user_id` (upsert do estado); descartar repetidos por `event_id` (entrega pelo menos uma vez, sem ordem garantida); consumidor novo lê o tópico desde o início. Conta `DELETED` ou `ANONYMIZED` deve deixar de ser usada (o login dela já é recusado). Vínculos com tenants não têm evento.

#### B. Código de erro novo `ERR-CTX-009` (409)

"Operação recusada por regra de proteção da conta ou do tenant": remover, suspender ou tirar o papel do último administrador ativo do tenant; tirar o último dono; excluir o último `PLATFORM_ADMIN` ativo; `PLATFORM_ADMIN` excluindo ou anonimizando a si mesmo; restaurar conta anonimizada. É distinto do `ERR-CTX-005` (unicidade), para o front não mostrar "já existe". Quem já trata `409` de forma genérica não quebra. Também é novo o `ERR-REQ-005` (429), hoje só no limite de 3 pedidos de troca de e-mail por hora, sem `Retry-After`.

#### C. Efeitos para os consumidores

- Trocar papéis, remover ou suspender um membro, trocar o e-mail, excluir a conta ou revogar sessões **revoga as sessões** do usuário (no tenant ou em todos): o refresh responde `401` e o Identity e o `introspect` recusam o access token na hora. Serviços que só validam a assinatura pelo JWKS enxergam a revogação com atraso de até 15 minutos (a vida do access token), limite já existente.
- A suspensão por grupo (`PATCH /api/v1/users/{user_id}/status`, `scope: GROUP`) passa a derrubar também o access token do usuário.

#### D. Pedidos externos

Preparados na T-051 e abertos como BDSD#40 (DBAs) e kit-infra#20 (tópico), com aviso ao front. Com a AWS desligada em 2026-12-16, os dois deixaram de bloquear a entrega e são só observações sobre um ambiente que não existe mais. Textos e ordem em [`Docs/GestaoUsuarios-Pacote-Pedidos.md`](GestaoUsuarios-Pacote-Pedidos.md). Ordem: Pedido 1 aplicado e confirmado → merge da fase 0 → rotas; `USUARIO_EVENT_ENABLED=true` só quando o tópico existir no ambiente.

---
## 4. Guia de Ação Rápida para as Equipes Parceiras

### 4.1. Equipe 9 (`portal-b2b-kit-infra`)
- [ ] Aplicar no `gateway/common_routes.conf` e `nginx.conf` os roteamentos para `/api/v1/auth`, `/api/v1/tenants`, `/api/v1/users` e `/.well-known/jwks.json` (§3.1).
- [ ] Acrescentar o container `redis:7.4.6-alpine` no `docker-compose.yml` (§3.2).
- [ ] Adicionar os 5 tópicos do `Identity-Service` (inclui `usuario_cadastrado`) em `scripts/init_topics.sh` (§3.5, §3.15).
- [ ] Confirmar que a regra de roteamento do ALB da AWS encaminha `/api/v1/tenants/*` (inclui o novo `/api/v1/tenants/{tenant_id}/users`); a regra não está neste repositório (§3.15).
- [ ] Aplicar `ALTER DEFAULT PRIVILEGES` no `database/01-init.sql` para corrigir o bug K1 (§3.6).
- [x] Regra de roteamento dos prefixos novos `/api/v1/economic-groups` (caminho exato) e `/api/v1/platform/` (prefixo com barra) no Nginx da VPS e no gateway da AWS: aplicada (kit-infra `471169f`) e conferida na AWS (§3.16).
- [ ] Criar o tópico `empresa_atualizada` **compactado** (`cleanup.policy=compact`) antes de o Identity ligar o EV-06 (§3.17).
- [ ] Criar o tópico `usuario_atualizado` **compactado**, 3 partições, antes de o Identity ligar o EV-07 (§3.18).

### 4.2. Grupo 2 (`Sistema-MicServ-SD` — Produtos e Fornecimentos)
- [ ] Atualizar `services/common/auth.py` para validar tokens via RS256 consultando `http://gateway:8080/.well-known/jwks.json` com o snippet disponibilizado (§3.3).
- [ ] Ajustar o deserializador do consumidor Kafka de `empresa_cadastrada` para processar o payload oficial contendo `tenant_id`, `cnpj`, `legal_name`, `status` e a lista `scopes` (§3.5).
- [ ] Mapear as chamadas autorizadas utilizando a claim `active_scope` para distinguir se o solicitante opera como `SUPPLIER` ou `BUYER` (§3.4).
- [ ] Se o seu serviço chama `POST /api/v1/auth/login`, tratar o novo `403 ERR-AUTH-011` (troca de senha obrigatória, §3.15); se consome eventos de identidade, o `usuario_cadastrado` (EV-05) é novo e opcional (§3.15).
- [ ] Opcional: consumir o `usuario_atualizado` (EV-07) para saber quando uma conta foi excluída, restaurada (com o status restaurado) ou anonimizada, e tratar o `409 ERR-CTX-009` se chamar as rotas de membros (§3.18).

### 4.3. Grupo 8 (`AED---Processo-e-Artefato-SD-` — QA e Testes)
- [ ] Atualizar as suites de teste de integração (pytest / Playwright / Postman) para contemplar o fluxo de autenticação em 2 passos: `POST /api/v1/auth/login` seguido de `POST /api/v1/auth/switch-context` (§3.4).
- [ ] Validar a presença e integridade do cabeçalho `X-Correlation-Id` em formato UUID nos testes ponta a ponta (§3.8).
- [ ] Executar asserções de erro baseadas na RFC 9457 com campo `code` e content-type `application/problem+json` (§3.7).
- [ ] Cobrir o fluxo de cadastro: cadastrar → login `403 ERR-AUTH-011` → trocar a senha → login `200` (§3.15; coleção Postman, pasta 3.3).

---
*Documento elaborado e chancelado pela Equipe de Arquitetura do Identity-Service. Dúvidas de integração podem ser endereçadas diretamente ao repositório ou via canal técnico de arquitetura da disciplina.*
