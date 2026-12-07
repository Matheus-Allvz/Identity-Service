# Relatório de QA ponta a ponta — Identity-Service (2026-12-06)

> Cartão C-031 (etapa: checagem). Executado por Lovelace (Analista de QA) no ambiente **local**, sem VPS nem AWS. Nenhum código do produto foi alterado: as falhas viram achados (§4), e as correções ficam para cartões do Maestro.

## 1. Resumo

| Resultado | Cenários |
|---|---|
| passou | 299 |
| **falhou** | 8 (agrupados nos achados da §4) |
| coberto só pela suíte automatizada | 20 |
| não aplicável | 2 |
| pendente (com motivo) | 2 |
| **Total** | **331** |

Escopo coberto: RF-01 a RF-19 (M-00 a M-14, critérios CA-xx.y) e as UTs pós-MVP QW-01, QW-02, QW-04, NEW-06, NEW-07, NEW-08 (CA-NEW08.1 a .21) e NEW-09, além das rotas pedidas pelo Maestro: `POST /api/v1/tenants/{tenant_id}/users`, `POST /api/v1/auth/change-password`, `POST /api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password`, `GET /metrics` (200 com `METRICS_ENABLED=true` e 404 sem) e `ERR-AUTH-011` no login.

**Achados por gravidade** (detalhes em §4):

| ID | Gravidade | Módulo provável | Achado |
|---|---|---|---|
| A-01 | Média | M-14 (`OutboxPublisherWorker`) | Com o broker fora por ~60 s, eventos marcados `FAILED` na outbox foram entregues depois que o broker voltou (um deles duas vezes), e outro nunca foi entregue. Na outbox, `FAILED` não indica "não entregue" |
| A-02 | Média | M-11 (`SchemaMigrator`) | Blue e green subindo juntos sobre uma base vazia aplicam as migrações ao mesmo tempo; uma instância cai com `42P07` e só sobe porque o Docker a reinicia |
| A-03 | Média | M-00/M-07 (`SigningKeyProvider`, tratador global) | PEM da chave inválida: o serviço sobe e responde 500 `ERR-SYS-001` em **todas** as rotas, inclusive `/health/live` e o JWKS, em vez de falhar na subida ou responder 503 `ERR-SYS-002` |
| A-04 | Média | M-00 Telemetria (NEW-09) | Em `/metrics`, as métricas `identity.*` saem como `identityservice_identity_*`, do tipo `gauge` e sem `_total`, enquanto `Docs/Observabilidade.md` documenta `identity_*` e usa `identity_*_total` nas consultas e alertas |
| A-05 | Baixa | M-00/`Program.cs` (NEW-09) | Com `LOG_FORMAT=json`, 5 linhas da subida não são JSON (libgssapi nativa e "Falha ao executar migrações") |
| A-06 | Baixa | Configuração de log (M-00/M-14) | O EF registra `Executed DbCommand` em INFO a cada 500 ms (poll da outbox): cerca de 9 mil linhas em 15 min |
| A-07 | Baixa (documental) | M-07 / spec | `Cache-Control` do JWKS = `public, max-age=3600, stale-while-revalidate=86400`, enquanto o CA-11.1 e o `40` §1 congelados pedem `public, max-age=300`. É desvio deliberado (Docs/Alinhamento-Ecossistema-B2B.md), mas sem CR na spec |
| A-08 | Baixa (documental) | M-03 / spec | CA-03.1 diz "roles vazio" em `MACRO_GROUP`; a implementação devolve a interseção, como manda a RG-12 (`10-nucleo`). A inconsistência está no texto do CA |
| A-09 | Baixa | M-00/M-11 (timeout de conexão) | Com o PostgreSQL indisponível, o login responde 503 `ERR-SYS-002` corretamente, mas só depois de **60 s**; um ALB pode devolver 504 antes |

## 2. Ambiente e método

- **Subida:** `docker compose -f docker-compose.infra.yml up -d --wait` (PostgreSQL 17.6, Redis 7.4.6, Kafka 3.9.1) e `docker compose -f docker-compose.yml -f <override local> up -d --build --wait` (blue em `127.0.0.1:8081`, green em `127.0.0.1:8082`). O override, fora do Git, só liga `METRICS_ENABLED=true` e `LOG_FORMAT=json` no **blue**; o green fica sem os dois, para os cenários de "desligado". `.env` local criado a partir do `.env.example`, com uma chave RSA 2048 gerada só para o teste (não commitado; conteúdo fora deste relatório). `OTEL_EXPORTER_OTLP_ENDPOINT` aponta para `otel-collector:4317`, que não existe localmente: isso cobre o caso "coletor inacessível". `OTEL_TRACES_SAMPLER_ARG=1.0`.
- **Instâncias extras** (`docker run` da mesma imagem, na rede `identity-net`, removidas ao final): sem OTLP e com `OPENAPI_ENABLED=false` (CA-QW04.4, CA-NEW09.12, RN-NEW09.1); variáveis inválidas (falha rápida); `DB_CONNECTION_STRING` vazia ou inválida (CA-19.3); PEM truncada (A-03).
- **Dados:** `seed-demo.sql` aplicado só no PostgreSQL local. Arranjos feitos por endpoint sempre que possível (48 tenants extras e vínculos do comprador para o limite de 50 do `MACRO_GROUP`, tenants dos eventos, usuários da NEW-08). Sem endpoint para isso, por SQL no banco local: um 2º grupo econômico, um grupo `SUSPENDED`, dois usuários `SUPPORT_AGENT`, um admin no 2º grupo, e mudanças pontuais de estado para pré-condições (`LOCKED` com prazo vencido, tenant `SUSPENDED` sem denylist, `expires_at` no limite, família revogada), sempre desfeitas logo depois. Tokens com claims específicas (exp em 1–2 s, `act`, `jti` na denylist, sem `usuario:criar`) foram cunhados com a chave **de teste** do ambiente local; assinatura forjada usou outra chave.
- **Execução:** scripts Python (`requests` + `PyJWT`) por módulo, chamando os endpoints por HTTP. Verificações: status, `code` `ERR-*`, corpo RFC 9457 (6 campos, `application/problem+json`) e headers (`Cache-Control`, `Pragma`, `X-Correlation-Id`, `Location`). Efeitos conferidos por consultas no PostgreSQL local (`refresh_token`, `auth_audit_log`, `outbox_message`, `user_account`, `tenant_member`), no Redis (`denylist:jti|user|tenant`, valor e TTL) e no Kafka (`kafka-console-consumer` com headers: chave de partição, `context_jws` validado pelo JWKS, `traceparent`).
- **Falhas simuladas:** `docker pause` do Redis (CA-05.7, CA-09.4), do PostgreSQL (503 no login) e do Kafka (~9 s e ~60 s: CA-14.7, CA-14.8), sempre seguido de `unpause`.
- **Não executado:** a suíte `dotnet test` não foi rodada nesta tarefa; "coberto só pela suíte" quer dizer que o teste citado existe (conferido por nome em `tests/`). Newman não está instalado (os fluxos da coleção foram exercidos pelos scripts). Nenhuma evidência traz token completo, senha ou segredo.

## 3. Resultados por módulo

Legenda: **passou**; **falhou** (ver §4); **coberto só pela suíte** (cenário que depende de falha injetada no código ou de interface interna sem endpoint; o teste citado existe na suíte, mas a suíte não foi rodada nesta tarefa); **não aplicável**; **pendente** (com motivo).

### M-00 · Rotas, bypass e tratador global (RF-15, RF-17)

Resumo: 14 passou, 1 coberto só pela suíte automatizada

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-15.1 | denylist:user >= iat em switch-context | passou | POST /api/v1/auth/switch-context -> 403 ERR-AUTH-004 title='Utilizador suspenso ou revogado globalmente' |
| CA-15.2 | rota pública sem token, corpo {} | passou | POST /api/v1/auth/login -> 400 ERR-VAL-001 |
| CA-15.3 | X-Correlation-Id=01900000-0000-7000-8000-000000000001 | passou | POST /api/v1/auth/login -> 400 ERR-VAL-001 X-Correlation-Id resp=01900000-0000-7000-8000-000000000001 (eco=True) |
| CA-15.3 | X-Correlation-Id=invalido-formato | passou | POST /api/v1/auth/login -> 400 ERR-VAL-001 X-Correlation-Id resp=01a24d98-c5a4-747e-abf7-fe0e507b12bb (eco=False) |
| RFC9457 | corpo de erro com 6 campos e problem+json | passou | Content-Type=application/problem+json; charset=utf-8 campos=['code', 'correlation_id', 'detail', 'status', 'title', 'type'] |
| CA-17.1 | ISigningKey lança CryptographicException → 503 | coberto só pela suíte automatizada | falha de chave em memória não é injetável por HTTP; ver testes CA_17_1 |
| ERR-REQ-001 | rota inexistente | passou | GET /api/v1/nao-existe -> 404 ERR-REQ-001 |
| ERR-REQ-002 | método errado em /login | passou | GET /api/v1/auth/login -> 405 ERR-REQ-002 |
| ERR-REQ-003 | corpo > 64 KiB em /login | passou | POST /api/v1/auth/login -> 413 ERR-REQ-003 |
| ERR-REQ-004 | Content-Type text/plain em /login | passou | POST /api/v1/auth/login -> 415 ERR-REQ-004 |
| CA-17.2 | 4 POST /tenants simultâneos com o mesmo CNPJ (23505 → 409) | passou | respostas=[(201, None), (409, 'ERR-CTX-005'), (409, 'ERR-CTX-005'), (409, 'ERR-CTX-005')] tenants +1; corpo 409 campos=['code', 'correlation_id', 'detail', 'status', 'title', 'type'] |
| Health | /health/ready e /health/live com Redis fora | passou | ready=503 live=200 |
| Health | /health/ready com PostgreSQL fora | passou | ready=503 |
| 40 §1 Cache | Cache-Control no-store em EP-01..EP-05 (Pragma exceto EP-04) | passou | EP-01 login=200 CC=no-store Pragma=no-cache; EP-02 switch-context=200 CC=no-store Pragma=no-cache; EP-03 refresh=200 CC=no-store Pragma=no-cache; EP-04 logout=204 CC=no-store Pragma=None; EP-05 impersonate=200 CC=no-store Pragma=no-cache |
| Falha rápida | código de saída nas variáveis inválidas | passou | METRICS_ENABLED/LOG_FORMAT/TEMP_PASSWORD_TTL_HOURS inválidos encerram com exit 139 e 'Unhandled exception' (o processo não sobe; CA-19.3 pede exit 1 só para BD, que retornou 1) — *observação: 139 em vez de 1* |

### M-01 · Login (RF-01) e ERR-AUTH-011

Resumo: 13 passou, 1 coberto só pela suíte automatizada

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-01.1 | login com e-mail com espaços/maiúsculas | passou | POST /api/v1/auth/login -> 200  view_mode=NONE falhas=0 LOGIN_SUCCESS +1 Cache-Control/Pragma ok=True refresh_len=43 |
| CA-01.2 | email=invalido senha=<válida> | passou | POST /api/v1/auth/login -> 422 ERR-VAL-003 |
| CA-01.2 | email=comprador@agrobrasil.com.br senha=fraca | passou | POST /api/v1/auth/login -> 422 ERR-VAL-003 |
| CA-01.2 | email=comprador@agrobrasil.com.br senha=SemDigitoOuEspecial | passou | POST /api/v1/auth/login -> 422 ERR-VAL-003 |
| CA-01.3 | credencial inválida (inexistente) | passou | POST /api/v1/auth/login -> 401 ERR-AUTH-001 LOGIN_FAILED +1 tempo=70ms |
| CA-01.3 | credencial inválida (senha errada) | passou | POST /api/v1/auth/login -> 401 ERR-AUTH-001 LOGIN_FAILED +1 tempo=83ms |
| CA-01.4 | 5ª falha bloqueia conta | passou | POST /api/v1/auth/login -> 401 ERR-AUTH-001 falhas antes=4:4 status=LOCKED locked_until~+15min=t denylist:user=sim refresh=[['REVOKED', '1']] EV-03 +1 USER_LOCKED=1 |
| RN-30/PRS-83 | LOCKED dentro do prazo com senha certa | passou | POST /api/v1/auth/login -> 401 ERR-AUTH-001 |
| CA-01.5 | LOCKED expirado + senha certa reativa | passou | POST /api/v1/auth/login -> 200  status=ACTIVE locked_until=null falhas=0 |
| CA-01.6 | SUSPENDED com senha certa | passou | POST /api/v1/auth/login -> 403 ERR-AUTH-004 falhas mantidas=2 |
| RN-32a | SUSPENDED com senha errada não soma falha | passou | POST /api/v1/auth/login -> 401 ERR-AUTH-001 falhas=2 |
| CA-01.7 | falha na gravação da auditoria → 500 e rollback | coberto só pela suíte automatizada | falha de escrita no meio da transação não é injetável por HTTP sem alterar o banco; ver testes CA_01_7 |
| RN-03 / CA-17.1 | PostgreSQL indisponível no login | passou | POST /login -> 503 ERR-SYS-002 em 60.0s |
| Recuperação | login após o PostgreSQL voltar | passou | POST /api/v1/auth/login -> 200 |

### M-02 · Sessão e refresh (RF-04)

Resumo: 12 passou, 1 coberto só pela suíte automatizada

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-04.1 | rotação com sucesso mantém contexto SINGLE | passou | POST /api/v1/auth/refresh -> 200  pai=CONSUMED filho=[['604800', 'SINGLE', 'BUYER']] view_mode=SINGLE roles=['BUYER_OPERATOR'] no-store/no-cache=True TOKEN_REFRESHED=1 |
| CA-04.8 | exp-iat=900 e filho 604800 s | passou | exp-iat=900 filho expires_at-created_at=604800 |
| CA-04.2 | token inexistente de 43 chars | passou | POST /api/v1/auth/refresh -> 401 ERR-AUTH-005 len=43 ACTIVE antes/depois=8/8 |
| RN-11 | formato inválido (len/charset) | passou | POST /api/v1/auth/refresh -> 400 ERR-VAL-001 len=42 |
| RN-11 | formato inválido (len/charset) | passou | POST /api/v1/auth/refresh -> 400 ERR-VAL-001 len=44 |
| RN-11 | formato inválido (len/charset) | passou | POST /api/v1/auth/refresh -> 400 ERR-VAL-001 len=43 |
| CA-04.3 | reuso de token CONSUMED | passou | POST /api/v1/auth/refresh -> 401 ERR-AUTH-006 família=[['REVOKED', '2']] EV-04 +1 chaves denylist=['denylist:jti:01a24d9a-23e8-7fcc-b524-ad429f00d084', 'denylist:user:01900000-0000-7000-8000-000000000103', 'denylist:jti:01a24d9a-2350-77cd-a099-03f1e55dc782'] |
| CA-04.3b | RT ativo da família revogada não roda mais | passou | POST /api/v1/auth/refresh -> 401 ERR-AUTH-005 |
| CA-04.4 | revalidação reprovada USER_SUSPENDED | passou | POST /api/v1/auth/refresh -> 403 ERR-AUTH-004 família=[['REVOKED', '1']] |
| CA-04.4 | revalidação reprovada TENANT_SUSP | passou | POST /api/v1/auth/refresh -> 403 ERR-CTX-002 família=[['REVOKED', '1']] |
| CA-04.5 | expires_at = agora | passou | POST /api/v1/auth/refresh -> 401 ERR-AUTH-005 status mantido=ACTIVE |
| CA-04.6 | duas rotações simultâneas do mesmo RT | passou | respostas=[(200, None), (401, 'ERR-AUTH-006')] família=[['REVOKED', '2']] |
| CA-04.7 | IF-01.3 idempotente (3 linhas, depois 0) | coberto só pela suíte automatizada | interface interna sem endpoint; ver CA_04_7_* |

### M-03 · Troca de contexto (RF-02, RF-03)

Resumo: 19 passou, 1 falhou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-02.1 | troca SINGLE com exp em ~2 s | passou | POST /api/v1/auth/switch-context -> 200  denylist:jti='1' ttl=2 RT=[['SINGLE', '01900000-0000-7000-8000-000000000010']] |
| CA-02.2 | token com claim act | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-007 denylist jti=0 |
| CA-02.3 | corpo {"view_mode":"NONE"} | passou | POST /api/v1/auth/switch-context -> 400 ERR-VAL-001 |
| CA-02.3 | corpo {"view_mode":"SINGLE","target_tenants":["01900000-0000-7000- | passou | POST /api/v1/auth/switch-context -> 400 ERR-VAL-001 |
| CA-02.3 | corpo {"view_mode":"MACRO_GROUP","target_tenant_id":"01900000-0000 | passou | POST /api/v1/auth/switch-context -> 400 ERR-VAL-001 |
| CA-02.3 | corpo {"view_mode":"MACRO_GROUP","target_group_id":"01900000-0000- | passou | POST /api/v1/auth/switch-context -> 400 ERR-VAL-001 |
| CA-02.4 | tenant inexistente | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-001 |
| CA-02.4 | tenant suspenso | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-002 |
| CA-02.4 | sem vínculo | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-001 |
| CA-02.4 | vínculo suspenso | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-001 |
| CA-02.4 | sem papéis (SUPPLIER ativo, sem papel) | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-003 |
| CA-03.1 | MACRO_GROUP com 50 tenants | **falhou** | POST /api/v1/auth/switch-context -> 200  allowed=50 ordenado=True roles=['BUYER_OPERATOR'] perms=5 jti denylist=1 |
| CA-03.1b | MACRO_GROUP com 51 tenants (borda) | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-004 |
| CA-03.2 | array vazio | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-004 token de entrada ainda válido: /me=200 |
| CA-03.2 | tenant de outro grupo | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-004 token de entrada ainda válido: /me=200 |
| CA-03.2 | can_view_group falso (fornecedor) | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-004 token de entrada ainda válido: /me=200 |
| CA-03.2 | permissões vazias (SUPPLIER) | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-003 token de entrada ainda válido: /me=200 |
| CA-03.2 | tenant duplicado | passou | POST /api/v1/auth/switch-context -> 403 ERR-CTX-004 token de entrada ainda válido: /me=200 |
| CA-03.3 | fid sem RT ativo | passou | POST /api/v1/auth/switch-context -> 401 ERR-AUTH-002 |
| CA-03.4 | duas trocas simultâneas com o mesmo token | passou | respostas=[(200, None), (401, 'ERR-AUTH-002')] |

### M-04 · Criar tenant (RF-07)

Resumo: 19 passou, 1 coberto só pela suíte automatizada

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-07.1 | TENANT_ADMIN cria tenant (+TENANT_ADMIN, GROUP_MANAGER) | passou | POST /api/v1/tenants -> 201  Location=/api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa scopes=['BUYER', 'TENANT_ADMIN'] BD=[['BUYER'], ['TENANT_ADMIN']] papel=[['GROUP_MANAGER']] EV-01 +1 auditoria=MEMBER_ADDED,TENANT_CREATED |
| CA-07.2 | PLATFORM_ADMIN cria tenant sem vínculo, geo 90/180 | passou | POST /api/v1/tenants -> 201  scopes=['CARRIER'] membros=0 EV-01 +1 |
| CA-07.3 | CNPJ já existente | passou | POST /api/v1/tenants -> 409 ERR-CTX-005 |
| CA-07.4 | cnpj=11111111111111 lat=0.0 lng=0.0 | passou | POST /api/v1/tenants -> 422 ERR-VAL-002 |
| CA-07.4 | cnpj=99000001000199 lat=0.0 lng=0.0 | passou | POST /api/v1/tenants -> 422 ERR-VAL-002 |
| CA-07.4 | cnpj=77000004000102 lat=-90.000001 lng=0.0 | passou | POST /api/v1/tenants -> 422 ERR-VAL-002 |
| CA-07.4 | cnpj=77000004000102 lat=90.000001 lng=0.0 | passou | POST /api/v1/tenants -> 422 ERR-VAL-002 |
| CA-07.4 | cnpj=77000004000102 lat=0.0 lng=-180.000001 | passou | POST /api/v1/tenants -> 422 ERR-VAL-002 |
| CA-07.4 | cnpj=77000004000102 lat=0.0 lng=180.000001 | passou | POST /api/v1/tenants -> 422 ERR-VAL-002 |
| CA-07.5 | falha simulada em tenant_scope → 500 e rollback | coberto só pela suíte automatizada | falha no meio da transação não é injetável por HTTP; ver CA_07_5_* |
| CA-07.6 | BUYER | passou | POST /api/v1/tenants -> 403 ERR-CTX-007 |
| CA-07.6 | TENANT_ADMIN_OUTRO_GRUPO | passou | POST /api/v1/tenants -> 403 ERR-CTX-007 |
| CA-07.7 | grupo inexistente | passou | POST /api/v1/tenants -> 404 ERR-CTX-008 |
| CA-07.7 | grupo suspenso | passou | POST /api/v1/tenants -> 403 ERR-CTX-002 |
| CA-07.8 | legal_name='A' | passou | POST /api/v1/tenants -> 400 ERR-VAL-001 |
| CA-07.8 | legal_name=' A ' | passou | POST /api/v1/tenants -> 400 ERR-VAL-001 |
| CA-07.8 | scopes=[] | passou | POST /api/v1/tenants -> 400 ERR-VAL-001 |
| CA-07.8 | scopes=['BUYER', 'BUYER'] | passou | POST /api/v1/tenants -> 400 ERR-VAL-001 |
| CA-07.8 | branch_type='INVALID' | passou | POST /api/v1/tenants -> 400 ERR-VAL-001 |
| CA-07.8 | group_id='nao-uuid' | passou | POST /api/v1/tenants -> 400 ERR-VAL-001 |

### M-05 · Membros (RF-08)

Resumo: 13 passou, 1 coberto só pela suíte automatizada

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-08.1 | TENANT_ADMIN vincula com role BUYER | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 201  is_owner=False can_view_group=True member_role=1 MEMBER_ADDED=1 |
| CA-08.2 | PLATFORM_ADMIN vincula is_owner true / can_view_group false | passou | POST /api/v1/tenants/{TT}/members (PLATFORM_ADMIN, is_owner=true, can_view_group=false) -> 201 na 1ª execução; na reexecução 409 ERR-CTX-005 porque o vínculo já existia |
| CA-08.3 | vínculo duplicado | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 409 ERR-CTX-005 |
| CA-08.4 | papel CARRIER sem escopo ativo | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 422 ERR-CTX-006 |
| CA-08.5 | falha simulada em member_role → 500 e rollback | coberto só pela suíte automatizada | ver CA_08_5_* |
| CA-08.6 | BUYER | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 403 ERR-CTX-007 |
| CA-08.6 | TENANT_ADMIN_OUTRO_TENANT | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 403 ERR-CTX-007 |
| CA-08.7 | tenant inexistente (PLATFORM_ADMIN) | passou | POST /api/v1/tenants/01900000-0000-7000-8000-999999999999/members -> 404 ERR-CTX-008 |
| CA-08.7 | usuario inexistente (PLATFORM_ADMIN) | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 404 ERR-CTX-008 |
| CA-08.7 | papel inexistente (PLATFORM_ADMIN) | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 404 ERR-CTX-008 |
| CA-08.8 | role_ids vazio | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 400 ERR-VAL-001 |
| CA-08.8 | role_ids duplicado | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 400 ERR-VAL-001 |
| CA-08.8 | 11 role_ids | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 400 ERR-VAL-001 |
| CA-08.8 | user_id não-uuid | passou | POST /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/members -> 400 ERR-VAL-001 |

### M-06 · Impersonation (RF-06)

Resumo: 24 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-06.1 | emissão com contexto completo e auditoria | passou | POST /api/v1/auth/impersonate -> 200  ctx.sub=alvo:True view_mode=SINGLE scope=BUYER act={'sub': '01900000-0000-7000-8000-0000000001a0', 'ticket_id': 'CHAMADO-123'} refresh_token presente=False fid no JWT=False auditoria +1 ticket=CHAMADO-123 Cache-Control=no-store |
| CA-06.2 | SUPPORT_AGENT com act | passou | POST /api/v1/auth/impersonate -> 403 ERR-AUTH-010 |
| CA-06.2 | operador NONE | passou | POST /api/v1/auth/impersonate -> 403 ERR-AUTH-010 |
| CA-06.2 | alvo SUPPORT_AGENT | passou | POST /api/v1/auth/impersonate -> 403 ERR-AUTH-010 |
| CA-06.2 | alvo PLATFORM_ADMIN | passou | POST /api/v1/auth/impersonate -> 403 ERR-AUTH-010 |
| CA-06.2 | auto-delegação | passou | POST /api/v1/auth/impersonate -> 403 ERR-AUTH-010 |
| CA-06.3 | alvo SUSPENDED | passou | POST /api/v1/auth/impersonate -> 403 ERR-AUTH-004 |
| CA-06.3 | alvo em denylist:user | passou | POST /api/v1/auth/impersonate -> 403 ERR-AUTH-004 |
| CA-06.3 | alvo LOCKED futuro | passou | POST /api/v1/auth/impersonate -> 403 ERR-AUTH-004 |
| CA-06.4 | alvo LOCKED expirado | passou | POST /api/v1/auth/impersonate -> 200 |
| CA-06.5 | tenant SUSPENDED | passou | POST /api/v1/auth/impersonate -> 403 ERR-CTX-002 |
| CA-06.5 | tenant em denylist | passou | POST /api/v1/auth/impersonate -> 403 ERR-CTX-002 |
| CA-06.5 | vínculo SUSPENDED | passou | POST /api/v1/auth/impersonate -> 403 ERR-CTX-001 |
| CA-06.5 | sem vínculo | passou | POST /api/v1/auth/impersonate -> 403 ERR-CTX-001 |
| CA-06.5 | escopo inativo | passou | POST /api/v1/auth/impersonate -> 403 ERR-CTX-003 |
| CA-06.6 | ticket_id=AB-1 | passou | POST /api/v1/auth/impersonate -> 200 |
| CA-06.6 | ticket_id=ABCDEFGHIJ-1234567890 | passou | POST /api/v1/auth/impersonate -> 200 |
| CA-06.6 | ticket_id=A-1 | passou | POST /api/v1/auth/impersonate -> 422 ERR-VAL-004 |
| CA-06.6 | ticket_id=AB- | passou | POST /api/v1/auth/impersonate -> 422 ERR-VAL-004 |
| CA-06.6 | ticket_id=AB-12345678901 | passou | POST /api/v1/auth/impersonate -> 422 ERR-VAL-004 |
| CA-06.6 | ticket_id=ab-123 | passou | POST /api/v1/auth/impersonate -> 422 ERR-VAL-004 |
| CA-06.7 | alvo=999999999999 tenant=000000000010 | passou | POST /api/v1/auth/impersonate -> 404 ERR-CTX-008 |
| CA-06.7 | alvo=000000000103 tenant=999999999999 | passou | POST /api/v1/auth/impersonate -> 404 ERR-CTX-008 |
| CA-06.7 | alvo=id-invalido tenant=000000000010 | passou | POST /api/v1/auth/impersonate -> 400 ERR-VAL-001 |

### M-07 · Chaves e JWKS (RF-11)

Resumo: 9 passou, 3 coberto só pela suíte automatizada, 2 falhou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-11.1 | JWKS público com query e corpo | **falhou** | GET /.well-known/jwks.json?origem=gw -> 200 CT=application/json; charset=utf-8 CC=public, max-age=3600, stale-while-revalidate=86400 keys=1 kid=key-2026-02 (kid configurado por JWT_KEY_ID) e=AQAB |
| CA-11.2 | POST no JWKS | passou | POST /.well-known/jwks.json -> 405 ERR-REQ-002 |
| CA-11.2 | GET /.well-known/jwks-outro | passou | GET /.well-known/jwks-outro -> 404 ERR-REQ-001 |
| CA-11.2 | chave indisponível → 503 | coberto só pela suíte automatizada | ISigningKey em memória; ver CA_11_2_* |
| CA-11.3 | token NONE real: header e claims | passou | header={'alg': 'RS256', 'kid': 'key-2026-02', 'typ': 'JWT'} exp-iat=900 jti v7 |
| CA-11.4 | token SINGLE real: coleções ordenadas | passou | view_mode=SINGLE roles=['BUYER_OPERATOR'] permissions=['demanda:criar', 'demanda:listar', 'leilao:participar', 'pedido:visualizar', 'produtos:criar'] |
| CA-11.5 | token MACRO_GROUP real com 50 tenants ordenados | passou | verificado em CA-03.1 (allowed_tenants=50, ordenado) |
| CA-11.6 | token de impersonation: sem fid, act e assinatura válida | passou | assinatura válida via JWKS=True fid=False act.ticket=CHAMADO-123 |
| CA-11.7 | combinações inconsistentes → ArgumentException | coberto só pela suíte automatizada | ITokenIssuer.Issue é interno; ver CA_11_7_* |
| CA-11.8 | CryptographicException → 503 | coberto só pela suíte automatizada | ver CA_11_8_* |
| RN-92/RG-06 | token assinado com outra chave | passou | GET /api/v1/auth/me -> 401 ERR-AUTH-002 |
| RG-06 | kid desconhecido | passou | GET /api/v1/auth/me -> 401 ERR-AUTH-002 |
| RG-06 | alg=none | passou | GET /api/v1/auth/me -> 401 ERR-AUTH-002 |
| CA-17.1 / CA-11.2 (por fora) | chave RSA configurada inválida (PEM truncada) | **falhou** | container sobe (estado=running); respostas=[('/health/live', 500, 'ERR-SYS-001'), ('/.well-known/jwks.json', 500, 'ERR-SYS-001'), ('POST /login', 500, 'ERR-SYS-001')]; esperado: JWKS/login 503 ERR-SYS-002 (ou falha na subida), /health/live 200 |

### M-08 · Acessos (RF-18)

Resumo: 5 coberto só pela suíte automatizada, 1 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-18.1 | ResolveRolesAsync dono BUYER | coberto só pela suíte automatizada | IF-09 é interface interna; efeito observável verificado via EP-02/EP-03/login (ver CA-02.4, CA-03.1/3.2, CA-04.4, CA-01.6) |
| CA-18.2 | ResolveMacroGroupAsync interseção | coberto só pela suíte automatizada | IF-09 é interface interna; efeito observável verificado via EP-02/EP-03/login (ver CA-02.4, CA-03.1/3.2, CA-04.4, CA-01.6) |
| CA-18.3 | MACRO 0/51 tenants | coberto só pela suíte automatizada | IF-09 é interface interna; efeito observável verificado via EP-02/EP-03/login (ver CA-02.4, CA-03.1/3.2, CA-04.4, CA-01.6) |
| CA-18.4 | CheckUserAsync SUSPENDED | coberto só pela suíte automatizada | IF-09 é interface interna; efeito observável verificado via EP-02/EP-03/login (ver CA-02.4, CA-03.1/3.2, CA-04.4, CA-01.6) |
| CA-18.5 | GetGroupMembershipAsync bypass | coberto só pela suíte automatizada | IF-09 é interface interna; efeito observável verificado via EP-02/EP-03/login (ver CA-02.4, CA-03.1/3.2, CA-04.4, CA-01.6) |
| CA-18.1 (via EP-02) | dono do tenant em BUYER recebe BUYER_OPERATOR | passou | roles=['BUYER_OPERATOR'] permissions=['demanda:criar', 'demanda:listar', 'leilao:participar', 'pedido:visualizar', 'produtos:criar'] |

### M-09 · Logout (RF-05)

Resumo: 20 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-05.1 | logout corpo 0 bytes, exp em ~2 s | passou | POST /api/v1/auth/logout -> 204 corpo=0B CC=no-store Pragma=False denylist:jti=1 TTL=2 família=[['REVOKED', '2', 't']] LOGOUT metadata={} |
| CA-05.2 | logout sob impersonation, corpo {} | passou | POST /api/v1/auth/logout -> 204  refresh_token inalterado=True auditoria actor/ticket=[['01900000-0000-7000-8000-0000000001a0', 'SUP-12345678']] |
| CA-05.3 | corpo {"campo": 1} | passou | POST /api/v1/auth/logout -> 400 ERR-VAL-001 |
| CA-05.3 | corpo {"": "valor"} | passou | POST /api/v1/auth/logout -> 400 ERR-VAL-001 |
| CA-05.3 | corpo {"sessao": null} | passou | POST /api/v1/auth/logout -> 400 ERR-VAL-001 |
| CA-05.3 | corpo [] | passou | POST /api/v1/auth/logout -> 400 ERR-VAL-001 |
| CA-05.3 | corpo "logout" | passou | POST /api/v1/auth/logout -> 400 ERR-VAL-001 |
| CA-05.3 | corpo { | passou | POST /api/v1/auth/logout -> 400 ERR-VAL-001 |
| CA-05.4 | família já REVOKED | passou | POST /api/v1/auth/logout -> 204  família=[['REVOKED', '1', 't']] |
| CA-05.5 | sem Authorization | passou | POST /api/v1/auth/logout -> 401 ERR-AUTH-002 |
| CA-05.5 | exp = agora-1 | passou | POST /api/v1/auth/logout -> 401 ERR-AUTH-002 |
| CA-05.5 | jti em denylist | passou | POST /api/v1/auth/logout -> 401 ERR-AUTH-002 |
| CA-05.5 | assinatura forjada | passou | POST /api/v1/auth/logout -> 401 ERR-AUTH-002 |
| CA-05.6 | dois logouts simultâneos | passou | respostas=[204, 204] 3ª chamada=401 ERR-AUTH-002 |
| CA-05.8 | corpo de 65537 bytes | passou | POST /api/v1/auth/logout -> 413 ERR-REQ-003 |
| CA-05.8 | text/plain 5 bytes | passou | POST /api/v1/auth/logout -> 415 ERR-REQ-004 |
| CA-05.8 | sub em denylist com timestamp = iat | passou | -> 403 ERR-AUTH-004 |
| CA-05.8 | tenant em denylist | passou | -> 403 ERR-CTX-002 |
| CA-05.7 | Redis indisponível (container pausado) no logout | passou | POST /logout -> 503 ERR-SYS-002 em 5.1s; família=[['ACTIVE', '1']]; LOGOUT +0 |
| CA-05.7b | após o Redis voltar, o mesmo logout funciona | passou | -> 204 |

### M-10 · Estado do usuário (RF-10, RF-13)

Resumo: 16 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-10.1 | suspensão global (reason 5 chars) | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000104/status -> 200  scope=GLOBAL group_id=None BD=SUSPENDED família=[['REVOKED', '1', 't']] denylist:user=1 EV-03 +1 auditoria=1 |
| CA-10.1b | token antigo do suspenso é barrado | passou | GET /api/v1/auth/me -> 403 ERR-AUTH-004 |
| CA-10.5 | SUSPENDED repetido reexecuta efeitos | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000104/status -> 200  EV-03 +1 |
| CA-13.1 | reativação global de LOCKED | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000104/status -> 200  BD status=ACTIVE falhas=0 locked_until=null EV-03 +0 |
| CA-13.1b | login após reativação | passou | POST /api/v1/auth/login -> 200  (denylist:user ainda presente não deve barrar token novo) |
| CA-10.2 | suspensão em grupo por TENANT_ADMIN | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000103/status -> 200  scope=GROUP vínculos=[['SUSPENDED', '50']] família=[['REVOKED', '1', 't']] EV-03 +0 user_account=ACTIVE |
| CA-13.2 | reativação em grupo por TENANT_ADMIN | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000103/status -> 200  vínculos=[['ACTIVE', '50']] |
| CA-13.2b | reativação repetida (já ACTIVE) | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000103/status -> 200 |
| CA-10.3 | proprio_usuario | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000101/status -> 403 ERR-CTX-007 |
| CA-10.3 | proprietario | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000105/status -> 403 ERR-CTX-007 |
| CA-10.3 | sem_vinculo | passou | PATCH /api/v1/users/01900000-0000-7000-8000-0000000001a0/status -> 403 ERR-CTX-007 |
| CA-10.4 | inexistente por PLATFORM_ADMIN | passou | PATCH /api/v1/users/01900000-0000-7000-8000-999999999999/status -> 404 ERR-CTX-008 |
| CA-10.4 | inexistente por TENANT_ADMIN | passou | PATCH /api/v1/users/01900000-0000-7000-8000-999999999999/status -> 403 ERR-CTX-007 |
| CA-13.3 | {"status":"ACTIVE","reason":"Reativa"} | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000104/status -> 200 |
| CA-13.3 | {"status":"LOCKED","reason":"Bloqueio"} | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000104/status -> 400 ERR-VAL-001 |
| CA-13.3 | {"status":"ACTIVE","reason":"1234"} | passou | PATCH /api/v1/users/01900000-0000-7000-8000-000000000104/status -> 400 ERR-VAL-001 |

### M-11 · Esquema e migrações (RF-19)

Resumo: 6 passou, 1 coberto só pela suíte automatizada, 1 falhou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-19.1 | migração em base vazia + seed de papéis | passou | migrações=['20261103011650_InitialCreate', '20261117001520_AddServiceAccount', '20261204004614_AddUserProvisioning'] tabelas ENT-01..10=10 identity_app=1 FORCE RLS em=['member_role', 'service_account', 'tenant_member', 'tenant_scope'] role=4 permissões distintas (sem produtos:criar do seed)=18 (17 + usuario:criar da AddUserProvisioning) JWKS=200 |
| CA-19.2 | reinício idempotente (green reiniciado) | passou | docker restart identity-service-green -> log 'Esquema já migrado ... nenhum DDL executado'=True; role=4; histórico=3; JWKS green=200 |
| CA-19.3 | DB_CONNECTION_STRING='' | passou | docker run ... -> exit=1; 'Now listening' no log=False; última linha=Variáveis de ambiente obrigatórias não fornecidas (DB_CONNECTION_STRING/DB_HOST/DATABASE_URL, REDIS_CONNECTION_STRING/REDIS_HOST/REDIS_URL, KAFKA_BOOTSTRAP_SERV |
| CA-19.3 | DB_CONNECTION_STRING='Host=127.0.0.1;Port=5433;Database=identity;Username=invalido' | passou | docker run ... -> exit=1; 'Now listening' no log=False; última linha=Falha ao executar migrações: Failed to connect to 127.0.0.1:5433 |
| CA-19.4 | DELETE de tenant referenciado | passou | psql BEGIN; DELETE FROM tenant (HQ); ROLLBACK -> ERROR:  update or delete on table "tenant" violates foreign key constraint "fk_auth_audit_log_tenant_id" on table "auth_audit_log" |
| CA-19.5 | FORCE RLS e identity_app sem DDL | passou | identity_app CREATE db/schema, super, createrole, createdb, bypassrls=['f', 'f', 'f', 'f', 'f', 'f']; tabelas de que é dono=0; FORCE RLS em ['member_role', 'service_account', 'tenant_member', 'tenant_scope'] (tabelas com tenant_id) |
| CA-19.6 | DbContext scoped sem pooling | coberto só pela suíte automatizada | DI interno; ver CA_19_6_* |
| CA-19.1 (blue/green) | subida simultânea das duas instâncias com base vazia | **falhou** | docker compose up (blue e green juntos): blue registrou 'Falha ao executar migrações: 42P07: relation "service_account" already exists' e reiniciou (RestartCount=1); green aplicou as 3 migrações |

### M-12 · Estado do tenant (RF-09, RF-12)

Resumo: 14 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-09.1 | suspensão de tenant por PLATFORM_ADMIN | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000030/status -> 200  BD=SUSPENDED denylist:tenant=1 TTL=899 família=[['REVOKED', '1', 't']] EV-02 +1 |
| CA-09.1b | token SINGLE do tenant suspenso é barrado | passou | GET /api/v1/auth/me -> 403 ERR-CTX-002 |
| CA-09.2 | suspensão repetida | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000030/status -> 200  EV-02 +1 auditoria +1 |
| CA-12.1 | reativação remove denylist | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000030/status -> 200  denylist=0 outbox +0 |
| CA-12.2 | reativação repetida | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000030/status -> 200 |
| CA-09.3 | PLATFORM_ADMIN reason='1234' | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000010/status -> 400 ERR-VAL-001 |
| CA-09.3 | PLATFORM_ADMIN reason='   ab   ' | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000010/status -> 400 ERR-VAL-001 |
| CA-09.3 | NONE/BUYER reason='Suspensao indevida' | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000010/status -> 403 ERR-CTX-007 |
| CA-09.3 | SUPPORT_AGENT reason='Tentativa suporte' | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000010/status -> 403 ERR-CTX-007 |
| RN-144 (C8) | TENANT_ADMIN dono do tenant (is_owner) suspende o próprio tenant | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000010/status -> 200 (permitido pela C8; tenant reativado em seguida pelo PLATFORM_ADMIN) |
| CA-12.3 | invalido-uuid | passou | PATCH /api/v1/tenants/invalido-uuid/status -> 400 ERR-VAL-001 |
| CA-12.3 | 01900000-0000-7000-8000-999999999999 | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-999999999999/status -> 404 ERR-CTX-008 |
| RN-144 (C8) | TENANT_ADMIN não-dono (is_owner=false) tenta suspender | passou | PATCH /api/v1/tenants/01a24d9b-18c5-7101-bf59-e64edba8c1aa/status -> 403 ERR-CTX-007 is_owner=f |
| CA-09.4 | Redis indisponível na suspensão de tenant | passou | PATCH /api/v1/tenants/01900000-0000-7000-8000-000000000020/status -> 503 ERR-SYS-002 em 5.8s; tenant=ACTIVE |

### M-13 · Isolamento (RF-16)

Resumo: 6 coberto só pela suíte automatizada, 5 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-16.4 | INSERT em tenant_scope de outro tenant (identity_app) | passou | -> ERROR:  new row violates row-level security policy for table "tenant_scope" |
| CA-16.4 | INSERT ... RETURNING no próprio tenant | passou | -> rc=0 INSERT 0 1 (ROLLBACK ao final) |
| CA-16.5 | UPDATE cruzado afeta 0 linhas | passou | -> UPDATE 0 |
| CA-16.5 | UPDATE movendo tenant_id para TEN2 | passou | -> ERROR:  new row violates row-level security policy for table "tenant_member" |
| CA-16.8 (parcial) | sessão limpa (variáveis vazias) não enxerga tenant_member | passou | -> count=0 |
| CA-16.1 | camada 2 filtro LINQ | coberto só pela suíte automatizada | camada interna do EF/DbContext; ver CA_16_1_*; efeito HTTP: CA-08.6 e CA-07.6 negam escrita cruzada |
| CA-16.2 | camada 2 50 tenants e bypass | coberto só pela suíte automatizada | camada interna do EF/DbContext; ver CA_16_2_*; efeito HTTP: CA-08.6 e CA-07.6 negam escrita cruzada |
| CA-16.3 | camada 3 interceptor de escrita | coberto só pela suíte automatizada | camada interna do EF/DbContext; ver CA_16_3_*; efeito HTTP: CA-08.6 e CA-07.6 negam escrita cruzada |
| CA-16.6 | ExecuteWithBypassAsync reposição | coberto só pela suíte automatizada | camada interna do EF/DbContext; ver CA_16_6_*; efeito HTTP: CA-08.6 e CA-07.6 negam escrita cruzada |
| CA-16.7 | reposição sob 25P02 | coberto só pela suíte automatizada | camada interna do EF/DbContext; ver CA_16_7_*; efeito HTTP: CA-08.6 e CA-07.6 negam escrita cruzada |
| CA-16.8 | pool reconfigura variáveis (interceptor) | coberto só pela suíte automatizada | camada interna do EF/DbContext; ver CA_16_8_*; efeito HTTP: CA-08.6 e CA-07.6 negam escrita cruzada |

### M-14 · Eventos e outbox (RF-14)

Resumo: 9 passou, 1 não aplicável, 1 falhou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-14.1 | EV-01 empresa_cadastrada publicado | passou | outbox=['PUBLISHED', '0', 't'] latência=0.01s Kafka key=tenant:True headers=['acting_scope', 'context_jws', 'correlation_id', 'event_id', 'group_id', 'initiator_user_id', 'tenant_id', 'traceparent'] acting_scope=TENANT_ADMIN context_jws RS256 válido=True exp-iat=300 |
| CA-14.2 | EV-02 tenant_bloqueado com personificação | passou | impersonate=200 PATCH=200 outbox=PUBLISHED initiator=admin:True actor=suporte:True |
| CA-14.3 | EV-03 por 5 falhas de login | passou | key=user_id:True headers=['acting_scope', 'context_jws', 'correlation_id', 'event_id', 'initiator_user_id', 'traceparent'] status=LOCKED reason ok=True |
| CA-14.4 | EV-03 por suspensão administrativa (token MACRO_GROUP) | passou | switch MACRO=200 PATCH=200 headers=['acting_scope', 'context_jws', 'correlation_id', 'event_id', 'group_id', 'initiator_user_id', 'traceparent'] group_id=True status=SUSPENDED locked_until=None |
| CA-14.5 | EV-04 sessao_comprometida | passou | reuso=401 ERR-AUTH-006 acting_scope=BUYER context_jws.allowed_tenants=['01900000-0000-7000-8000-000000000010'] |
| CA-14.6 | latência outbox → PUBLISHED (todas as mensagens do teste) | passou | mensagens=65 max=0.70s média=0.29s (inclui 48 EV-01 do arranjo em sequência) |
| CA-14.8 (fora longo) | Kafka pausado: worker não aborta e incrementa retry mantendo PENDING | passou | criação com Kafka fora -> 201 (evento na outbox); evolução (s: [status,retry])=[(5, [('PENDING', '0'), ('PENDING', '0')]), (10, [('PENDING', '1'), ('PENDING', '1')]), (15, [('PENDING', '2'), ('PENDING', '2')]), (20, [('PENDING', '3'), ('PENDING', '3')]), (25, [('PENDING', '3'), ('PENDING', '3')]), (30, [('PENDING', '4'), ('PENDING', '4')]), (35, [('FAILED', '5'), ('FAILED', '5')]), (40, [('FAILED', '5'), ('FAILED', '5')]), (45, [('FAILED', '5'), ('FAILED', '5')]), (50, [('FAILED', '5'), ('FAILED', '5')]), (55, [('FAILED', '5'), ('FAILED', '5')]), (60, [('FAILED', '5'), ('FAILED', '5')])]; app viva=200 |
| CA-14.7 | após falhas repetidas: retry até 5 → FAILED | passou | estado após ~60 s de broker fora=[['FAILED', '5'], ['FAILED', '5']] |
| CA-14.8b | broker retomado: mensagens PENDING publicadas | não aplicável | estado final=[['FAILED', '5'], ['FAILED', '5']]; mensagens no tópico com essas chaves=2 — *com o broker fora por ~60 s as mensagens esgotaram as 5 tentativas (FAILED), comportamento previsto no CA-14.7; a retomada foi verificada com indisponibilidade curta (t_kafka2)* |
| CA-14.7 (divergência) | mensagem marcada FAILED na outbox chegou ao tópico depois que o broker voltou | **falhou** | broker pausado ~60 s com 2 eventos EV-01 na outbox: ambos terminaram FAILED (retry 5). Depois de retomar o broker, o evento 'Kafka fora 0' apareceu 2 vezes no tópico (mesmo event_id) e o 'Kafka fora 1' nenhuma. FAILED na outbox não indica 'não entregue' |
| CA-14.8 | Kafka pausado ~9 s: retry incrementa e, ao voltar, PUBLISHED | passou | durante=[['PENDING', '1'], ['PENDING', '1']]; depois=[['PUBLISHED', '1'], ['PUBLISHED', '1']]; cópias no tópico por chave={'7740e3': 2, '675dc3': 1} — *na retomada, um dos dois eventos chegou duplicado ao tópico (mesmo event_id); at-least-once é previsto na spec (M-14 §'Concorrência', consumidor desduplica por event_id)* |

### QW-01 · Auto-contexto no login

Resumo: 9 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-QW01.1 | login só email/senha (regressão) | passou | POST /api/v1/auth/login -> 200 |
| CA-QW01.2 | alvo explícito → SINGLE; refresh mantém contexto | passou | POST /api/v1/auth/login -> 200  view_mode=SINGLE roles=['GROUP_MANAGER'] context=True RT=[['SINGLE', 'TENANT_ADMIN']] auditoria=['CONTEXT_SWITCHED', 'LOGIN_SUCCESS'] refresh→200 view_mode=SINGLE |
| RN-QW01.7 | LOGIN_SUCCESS e CONTEXT_SWITCHED na mesma operação | passou | últimos eventos=['CONTEXT_SWITCHED', 'LOGIN_SUCCESS'] |
| CA-QW01.4 | auto_context com multi-tenant | passou | POST /api/v1/auth/login -> 200  view_mode=NONE |
| CA-QW01.5 | alvo sem vínculo | passou | POST /api/v1/auth/login -> 403 ERR-CTX-001 refresh_token +0 |
| CA-QW01.6 | só target_scope | passou | POST /api/v1/auth/login -> 400 ERR-VAL-001 |
| CA-QW01.6 | auto_context string | passou | POST /api/v1/auth/login -> 400 ERR-VAL-001 |
| CA-QW01.7 | senha errada com alvo válido | passou | POST /api/v1/auth/login -> 401 ERR-AUTH-001 |
| CA-QW01.3 | auto_context com 1 contexto e 1 escopo | passou | POST /api/v1/auth/login -> 200  contextos=1 escopos=[['CARRIER']] view_mode=SINGLE scope=CARRIER (usuário criado pela EP-15 em tenant só CARRIER) |

### QW-02 · GET /api/v1/auth/me

Resumo: 6 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-QW02.1 | token SINGLE → claims iguais | passou | GET /api/v1/auth/me -> 200  diferenças=[] CC=no-store |
| CA-QW02.2 | token NONE | passou | GET /api/v1/auth/me -> 200 |
| CA-QW02.3 | token de impersonation | passou | GET /api/v1/auth/me -> 200  act={'sub': '01900000-0000-7000-8000-0000000001a0', 'ticket_id': 'SUP-123'} |
| CA-QW02.4 | sem Authorization | passou | GET /api/v1/auth/me -> 401 ERR-AUTH-002 application/problem+json; charset=utf-8 |
| CA-QW02.5 | jti revogado por logout | passou | GET /api/v1/auth/me -> 401 ERR-AUTH-002 |
| QW-02 405 | POST em /me | passou | POST /api/v1/auth/me -> 405 ERR-REQ-002 |

### QW-04 · OpenAPI e Swagger

Resumo: 4 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-QW04.1 | GET /openapi.json | passou | -> 200 openapi=3.1.0 CC=public, max-age=300 paths=19 |
| CA-QW04.3 | GET /swagger | passou | -> 200 text/html; charset=utf-8 referencia /openapi.json=True |
| CA-QW04.2 (parcial) | toda operação do documento existe na aplicação | passou | operações sem rota=[]; sentido inverso (rota sem documento) coberto só pela suíte: CA_QW04_2 |
| CA-QW04.4 | OPENAPI_ENABLED=false → /openapi.json e /swagger 404 | passou | instância extra qa-nootel: /openapi.json -> 404 ERR-REQ-001; /swagger -> 404 ERR-REQ-001 |

### NEW-06 · Client Credentials

Resumo: 11 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-NEW06.9 | RLS impede leitura de service_account fora do fluxo de autenticação | passou | identity_app sem app.auth_flow -> count=0 |
| CA-NEW06.1 | form-urlencoded → JWT de serviço | passou | POST /api/v1/auth/token -> 200 token_use=service client_id=order-service fid=False view_mode=SINGLE scope=BUYER refresh=False |
| CA-NEW06.8 | SERVICE_TOKEN_ISSUED gravado | passou | auditoria +1 user_id=null tenant/group preenchidos=True metadata={"client_id": "order-service"} |
| CA-NEW06.2 | Basic e JSON | passou | Basic -> 200; JSON -> 200 |
| CA-NEW06.3 | segredo errado / inexistente / suspensa idênticos | passou | respostas (status, code, title, detail)=(401, 'ERR-AUTH-001', 'Credenciais inválidas', 'Credenciais inválidas') iguais=True |
| CA-NEW06.4 | grant_type=password | passou | -> 400 ERR-VAL-001 |
| NEW-06 415 | Content-Type text/plain | passou | -> 415 ERR-REQ-004 |
| CA-NEW06.5 | tenant suspenso | passou | -> 403 ERR-CTX-002 |
| CA-NEW06.6 | token de serviço no switch-context | passou | POST /api/v1/auth/switch-context -> 401 ERR-AUTH-002 |
| CA-NEW06.7 | introspect de token de serviço | passou | -> 200 active=True token_use=None |
| CA-NEW06.9 | migração e RLS de service_account | passou | migração AddServiceAccount no histórico (CA-19.1) e identity_app sem auth_flow lê 0 linhas (ver linha CA-NEW06.9 em M-13) |

### NEW-07 · Métricas OpenTelemetry

Resumo: 4 passou, 1 não aplicável

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-NEW07.1 | identity.tokens.issued por kind (user/impersonation/service) | passou | valores={'user': 41.0, 'impersonation': 8.0, 'service': 3.0} |
| CA-NEW07.2 | sem token em rota protegida incrementa identity.problems{ERR-AUTH-002,401} | passou | 25.0 -> 26.0 |
| CA-NEW07.3 | jti revogado incrementa identity.denylist.hits{kind=jti} | passou | 4.0 -> 5.0 |
| CA-NEW07.4 | coletor OTLP inacessível: JWKS 200 e identity.jwks.requests incrementa | passou | OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317 (inexistente); JWKS=200; contador 6.0 -> 7.0 |
| CA-NEW07.5 | séries no backend de homologação | não aplicável | exige o backend de métricas de homologação; fora do escopo (só ambiente local) |

### NEW-08 · Cadastro de usuário (EP-15, EP-16, EP-17)

Resumo: 52 passou

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-NEW08.1 | TENANT_ADMIN cadastra no próprio tenant | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 201  campos=['can_view_group', 'created_at', 'email', 'is_owner', 'member_id', 'must_change_password', 'name', 'platform_role', 'roles', 'status', 'temporary_password', 'temporary_password_expires_at', 'tenant_id', 'user_id'] temporary_password presente=True hash na resposta=False Cache-Control=no-store |
| CA-NEW08.2 | usuário aparece como membro com os papéis pedidos | passou | tenant_member/member_role=[['ACTIVE', 'BUYER_OPERATOR']] |
| CA-NEW08.13 | EV-05 na outbox com context_jws, sem PII | passou | outbox=PUBLISHED headers=['acting_scope', 'context_jws', 'correlation_id', 'event_id', 'group_id', 'initiator_user_id', 'tenant_id', 'traceparent'] email/nome/senha no payload=False |
| CA-NEW08.14 (cadastro) | USER_CREATED e MEMBER_ADDED sem PII | passou | auditoria=['USER_CREATED', 'MEMBER_ADDED'] metadata=['{}', '{}'] |
| CA-NEW08.10 | login com senha temporária válida | passou | POST /api/v1/auth/login -> 403 ERR-AUTH-011 token emitido=False falhas=0 |
| CA-NEW08.10 | login com senha temporária vencida | passou | POST /api/v1/auth/login -> 401 ERR-AUTH-001 falhas=0 (não incrementa) |
| CA-NEW08.12 | EP-16 com senha atual errada | passou | POST /api/v1/auth/change-password -> 401 ERR-AUTH-001 falhas=1 |
| EP-16 | nova senha igual à atual | passou | POST /api/v1/auth/change-password -> 422 ERR-VAL-003 |
| EP-16 | nova senha fora da política | passou | POST /api/v1/auth/change-password -> 422 ERR-VAL-003 |
| EP-16 | corpo sem new_password | passou | POST /api/v1/auth/change-password -> 400 ERR-VAL-001 |
| CA-NEW08.11 | troca de senha e login com a nova | passou | EP-16 -> 204 CC=no-store must_change/validade/falhas=['f', 'null', '0'] login nova=200 login temporária=401 ERR-AUTH-001 |
| CA-NEW08.14 (troca) | PASSWORD_CHANGED sem PII | passou | PASSWORD_CHANGED=1 metadata={} |
| CA-NEW08.12 | EP-16 em conta do seed sem troca obrigatória | passou | POST /api/v1/auth/change-password -> 401 ERR-AUTH-001 |
| CA-NEW08.3 | papel inexistente: erro do EP-07, nada criado | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 404 ERR-CTX-008 users +0 |
| CA-NEW08.3 | papel com escopo inativo: 422, nada criado | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 422 ERR-CTX-006 users +0 |
| CA-NEW08.4 | PLATFORM_ADMIN cadastra em outro tenant | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000030/users -> 201 |
| CA-NEW08.4 | PLATFORM_ADMIN tenant inexistente | passou | POST /api/v1/tenants/01900000-0000-7000-8000-999999999999/users -> 404 ERR-CTX-008 |
| CA-NEW08.5 | TENANT_ADMIN sem usuario:criar (token cunhado com a chave de teste) | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 403 ERR-CTX-007 |
| CA-NEW08.5 | TENANT_ADMIN de outro tenant | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000020/users -> 403 ERR-CTX-007 |
| CA-NEW08.5 | BUYER | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 403 ERR-CTX-007 |
| CA-NEW08.5 | token com act | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 403 ERR-CTX-007 |
| CA-NEW08.6 | sem token | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 401 ERR-AUTH-002 |
| CA-NEW08.7 | e-mail já cadastrado em maiúsculas | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 409 ERR-CTX-005 |
| CA-NEW08.8 | e-mail malformado | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 422 ERR-VAL-003 |
| CA-NEW08.9 | platform_role | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 400 ERR-VAL-001 |
| CA-NEW08.9 | status | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 400 ERR-VAL-001 |
| CA-NEW08.9 | password | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 400 ERR-VAL-001 |
| CA-NEW08.9 | campo desconhecido | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 400 ERR-VAL-001 |
| CA-NEW08.9 | EMAIL_INVITE | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 400 ERR-VAL-001 |
| CA-NEW08.9 | name 1 char após trim | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 400 ERR-VAL-001 |
| CA-NEW08.9 | name 161 chars | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 400 ERR-VAL-001 |
| CA-NEW08.9 (borda) | name 2 chars | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 201 |
| CA-NEW08.9 (borda) | name 160 chars | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users -> 201 |
| CA-NEW08.15 | AddUserProvisioning aplicada; GROUP_MANAGER tem usuario:criar | passou | usuario:criar em GROUP_MANAGER=t; migração no histórico |
| CA-NEW08.16 | TENANT_ADMIN reemite senha temporária | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-c214-7fb6-935b-e0bc0cfc31de/temporary-password -> 200  nova!=anterior=True validade≈72h CC=no-store auditoria TEMP_PASSWORD_REISSUED actor=admin:True metadata={} |
| CA-NEW08.16 | PLATFORM_ADMIN reemite | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-c214-7fb6-935b-e0bc0cfc31de/temporary-password -> 200 |
| CA-NEW08.17 | senha anterior deixa de valer (login e EP-16) | passou | login anterior=401 ERR-AUTH-001; EP-16 anterior=401 ERR-AUTH-001; login nova=403 ERR-AUTH-011 |
| EP-17 | corpo com chave | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-c214-7fb6-935b-e0bc0cfc31de/temporary-password -> 400 ERR-VAL-001 |
| CA-NEW08.18 | reemissão para conta sem troca pendente | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-9aaa-7b84-a373-fb44908b6c3d/temporary-password -> 403 ERR-CTX-007 |
| CA-NEW08.18 | reemissão para conta SUSPENDED | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-c754-7e0b-8a5a-91645f3c11c8/temporary-password -> 403 ERR-CTX-007 |
| CA-NEW08.19 | sem usuario:criar (token cunhado) | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-c214-7fb6-935b-e0bc0cfc31de/temporary-password -> 403 ERR-CTX-007 |
| CA-NEW08.19 | TENANT_ADMIN de outro tenant | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000020/users/01a24da2-c214-7fb6-935b-e0bc0cfc31de/temporary-password -> 403 ERR-CTX-007 |
| CA-NEW08.19 | token com act | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-c214-7fb6-935b-e0bc0cfc31de/temporary-password -> 403 ERR-CTX-007 |
| CA-NEW08.19 | sem token | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-c214-7fb6-935b-e0bc0cfc31de/temporary-password -> 401 ERR-AUTH-002 |
| CA-NEW08.20 | P em A (grupo X) e B (grupo Y): admins de A e B → 403; PLATFORM_ADMIN → 200 | passou | vínculo em B=201; admin B=403 ERR-CTX-007; admin A=403 ERR-CTX-007; hash inalterado=True; temporária de A ainda vale (login→403 ERR-AUTH-011); PLATFORM_ADMIN=200 |
| CA-NEW08.21 | mesmo cenário com P LOCKED | passou | admin B=403 ERR-CTX-007; admin A=403 ERR-CTX-007; status=LOCKED |
| EP-17 | conta LOCKED com troca pendente volta a ACTIVE | passou | POST /api/v1/tenants/01900000-0000-7000-8000-000000000010/users/01a24da2-cec4-793f-9180-19e6bb779d69/temporary-password -> 200  status/falhas=['ACTIVE', '0'] |
| CA-NEW08.12 | EP-16 em conta sem troca obrigatória (senha certa) não incrementa | passou | POST /api/v1/auth/change-password -> 401 ERR-AUTH-001 falhas antes/depois=0/0 |
| EP-16 | conta sem troca obrigatória com senha errada | passou | POST /api/v1/auth/change-password -> 401 ERR-AUTH-001 falhas=0->1 |
| EP-16 | e-mail inexistente (indistinguível) | passou | POST /api/v1/auth/change-password -> 401 ERR-AUTH-001 |
| RN-NEW08.4 | TEMP_PASSWORD_TTL_HOURS=169 impede a subida | passou | docker run -> exit=139; 'Now listening'=False; msg=['Unhandled exception. System.InvalidOperationException: TEMP_PASSWORD_TTL_HOURS inválida: informe um inteiro de 1 a 168 (horas).'] |
| RN-NEW08.4 | TEMP_PASSWORD_TTL_HOURS=0 impede a subida | passou | docker run -> exit=139; 'Now listening'=False; msg=['Unhandled exception. System.InvalidOperationException: TEMP_PASSWORD_TTL_HOURS inválida: informe um inteiro de 1 a 168 (horas).'] |

### NEW-09 · /metrics, traceparent, X-Ray e logs JSON

Resumo: 19 passou, 3 falhou, 1 pendente

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| CA-NEW09.11 | traceparent no evento (OTLP ativo) | passou | traceparent=00-6b15ebad2f0b1f892... formato W3C=True |
| CA-NEW09.16 | trace-id no formato X-Ray (8 hex = epoch) | passou | 8 primeiros hex=6b15ebad -> epoch 1796598701 (agora 1796598714) |
| CA-NEW09.1 | sem METRICS_ENABLED (green) → 404 | passou | GET green /metrics -> 404 ERR-REQ-001 |
| CA-NEW09.2 | METRICS_ENABLED=true (blue) sem token | passou | -> 200 CT=text/plain; version=0.0.4; charset=utf-8 CC=no-store |
| CA-NEW09.3 | série do JWKS | passou | http_requests_total{service="usuarios-service",method="GET",path="/.well-known/jwks.json",status_code="200"} 6 |
| CA-NEW09.4 | dois tenants → uma série com o template | passou | séries=['http_requests_total{service="usuarios-service",method="POST",path="/api/v1/tenants/{tenant_id}/members",status_code="201"} 54', 'http_requests_total{service="usuarios-service",method="POST",path="/api/v1/tenants/{tenant_id}/members",status_code="400"} 17', 'http_requests_total{service="usuarios-service",method="POST",path="/api/v1/tenants/{tenant_id}/members",status_code="409"} 4', 'http_requests_total{service="usuarios-service",method="POST",path="/api/v1/tenants/{tenant_id}/members",status_code="422"} 1', 'http_requests_total{service="usuarios-service",method="POST",path="/api/v1/tenants/{tenant_id}/members",status_code="403"} 2', 'http_requests_total{service="usuarios-service",method="POST",path="/api/v1/tenants/{tenant_id}/members",status_code="404"} 3', 'http_requests_total{service="usuarios-service",method="POST",path="/api/v1/tenants/{tenant_id}/members",status_code="401"} 1'] |
| CA-NEW09.5 | rota inexistente → unmatched | passou | séries unmatched=['http_requests_total{service="usuarios-service",method="GET",path="unmatched",status_code="404"} 4', 'http_requests_total{service="usuarios-service",method="GET",path="unmatched",status_code="405"} 1', 'http_requests_total{service="usuarios-service",method="POST",path="unmatched",status_code="405"} 2'] |
| CA-NEW09.6 | histograma http_request_duration_seconds | passou | exemplo=http_request_duration_seconds_bucket{service="usuarios-service",method="POST",path="/api/v1/auth/login",le="0.005"} 15 |
| CA-NEW09.7 | nenhum dado pessoal/identificador em /metrics | passou | ocorrências=[] |
| CA-NEW09.10 | openapi.json sem /metrics | passou | /metrics em paths=False; teste de deriva CA_QW04_2 coberto pela suíte |
| RN-NEW09.9 | /metrics e /health não contados | passou | séries com /metrics ou /health=[] |
| Docs/Observabilidade §5.1 | séries identity.* expostas como identity_* (contadores) | **falhou** | nomes reais=['identityservice_identity_denylist_hits', 'identityservice_identity_jwks_requests', 'identityservice_identity_outbox_published', 'identityservice_identity_problems', 'identityservice_identity_tokens_issued']; tipos=['gauge', 'gauge', 'gauge', 'gauge', 'gauge'] |
| CA-NEW09.13 | LOG_FORMAT=json: linhas JSON com correlationId do pedido | passou | linhas=40 não-JSON=0 linhas com correlationId=01a24da4…: 4; níveis=['INFO'] |
| CA-NEW09.14 | login com senha errada não grava e-mail/senha/token | passou | ocorrências=[] |
| CA-NEW09.13 (subida) | todas as linhas do log desde a subida são JSON | **falhou** | linhas não-JSON=5 de 9255; exemplos=['Cannot load library libgssapi_krb5.so.2 ', 'Error: libgssapi_krb5.so.2: cannot open shared object file: No such file or directory', 'Falha ao executar migrações: 42P07: relation "service_account" already exists'] |
| CA-NEW09.15 | sem LOG_FORMAT (green): logs em texto | passou | linhas JSON=0 de 30; exemplo=info: Microsoft.EntityFrameworkCore.Database.Command[20101] |
| Observação | volume de log INFO do EF (poll da outbox a cada 500 ms) | **falhou** | linhas 'Executed DbCommand' em INFO na janela de ~2 s=12 |
| CA-NEW09.8 | METRICS_ENABLED=abc impede a subida | passou | docker run -> exit=139; 'Now listening'=False; msg=['Unhandled exception. System.InvalidOperationException: METRICS_ENABLED inválida: use true ou false.'] |
| RN-NEW09.6 | LOG_FORMAT=xml impede a subida | passou | docker run -> exit=139; 'Now listening'=False; msg=['Unhandled exception. System.InvalidOperationException: LOG_FORMAT inválida: use text ou json.'] |
| CA-NEW09.12 | sem OTLP: evento sem traceparent (ausente) e demais headers iguais | passou | POST /tenants (instância sem OTEL_EXPORTER_OTLP_ENDPOINT) -> 201; headers=['acting_scope', 'context_jws', 'correlation_id', 'event_id', 'group_id', 'initiator_user_id', 'tenant_id'] |
| RN-NEW09.1 | sem variáveis novas: /metrics inexistente e respostas iguais | passou | /metrics -> 404; /me -> 200 |
| CA-NEW09.9 | service.name do recurso OTel | pendente | sem coletor OTLP local não há como ler o recurso exportado; a pessoa confere em homologação (coberto pela suíte: CA_NEW09_9) |
| CA-NEW09.17 | falha no coletor OTLP não altera respostas nem eventos | passou | todo o teste rodou com OTEL_EXPORTER_OTLP_ENDPOINT apontando para coletor inexistente: respostas normais e eventos gravados/publicados (M-14) |

### Ferramentas

Resumo: 1 pendente

| RF/CA | Cenário | Resultado | Evidência (comando → resposta relevante) |
|---|---|---|---|
| Newman | coleção Docs/postman-collection-b2b.json | pendente | newman não está instalado nesta máquina; os mesmos fluxos foram exercidos por script Python (requests) |
## 4. Achados (falhas) — passos, esperado × obtido

### A-01 · Outbox: `FAILED` não corresponde a "não entregue" (Média · M-14)
- **Passos:** (1) `docker pause identity-kafka`; (2) como `PLATFORM_ADMIN`, criar 2 tenants (`POST /api/v1/tenants` → 201; 2 EV-01 `PENDING` na outbox); (3) esperar ~60 s: `retry_count` sobe 1, 2, …, 5 e as duas linhas ficam `FAILED`; (4) `docker unpause identity-kafka`; (5) ler o tópico `empresa_cadastrada`.
- **Esperado (CA-14.7/RN-169):** `FAILED` = esgotou as 5 tentativas **sem** publicar; nada desses eventos aparece no tópico (ou, se o produtor entregar, a outbox registra isso).
- **Obtido:** o 1º evento aparece **2 vezes** no tópico (mesmo `event_id`), e o 2º, nenhuma. A outbox mostra os dois como `FAILED, retry 5`.
- **Causa provável:** a mensagem continua na fila interna do produtor depois que o worker desiste da espera de 3000 ms; a entrega acontece depois, sem retorno para a outbox. Com indisponibilidade curta (~9 s), os eventos voltaram a `PUBLISHED`, mas um chegou duplicado. Isso é *at-least-once*, previsto na spec (o consumidor desduplica por `event_id`); a divergência com `FAILED` não está prevista.

### A-02 · Migração concorrente na subida blue/green (Média · M-11)
- **Passos:** volumes vazios → `docker compose -f docker-compose.yml up -d` (blue e green juntos) → `docker inspect -f '{{.RestartCount}}' identity-service-blue` → `docker logs identity-service-blue`.
- **Esperado:** só uma instância aplica as migrações (lock) e a outra espera ou encontra o esquema pronto; nenhuma cai.
- **Obtido:** blue com `RestartCount=1` e log `Falha ao executar migrações: 42P07: relation "service_account" already exists`; o green aplicou as 3 migrações. O blue só subiu porque o Docker o reiniciou (`restart: unless-stopped`). Em orquestrador sem reinício, ou com o reinício contado como falha de deploy, a subida quebra.

### A-03 · Chave RSA inválida não falha na subida (Média · M-00/M-07)
- **Passos:** `docker run` da imagem com `JWT_RSA_PRIVATE_KEY_PEM` = só a linha de cabeçalho da PEM (demais variáveis válidas) → `GET /health/live`, `GET /.well-known/jwks.json`, `POST /api/v1/auth/login`.
- **Esperado:** falhar na subida, como já acontece com variável ausente (CA-19.3/RN-NEW09.6). Na pior hipótese, 503 `ERR-SYS-002` nas rotas que usam a chave (CA-17.1/CA-11.2/RN-29) e `/health/live` 200.
- **Obtido:** o container fica `running` ("Now listening") e as três rotas respondem **500 `ERR-SYS-001`**, inclusive `/health/live`. O log não diz a causa (só `Internal or infrastructure error occurred. Code: ERR-SYS-001`). A importação da PEM roda no construtor do `SigningKeyProvider` resolvido sob demanda, e a exceção (não `CryptographicException`) cai no 500 genérico.

### A-04 · Nomes e tipos das métricas `identity.*` em `/metrics` (Média · M-00 Telemetria)
- **Passos:** blue com `METRICS_ENABLED=true` → `GET /metrics`.
- **Esperado (Docs/Observabilidade.md §5.1; consultas do mesmo documento):** séries `identity_*` como contadores (`identity_tokens_issued_total`, `identity_problems_total`, …).
- **Obtido:** `identityservice_identity_tokens_issued`, `identityservice_identity_problems`, `identityservice_identity_denylist_hits`, `identityservice_identity_jwks_requests` e `identityservice_identity_outbox_published`, todas com `# TYPE … gauge` e sem `_total`, mais `prometheus_net_meteradapter_instruments_connected`. As consultas e alertas documentados (`rate(identity_tokens_issued_total[5m])` etc.) não casam com nada no Prometheus que raspa `/metrics`. As séries HTTP do guia (`http_requests_total`, `http_request_duration_seconds`) estão corretas.

### A-05 · Linhas não-JSON no log com `LOG_FORMAT=json` (Baixa · M-00/`Program.cs`)
- **Passos:** blue com `LOG_FORMAT=json` → `docker logs identity-service-blue`.
- **Esperado (CA-NEW09.13):** cada linha é um JSON válido.
- **Obtido:** nos pedidos, todas as linhas são JSON e trazem `correlationId` igual ao `X-Correlation-Id`. Na subida, porém, há 5 linhas em texto: `Cannot load library libgssapi_krb5.so.2` e `Error: libgssapi_krb5.so.2…` (stderr nativo do Npgsql) e `Falha ao executar migrações: 42P07…` (escrita direta no console).

### A-06 · Volume de log INFO do EF (Baixa · configuração de log)
- **Obtido:** `Microsoft.EntityFrameworkCore.Database.Command` em INFO registra o `SELECT * FROM outbox_message … FOR UPDATE SKIP LOCKED` a cada 500 ms, por instância: 9.255 linhas no blue em ~15 min. Gera ruído e custo de ingestão (CloudWatch). **Esperado:** categoria do EF em `Warning` nos ambientes publicados. Não há CA explícito; fica registrado como observação.

### A-07 · `Cache-Control` do JWKS diverge da spec congelada (Baixa, documental · M-07)
- **Passos:** `GET /.well-known/jwks.json?origem=gw` com corpo.
- **Esperado (CA-11.1, `40` §1, PRS-44):** `public, max-age=300`. **Obtido:** `public, max-age=3600, stale-while-revalidate=86400`, o que bate com Docs/Alinhamento-Ecossistema-B2B.md e com os testes da suíte. Os demais itens do CA passaram (200, `application/json; charset=utf-8`, 1 chave RSA/sig/RS256, `kid` configurado, `n` sem `=`, `e=AQAB`). Falta registrar um CR na spec, ou decidir pelo valor da spec.

### A-08 · CA-03.1 "roles vazio" × RG-12 (Baixa, documental · M-03)
- **Obtido:** `MACRO_GROUP` com 50 tenants → 200, 50 tenants ordenados, `jti` anterior na denylist, `roles=["BUYER_OPERATOR"]` e 5 permissões, que é a interseção dos papéis, como manda a RG-12 (`10-nucleo` §3) e a IF-09.5. O texto do CA-03.1 pede `roles` vazio (o exemplo dele provavelmente tinha papéis diferentes por tenant). A decisão sobre o texto do CA é do PO.

### A-09 · Login demora 60 s com o PostgreSQL fora (Baixa · M-00/M-11)
- **Passos:** `docker pause identity-postgres` → `POST /api/v1/auth/login`.
- **Obtido:** 503 `ERR-SYS-002` (correto), mas depois de 60,0 s. Com o Redis fora, as respostas 503 saíram em ~5 s. **Esperado:** resposta rápida (timeout de conexão menor), para não estourar o timeout do ALB/gateway.

### Observações sem falha
- Falha rápida por variável inválida (`METRICS_ENABLED=abc`, `LOG_FORMAT=xml`, `TEMP_PASSWORD_TTL_HOURS=0/169`): o processo não sobe, mas sai com código 139 (`Unhandled exception`), não 1. O CA-19.3 só exige 1 para o caso da BD, que retornou 1.
- O payload dos eventos traz um envelope com campos duplicados em camelCase e snake_case (`eventId`/`event_id`, `payload{…}`). Os campos exigidos pela spec estão presentes; os headers seguem a PRS-56 (ausentes quando sem valor).

## 5. O que não foi testado e por quê

- **Coberto só pela suíte (20):** CA-01.7, CA-04.7, CA-07.5, CA-08.5 (falha injetada no meio da transação); CA-11.2 (chave indisponível), CA-11.7, CA-11.8, CA-17.1 (falha da `ISigningKey` em memória; ver também A-03, que reproduz por fora uma chave inválida); CA-18.1 a CA-18.5 (IF-09 interna; efeito observável conferido via EP-02/EP-03); CA-19.6 (DI); CA-16.1, .2, .3, .6, .7, .8 (camadas EF internas; as camadas 4/RLS foram conferidas direto no PostgreSQL como `identity_app`, e a negação HTTP de escrita cruzada em CA-07.6 e CA-08.6). Testes em `tests/IdentityService.Acceptance/F00..F02AceitacaoTests.cs` (`CA_xx_y_*`), `tests/IdentityService.Tests/M15DocsTests.cs` e `Observabilidade09Tests.cs`.
- **Pendente:** CA-NEW09.9 (o `service.name` do recurso OTel exige um coletor para ler o que foi exportado; a pessoa confere em homologação); Newman (não instalado).
- **Não aplicável:** CA-NEW07.5 (backend de métricas de homologação, fora do ambiente local); retomada do CA-14.8 após 60 s fora (as mensagens esgotaram as tentativas como prevê o CA-14.7; a retomada foi provada com indisponibilidade curta).
- QW-03 (SDKs) não estava no escopo do cartão.

## 6. Encerramento

Ambiente derrubado ao final com `docker compose … down -v` (serviço e infraestrutura) e remoção das instâncias extras. Os volumes `identity_*` não existiam antes do teste.

> **Nota:** A-07 e A-08 registrados no 90-registo §13.
