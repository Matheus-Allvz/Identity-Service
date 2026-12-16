# Identity-Service
## Especificação Modular de Requisitos para LLMs & Arquitetura Multi-Tenant

> **Status:** Gate 4 Congelado + Plano de Fases `UT-5-00` Concluído (15 de 15 módulos congelados · 109 CAs com 100% `@borda` · $\Sigma w = 327$ · Lint 0 · Pacotes $\le 59.6\text{ KiB}$)  
> **Versão entregue (2026-12-16):** MVP, melhorias pós-MVP (QW-01 a QW-04, NEW-06 a NEW-10, NEW-12 e NEW-13) e a gestão de usuários (PR #70) na `main` e implantados na VPS; a AWS foi desligada e o serviço roda localmente pelo [manual de implementação](Docs/Manual-Implementacao-Autenticacao.md); papéis personalizados por empresa ficam como trabalho futuro · ver o [relatório técnico](Docs/Relatorio-Tecnico-Versao-Estavel.md) e o [índice da documentação](Docs/README.md)  
> **Metodologia:** Processo de Especificação de Requisitos para LLMs v2.1  
> **Autor / PO:** Matheus Allvz  
> **Orquestrador:** Carcará (Antigravity Multi-Agent Orchestrator)

---

## 📌 Visão Geral

O **Identity-Service** é o microsserviço central de autenticação, emissão de tokens JWT/JWKS, controle de sessão, gestão de tenants, membros e RBAC com isolamento estrito de dados via **PostgreSQL Row Level Security (RLS)**.

Este repositório contém:
1. **A Metodologia Completa:** O processo formal de Engenharia de Requisitos para Modelos de Linguagem (LLMs), os guias de preenchimento, as regras de linter léxico e os modelos estruturais de template.
2. **A Especificação Modular v2:** A especificação técnica completa do microsserviço, dividida em fundação congelada (Gate 1 e Gate 2) e 15 módulos desacoplados concebidos para execução paralela por agentes de IA sem saturação de contexto.
3. **O Guia Mestre de Apresentação:** Documento autossuficiente com fundamentação teórica, anatomia dos templates, governança e roteiro de *Pitch Deck* em 12 slides para liderança e times de engenharia.

---

## 🏛️ Filosofia de Engenharia

O desenvolvimento guiado por LLMs exige uma abordagem radicalmente diferente da especificação de software tradicional:

* **Mundo Fechado (*Closed-World Assumption*):** O que não estiver explicitamente especificado no pacote do módulo não existe nem deve ser implementado. Diante de ambiguidade, o agente deve registrar hipótese ou lacuna (`L-nn`) em vez de inferir ou adivinhar.
* **Princípio *Evidence-or-Zero*:** Toda afirmação sobre o sistema deve ser sustentada por evidência comprovável (`[MEDIDO]`, `[CÓDIGO]`, `[DOC]`, `[HISTÓRICO]`). Todo comportamento mensurável exige script executável na pasta `evidencias/`.
* **Isolamento de Contexto ($\le 60\text{ KiB}$):** Nenhum agente recebe o repositório inteiro. Cada módulo é especificado a partir de um pacote modular isolado e autocontido (`pacote-M-nn.md`), prevenindo degradação de atenção e alucinação silenciosa.
* **Rigor Léxico (Lint 0):** Proibição estrita de termos ambíguos (*"se aplicável"*, *"conforme necessário"*, *"temporariamente"*, *"robusto"*, etc.). Regras de negócio formalizadas em **SE / ENTÃO / SENÃO** e critérios de aceitação em sintaxe **Gherkin** com oráculos determinísticos e tags de severidade (`@critico`, `@borda`, `@MUST`).

---

## 📂 Estrutura do Repositório

```text
Identity-Service/
├── README.md                                          # Este documento de entrada
│
├── Etapa1/                                            # PROCESSO E TEMPLATES METODOLÓGICOS
│   ├── 01_processo_especificacao_requisitos_llm.md    # Processo formal (5 fases, 4 gates, governança)
│   ├── 03_guia_preenchimento_template.md              # Guia léxico, formato Gherkin e regras de qualidade
│   ├── apresentacao_processo_e_template_ponta_a_ponta.md # GUIA MESTRE DE APRESENTAÇÃO (Ponta a Ponta)
│   └── template/                                      # Conjunto de modelos de especificação
│       ├── 00-indice.md                               # Modelo de índice e mapa de dependências
│       ├── 10-nucleo.md                               # Modelo de núcleo arquitetural e ADRs
│       ├── 20-sistema-existente.md                    # Modelo de levantamento do sistema legado
│       ├── 30-dados.md                                # Modelo físico de dados e RLS
│       ├── 40-contratos.md                            # Modelo de interfaces, RFC 9457 e contratos
│       ├── 50-modulos/M-nn-modelo.md                  # Modelo canónico de módulo funcional
│       ├── 60-plano-de-fases.md                       # Modelo de fatiamento em fases F-nn
│       ├── 70-ambiente-teste.md                       # Modelo do ambiente de testes e containers
│       ├── 80-orquestracao.md                         # Modelo de governança e briefs de agentes
│       └── 90-registo.md                              # Modelo do registo de estado do projeto
│
├── Etapa2/                                            # ESPECIFICAÇÃO v2 DO IDENTITY-SERVICE
│   ├── spec-v2/                                       # Fundação congelada e módulos ativos
│   │   ├── 00-indice.md                               # Índice consolidado e mapa de UTs
│   │   ├── 10-nucleo.md                               # Núcleo, fronteiras, stack pinada e ADRs
│   │   ├── 20-sistema-existente.md                    # Análise do userservice legado e lacunas
│   │   ├── 30-dados.md                                # Modelo PostgreSQL, DDL, ENUMs e RLS
│   │   ├── 40-contratos.md                            # Endpoints, contratos de erro e interfaces
│   │   ├── 60-plano-de-fases.md                       # Plano de 4 fases de implementação (F-00 a F-03)
│   │   ├── 70-ambiente-teste.md                       # Testcontainers, Kestrel e suite de integração
│   │   ├── 80-orquestracao.md                         # Papéis, protocolo e briefs de delegação
│   │   ├── 90-registo.md                              # Fonte única de estado, log D-nn, PRS e CRs
│   │   ├── spec.sha256                                # Hashes SHA-256 de congelamento do Gate 4
│   │   │
│   │   ├── 50-modulos/                                # OS 15 MÓDULOS DE ESPECIFICAÇÃO (Onda 3)
│   │   │   ├── M-00-rotas-bypass.md                   # M-00: Encaminhamento, bypass e tratador global
│   │   │   ├── M-01-login.md                          # M-01: Autenticação por palavra-passe e bloqueio
│   │   │   ├── M-02-sessao-refresh.md                 # M-02: Rotação de refresh token e detecção de reuso
│   │   │   ├── M-03-troca-contexto.md                 # M-03: Troca de contexto ativo (SINGLE / MACRO)
│   │   │   ├── M-04-criar-tenant.md                   # M-04: Provisionamento de novos tenants
│   │   │   ├── M-05-membros.md                        # M-05: Associação de membros e papéis
│   │   │   ├── M-06-impersonation.md                  # M-06: Impersonation por suporte com auditoria
│   │   │   ├── M-07-chaves.md                         # M-07: Rotação de chaves RSA e endpoint JWKS
│   │   │   ├── M-08-acessos.md                        # M-08: Consultas de elegibilidade e RBAC
│   │   │   ├── M-09-logout.md                         # M-09: Revogação de sessão e denylist Redis
│   │   │   ├── M-10-estado-usuario.md                 # M-10: Suspensão e reativação de utilizador
│   │   │   ├── M-11-esquema.md                        # M-11: Migrações EF Core e seed determinístico
│   │   │   ├── M-12-estado-tenant.md                  # M-12: Suspensão e reativação de tenants
│   │   │   ├── M-13-isolamento.md                     # M-13: Isolamento multi-tenant PostgreSQL RLS
│   │   │   └── M-14-eventos.md                        # M-14: Publicação outbox de eventos Kafka
│   │   │
│   │   ├── pacotes/                                   # PACOTES MODULARES PRÉ-COMPILADOS (≤ 60 KiB)
│   │   │   ├── pacote-M-00.md até pacote-M-14.md      # Contextos autocontidos para agentes de IA
│   │   │
│   │   └── evidencias/                                # SCRIPTS DE VALIDAÇÃO E EVIDÊNCIAS
│   │       ├── medir-pacotes.py                       # Verificador de orçamento e fecho de referências
│   │       ├── lint-modulo.py                         # Linter de conformidade léxica e termos proibidos
│   │       ├── matriz-isolamento.sql                  # Matriz RLS multi-tenant (21 casos testados)
│   │       ├── medir-postgres.sh                      # Validação de DDL e RLS no PostgreSQL
│   │       └── medir-env70.sh                         # Validação do ambiente de testes
│   │
│   └── validacoes/                                    # Relatórios de validação formal dos Gates 1 e 2
│
├── src/IdentityService/                               # CÓDIGO DO SERVIÇO (.NET 10, módulos M00 a M16)
├── tests/                                             # Suítes de testes (IdentityService.Tests e .Acceptance)
├── pages/                                             # Playground de testes (pages-identity.matheus-alves.dev)
├── specs/                                             # Tarefas das features pós-MVP (001 a 005)
├── .aracne/spec/                                      # Planejamento oficial: PRDs, RFC, TDDs e ADRs (.tekumi/spec/ é legado)
│
└── Docs/                                              # GUIAS, OPERAÇÃO, CONTRATOS COM OUTRAS EQUIPES E RELATÓRIOS
    ├── README.md                                      # ÍNDICE: cada documento, para quem serve e se está atual
    └── Relatorio-Tecnico-Versao-Estavel.md            # Relatório técnico da versão estável (estado real, riscos, próximos passos)
```

> **Documentação:** a lista completa, com o público de cada documento (dev, operação, front, QA) e o que está defasado, fica em [`Docs/README.md`](Docs/README.md). O estado real do projeto, as features publicadas, os ambientes e o que falta estão no [relatório técnico da versão estável](Docs/Relatorio-Tecnico-Versao-Estavel.md).

---

## 📊 Painel de Métricas da Especificação (Gate 4 Congelado)

| Módulo | Nome | Tamanho (Bytes) | Tamanho (KiB) | Teto (KiB) | Pacote Total (KiB) | Erros Lint | CAs (`@borda`) | $\Sigma w$ | Estado |
|---|---|---|---|---|---|---|---|---|---|
| **M-00** | Rotas, bypass e tratador global | 12 261 | 11.97 | 12.0 | 59.0 | 0 | 5 (100%) | 15 | **Congelado (Gate 4)** |
| **M-01** | Login e bloqueio de conta | 12 165 | 11.88 | 12.0 | 59.2 | 0 | 7 (100%) | 21 | **Congelado (Gate 4)** |
| **M-02** | Sessão, refresh e detecção de reuso | 10 159 | 9.92 | 10.0 | 59.2 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **M-03** | Troca de contexto (SINGLE / MACRO) | 14 010 | 13.68 | 14.0 | 58.6 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **M-04** | Provisionamento de tenant | 14 280 | 13.95 | 14.0 | 59.4 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **M-05** | Membros e atribuição de papéis | 10 233 | 9.99 | 10.0 | 59.3 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **M-06** | Impersonation por suporte | 13 564 | 13.25 | 13.5 | 59.1 | 0 | 7 (100%) | 21 | **Congelado (Gate 4)** |
| **M-07** | Gestão de chaves RSA e JWKS | 16 938 | 16.54 | 20.0 | 55.5 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **M-08** | Consultas de acessos e elegibilidade | 11 692 | 11.42 | 11.5 | 59.6 | 0 | 5 (100%) | 15 | **Congelado (Gate 4)** |
| **M-09** | Logout e revogação em Redis | 19 720 | 19.26 | 20.0 | 58.1 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **M-10** | Estado do utilizador (ativo/suspenso) | 10 225 | 9.99 | 10.0 | 59.3 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **M-11** | Esquema, migrações e seed | 6 730 | 6.57 | 7.0 | 59.2 | 0 | 6 (100%) | 18 | **Congelado (Gate 4)** |
| **M-12** | Estado do tenant (ativo/suspenso) | 13 389 | 13.08 | 14.0 | 58.2 | 0 | 7 (100%) | 21 | **Congelado (Gate 4)** |
| **M-13** | Isolamento e interceptores RLS | 16 373 | 15.99 | 16.0 | 57.8 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **M-14** | Eventos e outbox Kafka | 17 462 | 17.05 | 17.5 | 58.0 | 0 | 8 (100%) | 24 | **Congelado (Gate 4)** |
| **Total** | **15 módulos homologados** | **199 201** | **194.53 KiB** | — | **$\le 59.6\text{ KiB}$** | **0** | **109 CAs** | **327** | **100% OK** |

---

## ⚙️ Configuração opcional do serviço

| Variável | Padrão | Descrição |
|---|---|---|
| `TEMP_PASSWORD_TTL_HOURS` | `72` | Validade, em horas, da senha temporária gerada no cadastro de usuário (`POST /api/v1/tenants/{tenant_id}/users`) e na reemissão. Inteiro de **1 a 168**. Valor presente e inválido (`0`, `169`, texto, vazio) **impede a aplicação de subir**. Já vem no `docker-compose.yml` com o padrão de 72 h. |
| `AUTO_MIGRATE` | `true` | Se o serviço aplica migrações do banco ao subir. `true` mantém o comportamento de dev, testes, `docker-compose` e VPS. `false` (ambiente AWS, onde os DBAs aplicam o DDL e o usuário da aplicação só tem DML): o serviço **nunca** aplica migração; sem migração pendente sobe normalmente, e com pendente (ou sem histórico) falha na subida listando as pendentes, sem tentar DDL. Em qualquer modo, se o histórico já cobre todas as migrações, nenhum DDL é executado na subida. Valores aceitos: `true`, `false`, `1`, `0`; outro valor impede a subida. |
| `EMPRESA_EVENT_ENABLED` | _(ausente = `false`)_ | Liga a publicação do evento de estado completo da empresa, EV-06 `empresa_atualizada` (NEW-12), na criação, suspensão e reativação do tenant. Desligado, nenhum EV-06 é gravado e tudo funciona como antes. Aceita `true`, `false`, `1`, `0`; outro valor impede a subida (a mensagem cita só o nome). Ligar só depois de os DBAs aplicarem o `Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql` e de a infraestrutura criar o tópico compactado (ordem em `Docs/Alinhamento-Ecossistema-B2B.md` §3.17). |
| `EMPRESA_EVENT_INITIAL_LOAD` | _(ausente = `false`)_ | `true` dispara, uma vez, a carga inicial: um EV-06 por tenant existente, em segundo plano, cerca de 5 s depois da subida, sem atrasar a prontidão; idempotente e segura com duas instâncias. Só roda com `EMPRESA_EVENT_ENABLED=true` (sem ele, só um aviso). Mesma validação de valores. Remova a variável depois de usar; rodar de novo é inofensivo. |
| `METRICS_ENABLED` | _(ausente = `false`)_ | `true` cria `GET /metrics` (Prometheus, anônima e interna, fora do OpenAPI) com `http_requests_total` e `http_request_duration_seconds` (etiquetas `service`, `method`, `path` = template da rota, `status_code`) e as `identity_*`. Outro valor impede a subida. Detalhes em `Docs/Observabilidade.md` §5. |
| `LOG_FORMAT` | `text` | `json`: logs em uma linha JSON (`timestamp`, `level`, `service`, `category`, `message`, `correlationId`, `exception`), sem dado pessoal. Outro valor impede a subida. |
| `OTEL_SERVICE_NAME` | `identity-service` | `service.name` do OpenTelemetry. A etiqueta `service` das métricas HTTP e dos logs JSON usa `OTEL_SERVICE_NAME` e, sem ele, `usuarios-service`. Com `OTEL_EXPORTER_OTLP_ENDPOINT`, os IDs de trace seguem o formato do X-Ray e os eventos Kafka levam o header `traceparent`. |

| `PORT` | _(não definida = 8080 da imagem)_ | Porta de escuta. Tem **prioridade** sobre o `ASPNETCORE_HTTP_PORTS=8080` que a imagem `aspnet` já traz (AWS: `PORT=8101`); só `ASPNETCORE_URLS` explícita a substitui. Sem `PORT`, vale a 8080 (compose e VPS). O script `healthcheck` da imagem usa `PORT` por padrão. |
| `DB_SSLMODE` (ou `PGSSLMODE`) | _(não definida)_ | Só no caminho `DB_HOST`/`DB_NAME`/`DB_USER`/`DB_PASSWORD`: modo SSL da conexão com o PostgreSQL (`disable`, `allow`, `prefer`, `require`, `verify-ca`, `verify-full`). `DB_SSLMODE` tem prioridade sobre `PGSSLMODE`. Sem nenhuma, vale o padrão do Npgsql; valor inválido impede a subida. |
| `DB_SCHEMA` | _(não definida)_ | Schema do serviço no `search_path` (caminho `DB_HOST`/`DATABASE_URL`). Se definido e o schema **não existir**, o serviço encerra na subida com `schema 'usuarios' não existe; aplicar o DDL dos DBAs`, sem tentar DDL (antes o PostgreSQL ignorava o schema e o EF tentava criar o histórico no `public`). A checagem é só de leitura. |
| `KAFKA_SECURITY_PROTOCOL` | _(não definida = PLAINTEXT)_ | `PLAINTEXT`, `SSL`, `SASL_PLAINTEXT` ou `SASL_SSL`. Valor inválido impede a subida. |
| `KAFKA_SASL_MECHANISM`, `KAFKA_SASL_USERNAME`, `KAFKA_SASL_PASSWORD` | _(não definidas)_ | Obrigatórias com `SASL_PLAINTEXT`/`SASL_SSL` (mecanismos: `PLAIN`, `SCRAM-SHA-256`, `SCRAM-SHA-512`); usá-las sem protocolo SASL impede a subida. A senha nunca vai para log nem para mensagem de erro. |
| `KAFKA_SSL_CAFILE` | _(não definida)_ | Caminho do certificado da CA (ex.: `/etc/portal-certs/ca.crt`); só com `SSL` ou `SASL_SSL`. Sem nenhuma variável `KAFKA_SECURITY_*`/`KAFKA_SASL_*`/`KAFKA_SSL_*`, o comportamento é o de sempre (PLAINTEXT). |

**Health check dentro do container (AWS):** a imagem `aspnet` não traz `curl`, `wget` nem `python3`, que a infraestrutura usa para testar `/health` de dentro do container. A imagem inclui o script `healthcheck` (`src/IdentityService/healthcheck/healthcheck.sh`, bash puro, sem pacote novo e portanto sem superfície nova para o Trivy), também exposto como `curl` e `wget`: faz um `GET http://host:porta/caminho`, sai com `0` só se a resposta for 2xx e imprime o corpo (ex.: `curl -f http://127.0.0.1:8080/health`, `wget -q -O- http://127.0.0.1:8080/health`). Só entende `http://`; as opções são ignoradas. O `healthcheck` do `docker-compose.yml` (bash + `/dev/tcp`) continua o mesmo.
| `KAFKA_MESSAGE_TIMEOUT_MS` | `30000` | Tempo que o producer Kafka tem para entregar uma mensagem (inclui as retentativas internas do librdkafka), de 1000 a 300000 ms. Uma tentativa da outbox (das 5 da RF-14) só conta como falha quando o producer desiste; com o padrão, uma queda do broker de até ~30 s não gasta tentativa. O producer é idempotente (`acks=all`). A entrega continua *at-least-once*: se o producer desistir de uma mensagem que o broker chegou a gravar, ela pode chegar duas vezes; consumidores deduplicam pelo header `event_id`. Valor inválido impede a subida. |
| `DB_CONNECT_TIMEOUT_SECONDS` | `5` | Timeout de conexão com o PostgreSQL (Npgsql `Timeout`), em segundos (1 a 600). Com o banco fora do ar o login devolve 503 `ERR-SYS-002` em segundos, não em um minuto. Um `Timeout` escrito na própria connection string prevalece. Valor inválido impede a subida. |
| `DB_COMMAND_TIMEOUT_SECONDS` | `10` | Timeout de comando (Npgsql `Command Timeout`), em segundos (1 a 600). A migração da subida usa um limite próprio mais alto (300 s). Um `Command Timeout` na connection string prevalece. |

**Migração concorrente e chave de assinatura:** quando de fato vai migrar, o serviço toma um `pg_advisory_lock` (sem DDL nem privilégio extra), então slots blue e green subindo juntos numa base vazia se serializam: o segundo espera e vê que não há pendências. O caminho sem pendência (e `AUTO_MIGRATE=false`) nunca toma o lock. Fora de Development e Testing, `JWT_RSA_PRIVATE_KEY_PEM` é validada na subida: PEM ilegível, chave que não é RSA ou com menos de 2048 bits encerra o processo com mensagem clara, sem exibir a chave.

O script de banco da migração `AddUserProvisioning` para ambientes onde os DBAs aplicam DDL está em [`Docs/DDL-AWS-AddUserProvisioning.sql`](Docs/DDL-AWS-AddUserProvisioning.sql) (idempotente, numa transação; instruções em `Docs/Alinhamento-Respostas-Equipes.md` §3.5).

---

## 🔑 Primeiro admin da plataforma e carga das contas de teste (NEW-10)

Sem nenhuma conta `PLATFORM_ADMIN` não há quem chame `POST /api/v1/economic-groups` (EP-19), `POST /api/v1/platform/users` (EP-20) e as demais rotas administrativas. Por isso, **na subida**, se não existir nenhuma conta `PLATFORM_ADMIN` e as variáveis abaixo estiverem definidas, o serviço cria **uma** conta `PLATFORM_ADMIN`, ativa, sem tenant e sem troca obrigatória de senha. O resto da carga usa só a API (EP-19, EP-06, EP-15, EP-07 e EP-16), de modo que o evento `empresa_cadastrada` sai com `context_jws` válido.

| Variável | Obrigatória | Descrição |
|---|---|---|
| `PLATFORM_ADMIN_BOOTSTRAP_EMAIL` | sim, junto com o hash | E-mail do primeiro admin (5 a 320 caracteres, endereço válido). |
| `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH` | sim, junto com o e-mail | Hash Argon2id no formato `$argon2id$v=19$m=19456,t=2,p=1$<sal>$<hash>`. **Nunca a senha em texto.** |
| `PLATFORM_ADMIN_BOOTSTRAP_NAME` | não | Nome da conta (2 a 160 caracteres). Padrão: `Administrador da plataforma`. |

**Gerar o hash (a senha nunca vai em argumento, variável de ambiente nem log).** O subcomando `hash-password` da imagem lê a senha da entrada padrão e imprime só o hash, sem subir o servidor:

```bash
# Com terminal: pede a senha sem eco.
docker run --rm -i <imagem> hash-password

# Por pipe (docker run -i): lê uma linha da entrada padrão.
read -rs SENHA && printf '%s\n' "$SENHA" | docker run --rm -i <imagem> hash-password; unset SENHA
```

Guarde a senha só num arquivo local fora do repositório e o hash só na variável do ambiente. Valores com `$` vão **entre aspas simples** (`'$argon2id$v=19$...'`); sem aspas, o shell e o `docker compose` interpretam cada `$` e o hash fica corrompido (a subida acusa o formato inválido, sem mostrar o valor).

**Onde ficam as variáveis, por ambiente:**
- **AWS, ambiente "integracao" (o único que liga o primeiro admin):** a equipe as escreve por SSM (workflow `identity-bootstrap-env`) num bloco temporário do `.env.usuarios` do `usuarios-service` (mecanismo confirmado, Q-185 respondida em `Etapa2/spec-v2/90-registo.md` §4: `env_file` do docker compose e bloco temporário por SSM; ver "Escrever e remover as variáveis na AWS (workflow manual, NEW-10)" mais abaixo). Os outros ambientes **não** recebem estas variáveis.
- **VPS e `docker-compose` local:** `.env` do servidor, **fora do Git**, com acesso restrito ao usuário do deploy. O `docker-compose.yml` traz as variáveis comentadas e sem valor.

**Remova as variáveis depois de confirmar o admin.** A conta já existe e as variáveis não servem mais; enquanto estiverem definidas, cada subida registra o alerta `variáveis do primeiro admin ainda definidas; remova-as`. Com a configuração inválida e **sem** admin, a subida falha (saída 1) citando só o nome da variável e a regra, fora de `Development` e `Testing`; com admin já existente, não falha. O e-mail de uma conta que já existe nunca é elevado a admin. O log e a auditoria nunca trazem e-mail, nome nem hash.

**Carga das contas de teste pela API.** A coleção [`Docs/postman-carga-contas-teste.json`](Docs/postman-carga-contas-teste.json) cria a partir do primeiro admin: grupo (EP-19), matriz, filial e transportadora (EP-06), os usuários administrador do grupo, fornecedor, comprador (também na filial, EP-07) e transportador (EP-15) e a troca das senhas temporárias (EP-16), terminando com o login de cada persona. Passo a passo:
1. Crie um ambiente local do Postman (fora do Git) e preencha as variáveis vazias: `baseUrl`, `adminEmail`, `adminPassword`, `groupName`, os três CNPJs (dígito verificador válido e ainda não usados), e-mail e senha definitiva de cada persona e os quatro ids de papel. O arquivo versionado não traz nenhum valor sensível.
2. Rode a coleção na ordem (Collection Runner). Cada id devolvido (grupo, tenants, usuários, vínculo) é gravado numa variável do ambiente, e a senha temporária do EP-15 fica só em variável local da execução, é usada na troca e apagada, sem ser impressa.
3. **Retomada:** se a execução parar no meio, rode de novo. O script de pré-requisição pula todo passo cujo id já está preenchido. Um `409` sem o id correspondente (o recurso existe, mas a variável está vazia) interrompe a execução com a mensagem dizendo qual variável preencher; como não há rota de consulta de grupo, tenant ou usuário, copie o id de quem criou.
4. Ao terminar, limpe as senhas e o token do ambiente do Postman.

A coleção `Docs/postman-collection-b2b.json` ganhou a pasta "8. Grupo e Contas de Plataforma (NEW-10)" para as rotas EP-19, EP-20 e EP-21.

**Decisões.** D-33: as rotas de grupo econômico e de equipe da plataforma (EP-19 a EP-21) são só do `PLATFORM_ADMIN`. D-34 / D-5: a permissão `produtos:criar` no papel `BUYER_OPERATOR` **fica fora desta UT**, decidido pela pessoa; nenhum papel muda. D-35: as contas de serviço da carga **não** passam pela API: são criadas pelo próprio serviço na subida, só no ambiente "integracao" da AWS, com um `REVOKE` pedido aos DBAs depois (revê a D-2 da D-34). O procedimento completo em duas rodadas e as variáveis `SERVICE_ACCOUNT_BOOTSTRAP_<n>_*` ficam na seção das contas de serviço na subida (T-017), ao lado desta; aqui não se repete. Fora da carga: contas de suporte (`SUPPORT_AGENT`), editar, suspender ou listar grupos, promover conta existente e editar ou remover usuários; o fornecedor entra só como `SUPPLIER_SALES`.

---

## 🤖 Contas de serviço criadas na subida (NEW-10, D-35)

As contas de serviço da carga (`order-service` e `catalog-service`) **não** têm rota: o próprio serviço as cria **na subida**, a partir de variáveis numeradas, quando o `client_id` ainda não existe. Só o ambiente "integracao" da AWS recebe estas variáveis; os outros ambientes, não. Quem executa é a equipe, depois da confirmação final da pessoa.

| Variável | Descrição |
|---|---|
| `SERVICE_ACCOUNT_BOOTSTRAP_<n>_CLIENT_ID` | `client_id` da conta: `^[a-z0-9][a-z0-9-]{2,63}$`. |
| `SERVICE_ACCOUNT_BOOTSTRAP_<n>_TENANT_ID` | UUID **real** do tenant da conta (só existe depois da carga pela API). |
| `SERVICE_ACCOUNT_BOOTSTRAP_<n>_ROLE_ID` | UUID do papel (um dos 4 papéis fixos); o escopo do papel precisa estar ativo no tenant. |
| `SERVICE_ACCOUNT_BOOTSTRAP_<n>_SECRET_HASH` | Hash Argon2id do segredo, no formato `$argon2id$v=19$m=19456,t=2,p=1$<sal>$<hash>`, gerado com `hash-password`. **Nunca o segredo em texto.** |

`<n>` começa em 1 (`SERVICE_ACCOUNT_BOOTSTRAP_1_*`, `SERVICE_ACCOUNT_BOOTSTRAP_2_*`, ...) e a leitura para no primeiro `<n>` sem nenhuma das quatro; um `<n>` com só parte delas é inválido. O segredo é aleatório e longo, gerado pela equipe e guardado só num arquivo local fora do repositório; o hash sai do mesmo subcomando do primeiro admin (`docker run --rm -i <imagem> hash-password`, segredo pela entrada padrão). Valores com `$` vão **entre aspas simples**.

**Procedimento em duas rodadas (ambiente "integracao" da AWS):**
1. **Rodada 1, admin:** injetar as variáveis do primeiro admin (seção acima) e subir o serviço; conferir o login do admin.
2. **Rodada 1, carga pela API:** rodar a carga das personas (coleção `Docs/postman-carga-contas-teste.json`) e **guardar os ids reais** de grupo e tenants que ela devolve, no arquivo local de estado, fora do Git.
3. **Rodada 2, contas de serviço:** injetar `SERVICE_ACCOUNT_BOOTSTRAP_1_*` e `SERVICE_ACCOUNT_BOOTSTRAP_2_*` com os ids **reais** de tenant e de papel e reiniciar o serviço. O log deve mostrar `Conta de serviço <client_id>: criada.` para cada conta.
4. **Conferência:** `POST /api/v1/auth/token` (`grant_type=client_credentials`) com o `client_id` e o segredo de cada conta deve emitir token.
5. **Remover todas as variáveis** de bootstrap (admin e contas) e confirmar que o serviço sobe sem elas.
6. **Pedido aos DBAs** (pedido único, que não trava a entrega): `REVOKE INSERT, UPDATE ON usuarios.service_account FROM svc_usuarios`.

**Como a rotina grava.** Com a conexão da própria role de login (`svc_usuarios` na AWS), sem `SET ROLE identity_app`, numa transação por conta que libera só o tenant da conta (`app.allowed_tenants` e `app.write_tenants`; nunca `app.auth_flow`). Grava a conta `ACTIVE` e uma auditoria `USER_CREATED` com `metadata = {"origin":"bootstrap","entity":"service_account","client_id":"<valor>"}`. Nenhum evento, rota ou migração.

**Desfechos no log (só o `client_id` e o desfecho, nunca o hash):**
- `criada`: a conta foi criada agora.
- `já existe`: o `client_id` já existe no tenant; nada é alterado, nem em reinício.
- `client_id já existe, possivelmente noutro tenant; nada alterado`: o `client_id` pertence a outro tenant; nada muda. Confira os ids antes de seguir.
- `sem permissão; nada criado`: a role não tem `INSERT` (por exemplo depois do `REVOKE`). É só um erro no log e **o serviço sobe**.
- `role ignora a RLS; contas de serviço não criadas`: a role é superusuária, tem `BYPASSRLS` ou é dona de `service_account`, como o usuário do contêiner na **VPS e no `docker-compose` local**. Nada é gravado e **o serviço sobe**. Por isso as contas só nascem na AWS.
- Configuração inválida (formato errado, `<n>` incompleto, tenant inexistente ou suspenso, grupo suspenso, escopo do papel inativo): fora de `Development` e `Testing` a subida falha (saída 1) citando só o nome da variável; nesses dois, só alerta. Com várias contas, as válidas processadas antes da inválida já ficam criadas; depois de corrigir, o reinício as trata como `já existe`.

**O que as outras equipes recebem:** o `client_id` e o tenant de cada conta (publicados em `Docs/Alinhamento-Respostas-Equipes.md` §3.6). **Nunca o segredo nem o hash**: eles ficam só no arquivo local da equipe, fora do repositório, e não vão para arquivo versionado, issue ou mensagem.

### Escrever e remover as variáveis na AWS (workflow manual, NEW-10)

As variáveis do primeiro admin e das contas de serviço entram no `/opt/portal-b2b/.env.usuarios` das instâncias da AWS (`Ambiente=integracao`, `Role=Application`) pelo workflow manual [`.github/workflows/identity-bootstrap-env.yml`](.github/workflows/identity-bootstrap-env.yml), pelo mesmo canal SSM do `deploy.yml`. **Quem roda é a equipe, só depois da confirmação final da pessoa, e a infraestrutura é avisada antes.**

| Ação (`acao`) | O que faz |
|---|---|
| `aplicar-admin` | Grava o bloco `admin` (`PLATFORM_ADMIN_BOOTSTRAP_EMAIL`, `_PASSWORD_HASH`, e `_NAME` se definido). |
| `aplicar-contas` | Grava o bloco `contas` (`SERVICE_ACCOUNT_BOOTSTRAP_1_*` e, se definidas, `_2_*`). |
| `remover-tudo` | Apaga os dois blocos e só eles. |
| `conferir` | Mostra só os **nomes** das variáveis presentes nos blocos, nunca os valores. |

**Como usar, na ordem do procedimento acima:**
1. Defina os secrets do repositório com os **mesmos nomes das variáveis**, na hora da operação (`gh secret set PLATFORM_ADMIN_BOOTSTRAP_EMAIL`, e assim por diante; o valor sai da entrada padrão ou de arquivo local, nunca de argumento). Valor nenhum entra como input do workflow, porque input aparece no log. Os secrets `AWS_ACCESS_KEY_ID` e `AWS_SECRET_ACCESS_KEY` são os do `deploy.yml`.
2. Rode `aplicar-admin`, depois o **workflow Deploy** (`deploy.yml`, `workflow_dispatch`) para reiniciar o serviço. Este workflow **não reinicia**. Confira o login do admin.
3. Faça a carga pela API, guarde os ids reais e rode `aplicar-contas` com os secrets das contas; reinicie pelo Deploy e confira com `POST /api/v1/auth/token`.
4. Rode `remover-tudo`, reinicie pelo Deploy e **apague os secrets** do repositório (`gh secret delete <NOME>`). Use `conferir` antes e depois para ver o estado.

**Como é gravado.** Cada grupo vai num bloco delimitado (`# BEGIN identity-bootstrap:admin` ... `# END identity-bootstrap:admin`, e `contas`), com `NOME='valor'` entre **aspas simples** por causa do `$` do hash. A aplicação é idempotente (substitui o bloco do grupo), faz cópia do arquivo antes (`.env.usuarios.bak-identity-bootstrap-<data>`, **só a mais recente fica**) e não toca nas outras linhas. A cópia guarda o bloco e o resto do `.env.usuarios` (segredos da infra), por isso é temporária: **`remover-tudo` (e qualquer remoção) também apaga todas as cópias `*.bak-identity-bootstrap-*`** e não cria nenhuma. Os valores são mascarados no log (`::add-mask::`); o workflow recusa hash fora do formato Argon2id sem mostrá-lo. O script que edita o arquivo é `.github/scripts/identity-bootstrap-env.sh`, testado localmente com arquivo de exemplo.

**Avisos.**
- O hash vai no comando SSM e **fica no histórico do SSM** (a pessoa aceitou); é hash Argon2id, nunca a senha.
- O próximo `aws-sync-env.sh` da infra **reescreve o `.env.usuarios` e apaga o bloco**. Avise a infra antes e, se o sync rodar entre a gravação e o reinício, aplique de novo.
- Só o ambiente "integracao" recebe estas variáveis. Remova-as depois de confirmar o admin e as contas.
- **Antes do primeiro `aplicar-admin`**, confirme com a infra, no `aws-deploy-service.sh` e no `docker-compose.aws.yml`, como o `.env.usuarios` é lido. O `env_file` do `docker compose` remove as aspas simples; `docker run --env-file` as mantém literais, e então o hash chegaria com aspas, o bootstrap daria configuração inválida e, fora de `Development`, a subida do `usuarios-service` encerraria com saída 1. Se a leitura não for por `env_file` do compose, grave sem aspas (o hash não tem espaço nem aspa) ou escape o `$` como `$$`, conforme o leitor, antes de rodar.

---

## 🚀 Como Apresentar o Projeto

Para apresentar a metodologia, a arquitetura do processo e o template modular a equipas técnicas e executivas, utilize o documento mestre:

👉 **[`Etapa1/apresentacao_processo_e_template_ponta_a_ponta.md`](Etapa1/apresentacao_processo_e_template_ponta_a_ponta.md)**

O documento contém um roteiro de 12 slides pronto para conduzir uma apresentação executiva, explicando:
1. Por que o desenvolvimento tradicional com LLMs gera dívida técnica e alucinações.
2. A solução através de pacotes modulares isolados e limites matemáticos de contexto.
3. Como os 4 Gates de qualidade e o princípio *Evidence-or-Zero* asseguram determinismo.
4. Demonstração prática dos 15 módulos do Identity-Service produzidos por agentes autônomos sob orquestração.
