# Relatório técnico da versão estável — Identity-Service

> **Data:** 2026-12-14, atualizado em 2026-12-16 (cartão C-154) · **Cartões:** C-142 (a partir da avaliação de completude do C-141) e C-154 · **Autor:** Turing (arquitetura)
> **Versão descrita:** a `main` publicada com a gestão de usuários, commit `f77b0a7` (merge do PR #70). OpenAPI `1.1.0`, 41 caminhos. A AWS foi desligada em 2026-12-16.
> **Para quem:** quem chega ao projeto (dev, operação, front, QA) e precisa saber, num só lugar, o que o serviço faz, como está montado, o que está publicado, em que ambiente roda e o que falta.
> **Regra deste documento:** não traz senha, token, chave, segredo, IP nem dado pessoal. Onde algo sensível existe, ele só diz **onde** fica. Contratos não são repetidos aqui: o texto aponta para o documento dono de cada assunto.

O índice de toda a documentação, com o público de cada documento, está em [`Docs/README.md`](README.md).

---

## 1. Visão geral e escopo

O **Identity-Service** é o serviço de identidade da plataforma B2B multiempresa (multi-tenant). Ele é o **único emissor de tokens** da plataforma: autentica pessoas e contas de serviço, emite tokens JWT (JSON Web Token) assinados com RS256 (RSA com SHA-256) e publica as chaves públicas em JWKS (JSON Web Key Set), para que os outros microsserviços validem o token sozinhos, sem chamar o Identity. Ele também governa empresas (tenants), grupos econômicos, membros, papéis e o estado de contas e empresas.

**O que está dentro do escopo da versão entregue:**

- Login com senha e bloqueio por tentativas, sessão com refresh token rotativo e detecção de reuso, troca de contexto (uma empresa ou o grupo inteiro), logout com revogação imediata.
- Criação de empresas e grupos econômicos, vínculo de membros, cadastro de usuários com senha temporária e troca obrigatória no primeiro acesso.
- Suspensão e reativação de usuários e de empresas; impersonation (suporte agindo em nome de alguém) com auditoria.
- Contas de serviço (máquina a máquina, OAuth 2.0 Client Credentials).
- "Esqueci minha senha" com código enviado por e-mail (provedor Resend).
- Eventos de domínio para os outros serviços, pelo padrão outbox (a mensagem é gravada na mesma transação do banco e publicada no Kafka depois).
- Observabilidade: métricas Prometheus, traces OpenTelemetry e logs JSON.
- Gestão de usuários (15 itens, PR #70): listar, detalhar, editar, suspender, remover e restaurar membros e contas; trocar papéis; convite por e-mail; troca de e-mail por código; sessões; histórico de ações; exportação de dados e anonimização a pedido; proteção contra empresa sem administrador (§4.2).

**O que está fora:** MFA e passkeys (EST-02) e auditoria com encadeamento criptográfico (EST-04), postergadas sem data; papéis personalizados por empresa (fase 4 da gestão de usuários, T-043 a T-048, adiada por decisão da pessoa; trabalho futuro).

**Definição da versão entregue (decisão da pessoa, 2026-12-16).** Em 2026-12-14 a versão estável era a `main` em `26f2fe5`, sem a gestão de usuários, que ainda esperava o DDL dos DBAs (BDSD#40) e o tópico `usuario_atualizado` (kit-infra#20). Em 2026-12-16 a pessoa decidiu que a versão entregue é a que **inclui** a gestão de usuários. Ela entrou na `main` pelo PR #70 (merge `f77b0a7`, merge de administrador autorizado pela pessoa só para esse PR, porque ela é a única integrante e a `main` exige uma aprovação) e foi implantada na VPS pelo deploy do C-153. A AWS foi desligada: BDSD#40 e kit-infra#20 deixaram de ser bloqueios e viram observações sobre um ambiente que não existe mais.

---

## 2. Arquitetura

### 2.1 Componentes

| Peça | Papel | Onde está |
|---|---|---|
| Serviço HTTP | ASP.NET Core em .NET 10, um projeto só (`src/IdentityService`), organizado em módulos `M00` a `M16` | `src/IdentityService/Modules/` |
| PostgreSQL | Dados de identidade no schema do serviço, isolados por RLS (Row Level Security: o próprio banco filtra as linhas pelo tenant da transação) | migrações EF Core em `M11Esquema` |
| Redis | Denylist de tokens revogados (fail-closed: sem Redis, o token não passa), códigos do "esqueci minha senha" (só o hash, com validade curta) e os limites de pedidos dele. As tentativas de login erradas ficam no banco, na conta do usuário | `M09Logout`, `M01Login/PasswordReset` |
| Kafka | Saída dos eventos de domínio, pela outbox (entrega *at-least-once*, consumidores deduplicam pelo `event_id`) | `M14Eventos` |
| Resend | Envio dos e-mails do "esqueci minha senha", por uma fila em memória com limites | `M01Login/PasswordReset/Mail` |
| OpenTelemetry | Métricas e traces por OTLP; IDs de trace no formato do X-Ray na AWS; `traceparent` nos eventos | `M00Transversal`, [`Observabilidade.md`](Observabilidade.md) |
| Playground de testes | Página estática que exercita o serviço na VPS e na AWS, sem credencial fixa no código | `pages/`, [`Playground-Testes-AWS.md`](Playground-Testes-AWS.md) |

**Módulos.** `M00` transversal (rotas, bypass, tratador global de erros RFC 9457), `M01` login, troca de senha e "esqueci minha senha", `M02` refresh, `M03` troca de contexto, `M04` empresas e grupos, `M05` membros e cadastro de usuário, `M06` impersonation, `M07` chaves e JWKS, `M08` consultas de acesso, `M09` logout e denylist, `M10` estado do usuário, `M11` esquema e migrações, `M12` estado da empresa, `M13` isolamento RLS, `M14` eventos e outbox, `M15` documentação (OpenAPI e Swagger UI), `M16` contas de serviço. A especificação de `M-00` a `M-14` está em `Etapa2/spec-v2/50-modulos/`; `M15`, `M16` e as extensões pós-MVP estão em [`Especificacao-Melhorias-Pos-MVP.md`](Especificacao-Melhorias-Pos-MVP.md).

### 2.2 Banco de dados

- **Cinco migrações** na `main`: `InitialCreate`, `AddServiceAccount`, `AddUserProvisioning`, `AddEmpresaAtualizadaTopic` e `AddUserManagement` (gestão de usuários).
- **Dois modos de migração** (`AUTO_MIGRATE`): na VPS e no `docker-compose` o serviço aplica as migrações ao subir; na AWS (`AUTO_MIGRATE=false`, ambiente hoje desligado) os DBAs aplicavam o DDL (Data Definition Language, os comandos que mudam a estrutura do banco) e o serviço só confere que nada está pendente. Os scripts para os DBAs ficam em `Docs/DDL-AWS-*.sql`.
- **RLS.** Cada transação recebe o contexto do token em variáveis de sessão do PostgreSQL (`app.allowed_tenants`, `app.write_tenants` e outras); as políticas do banco filtram por elas. O contrato para outros serviços que queiram o mesmo modelo está em [`Guia-RLS-Contexto-Banco.md`](Guia-RLS-Contexto-Banco.md) e no ADR-13.
- Modelo físico, DDL e enums: `Etapa2/spec-v2/30-dados.md` (congelado) e, para o que veio depois, a adenda pós-MVP.

### 2.3 Eventos (Kafka, pela outbox)

| Evento | Tópico | Origem |
|---|---|---|
| EV-01 | `empresa_cadastrada` | criação de empresa |
| EV-02 | `tenant_bloqueado` | suspensão de empresa |
| EV-03 | `usuario_bloqueado` | bloqueio por tentativas ou suspensão de usuário |
| EV-04 | `sessao_comprometida` | reuso de refresh token |
| EV-05 | `usuario_cadastrado` | cadastro de usuário (NEW-08) |
| EV-06 | `empresa_atualizada` | estado completo da empresa, tópico compactado (NEW-12), ligado por `EMPRESA_EVENT_ENABLED` |
| EV-07 | `usuario_atualizado` | mudanças de usuário e membro (gestão de usuários); **desligado por padrão** (`USUARIO_EVENT_ENABLED=false`): desligado, nada é gravado na outbox. Só deve ser ligado com o tópico criado no ambiente |

Contratos dos eventos: `Etapa2/spec-v2/40-contratos.md` §6 (EV-01 a EV-04) e a adenda pós-MVP (EV-05 a EV-07). Acordos com as equipes consumidoras: [`Alinhamento-Ecossistema-B2B.md`](Alinhamento-Ecossistema-B2B.md).

### 2.4 Deploy e alta disponibilidade

- **VPS (produção, `identity.matheus-alves.dev`).** Workflow `deploy-vps.yml`, disparado por push na `main`: roda as duas suítes de teste e só então publica. A infraestrutura persistente (banco, Redis, Kafka) sobe por `docker-compose.infra.yml`; o app sobe em dois slots, **blue e green**, por `docker-compose.yml` e `deploy.sh`, com o Caddy trocando o tráfego só depois que o slot novo responde ao health check. Desenho e evidência: [`Arquitetura-Alta-Disponibilidade-Blue-Green.md`](Arquitetura-Alta-Disponibilidade-Blue-Green.md) e `Docs/zero_downtime_evidence.json`. Duas instâncias subindo juntas não brigam pela migração: quem migra toma um `pg_advisory_lock`.
- **AWS (ambiente "integracao"): desligada em 2026-12-16.** O workflow `deploy.yml` continua no repositório (monta a imagem, envia ao ECR e reinicia o serviço por SSM, **sem rodar os testes**, ver R2) e falha a cada push na `main`, o que é esperado. Variáveis de bootstrap entram por um workflow manual próprio, `identity-bootstrap-env.yml` (README, seção "Escrever e remover as variáveis na AWS").
- **Playground.** `deploy-pages.yml` roda os testes da página `pages/`; a publicação acontece no `deploy.sh` da VPS, que copia `pages/` para a pasta estática servida pelo Caddy em `pages-identity.matheus-alves.dev`.
- **Anti-vazamento.** `secret-scan.yml` roda em todo push e PR na `main`.

---

## 3. Contratos e rotas

O contrato completo é o OpenAPI 3.1 em [`src/IdentityService/Modules/M15Docs/openapi.json`](../src/IdentityService/Modules/M15Docs/openapi.json), servido pelo próprio serviço com Swagger UI (EP-13 e EP-14). **Este relatório não repete o contrato.** Resumo do que existe na `main` (41 caminhos documentados):

| Grupo | Rotas |
|---|---|
| Autenticação e sessão | `login`, `me`, `switch-context`, `refresh`, `logout`, `change-password`, `impersonate`, `introspect` (só desenvolvimento) — todas em `/api/v1/auth/` |
| Esqueci minha senha | `/api/v1/auth/password-reset/request` e `/confirm` |
| Máquina a máquina | `POST /api/v1/auth/token` (`client_credentials`) |
| Empresas e grupos | `POST /api/v1/tenants`, `POST /api/v1/economic-groups`, `PATCH /api/v1/tenants/{tenant_id}/status` |
| Usuários e membros | `POST /api/v1/tenants/{tenant_id}/users`, reemissão de senha temporária, `GET /api/v1/roles` |
| Gestão de membros | `GET`/`POST /api/v1/tenants/{tenant_id}/members`; `GET`/`PATCH`/`DELETE .../members/{member_id}`; `PATCH .../members/{member_id}/status`; `PUT .../members/{member_id}/roles`; convite em `POST /api/v1/tenants/{tenant_id}/users/{user_id}/invite` e aceite anônimo em `POST /api/v1/auth/invite/accept` |
| Gestão de contas | `PATCH`/`DELETE /api/v1/users/{user_id}`; `.../status`, `.../restore`, `.../unlock`, `.../email-change` (e `/confirm`), `.../sessions` (lista, revogação de todas e de uma), `.../audit-events`, `.../data-export`, `.../anonymization-request` e `.../anonymize` |
| Equipe da plataforma | `POST /api/v1/platform/users` e reemissão de senha temporária |
| Infraestrutura | `GET /.well-known/jwks.json`, `GET /health`, `/health/live`, `/health/ready` |

`GET /metrics` (Prometheus, `METRICS_ENABLED=true`) existe, mas fica **fora** do OpenAPI de propósito: é interna e anônima.

**Erros.** Todos seguem a RFC 9457 (`application/problem+json`) com `code` (`ERR-*`) para decisão no cliente e `correlation_id` para rastreio.

**Onde cada consumidor lê o que precisa:** front em [`Guia-Front-Identity.md`](Guia-Front-Identity.md); chamadas de ponta a ponta com `curl` em [`Guia-Consumo-Testes-B2B.md`](Guia-Consumo-Testes-B2B.md); validação do token em outras linguagens em [`Docs/sdks/`](sdks/README.md); coleções Postman em `Docs/postman-*.json`.

---

## 4. Features entregues, por spec

### 4.1 Base (MVP) e melhorias rápidas

| Item | Estado |
|---|---|
| MVP, módulos M-00 a M-14 (`Etapa2/spec-v2`) | **Na `main` e publicado.** 109 de 109 critérios de aceite; Gate 5 com parecer CONFORME (`Etapa2/spec-v2/90-registo.md` §11). |
| QW-01 a QW-04 (auto-contexto no login, `/auth/me`, SDKs, OpenAPI e Swagger) | **Na `main` e publicado** (PRs #17 a #20). Os SDKs de TypeScript e Go não são compilados no repositório. |
| NEW-06 contas de serviço (M2M) | **Na `main` e publicado** (PR #21). |
| NEW-07 e NEW-09 observabilidade (OpenTelemetry, `/metrics`, X-Ray, `traceparent`, logs JSON) | **Na `main` e publicado** (PRs #22 e #35; correções de QA nos PRs #36 a #38). |

### 4.2 Features do quadro (`specs/` e `.aracne/spec/`)

| Spec | Feature | Estado real | Evidência |
|---|---|---|---|
| 001 `cadastro-usuario` | NEW-08: cadastro de usuário, senha temporária e troca no primeiro acesso | **Na `main` e publicado.** 12 de 12 tarefas. | PR #29; RFC-001 e ADR-12 |
| 002 `bootstrap-admin-api` | NEW-10: primeiro admin da plataforma criado na subida e carga das contas de teste pela API | **Na `main` e publicado**, inclusive a operação na AWS. 18 de 18 tarefas. | PRs #42 a #45; ADR-15 |
| 003 `empresa-public-sync` | NEW-11: o Identity gravaria `public.empresa` | **Cancelada** (revogada e encerrada pelas decisões D-37 e D-39). Nada foi publicado: 5 tarefas foram feitas só numa branch local, guardada como histórico, e as outras 7 foram canceladas. A equipe de Fornecimentos assumiu as tabelas, e o EV-06 da 004 tomou o lugar. Não é pendência. | `specs/003-empresa-public-sync/tasks.md`; ADR-16 substituído pelo ADR-17 |
| 004 `empresa-evento-cdc` | NEW-12: evento de estado completo da empresa (EV-06) e carga inicial | **Na `main` e publicado**, inclusive a operação na AWS. 11 de 11 tarefas. | PRs #55, #64 e #65; ADR-17 |
| 005 `esqueci-senha-email` | NEW-13: "esqueci minha senha" com código por e-mail | **Na `main` e publicado.** 13 de 13 tarefas. Entrega do e-mail confirmada em teste de ponta a ponta na AWS. Pendência: Q-4 na VPS (§9, R4). | PRs #58, #62, #63, #67 e #68; ADR-18; [`Esqueci-Senha-Operacao.md`](Esqueci-Senha-Operacao.md) |
| 006 `front-testes-aws` | Playground de testes consumindo a AWS, com fluxo guiado e sem credencial fixa | **Na `main` e publicado.** | PRs #48 a #53 e #56; PRD 006 |
| 006 `gestao-usuarios` | Gestão de usuários (15 itens): listar, editar, suspender, excluir e restaurar usuários e membros; convites; sessões; auditoria; proteção contra empresa sem admin | **Na `main` e implantada na VPS** (PR #70, merge `f77b0a7`; deploy do C-153 passou). 45 de 51 tarefas feitas; as 6 pendentes são a fase 4, adiada. OpenAPI de 24 para 41 caminhos; 1.222 testes passando. **Conferido na VPS (C-157):** a migração `AddUserManagement` está aplicada e as rotas de leitura de papéis e membros respondem como esperado (200 para o admin de empresa, 403 para o fornecedor). Evento `usuario_atualizado` desligado por padrão. | PR #70; [`GestaoUsuarios-Pacote-Pedidos.md`](GestaoUsuarios-Pacote-Pedidos.md); [`Textos-Email-Gestao-Usuarios.md`](Textos-Email-Gestao-Usuarios.md); 90-registo D-40 |
| Fase 4 da gestão (papéis personalizados, T-043 a T-048) | Papéis com permissões próprias por empresa | **Adiada** por decisão da pessoa; **trabalho futuro**. Exigiria mudança no banco. Hoje todos usam os 4 papéis fixos. | Quadro |

**Numeração.** A spec `006` da `main` é o playground (`006-front-testes-aws`, em `.tekumi/spec/`); a gestão de usuários foi planejada com o mesmo número 006 (`specs/006-gestao-usuarios`) e, na pasta do método, em `.aracne/spec/007-gestao-usuarios`. Nenhuma das duas pastas de planejamento da gestão foi versionada pelo PR #70, então a colisão de número continua só no planejamento local (R3); o código, os testes e a documentação da gestão estão na `main`.

---

## 5. Qualidade e testes

- **Suítes.** `tests/IdentityService.Tests` (unidade e integração com Testcontainers: PostgreSQL, Redis e Kafka reais) e `tests/IdentityService.Acceptance` (aceite por fase, F-00 a F-03, ligadas aos critérios da spec). Ambiente de teste: `Etapa2/spec-v2/70-ambiente-teste.md`.
- **Números registrados.** 419 testes no fim do MVP; 815 na `main` antes da gestão de usuários; 1.167 ao fim da fase 1 dela; **1.222** na `main` com a gestão (211 de aceite e 1.011 de unidade e integração), sem falhas nem testes pulados, na rodada completa do C-153 (SDK 10.0.405) em 2026-12-16.
- **Verificado na VPS (C-157):** teste de fumaça autenticado, só de leitura, na VPS (C-157): com o admin de empresa, login e troca de contexto responderam 200, `GET /api/v1/roles` 200 com os 4 papéis fixos e `GET /members` paginado 200 com `user_status` e `member_status`; com o fornecedor, as duas rotas responderam 403; sem 500 nem erro de coluna, o que mostra a migração `AddUserManagement` aplicada no banco da VPS. Não foram exercitadas na VPS as escritas (convidar, mudar papel). Na VPS, o workflow roda as duas suítes a cada deploy e o do PR #70 passou.
- **QA de ponta a ponta.** [`Relatorio-QA-E2E-2026-12-06.md`](Relatorio-QA-E2E-2026-12-06.md); os achados de código foram corrigidos nos PRs #36 a #38, e os dois achados documentais (A-07 e A-08) estão em `90-registo.md` §13.
- **Build.** `dotnet build --warnaserror` limpo é condição de pronto de cada UT (adenda pós-MVP §8).

---

## 6. Segurança e LGPD

- **Tokens.** RS256 com emissor único; chave privada validada na subida (RSA, no mínimo 2048 bits); rotação e JWKS com cache (`M07`). Denylist no Redis, fail-closed. `Cache-Control: no-store` em toda resposta com token ou identidade.
- **Isolamento.** RLS no PostgreSQL; o usuário da aplicação na AWS só tem DML (inserir, ler, alterar e apagar linhas), sem DDL.
- **Senhas.** Hash Argon2id; bloqueio por tentativas; senha temporária com validade (`TEMP_PASSWORD_TTL_HOURS`) e troca obrigatória. "Esqueci minha senha": código de uso único, guardado no Redis só como hash Argon2id; limites por e-mail e por IP; o pedido responde sempre igual, exista ou não a conta, e a confirmação devolve um erro único para todas as falhas (não revela quem tem cadastro).
- **Segredos.** [`Politica-Seguranca-Segredos.md`](Politica-Seguranca-Segredos.md): `.gitignore`, hook de pre-commit, `secret-scan.yml` e interpolação obrigatória no compose. Segredos de bootstrap entram como secrets do GitHub e são apagados depois do uso; o segredo das contas de serviço nunca sai do arquivo local da equipe.
- **Auditoria.** Ações administrativas e impersonation gravam auditoria; o encadeamento criptográfico (EST-04) está postergado.
- **LGPD.** Logs e métricas não levam dado pessoal; os e-mails não citam o nome da pessoa. Na gestão de usuários (publicada), a pessoa decidiu: e-mail de conta excluída fica reservado; anonimização manual, a pedido do titular, executada pelo admin da plataforma.
- **Riscos aceitos pela pessoa:** ver §9, R1.

**Onde ficam as credenciais de teste (sem os valores):**

| Ambiente | Onde |
|---|---|
| VPS | Contas de demonstração do seed: `seed-demo.sql` e `Docs/Guia-Consumo-Testes-B2B.md` §2.3. |
| AWS "integracao" | Contas criadas pela carga via API (coleção `Docs/postman-carga-contas-teste.json`); senhas e ids reais só no arquivo local de estado da equipe, fora do Git. Segredos das contas de serviço: só nesse arquivo local; as outras equipes recebem o `client_id` e o tenant (`Alinhamento-Respostas-Equipes.md` §3.6). |
| Playground | Nada fixo no código: a pessoa digita as credenciais (`pages/js/credentials.js`). |

---

## 7. Operação

| Assunto | Documento |
|---|---|
| Variáveis de configuração (migração, Kafka com SASL/SSL, timeouts, porta, schema, métricas, logs) | [`README.md`](../README.md), seção "Configuração opcional do serviço" |
| Primeiro admin da plataforma, carga das contas e contas de serviço (procedimento em duas rodadas) | [`README.md`](../README.md), seções NEW-10 e D-35 |
| Deploy blue/green na VPS | [`Arquitetura-Alta-Disponibilidade-Blue-Green.md`](Arquitetura-Alta-Disponibilidade-Blue-Green.md), `deploy.sh`, `.github/workflows/deploy-vps.yml` |
| Deploy na AWS e variáveis de bootstrap (ambiente desligado) | `.github/workflows/deploy.yml` e `identity-bootstrap-env.yml` |
| DDL para os DBAs da AWS | `Docs/DDL-AWS-AddUserProvisioning.sql`, `Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql`, `Docs/DDL-AWS-GestaoUsuarios-Pedido1.sql` (e o de volta); só valem se um ambiente com banco administrado por DBAs voltar; ordem de ligação do EV-06 em `Alinhamento-Ecossistema-B2B.md` §3.17 |
| "Esqueci minha senha": variáveis, remetente por ambiente, limites e pedidos à infra | [`Esqueci-Senha-Operacao.md`](Esqueci-Senha-Operacao.md) |
| Observabilidade: ativação, catálogo de métricas, consultas | [`Observabilidade.md`](Observabilidade.md) |
| Resposta a incidente de chave (rotação RSA) | [`Politica-Seguranca-Segredos.md`](Politica-Seguranca-Segredos.md) §3 |
| Health checks (inclusive dentro do container na AWS) | `README.md`, parágrafo "Health check dentro do container" |

**Situação dos ambientes (2026-12-16).**

- **VPS:** roda a `main` com a gestão de usuários (`f77b0a7`), implantada pelo deploy do C-153; `/health/live` e `/health/ready` responderam 200 e o JWKS respondeu 200; as rotas de membros e `/api/v1/roles` respondem 401 sem token. As contas de empresa entravam normalmente quando conferidas no C-140; o login do master é recusado (R6).
- **AWS:** **desligada**. O código, o `deploy.yml` e os scripts de DDL continuam no repositório e o serviço funciona, mas não há ambiente. Os pedidos BDSD#40 (DDL) e kit-infra#20 (tópico `usuario_atualizado`) ficam como registro histórico.
- **Execução local:** `docker-compose` sobe banco, Redis, Kafka e serviço; o passo a passo está em [`Manual-Implementacao-Autenticacao.md`](Manual-Implementacao-Autenticacao.md).

---

## 8. Nota de completude (C-141)

Avaliação feita só com leitura, pela Curie, em 2026-12-14.

| Dimensão | Peso | Nota | Principais motivos |
|---|---|---|---|
| Escopo funcional | 30 | 80 | Nota de 14/12, antes da publicação: MVP completo e pós-MVP publicado; gestão de usuários só local; fase 4 adiada; master sem tela no portal |
| Qualidade e testes | 20 | 85 | Suítes amplas com contêineres reais e aceite por critério; AWS publica sem rodar testes |
| Segurança | 20 | 72 | Base sólida (RS256, RLS, denylist fail-closed, Argon2id, secret scan); riscos aceitos de credenciais de demonstração; Q-4 na VPS |
| Operação e deploy | 15 | 72 | Blue/green na VPS com testes; deploy da AWS instável e sem testes |
| Documentação | 15 | 70 | Muito conteúdo, mas espalhado, com estados defasados e links para uma pasta não versionada |
| **Final (média ponderada)** | **100** | **77** | |

A nota é de 14/12 e não foi refeita. Na época, contando só o que estava publicado, ficava perto de 74; com a gestão de usuários publicada, perto de 85 (estimativa).

**O que este cartão (C-142) muda na dimensão Documentação:** passa a existir um índice com público por documento ([`Docs/README.md`](README.md)), este relatório, e as tabelas de estado do registo e da adenda pós-MVP foram atualizadas. Os links para `.aracne/spec/` estão certos, mas só abrem no GitHub quando a pasta for versionada (R3). A reavaliação da nota é de quem avalia, não deste relatório.

---

## 9. Riscos, dívidas e próximos passos

### 9.1 Riscos e dívidas

| ID | Risco ou dívida | Impacto | Situação |
|---|---|---|---|
| R1 | Contas de demonstração da VPS entram com senhas publicadas no repositório, num ambiente com dados reais; segredos vistos numa sessão local de agente (ambiente de integração) | Alto se explorado | **Aceito pela pessoa** ("deixar como está"). Revisitar antes de qualquer uso externo da VPS. |
| R2 | O deploy da AWS (`deploy.yml`) não roda testes e falha a cada push na `main`, porque a AWS foi desligada | Baixo hoje; relevante se a AWS voltar | Observação: ajustar ou desligar o workflow antes de religar a AWS |
| R3 | Planejamento fora do Git: a pasta oficial é `.aracne/spec/` (método Aracne Spec; `.tekumi/spec/` é legado). Os links da documentação já apontam para ela, mas a `main` ainda versiona o conteúdo em `.tekumi/spec/`, então esses links não abrem no GitHub até a pasta ser versionada. O PRD, o TDD e os ADRs 19 a 26 da gestão de usuários não estão versionados em nenhuma branch; o número 006 colide | Médio: decisões sem rastro para quem chega | Decidida a pasta; falta versionar `.aracne/spec/` |
| R4 | Q-4: na VPS o primeiro valor de `X-Forwarded-For` pode não ser o IP real, o que afeta os limites por IP, a auditoria e os eventos | Médio | Corrigido na AWS (kit-infra#15); pendente na VPS |
| R5 | O master (`PLATFORM_ADMIN`) não tem tela no portal: o proxy de login do front descarta o `platform_role` | Médio para a operação da plataforma | Com o front (portal-b2b-UI-UX#43) |
| R6 | O login do master na VPS é recusado; a causa (senha trocada ou conta bloqueada) não foi apurada | Médio | Aberto; o C-140 foi dispensado |
| R7 | Gestão de usuários na VPS: migração e leitura autenticada conferidas (C-157); escritas não exercitadas lá; evento `usuario_atualizado` desligado | Baixo | BDSD#40 e kit-infra#20 são só observações sobre a AWS desligada; o front lê o contrato no PR #70 |
| R8 | CORS: o serviço não implementa; o gateway da AWS ainda não devolve os cabeçalhos; o certificado da AWS é autoassinado | Baixo a médio para testes no navegador | Com a infra |
| R9 | SDKs de TypeScript e Go sem compilação no repositório | Baixo | Aberto |
| R10 | Docs defasados: [`Pipeline-Acoes-Test-Page.md`](Pipeline-Acoes-Test-Page.md) descreve as ações A01 a A12, e o código já tem A01 a A23; documentos de origem (`Ideia Base.md`, `Relatorio-Analise-e-Melhorias-Identity.md`) refletem o estado de novembro | Baixo | Marcados no índice |

### 9.2 Próximos passos, em ordem de impacto (do C-141)

1. Opcional: exercitar as escritas de membros na VPS (R7). A gestão de usuários já está publicada; o contrato está no PR #70 e no OpenAPI.
2. Versionar o planejamento em `.aracne/spec/` (R3) e atualizar o `90-registo` §12 a cada entrega, para não voltar a ficar defasado.
3. Resolver as dívidas de segurança aceitas (R1) e o Q-4 na VPS (R4).
4. Fazer o `deploy.yml` rodar os testes e estabilizar o disparo por push (R2).
5. Fase 4 da gestão: papéis personalizados (adiada).
6. Tela do master no portal (R5) e apurar o login do master na VPS (R6).
7. Postergados: MFA e passkeys (EST-02), auditoria encadeada (EST-04).

---

## 10. O que ficou de fora deste relatório

- Repetir contratos, corpos de requisição ou tabelas de erro: o dono é o OpenAPI e os guias citados.
- Reescrever os arquivos congelados da spec (`Etapa2/spec-v2`, os 23 de `spec.sha256`).
- Versionar a pasta `.aracne/spec/` e marcar a 003 como cancelada no quadro: o shell dos agentes não escreve nessa pasta, e o quadro é do Aracne.
- Rodar a suíte de testes de novo: os números vêm do cartão C-153.

## 11. Decisões da pessoa (2026-12-14)

- **Versão estável (14/12):** a `main` em `26f2fe5`, sem a gestão de usuários. **Substituída em 16/12** (ver abaixo).
- **003 `empresa-public-sync`:** cancelada (D-37 e D-39), não pendente.
- **Pasta oficial do planejamento:** `.aracne/spec/`; `.tekumi/spec/` é legado.

## 12. Decisões da pessoa (2026-12-16)

- **Versão entregue:** a gestão de usuários faz parte dela; está na `main` (PR #70, `f77b0a7`) e na VPS (§1 e §4.2).
- **Merge do PR #70:** merge de administrador, autorizado só para esse PR, porque a pessoa é a única integrante e a `main` exige uma aprovação.
- **Deploy da VPS:** deixado rodar, com a mudança no banco.
- **AWS:** desligada. BDSD#40 e kit-infra#20 deixam de ser bloqueios.
- **Fase 4 (papéis personalizados):** continua adiada e aparece como trabalho futuro.
