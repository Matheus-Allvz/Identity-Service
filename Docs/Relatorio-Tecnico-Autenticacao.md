# Relatório Técnico — Serviço de Autenticação (Identity-Service)

| | |
|---|---|
| **Grupo** | Autenticação — Identity-Service (no ecossistema B2B, "Equipe 1 (Identity)") · Turma/grupo: **CMP1896 - SISTEMAS DISTRIBUÍDOS** |
| **Integrantes** | Matheus Alves da Costa · Marcos Vinicius Oliveira Brandão · Vinícius Rodrigues Gonçalves Ferreira · Ludmila Lima Do Espírito Santo |
| **Data** | 16/12/2026 |
| **Versão descrita** | Versão entregue: ramo `main` publicado, com a gestão de usuários (PR #70, commit `f77b0a7`); contrato OpenAPI `1.1.0`, 41 caminhos. A AWS foi desligada; a VPS roda esta versão (§3.6). |
| **Material complementar** | Manual de implementação passo a passo: [`Manual-Implementacao-Autenticacao.md`](Manual-Implementacao-Autenticacao.md) · Índice de toda a documentação: [`README.md`](README.md) |

> **Regra deste documento.** Não traz senha, token, chave, segredo nem endereço IP. Onde uma credencial existe, ele diz só **onde** ela fica (§8.4).

---

## Sumário

1. [Resumo](#1-resumo)
2. [O serviço e o seu papel no ecossistema B2B](#2-o-serviço-e-o-seu-papel-no-ecossistema-b2b)
3. [Arquitetura da solução](#3-arquitetura-da-solução)
4. [Como o trabalho foi feito: especificação para LLMs e execução por agentes de IA](#4-como-o-trabalho-foi-feito-especificação-para-llms-e-execução-por-agentes-de-ia)
5. [Descrição do trabalho, em ordem](#5-descrição-do-trabalho-em-ordem)
6. [Decisões e justificativas](#6-decisões-e-justificativas)
7. [Testes e evidências](#7-testes-e-evidências)
8. [Segurança e LGPD](#8-segurança-e-lgpd)
9. [Limitações, riscos e próximos passos](#9-limitações-riscos-e-próximos-passos)
10. [Como reproduzir e onde ler mais](#10-como-reproduzir-e-onde-ler-mais)
- [Apêndice A — Autoavaliação de completude](#apêndice-a--autoavaliação-de-completude)
- [Apêndice B — Glossário](#apêndice-b--glossário)

---

## 1. Resumo

O Identity-Service é o serviço de **identidade, autenticação e governança de empresas** do Portal de Comércio B2B construído pelas equipes da disciplina. Ele é o **único emissor de tokens** da plataforma: autentica pessoas e sistemas, emite tokens JWT assinados com RS256 e publica as chaves públicas (JWKS), para que cada microsserviço valide o token sozinho. Ele também governa grupos econômicos, empresas (tenants, um por CNPJ), membros, papéis e o estado de contas e empresas, e publica eventos de domínio no Kafka.

O trabalho teve duas metades:

1. **Um método** para especificar requisitos de modo que uma LLM (modelo de linguagem) consiga implementá-los com poucas suposições (Etapa 1), aplicado ao próprio serviço (Etapa 2).
2. **O serviço em si**, construído por agentes de IA a partir dessa especificação, validado por uma suíte de aceite independente e depois evoluído em melhorias pós-MVP, até chegar a dois ambientes (VPS com deploy blue/green e AWS, esta já desligada).

Resultados principais: o MVP cumpriu **109 de 109 critérios de aceite** (97,25 % já no primeiro ciclo de construção, 100 % no final) com parecer final **CONFORME**; a versão entregue tem **1.222 testes automatizados** passando (211 de aceite e 1.011 de unidade e integração, sem falhas nem testes pulados); doze melhorias pós-MVP, entre elas a gestão de usuários, foram entregues e publicadas na `main`, e uma foi cancelada com justificativa.

---

## 2. O serviço e o seu papel no ecossistema B2B

### 2.1 O problema

O portal atende empresas do agronegócio e do atacado que compram, vendem e transportam entre si. Três características do domínio moldaram o serviço (fonte: [`Ideia Base.md`](Ideia%20Base.md) e [`Alinhamento-Ecossistema-B2B.md`](Alinhamento-Ecossistema-B2B.md) §1.1):

- **Vários CNPJs por organização.** Uma holding controla filiais e subsidiárias. Por isso o modelo é `economic_group` (grupo econômico) → `tenant` (um CNPJ) → `tenant_scope` (os papéis de negócio que esse CNPJ exerce).
- **Vários papéis ao mesmo tempo.** Uma cooperativa compra insumos, vende grãos e presta frete. Por isso há quatro **escopos operacionais** (`BUYER`, `SUPPLIER`, `CARRIER` e `TENANT_ADMIN`), e a pessoa escolhe explicitamente em qual escopo e em qual empresa está agindo (**troca de contexto**), podendo também ver várias empresas do grupo ao mesmo tempo (visão `MACRO_GROUP`).
- **Concorrentes na mesma base.** Empresas concorrentes não podem ver dados umas das outras. Por isso o isolamento por empresa é garantido em quatro camadas, a última delas no próprio banco (RLS).

### 2.2 O que o serviço faz (versão entregue)

- Login com senha, bloqueio após 5 tentativas erradas, sessão com refresh token rotativo e detecção de reuso, troca de contexto (uma empresa ou o grupo), logout com revogação imediata, consulta da própria identidade (`/auth/me`).
- Criação de grupos econômicos e empresas, vínculo de membros, cadastro de usuários com senha temporária e troca obrigatória no primeiro acesso.
- Suspensão e reativação de usuários e de empresas; *impersonation* (suporte agindo em nome de um cliente, vinculado a um chamado e auditado).
- Gestão de usuários: listar, detalhar, editar, suspender, remover e restaurar membros e contas; trocar papéis; convite por e-mail com código; troca de e-mail por código; consulta e encerramento de sessões; histórico de ações do usuário; exportação dos dados do titular e anonimização a pedido; proteção contra deixar a empresa sem administrador (`409 ERR-CTX-009`). Detalhes em §9.3.
- Gestão de usuários: listar, detalhar, editar, suspender, remover e restaurar membros e contas; trocar papéis; convite por e-mail com código; troca de e-mail por código; consulta e encerramento de sessões; histórico de ações do usuário; exportação dos dados do titular e anonimização a pedido; proteção contra deixar a empresa sem administrador (`409 ERR-CTX-009`). Detalhes em §9.3.
- Contas de serviço para integração máquina a máquina (OAuth 2.0 *Client Credentials*).
- "Esqueci minha senha" com código enviado por e-mail.
- Eventos de domínio no Kafka, com o contexto de quem agiu assinado criptograficamente.
- Observabilidade: métricas Prometheus, traces OpenTelemetry e logs JSON.

**Fora do escopo:** MFA e passkeys; auditoria com encadeamento criptográfico; papéis personalizados por empresa; telas (o serviço é só API; as telas são do grupo de front).

### 2.3 Integração com as outras equipes

O Identity é a autoridade central de identidade. O princípio que o grupo adotou para integrar foi **preservar o modelo e os contratos do Identity e pedir a adaptação dos parceiros, exceto quando a proposta do parceiro fosse uma melhoria técnica justificada** (decisão D-26; [`Alinhamento-Ecossistema-B2B.md`](Alinhamento-Ecossistema-B2B.md) §1). As 12 divergências iniciais com o ecossistema foram resolvidas uma a uma (mesmo documento, §2): em 9 o modelo do Identity foi mantido e em 3 o Identity incorporou a prática do ecossistema (endpoints de saúde e métricas, limite de 5 conexões por réplica e ajuste do `X-Correlation-Id`).

```mermaid
flowchart LR
    Front["Portal (grupo de front)"] -->|HTTPS| GW["API Gateway / ALB (infraestrutura)"]
    GW -->|/api/v1/auth, /tenants, /users, /platform, JWKS| ID["Identity-Service"]
    Outros["Microsserviços de domínio (Produtos, Fornecimentos, Pedidos...)"] -->|baixa a chave pública| JWKS["/.well-known/jwks.json"]
    ID --- JWKS
    ID -->|schema próprio + RLS| PG[("PostgreSQL (DBAs)")]
    ID -->|denylist, códigos| RD[("Redis")]
    ID -->|outbox → eventos| KF[["Kafka (infraestrutura)"]]
    KF -->|empresa_cadastrada, empresa_atualizada...| Outros
    ID -->|e-mails de recuperação| RS["Resend"]
```

| Parceiro | O que o Identity entrega | O que o Identity pediu ou recebeu |
|---|---|---|
| **Infraestrutura** (repositório `portal-b2b-kit-infra`) | Imagem do serviço, health checks, `/metrics`, variáveis documentadas | Rotas do gateway e do balanceador da AWS para os prefixos do Identity; container Redis; criação dos tópicos Kafka (inclusive o `empresa_atualizada` compactado); correção do `X-Forwarded-For` na borda da AWS; injeção de segredos |
| **Banco de dados (DBAs)** | Scripts DDL idempotentes em `Docs/DDL-AWS-*.sql` | Aplicação do DDL no schema `usuarios` da AWS, role de aplicação só com DML, revogação de privilégios que deixaram de ser necessários |
| **Front** (repositório `portal-b2b-UI-UX`) | Guia do front ([`Guia-Front-Identity.md`](Guia-Front-Identity.md)), OpenAPI, fluxo de primeiro acesso (`403 ERR-AUTH-011`) | Tratamento do primeiro acesso; tela do administrador da plataforma (pendente, §9.2) |
| **Produtos e Fornecimentos (Grupo 2)** | Validação do token por JWKS com exemplos em 4 linguagens ([`sdks/`](sdks/README.md)), eventos `empresa_cadastrada` e `empresa_atualizada`, contas de serviço | Consumo do evento de empresa para manter as próprias tabelas de empresa |
| **QA (Grupo 8)** | Coleções Postman, guia de testes com `curl` ([`Guia-Consumo-Testes-B2B.md`](Guia-Consumo-Testes-B2B.md)), playground | Adequação dos testes ao login em dois passos e ao formato de erro RFC 9457 |
| **Consumidores de eventos** | Contratos dos eventos EV-01 a EV-06, assinatura `context_jws`, header `traceparent` | Deduplicação pelo `event_id` (entrega *at-least-once*) |

Respostas detalhadas às perguntas das equipes: [`Alinhamento-Respostas-Equipes.md`](Alinhamento-Respostas-Equipes.md). Contrato de RLS para outros serviços: [`Guia-RLS-Contexto-Banco.md`](Guia-RLS-Contexto-Banco.md).

---

## 3. Arquitetura da solução

### 3.1 Visão geral

Um **monólito modular** em ASP.NET Core (.NET 10): um único projeto (`src/IdentityService`), dividido em 17 módulos com fronteiras rígidas. Cada módulo só escreve nas tabelas de que é dono e só chama outro módulo por interfaces declaradas (`IF-nn`).

| Módulo | Responsabilidade |
|---|---|
| `M00Transversal` | Rotas, autenticação do pedido, tratador global de erros (RFC 9457), correlação, telemetria |
| `M01Login` | Login, bloqueio por tentativas, troca de senha, "esqueci minha senha", equipe da plataforma |
| `M02Refresh` | Renovação de sessão com rotação e detecção de reuso |
| `M03Contexto` | Troca de contexto (`SINGLE` ou `MACRO_GROUP`) |
| `M04Tenants` | Criação de empresas e grupos econômicos; estado da empresa para o evento EV-06 |
| `M05Membros` | Vínculo de membros, cadastro de usuário e reemissão de senha temporária |
| `M06Impersonation` | Token de suporte em nome de um cliente (RFC 8693) |
| `M07Chaves` | Chave RSA, assinatura de tokens e JWKS |
| `M08Acessos` | Regras globais de acesso (papéis, escopos, elegibilidade) |
| `M09Logout` | Logout e denylist no Redis |
| `M10EstadoUsuario` | Suspensão e reativação de usuários |
| `M11Esquema` | Esquema do banco, migrações, seed e subida |
| `M12EstadoTenant` | Suspensão e reativação de empresas |
| `M13Isolamento` | Isolamento multi-tenant (filtros, interceptores, RLS) |
| `M14Eventos` | Outbox e publicação no Kafka |
| `M15Docs` | OpenAPI 3.1 e Swagger UI |
| `M16ContasServico` | Contas de serviço (máquina a máquina) |

Os módulos `M00` a `M14` são o MVP especificado em [`../Etapa2/spec-v2/50-modulos/`](../Etapa2/spec-v2/50-modulos/); `M15`, `M16` e as extensões vieram nas melhorias pós-MVP ([`Especificacao-Melhorias-Pos-MVP.md`](Especificacao-Melhorias-Pos-MVP.md)).

### 3.2 Dados

- PostgreSQL com o schema do serviço; 10 entidades no MVP ([`../Etapa2/spec-v2/30-dados.md`](../Etapa2/spec-v2/30-dados.md)) e mais a tabela de contas de serviço no pós-MVP.
- Cinco migrações EF Core: `InitialCreate`, `AddServiceAccount`, `AddUserProvisioning`, `AddEmpresaAtualizadaTopic` e `AddUserManagement` (a da gestão de usuários) (`src/IdentityService/Modules/M11Esquema/Persistence/Migrations/`).
- Nenhuma linha é apagada fisicamente e a auditoria só recebe `INSERT`.
- Identificadores UUID v7 gerados pela aplicação; nomes em `snake_case`.

### 3.3 Token de acesso

Assinado com RS256 (RSA 2048, `kid` no cabeçalho), válido por 900 s. Leva quem é a pessoa (`sub`), a família da sessão (`fid`), o papel na plataforma (`platform_role`), o modo de visão (`view_mode`), o grupo e a empresa ativos, a lista de empresas permitidas (`allowed_tenants`), o escopo ativo, os papéis e as permissões, e, em *impersonation*, quem agiu de fato (`act`). Tabela completa: [`../Etapa2/spec-v2/10-nucleo.md`](../Etapa2/spec-v2/10-nucleo.md) §3.5.

### 3.4 Eventos

| Evento | Tópico | Quando sai |
|---|---|---|
| EV-01 | `empresa_cadastrada` | Criação de empresa |
| EV-02 | `tenant_bloqueado` | Suspensão de empresa |
| EV-03 | `usuario_bloqueado` | Bloqueio por tentativas ou suspensão de usuário |
| EV-04 | `sessao_comprometida` | Reuso de refresh token |
| EV-05 | `usuario_cadastrado` | Cadastro de usuário |
| EV-06 | `empresa_atualizada` | Estado completo da empresa a cada mudança (tópico compactado; ligado por `EMPRESA_EVENT_ENABLED`) |

Todos saem pela outbox, com cabeçalhos de identidade e `context_jws` (o contexto de quem agiu, assinado com a chave do serviço e verificável pelo JWKS).

### 3.5 Rotas

O contrato completo é o OpenAPI 3.1 em [`../src/IdentityService/Modules/M15Docs/openapi.json`](../src/IdentityService/Modules/M15Docs/openapi.json), servido pelo próprio serviço com Swagger UI. São 41 caminhos documentados (eram 24 antes da gestão de usuários): autenticação e sessão (`/api/v1/auth/login`, `me`, `switch-context`, `refresh`, `logout`, `change-password`, `impersonate`, `token`, `password-reset/*`), governança (`/api/v1/tenants`, `/api/v1/economic-groups`, estado da empresa), membros (`/api/v1/tenants/{tenant_id}/members`, com detalhe, status e papéis, mais o catálogo `GET /api/v1/roles`), contas (`/api/v1/users/{user_id}` com status, restauração, destravamento, troca de e-mail, sessões, histórico de ações, exportação de dados e anonimização, e o aceite de convite em `/api/v1/auth/invite/accept`), equipe da plataforma (`/api/v1/platform/users`) e infraestrutura (`/.well-known/jwks.json`, `/health`). `GET /metrics` existe, mas fica fora do OpenAPI de propósito (é interna). Todos os erros seguem a RFC 9457 com um `code` estável (`ERR-*`) e um `correlation_id`.

### 3.6 Ambientes

| Ambiente | Como sobe | Uso |
|---|---|---|
| Local (`docker-compose.yml`) | Banco, Redis, Kafka e serviço em containers; o serviço aplica as migrações ao subir | Desenvolvimento e testes |
| VPS (`identity.matheus-alves.dev`) | Infraestrutura persistente + dois slots do serviço (blue/green) atrás do Caddy; deploy a cada push na `main`, depois das duas suítes de teste | Produção do grupo e demonstração |
| AWS, ambiente "integracao" | **Desligada.** Imagem no ECR, reinício por SSM e DDL aplicado pelos DBAs; o código e os workflows continuam no repositório, mas o ambiente não existe mais | Foi a integração com as outras equipes |
| Playground (`pages-identity.matheus-alves.dev`) | Página estática que exercita a API da VPS (a opção AWS ficou sem alvo) | Testes manuais guiados |

---

## 4. Como o trabalho foi feito: especificação para LLMs e execução por agentes de IA

O processo de desenvolvimento foi, ele mesmo, objeto do trabalho. A hipótese: **uma LLM alucina menos quando tem menos espaço para adivinhar e menos contexto difuso para misturar** ([`../Etapa1/01_processo_especificacao_requisitos_llm.md`](../Etapa1/01_processo_especificacao_requisitos_llm.md) §0). Toda a especificação e todo o código foram produzidos por agentes de IA, com o grupo nos papéis de dono do produto e de arquitetura: decidir, aprovar fases e autorizar merges e ações em produção.

### 4.1 Princípios do método

Os 12 princípios normativos (Etapa 1, §0.1) que guiaram tudo:

| Princípio | Na prática |
|---|---|
| Mundo fechado | O que não está especificado não é implementado. Diante de ambiguidade, o agente registra a dúvida e segue com a hipótese mais simples, marcada |
| Determinismo e atomicidade | Valores concretos no lugar de adjetivos; um identificador = uma regra = um resultado verificável |
| Rastreabilidade | Requisito ↔ regra ↔ endpoint/evento ↔ critério de aceite ↔ teste ↔ commit; os IDs aparecem no nome dos testes e nas mensagens de commit |
| Contexto mínimo | Cada agente recebe só o **pacote de contexto** da sua unidade de trabalho, com teto de tamanho (até 60 KiB por pacote de módulo) |
| Contrato antes do paralelismo e posse exclusiva | Duas unidades só correm em paralelo depois de congelados os contratos que partilham, e nunca escrevem no mesmo arquivo |
| Validação independente | Quem valida nunca é quem produziu, nem lê o relato de quem produziu; cada ciclo usa um validador novo |
| Humano nas decisões | Decisões de negócio, aceite de fases, merges e ações em produção exigem uma mensagem literal do humano, registrada como decisão `D-nn` |

### 4.2 Papéis

Dono do produto e arquitetura (humanos do grupo); orquestrador, analistas de requisitos, construtores, validadores, revisores de causa raiz e auditor de conformidade (agentes de IA). Os papéis de validação nunca acumulam com o papel que produziu o artefato validado (Etapa 1, §1.4).

### 4.3 Como a execução ocorreu de fato

1. **Especificação do MVP.** Agentes escreveram a especificação por unidades de trabalho, cada uma validada por um agente independente em *gates*. As decisões do dono do produto ficaram registradas literalmente em [`../Etapa2/spec-v2/90-registo.md`](../Etapa2/spec-v2/90-registo.md) §3.
2. **Construção do MVP por fases.** Quatro fases (F-00 a F-03). Em cada uma, um agente construtor implementou no seu próprio branch; um agente validador novo rodou a suíte e o roteiro e deu a nota; o merge só acontecia com aceite e aprovação humana.
3. **Suíte de aceite oculta.** O auditor escreveu `tests/IdentityService.Acceptance` **antes** da construção, fora da área de trabalho dos construtores, e ela só foi copiada para validar depois da entrega do primeiro ciclo de cada fase. Assim o construtor não conseguia "programar para o teste".
4. **Melhorias pós-MVP.** Para cada melhoria, o ciclo foi: requisitos (PRD) → desenho técnico (RFC quando havia opções a comparar, e ADR para registrar a decisão) → plano técnico (TDD) quando necessário → tarefas atômicas com critérios de aceite → implementação por um agente → revisão por outro agente → decisão humana de merge e de operação. A especificação congelada do MVP nunca foi editada: as extensões vivem numa adenda ([`Especificacao-Melhorias-Pos-MVP.md`](Especificacao-Melhorias-Pos-MVP.md)), e cada desvio do texto congelado foi registrado como decisão.
5. **Ferramentas e modelos.** Os agentes eram modelos de linguagem de grande porte com acesso a arquivos, compilador e Docker. No meio da Etapa 2, por limite de uso, a orquestração e a validação passaram de um modelo para outro (decisões D-24 e D-25). Isso foi registrado como ameaça à validade, porque o validador de um gate mudou de modelo.

---

## 5. Descrição do trabalho, em ordem

### 5.1 Etapa 1 — Método de especificação de requisitos para LLMs

Pasta [`../Etapa1/`](../Etapa1/). Três entregáveis:

| Entregável | Arquivo | Conteúdo |
|---|---|---|
| E1 — Processo | [`01_processo_especificacao_requisitos_llm.md`](../Etapa1/01_processo_especificacao_requisitos_llm.md) | Cinco fases, gates, papéis, métricas de conformidade e gestão de mudanças |
| E2 — Template | [`template/`](../Etapa1/template/) | Modelos dos arquivos da especificação (núcleo, dados, contratos, módulos, plano, registo) |
| E3 — Guia de preenchimento e *Definition of Ready* | [`03_guia_preenchimento_template.md`](../Etapa1/03_guia_preenchimento_template.md) | Como preencher cada modelo, com exemplos, e a checklist que diz quando a especificação está pronta |

**Evolução do método.** A versão 1.1 (em `Etapa1/_versoes/v1.1/`) gerava uma especificação única, para ser implementada numa só passagem. A especificação v1.0 do Identity feita assim ([`../Etapa2/spec_identity_service.md`](../Etapa2/spec_identity_service.md)) passou por uma **avaliação independente** ([`../Etapa2/avaliacao_independente.md`](../Etapa2/avaliacao_independente.md)), que deu notas entre 4,0 e 7,5 aos artefatos e encontrou, entre outros problemas, um critério de aceite crítico impossível de passar e um registro que declarava corrigidos defeitos que não estavam corrigidos. Com esse aprendizado, o grupo reescreveu o método como **versão 2**: o processo passou a ser decomposto em unidades de trabalho num grafo de dependências, com pacotes de contexto pequenos, validação independente a cada passo e implementação por fases, cada fase com aceite próprio.

**As cinco fases do método v2:**

| Fase | O que produz | Gate (condição de saída) |
|---|---|---|
| 1. Elicitação e contexto arquitetural | Núcleo (escopo, stack, ADRs, regras globais), sistemas externos, mapa de módulos | **Gate 1:** escopo aprovado, stack com versões exatas, cada ADR com a consequência no código, cada afirmação sobre sistema externo com evidência etiquetada |
| 2. Modelagem de domínio e contratos | Dados, contratos, interfaces, erros, ambiente de teste | **Gate 2:** tipos físicos e restrições completos, matriz de autorização, catálogo de erros sem órfãos, matriz de isolamento executada contra o banco real; **congela** núcleo, dados, contratos e ambiente de teste por hash SHA-256 |
| 3. Escrita dos módulos (em paralelo) | Um arquivo por módulo, com regras, endpoints e critérios de aceite | **Gate 3:** cobertura mínima de critérios (bordas, concorrência, retomada), pacote dentro do orçamento |
| 4. Validação de ambiguidade | Revisão cega, teste de divergência entre sessões independentes, **Índice de Ambiguidade** (defeitos ÷ itens especificados) | **Gate 4 (Definition of Ready):** checklist do E3 e Índice de Ambiguidade residual = 0 em todos os módulos |
| 5. Implementação por fases e auditoria | Código, suíte de aceite, relatório de conformidade | Aceite por fase (abaixo) e auditoria final |

**Métrica de conformidade.** A unidade é o critério de aceite (CA). Cada CA vale 1 se o teste passa; o peso vem da prioridade do requisito (obrigatório = 3, desejável = 2, opcional = 1). A conformidade ponderada é $C_w = \sum w_a s_a / \sum w_a$. Uma fase é aceita só se: compila, sobe e migra numa base vazia (G1); **todos** os CA críticos passam (G2, veto); $C_w \geq 90\%$ (G3); nada fora do escopo foi alterado (G4); as fases anteriores continuam passando (G5); o checklist de robustez passa (G6).

### 5.2 Etapa 2 — Especificação v2 do Identity-Service e os seus gates

Pasta [`../Etapa2/spec-v2/`](../Etapa2/spec-v2/):

| Arquivo | Conteúdo |
|---|---|
| [`00-indice.md`](../Etapa2/spec-v2/00-indice.md) | Mapa de módulos, faixas de identificadores |
| [`10-nucleo.md`](../Etapa2/spec-v2/10-nucleo.md) | Instruções obrigatórias para a LLM, ADR-01 a ADR-11, convenções, claims, regras globais RG-01 a RG-13, stack, catálogo de erros, regras por omissão, proibições |
| [`20-sistema-existente.md`](../Etapa2/spec-v2/20-sistema-existente.md) | PostgreSQL, Redis, Kafka, gateway e consumidores, com etiqueta de evidência |
| [`30-dados.md`](../Etapa2/spec-v2/30-dados.md) | Modelo físico, DDL, políticas de RLS, seed |
| [`40-contratos.md`](../Etapa2/spec-v2/40-contratos.md) | Endpoints, eventos, interfaces entre módulos, matriz de autorização |
| [`50-modulos/`](../Etapa2/spec-v2/50-modulos/) | M-00 a M-14 |
| [`60-plano-de-fases.md`](../Etapa2/spec-v2/60-plano-de-fases.md) | Fases F-00 a F-03 |
| [`70-ambiente-teste.md`](../Etapa2/spec-v2/70-ambiente-teste.md) | Contrato do ambiente de teste (Testcontainers, relógio, falhas injetadas) |
| [`80-orquestracao.md`](../Etapa2/spec-v2/80-orquestracao.md) | Modelos de brief dos agentes |
| [`90-registo.md`](../Etapa2/spec-v2/90-registo.md) | Estado, premissas, decisões, perguntas, retrabalho, relatório da Fase 5 |

**Como os gates correram (registo §1, §3 e §9).**

- As unidades da fundação (núcleo, sistemas externos, decomposição, dados e contratos) **não passaram** nos três ciclos de validação previstos e foram para *dead letter*. O dono do produto autorizou um **quarto ciclo excepcional**, com a carga dividida em unidades paralelas de arquivos disjuntos e validador novo (D-18), e depois um **quinto ciclo** restrito aos achados restantes (D-20). Os dois desvios ao limite de três ciclos foram registrados como ameaça à validade.
- **Gate 2** aceito no ciclo 5 (19/10/2026), com o congelamento da fundação por hash.
- **Gate 4** aceito em 02/11/2026 (D-26), com os 15 módulos dentro do orçamento (cada pacote com no máximo 59,6 KiB), 0 erros de lint e 109 critérios de aceite (peso total 327), todos com caso de borda. O conjunto inteiro foi congelado em `spec.sha256` (23 arquivos). A partir daí, qualquer mudança exige um pedido de alteração aprovado.

### 5.3 MVP — módulos M-00 a M-14

Construído em quatro fases ([`60-plano-de-fases.md`](../Etapa2/spec-v2/60-plano-de-fases.md); resultados em [`90-registo.md`](../Etapa2/spec-v2/90-registo.md) §11):

| Fase | Módulos | CA | $C_w$ no 1.º ciclo | $C_w$ final | Ciclos | PR |
|---|---|---|---|---|---|---|
| F-00 Fundação técnica e transversais | M-00, M-07, M-08, M-11, M-13, M-14 | 40 | 95,0 % | 100 % | 1 | #2 |
| F-01 Autenticação, sessão e contexto | M-01, M-02, M-03, M-06, M-09 | 38 | 97,37 % | 100 % | 2 | #3 |
| F-02 Empresas e membros | M-04, M-05 | 16 | 100 % | 100 % | 1 | #4 |
| F-03 Governança de estado | M-10, M-12 | 15 | 100 % | 100 % | 1 | #5 |
| **Total** | **15 módulos** | **109** | **97,25 %** | **100 %** | **média 1,25** | #2 a #6 |

A única fase com segundo ciclo (F-01) corrigiu um achado de concorrência na rotação de refresh token. A auditoria final (04/11/2026) confirmou: 109/109 CA, 59/59 CA críticos, compilação sem avisos, subida em Docker Compose com banco vazio, **nenhuma rota, tabela, campo ou evento fora da especificação** (auditoria anti-alucinação) e nenhum dado pessoal ou credencial de produção no repositório. Parecer: **CONFORME**. A meta da hipótese era $C_w^{(1)} \geq 80\%$; o resultado foi 97,25 %.

### 5.4 Melhorias pós-MVP

Depois do MVP, um diagnóstico do serviço ([`Relatorio-Analise-e-Melhorias-Identity.md`](Relatorio-Analise-e-Melhorias-Identity.md)) e uma matriz de melhorias ([`Guia-Onboarding-e-Matriz-Melhorias.md`](Guia-Onboarding-e-Matriz-Melhorias.md)) orientaram a evolução. Todas as melhorias estão especificadas na adenda [`Especificacao-Melhorias-Pos-MVP.md`](Especificacao-Melhorias-Pos-MVP.md), sem tocar no texto congelado.

| Item | O que entrega | Estado na versão estável |
|---|---|---|
| QW-01 | Login já com contexto (opcional): a pessoa informa empresa e escopo no próprio login, ou pede `auto_context` quando só há um contexto possível | Publicado (PR #20) |
| QW-02 | `GET /api/v1/auth/me`: quem sou, em que contexto estou | Publicado (PR #17) |
| QW-03 | Exemplos de validação do token em C#, TypeScript, Python e Go ([`sdks/`](sdks/README.md)) | Publicado (PR #18); os exemplos em TypeScript e Go não são compilados no repositório |
| QW-04 | OpenAPI 3.1 e Swagger UI servidos pelo serviço, com teste que falha se uma rota não estiver documentada | Publicado (PR #19) |
| NEW-06 | Contas de serviço: `POST /api/v1/auth/token` com `client_credentials` | Publicado (PR #21) |
| NEW-07 | Métricas e traces OpenTelemetry (OTLP), ligados só por variável | Publicado (PR #22) |
| NEW-08 | Cadastro de usuário com senha temporária, troca obrigatória no primeiro acesso, reemissão da senha temporária, evento EV-05 | Publicado (PR #29) |
| NEW-09 | Observabilidade no padrão da infraestrutura: `/metrics` Prometheus, IDs de trace no formato do X-Ray, `traceparent` nos eventos, logs JSON | Publicado (PR #35; correções do QA nos PRs #36 a #38) |
| NEW-10 | Primeiro administrador da plataforma criado pelo próprio serviço na subida; criação de grupos econômicos e da equipe da plataforma pela API; carga das contas de teste pela API | Publicado (PRs #42 a #45), inclusive a operação na AWS |
| NEW-11 | O Identity gravaria as tabelas de empresa de outro serviço | **Cancelada** (§6.13): nada publicado |
| NEW-12 | Evento EV-06 `empresa_atualizada` com o estado completo da empresa, tópico compactado e carga inicial | Publicado (PRs #55, #64 e #65), inclusive a operação na AWS |
| NEW-13 | "Esqueci minha senha" com código por e-mail (Resend) | Publicado (PRs #58, #62, #63, #67 e #68); entrega do e-mail confirmada em teste de ponta a ponta na AWS |

Também foi feito, em 06/12/2026, um **QA de ponta a ponta** ([`Relatorio-QA-E2E-2026-12-06.md`](Relatorio-QA-E2E-2026-12-06.md)). Os achados de código foram corrigidos nos PRs #36 a #38. Um deles (A-01) levou à decisão D-31 sobre o tempo de entrega do produtor Kafka (§6.7). Os dois achados apenas documentais ficaram registrados no [`90-registo.md`](../Etapa2/spec-v2/90-registo.md) §13, com a justificativa de qual texto vale.

### 5.5 Playground de testes

Página estática em [`../pages/`](../pages/), publicada em `pages-identity.matheus-alves.dev` ([`Playground-Testes-AWS.md`](Playground-Testes-AWS.md); PRs #48 a #53 e #56). Ela oferece:

- um **fluxo guiado**: JWKS → login → ativar contexto → `/me` → trocar contexto → refresh → logout, conferindo no fim que o token antigo deixou de valer;
- casos de **erro esperado** e **ações de administrador**.

Cada etapa mostra o status, o `correlation_id` e o `curl` equivalente, com token e senha mascarados. **Nenhuma credencial fica no código:** a pessoa digita a sua. Como o serviço não implementa CORS e o certificado da AWS é autoassinado, o Caddy da VPS repassa `/aws-api/*` para a AWS, e assim a página funciona na mesma origem.

### 5.6 Deploy

**VPS com blue/green** ([`Arquitetura-Alta-Disponibilidade-Blue-Green.md`](Arquitetura-Alta-Disponibilidade-Blue-Green.md)). No modelo antigo, o deploy derrubava tudo (`docker compose down`) e reconstruía, com **20 a 40 s** de indisponibilidade. No modelo novo:

- banco, Redis e Kafka sobem num compose separado (`docker-compose.infra.yml`) e não caem no deploy;
- o serviço roda em dois slots (blue e green);
- o `deploy.sh` sobe o slot novo, e o Caddy só passa tráfego a ele depois que o health check responde (sondagem a cada 1 s);
- o workflow `deploy-vps.yml` roda as duas suítes de teste antes de publicar.

Evidência medida em 05/11/2026 (`Docs/zero_downtime_evidence.json`): 744 requisições durante um deploy, **744 com sucesso, 0 s de indisponibilidade**.

**AWS (desligada).** O ambiente foi derrubado e não recebe mais deploy; o workflow `deploy.yml` continua no repositório e falha a cada push na `main`, o que é esperado. Quando o ambiente existia, o workflow montava a imagem, enviava ao ECR e reiniciava o serviço nas instâncias por SSM. Nesse ambiente o usuário do banco só tem DML, então o serviço sobe com `AUTO_MIGRATE=false` e os DBAs aplicam o DDL antes de cada imagem nova (§6.14). As variáveis de primeira subida entram por um workflow manual próprio (`identity-bootstrap-env.yml`) e são removidas depois do uso.

**Barreira contra vazamento.** O workflow `secret-scan.yml` roda em todo push e PR na `main`.

---

## 6. Decisões e justificativas

Cada decisão está no formato **contexto → decisão → por quê → alternativas descartadas**. As fontes estão indicadas em cada uma. Os ADR-01 a ADR-11 estão no núcleo congelado; os ADR-12 a ADR-18 e o RFC-001 estão na pasta de planejamento [`../.tekumi/spec/`](../.tekumi/spec/). Os códigos `D-nn` são decisões do grupo registradas no [`90-registo.md`](../Etapa2/spec-v2/90-registo.md) §3.

### 6.1 Stack: .NET 10, PostgreSQL, Redis e Kafka, com versões exatas

- **Contexto.** A arquitetura da disciplina ([`Ideia Base.md`](Ideia%20Base.md) §1) já previa microsserviços integrados por API Gateway e por Apache Kafka, banco centralizado com isolamento por contexto e revogação de tokens por uma denylist no Redis. O método exige "stack com versões exatas" no Gate 1, para a LLM não escolher versões nem bibliotecas por conta própria.
- **Decisão.** .NET SDK 10.0.402 / ASP.NET Core 10.0.13 (C# 14), PostgreSQL 17.6, Redis 7.4.6, Apache Kafka 3.9.1 (modo KRaft), Docker. A lista de pacotes é **exaustiva**: oito pacotes no serviço, sete nos testes. Uma lista explícita de pacotes proibidos (por exemplo, `JwtBearer`, `MediatR`, `AutoMapper`, `Moq`, `FluentAssertions`) completa a regra ([`10-nucleo.md`](../Etapa2/spec-v2/10-nucleo.md) §4 e §3.11).
- **Por quê.**
  - **PostgreSQL:** tem *Row-Level Security* nativa, o que permite a quarta camada de isolamento (§6.3).
  - **Redis:** chaves com TTL servem diretamente a uma denylist que expira junto com o token.
  - **Kafka:** é o barramento de eventos do ecossistema.
  - **.NET 10 (razões do grupo):** é uma versão de suporte longo; tem tipagem forte, que deixa os contratos verificáveis pelo compilador; e tem EF Core com migrações versionadas e Testcontainers para testes com dependências reais. Com isso, cada critério de aceite pode ser testado contra PostgreSQL, Redis e Kafka de verdade.
  - **Versões e pacotes fixos:** aplicam o princípio do mundo fechado. Com a lista fechada, a LLM não "resolve" um problema importando uma biblioteca que ninguém especificou.
- **Alternativas descartadas.** Deixar a escolha de bibliotecas ao construtor, que é a principal fonte de divergência entre execuções de LLM. Usar bibliotecas de conveniência (autenticação pronta, mapeadores, mediadores), que esconderiam regras de segurança fora do código especificado.
- **Desvio registrado.** Uma atualização automática do SDK na máquina de desenvolvimento levou a aceitar `rollForward: latestPatch` no `global.json` (D-28).

### 6.2 JWT RS256 com JWKS e emissor único

- **Contexto.** Vários microsserviços, em linguagens diferentes, precisam validar quem é o usuário em cada pedido. O kit inicial do ecossistema usava HS256 com um segredo compartilhado entre os serviços.
- **Decisão.** O Identity é o **único emissor**. Os tokens são assinados com RS256 (RSA ≥ 2048 bits, `kid` no cabeçalho), e a chave pública fica em `/.well-known/jwks.json`. Os outros serviços validam o token localmente, sem chamar o Identity. HS256 e chaves menores que 2048 bits são proibidos. Fora dos ambientes de desenvolvimento e teste, a chave privada é validada na subida (ADR-06; D-ECO-03).
- **Por quê.** Com segredo compartilhado, **qualquer** serviço que conheça o segredo consegue forjar um token de qualquer empresa (risco apontado pelo próprio Grupo 2). Com chave assimétrica, só o Identity assina e todos verificam. A validação local não cria dependência síncrona do Identity em cada pedido do ecossistema.
- **Alternativas descartadas.**
  - **HS256 compartilhado:** permite forjar tokens.
  - **Phantom token** (o gateway troca um token opaco pelo JWT): mais um salto e mais estado no gateway, sem necessidade no escopo (PRS-04).
  - **Introspecção a cada pedido:** acopla todos os serviços à disponibilidade do Identity. O endpoint `introspect` existe, mas só para diagnóstico em desenvolvimento (D-ECO-10).

### 6.3 Isolamento multi-tenant em quatro camadas e RLS com claims propagadas (ADR-05 e ADR-13)

- **Contexto.** Empresas concorrentes compartilham a mesma base. Um único `WHERE tenant_id` esquecido vaza dados. Mais tarde, os DBAs propuseram que o próprio banco decidisse a autorização a partir do token.
- **Decisão (ADR-05).** Quatro camadas:
  1. o middleware monta o contexto **só a partir do token validado**, nunca de cabeçalhos como `X-Tenant-Id`;
  2. um filtro global de leitura no EF Core;
  3. um interceptor que rejeita escrita fora das empresas autorizadas;
  4. RLS no PostgreSQL com `FORCE ROW LEVEL SECURITY`, numa role sem `BYPASSRLS`, alimentada a cada conexão por `SET ROLE identity_app` e por `set_config('app.allowed_tenants' | 'app.write_tenants' | 'app.auth_flow', ...)`.
- **Decisão (ADR-13), para o ecossistema.** Cada serviço valida o JWT localmente e repassa as claims ao banco **por transação** (`set_config(..., true)`). O banco aplica a RLS por empresa. O banco **não** recebe o token cru, **não** valida JWT e **não** replica permissões finas. O contrato está em [`Guia-RLS-Contexto-Banco.md`](Guia-RLS-Contexto-Banco.md).
- **Por quê.** Defesa em profundidade: um erro no código da aplicação é barrado pelo banco. O modelo foi testado no Identity com uma matriz de isolamento contra o banco real. Variáveis por transação não vazam de um pedido para o outro pelo pool de conexões, e esquecer o contexto **nega** o acesso em vez de vazar dados.
- **Alternativas descartadas.**
  - **O banco valida o JWT:** o PostgreSQL/RDS não verifica RS256 nativamente, não acompanha a rotação do JWKS e não vê a denylist do Redis; além disso, o token cru apareceria em logs e em `pg_stat_activity`.
  - **Só autorização na aplicação:** é exatamente o risco que se queria evitar.
  - **Variáveis por sessão sem limpeza garantida:** uma conexão devolvida ao pool levaria o contexto de uma empresa para o pedido seguinte.
- **Custo aceito.** Nos outros serviços, a revogação continua valendo só quando o token expira (até 15 min). As permissões finas continuam na aplicação.

### 6.4 Refresh token rotativo com detecção de reuso (ADR-07)

- **Contexto.** O token de acesso dura 900 s, então a sessão precisa ser renovada. Um refresh token roubado não pode valer indefinidamente.
- **Decisão.**
  - Cada login cria uma **família** de sessão.
  - Cada uso do refresh token o consome e emite um novo (rotação), com validade de 7 dias (604 800 s).
  - O banco guarda **só o hash** do token.
  - Se um token já consumido for apresentado de novo, **a família inteira é revogada**: o pedido recebe `401 ERR-AUTH-006` e sai o evento EV-04 `sessao_comprometida`.
  - Duas rotações concorrentes do mesmo token também são tratadas como reuso (PRS-84).
  - O refresh revalida o contexto guardado: empresa, vínculo, escopo e regras do grupo (D-19).
- **Por quê.** O reuso só acontece se duas partes têm o mesmo token: o dono legítimo e um atacante. Como não dá para saber qual é qual, encerra-se a sessão das duas. Guardar só o hash impede que um vazamento do banco entregue sessões válidas.
- **Alternativas descartadas.** Refresh token de longa duração sem rotação: um roubo daria acesso até a expiração. Rotação sem detecção de reuso: o atacante e a vítima continuariam a renovar em paralelo sem ninguém perceber.

### 6.5 Denylist no Redis com falha fechada (ADR-06, PRS-15 e PRS-16)

- **Contexto.** A validação local (§6.2) não enxerga logout, suspensão nem bloqueio de empresa até o token expirar. O domínio pede bloqueio imediato, por exemplo de uma empresa suspensa durante um leilão.
- **Decisão.** Três tipos de chave no Redis:
  - `denylist:jti:{jti}`: um token específico, no logout;
  - `denylist:user:{id}`: guarda o instante do bloqueio e rejeita todo token emitido até esse instante, inclusive o emitido no mesmo segundo (PRS-61);
  - `denylist:tenant:{id}`: empresa suspensa, com TTL de 900 s.

  A chave é gravada **antes** do commit, e a de empresa só é apagada depois do commit de uma reativação real. **Se o Redis ou o banco estiverem fora, o pedido é recusado com `503 ERR-SYS-002` (fail-closed).**
- **Por quê.** Num serviço de segurança, aceitar um token sem conseguir verificar se ele foi revogado seria falhar aberto, justamente no momento de incidente. O TTL igual à vida do token faz a denylist se limpar sozinha.
- **Alternativas descartadas.** Falha aberta (aceitar o token se o Redis cair): troca segurança por disponibilidade num ponto em que a segurança é o produto. Revogação guardada no banco: mais carga na base relacional a cada pedido.

### 6.6 Senhas com Argon2id (RNF-01, PRS-21) e login que não revela a conta (D-08)

- **Contexto.** As senhas precisam resistir a vazamento da base, e o login não pode servir para descobrir quais e-mails têm conta.
- **Decisão.**
  - **Hash Argon2id** com parâmetros fixos (`m=19456` KiB, `t=2`, `p=1`, sal de 16 bytes, hash de 32 bytes, formato PHC).
  - **Política de senha:** de 12 a 128 caracteres, com 4 classes de caracteres.
  - **Bloqueio:** 5 erros seguidos bloqueiam a conta por 900 s e encerram as sessões dela (D-09).
  - **Respostas iguais:** e-mail inexistente, senha errada e conta bloqueada recebem a mesma resposta (401). Para o e-mail inexistente, o serviço calcula um Argon2id contra um hash fictício, para igualar o tempo de resposta. O estado "suspensa" só é revelado com a senha correta.
- **Por quê.** O Argon2id é resistente a GPU por exigir memória, e esses parâmetros seguem o mínimo recomendado pela OWASP para Argon2id. Igualar o tempo e a resposta impede a enumeração de contas.
- **Alternativas descartadas.** Hashes rápidos (SHA-256, por exemplo), que caem rápido em ataque offline. Respostas distintas por motivo de falha, que revelariam quem tem cadastro.

### 6.7 Outbox com entrega *at-least-once* (ADR-09, PRS-62 e PRS-63; D-31)

- **Contexto.** Um evento não pode sair se a transação falhar, nem se perder se a transação gravar e o Kafka estiver fora.
- **Decisão.**
  - O evento é gravado em `outbox_message` **na mesma transação** da mudança.
  - Um worker publica no Kafka com produtor idempotente e `acks=all`, lendo com `FOR UPDATE SKIP LOCKED`, para que dois slots ativos ao mesmo tempo não publiquem a mesma linha.
  - São até 5 tentativas; depois disso a mensagem fica `FAILED`.
  - Os consumidores deduplicam pelo `event_id`.
  - Cada mensagem leva o `context_jws`.
  - Depois do QA de ponta a ponta, o tempo de entrega do produtor passou de 3 s para 30 s, configurável (D-31). Com 3 s, as 5 tentativas se esgotavam em cerca de 17 s, e um evento ia para `FAILED` enquanto o broker ainda podia entregá-lo.
- **Por quê.** É o padrão clássico para atomicidade entre banco e mensageria, sem transação distribuída. A entrega *exactly-once* de ponta a ponta não é alcançável sem a cooperação do consumidor. Por isso o contrato declara *at-least-once* e pede deduplicação.
- **Alternativas descartadas.** Publicar direto no Kafka dentro do pedido: perde o evento se o Kafka cair depois do commit, ou publica um fato que foi desfeito. Transação distribuída: complexa e sem suporte prático entre PostgreSQL e Kafka.

### 6.8 Observabilidade no padrão da infraestrutura (ADR-14; D-30)

- **Contexto.** A infraestrutura raspa `GET /metrics` com nomes fixos (`http_requests_total`, `http_request_duration_seconds`), liga traces pelo X-Ray e pede logs JSON com `correlationId`. Uma regra anterior (NEW-07) exigia que nada mudasse sem configuração.
- **Decisão.**
  - `prometheus-net` em `/metrics`, atrás de `METRICS_ENABLED`, com um middleware próprio que gera exatamente os nomes e as etiquetas do guia, com `path` igual ao template da rota.
  - IDs de trace no formato do X-Ray e header `traceparent`, **só** com a exportação OTLP ativa. O `traceparent` é capturado ao gravar na outbox (o worker publica depois, quando o trace do pedido já acabou).
  - Logs JSON por um formatador próprio, atrás de `LOG_FORMAT`, sem dados pessoais.
  - Cada recurso tem o seu interruptor e é desligado por padrão.
  - O header `traceparent` foi aceito como único desvio do contrato congelado de eventos (D-30).
- **Por quê.** Os nomes precisam bater com os painéis da infraestrutura, e as métricas nativas do OpenTelemetry saem com outros nomes. Com os interruptores, o comportamento padrão (testes, VPS) não muda.
- **Alternativas descartadas.**
  - **Exportador Prometheus do OpenTelemetry:** era um pacote ainda em beta e exigiria mudar a regra "sem endpoint, sem SDK".
  - **Formatador JSON nativo do .NET:** gera objetos aninhados com outros nomes.
  - **Ler o `traceparent` no worker:** o trace já terminou nesse ponto.
  - **Documentar `/metrics` no OpenAPI:** anunciaria uma rota interna aos consumidores.

### 6.9 Cadastro de usuário com senha temporária (RFC-001 e ADR-12; D-29)

- **Contexto.** O MVP não criava contas: elas vinham de seed e SQL. O ecossistema precisava que cada empresa cadastrasse as próprias pessoas, num monólito em que cada módulo só escreve nas suas tabelas (ADR-10). Por haver várias opções de desenho, a decisão passou primeiro por um RFC com critérios declarados antes das opções ([`../.tekumi/spec/001-cadastro-usuario/rfc-001.md`](../.tekumi/spec/001-cadastro-usuario/rfc-001.md)).
- **Decisão** ([`adr-012.md`](../.tekumi/spec/001-cadastro-usuario/adr-012.md)).
  - O módulo de membros (M-05) é dono do cadastro em `POST /api/v1/tenants/{tenant_id}/users` e já vincula a pessoa à empresa do caminho, na mesma operação.
  - O módulo de login (M-01) cria a conta por uma interface.
  - A senha temporária é **gerada pelo serviço**, devolvida uma única vez e válida por 72 h.
  - A troca obrigatória é barrada **no próprio login** (`403 ERR-AUTH-011`, sem emitir token).
  - A reemissão da senha temporária só é permitida a quem governa **todos** os grupos em que a pessoa tem vínculo.
  - Sai o evento EV-05. Dados pessoais: só nome e e-mail.
- **Por quê.** O desenho respeita o mapa de posse dos módulos e reaproveita o isolamento já testado do vínculo de membros. Barrar no login evita criar uma claim nova que todas as outras equipes teriam de passar a ler. A senha gerada pelo serviço não pode ser fraca nem trafegar no pedido de cadastro.
- **Alternativas descartadas** (lista completa no ADR-12).
  - **Rota `POST /api/v1/users` no M-01:** leria tabelas de outros módulos, e o gateway não roteava o caminho.
  - **Estender o vínculo de membros:** mudaria um contrato em uso.
  - **Módulo novo:** um módulo para uma operação só.
  - **Claim de "troca pendente":** os outros serviços aceitariam esse token.
  - **Senha escolhida por quem cadastra:** pode ser fraca.
  - **Reemissão permitida por qualquer administrador da empresa do caminho:** um grupo poderia tomar a conta de outro.

### 6.10 Primeiro administrador criado na subida (ADR-15; D-32 a D-35)

- **Contexto.** Na AWS, SQL no banco só passa pelo pipeline dos DBAs. Toda criação pela API exige alguém autenticado, e numa base nova não há ninguém. Dados gravados direto por SQL não geram o evento EV-01 assinado.
- **Decisão** ([`adr-015.md`](../.tekumi/spec/002-bootstrap-admin-api/adr-015.md)).
  - Na subida, o serviço cria **um** administrador da plataforma a partir de variáveis de ambiente (e-mail e **hash** Argon2id da senha, nunca a senha), **só se não existir nenhum**.
  - Uma trava consultiva do PostgreSQL protege contra duas instâncias subindo juntas.
  - A operação grava auditoria com a origem "bootstrap", não gera evento e não precisa de migração.
  - Fora do desenvolvimento, uma variável inválida impede a subida.
  - **Todo o resto é criado pela API** (grupos, empresas, usuários), para que os eventos saiam assinados. Para isso foram criadas as rotas de grupo econômico e de equipe da plataforma (D-33).
  - O hash é gerado por um subcomando `hash-password` da própria imagem, que lê a senha sem eco.
- **Por quê.** O desenho não depende dos DBAs para cada carga, não põe senha em texto no ambiente e mantém os eventos íntegros.
- **Alternativas descartadas.**
  - **Comando de carga disparado por workflow:** grava direto e não gera o EV-01.
  - **Workflow de SQL livre pelo GitHub:** passa por cima dos DBAs e de qualquer validação.
  - **Senha em texto na variável:** fica visível em `docker inspect`.
  - **Trava só pelo índice de e-mail:** não impede dois administradores com e-mails diferentes.
  - **Tipo de auditoria novo:** exigiria migração pelos DBAs.
- **Exceção aceita (D-35).** As duas contas de serviço da carga também são criadas na subida, só no ambiente de integração da AWS, aproveitando um privilégio que a role de login já tinha. O risco foi aceito pelo grupo, e a revogação desse privilégio foi pedida aos DBAs depois.

### 6.11 Contas de serviço (NEW-06)

- **Contexto.** Microsserviços precisam chamar outros serviços sem uma pessoa logada.
- **Decisão.** OAuth 2.0 *Client Credentials* em `POST /api/v1/auth/token`. O segredo é guardado só como hash. Não há bloqueio por tentativas (o segredo tem pelo menos 256 bits de entropia, e um bloqueio daria a terceiros um meio de derrubar integrações). A claim `token_use` distingue serviço de pessoa, e esses tokens não valem nas rotas do próprio Identity. Os erros seguem a RFC 9457, e não o formato `{"error": ...}` do OAuth, para os consumidores tratarem um formato só ([`Especificacao-Melhorias-Pos-MVP.md`](Especificacao-Melhorias-Pos-MVP.md) §5).
- **Alternativa descartada.** Uma rota para criar contas de serviço, que ficou fora: o provisionamento é feito por fora do serviço.

### 6.12 Evento de estado completo da empresa, EV-06 (ADR-17; D-37)

- **Contexto.** Os outros serviços precisam conhecer as empresas (CNPJ, razão social, status, escopos). Existiam só o evento de criação e o de suspensão; a reativação não gerava evento, e as empresas já existentes nunca tinham sido publicadas.
- **Decisão** ([`adr-017.md`](../.tekumi/spec/004-empresa-evento-cdc/adr-017.md)).
  - Evento novo, EV-06 `empresa_atualizada`, com o **estado completo** da empresa e `updated_at` como versão.
  - Gravado pela outbox na mesma transação da mudança, com o estado **relido do banco** (para a versão ser exatamente a gravada).
  - Tópico compactado por `tenant_id`, que guarda o último estado de cada empresa.
  - Só sai quando o estado muda de fato.
  - Uma carga inicial idempotente e segura com duas instâncias publica as empresas existentes.
  - Ligado por interruptor; a ordem de deploy (DDL → imagem → tópico → interruptor → carga) está documentada.
- **Por quê.** O evento de estado completo é aditivo (não quebra quem já consome o EV-01) e cobre reativação e carga. O tópico compactado permite que um consumidor novo leia tudo desde o início.
- **Alternativas descartadas.**
  - **Estender o EV-01 e o EV-02:** quebraria consumidores atuais.
  - **CDC no banco (Debezium e replicação lógica):** exige reiniciar o RDS e um Kafka Connect que a infraestrutura não tem, além de expor tabelas internas como contrato e ler sem RLS.
  - **Escrever direto nas tabelas do outro serviço:** ver §6.13.

### 6.13 Cancelamento da sincronização com `public.empresa` (NEW-11) e troca pelo EV-06 (ADR-16 → ADR-17; D-36, D-37, D-39)

- **Contexto.** As tabelas de empresa do modelo do professor (`public.empresa`, `public.empresa_perfil`) estavam vazias, e as gravações de outros serviços falhavam por chave estrangeira. A primeira solução aprovada (D-36, [`adr-016.md`](../.tekumi/spec/003-empresa-public-sync/adr-016.md)) foi o Identity copiar as próprias empresas para lá, por uma sincronização periódica em segundo plano.
- **Decisão.** No dia seguinte, o grupo **revogou** essa decisão (D-37): **o Identity não escreve no schema de nenhum outro serviço**. Cinco tarefas já estavam feitas numa branch local, que foi guardada como histórico, sem publicação. No lugar, entrou o EV-06 (§6.12). Em 10/12/2026, os DBAs informaram que a equipe de Fornecimentos assumiu essas tabelas e revogou os acessos do Identity a elas. A feature foi então encerrada (D-39): as 7 tarefas restantes foram canceladas e Fornecimentos passou a se atualizar pelo EV-06.
- **Por quê.** Escrever em tabelas de outro serviço acopla o Identity a um modelo que ele não controla, deixa a falha de um afetar o outro e leva a fronteira dos dados de autenticação para dentro de outro schema. O evento mantém cada serviço dono dos próprios dados.
- **Alternativas descartadas** (além da própria sincronização):
  - **Gravar na mesma transação do cadastro** ou por gatilhos: derrubaria o cadastro a cada erro na cópia;
  - **View no schema deles:** chave estrangeira não aponta para view;
  - **A equipe de banco consumir o evento:** ela não tem serviço para rodar um consumidor.
- **Lição registrada.** Uma decisão de integração tomada para destravar um parceiro foi revista quando o grupo pesou o acoplamento. O custo foi pequeno porque nada tinha sido publicado.

### 6.14 Recuperação de senha com Resend (ADR-18; D-38)

- **Contexto.** Quem esquecia a senha dependia de um administrador. O Identity não tem front próprio, e o grupo já usava o provedor Resend em outro serviço.
- **Decisão** ([`adr-018.md`](../.tekumi/spec/005-esqueci-senha-email/adr-018.md)).
  - **Rotas:** duas rotas anônimas, `password-reset/request` e `password-reset/confirm`.
  - **Pedido:** responde **sempre igual** (`202`), exista a conta ou não. A busca da conta e o envio do e-mail ocorrem em segundo plano.
  - **Código:** um **código** de 8 caracteres em base32 (40 bits), não um link. Ele é guardado no Redis **só como hash Argon2id**, vale 30 min, aceita até 5 tentativas e é de uso único.
  - **Limites:** por e-mail, por IP, na confirmação e um teto global, todos com falha fechada.
  - **Confirmação:** troca a senha e **revoga todas as sessões** na mesma transação, e sai um e-mail avisando que a senha foi alterada.
  - **Operação:** o recurso é desligado por padrão, não usa migração e não cria evento.
- **Por quê.**
  - **Código, e não link:** sem front no Identity, não há página para o link abrir.
  - **8 caracteres:** um código de 6 dígitos daria cerca de 13 % de chance de acerto num ano de ataque contínuo.
  - **Hash lento:** impede quebrar o código offline se o Redis vazar.
  - **Envio em segundo plano:** evita revelar a conta pelo tempo de resposta.
- **Alternativas descartadas.**
  - **Link com token longo:** exigiria front.
  - **SHA-256 no código:** quebrável em minutos se o Redis vazar.
  - **Limite só por IP:** o IP pode ser forjado.
  - **Tabela de códigos:** exigiria migração e rotina de limpeza.
  - **Envio dentro da requisição:** revelaria a conta pelo tempo.
  - **Código de erro novo:** o existente já descreve credencial inválida.
- **Risco aceito.** Sem MFA, quem controla o e-mail controla a conta. A verificação em duas etapas ficou para depois.

### 6.15 `AUTO_MIGRATE` e DDL pelos DBAs

- **Contexto.** A especificação previa um único mecanismo de migração: migrações EF Core aplicadas na subida (ADR-11). Na AWS, porém, o banco é administrado pela equipe de DBAs, e o usuário da aplicação só tem DML (ler e gravar linhas, sem mudar a estrutura).
- **Decisão.** A variável `AUTO_MIGRATE` define o modo, e a migração continua sendo uma só.
  - **Padrão `true`:** dev, testes, compose e VPS. O serviço aplica as migrações pendentes.
  - **`false`:** AWS. O serviço **nunca** aplica migração. Na subida, ele compara, só com leitura, o histórico do banco com as migrações do código: se nada falta, sobe; se falta algo, **não sobe** e lista o que falta, sem tentar DDL.
  - **Scripts para os DBAs:** cada migração que vai para a AWS ganha um script SQL idempotente, numa transação, que também registra a migração no histórico (`Docs/DDL-AWS-*.sql`).
  - **Duas instâncias subindo juntas:** quando o serviço vai de fato migrar, ele toma um `pg_advisory_lock`, então os dois slots do blue/green não brigam pela migração (`SchemaMigrator.cs`).
- **Por quê.** O serviço respeita a separação de responsabilidades da AWS (os DBAs mudam a estrutura e a aplicação só usa os dados) sem manter dois mecanismos de migração divergentes. Falhar na subida com migração pendente evita rodar código novo sobre um esquema antigo.
- **Alternativas descartadas.** Dar DDL ao usuário da aplicação na AWS, o que contraria a política dos DBAs e amplia o dano de uma credencial vazada. Manter scripts SQL avulsos como fonte principal, o que faria o esquema da VPS e o da AWS divergirem.
- **Consequência.** Toda feature com migração depende da agenda dos DBAs. Por isso as features seguintes preferiram desenhos **sem migração** sempre que possível (NEW-10, NEW-13).

### 6.16 Deploy blue/green na VPS

- **Contexto.** O deploy derrubava o serviço por 20 a 40 s, e quem estivesse autenticando ou renovando o token recebia erro.
- **Decisão.**
  - A infraestrutura persistente fica separada e não cai no deploy.
  - O serviço roda em dois slots, e o Caddy só manda tráfego ao slot que responde ao health check.
  - O deploy só acontece depois de as duas suítes de teste passarem.
  - O worker da outbox lê com `SKIP LOCKED`, para que dois slots ativos ao mesmo tempo não dupliquem eventos.
  - A trava de migração da §6.15 serializa as subidas.
- **Por quê.** Elimina a indisponibilidade com pouca infraestrutura (uma VPS, sem orquestrador). A evidência medida mostra 0 s de queda (§5.6).
- **Alternativas descartadas.** Orquestrador de containers (Kubernetes), que seria desproporcional para uma VPS e ficou fora do escopo da especificação. Manter o deploy destrutivo, que deixava os 20 a 40 s de indisponibilidade a cada publicação.

### 6.17 Monólito modular (ADR-10) e outras decisões de base

- **Monólito modular, e não microsserviços internos.** Um só processo e uma só transação de banco garantem atomicidade (mudança + auditoria + evento) sem transações distribuídas. As fronteiras rígidas entre módulos dão a mesma disciplina de posse dos dados e permitem que agentes diferentes construam módulos diferentes em paralelo.
- **Troca explícita de contexto (ADR-04).** O login emite um token **sem contexto** (`view_mode = NONE`), e só a troca de contexto ativa uma empresa e um escopo. Assim, o token nunca dá a uma pessoa poder em todas as empresas dela ao mesmo tempo. O QW-01 permite pular o passo quando o contexto é inequívoco, sem mudar a regra.
- **Impersonation auditável (ADR-08, RFC 8693).** O token do suporte leva a claim `act` com quem agiu e o número do chamado. Ele não tem refresh token e é recusado na troca de contexto e em outra impersonation.
- **Erros RFC 9457.** O formato é padronizado pela IETF, com um código estável para o cliente decidir e um `correlation_id` para rastrear o pedido.

---

## 7. Testes e evidências

| Suíte | O que cobre | Onde |
|---|---|---|
| Testes do construtor | Unidade e integração com Testcontainers (PostgreSQL, Redis e Kafka reais) | `tests/IdentityService.Tests` |
| Suíte de aceite | Um ou mais testes por critério de aceite, com o ID no nome, por fase (F-00 a F-03); escrita pelo auditor antes da construção | `tests/IdentityService.Acceptance` |
| Testes do playground | Lógica da página (`node --test pages/tests/playground.test.mjs`) | `pages/tests/` |

**Números registrados** (dos registros de cada etapa aprovada; ver [`90-registo.md`](../Etapa2/spec-v2/90-registo.md) §11 e §12):

| Momento | Testes |
|---|---|
| Auditoria final do MVP (04/11/2026) | 404 (195 do construtor + 209 de aceite), 0 falhas |
| Início das melhorias pós-MVP | 419 (208 + 211), 0 falhas |
| Antes da gestão de usuários (`main` em `26f2fe5`) | 815 |
| Gestão de usuários, fim da fase 1 (itens 1 a 5) | 1.167, sem falhas nem testes pulados |
| **Versão entregue (`main` em `f77b0a7`, PR #70)** | **1.222** (211 de aceite + 1.011 de unidade e integração), 0 falhas, 0 ignorados; rodada pelo cartão C-153 em 16/12/2026 |

**Outras evidências.**

- **Conformidade do MVP:** 109/109 critérios de aceite, 59/59 críticos, $C_w^{(1)} = 97{,}25\%$, $C_w^{\text{final}} = 100\%$, parecer CONFORME (§5.3).
- **Compilação estrita:** `dotnet build --warnaserror` sem erros nem avisos é condição de pronto de cada unidade.
- **Subida limpa (G1):** o serviço sobe em Docker Compose com banco vazio, migra, cria a role `identity_app`, aplica a RLS, faz o seed dos 4 papéis e responde no JWKS.
- **Deploy sem queda:** `Docs/zero_downtime_evidence.json`, com 744/744 pedidos bem-sucedidos durante um deploy.
- **QA de ponta a ponta:** [`Relatorio-QA-E2E-2026-12-06.md`](Relatorio-QA-E2E-2026-12-06.md); achados de código corrigidos nos PRs #36 a #38.
- **Entrega real do e-mail** de recuperação confirmada na AWS.
- **Na VPS, a suíte roda a cada deploy**, antes de publicar.

**Como conferir.** O número 1.222 vem da rodada completa do cartão C-153 (SDK 10.0.405), que também rodou os 135 testes do módulo de membros com `USUARIO_EVENT_ENABLED=false`. Na VPS, as duas suítes rodam a cada deploy e o deploy do PR #70 passou. O C-153 confirmou que o serviço subiu saudável (banco e Redis `UP`) e que `/api/v1/roles` e `/api/v1/tenants/{id}/members` respondem `401` sem token. Depois, o C-157 fez o teste de fumaça autenticado, só de leitura, na VPS (C-157): com o admin de empresa, login e troca de contexto responderam 200, `GET /api/v1/roles` 200 com os 4 papéis fixos e `GET /members` paginado 200 com `user_status` e `member_status`; com o fornecedor, as duas rotas responderam 403; sem 500 nem erro de coluna, o que mostra a migração `AddUserManagement` aplicada no banco da VPS. Não foram exercitadas na VPS as escritas (convidar, mudar papel); elas estão cobertas pelos testes. Para repetir os testes, siga o manual de implementação (§10).

---

## 8. Segurança e LGPD

### 8.1 Medidas de segurança

- **Tokens:**
  - RS256 com emissor único e chave privada validada na subida;
  - access token de 15 min e refresh rotativo com detecção de reuso;
  - denylist com falha fechada;
  - `Cache-Control: no-store` em toda resposta com token ou identidade.
- **Isolamento:** quatro camadas, a última no banco (RLS). Na AWS, o usuário da aplicação só tem DML.
- **Senhas:**
  - Argon2id e bloqueio por tentativas;
  - senha temporária com validade e troca obrigatória;
  - respostas iguais no login e na recuperação, para não revelar contas.
- **Entrada:** corpo de no máximo 64 KiB, `Content-Type` estrito, campos desconhecidos rejeitados e validação explícita no código.
- **Auditoria:** ações administrativas, logins e *impersonation* gravam auditoria na mesma transação, e a tabela de auditoria só recebe `INSERT`.
- **Segredos** ([`Politica-Seguranca-Segredos.md`](Politica-Seguranca-Segredos.md)):
  - `.gitignore`, hook de pre-commit, varredura de segredos no CI e interpolação obrigatória no compose;
  - segredos de primeira subida como secrets do GitHub, apagados depois do uso;
  - procedimento de resposta a incidente de chave.

### 8.2 LGPD

- **Minimização:** o cadastro guarda só nome e e-mail.
- **Logs e métricas sem dados pessoais:** a especificação proíbe registrar senha, hash, tokens, chaves e corpos de pedido. Os logs JSON não despejam o escopo com ids de usuário, e as métricas não têm etiqueta com empresa, CNPJ ou e-mail.
- **E-mails:** não citam o nome da pessoa e não trazem link, só o código.
- **Sem remoção física:** a especificação proíbe apagar linhas, para preservar a auditoria. O direito de eliminação do titular só ganhou fluxo com a gestão de usuários (anonimização a pedido). Na gestão de usuários (já publicada), o grupo decidiu por uma **anonimização manual, a pedido do titular, executada pelo administrador da plataforma**, e por manter reservado o e-mail de conta excluída.
- **Repositório:** a auditoria final do MVP confirmou que não há dados pessoais reais nem credenciais de produção.

### 8.3 Riscos de segurança conhecidos

Ver a tabela da §9.2 (R1, R4 e R8).

### 8.4 Onde ficam as credenciais (sem os valores)

| Ambiente | Onde |
|---|---|
| Local e VPS | Contas de demonstração do seed: `seed-demo.sql` e [`Guia-Consumo-Testes-B2B.md`](Guia-Consumo-Testes-B2B.md) §2.3. Variáveis do servidor: `.env` da VPS, fora do Git |
| AWS "integracao" | Contas criadas pela carga via API (`Docs/postman-carga-contas-teste.json`); senhas e ids reais só no arquivo local de estado da equipe, fora do Git. Segredos do serviço: mecanismo de segredos da infraestrutura |
| Contas de serviço | O segredo fica só com a equipe; as outras equipes recebem o `client_id` e a empresa ([`Alinhamento-Respostas-Equipes.md`](Alinhamento-Respostas-Equipes.md) §3.6) |
| Playground | Nada fixo no código: a pessoa digita as credenciais |

---

## 9. Limitações, riscos e próximos passos

### 9.1 Limitações

- Não há MFA nem passkeys (postergadas). Na recuperação de senha, quem controla o e-mail controla a conta.
- Nos outros serviços, a revogação só vale quando o token expira (até 15 min), porque eles não consultam a denylist.
- Não há papéis personalizados: todos usam os 4 papéis fixos do seed.
- O serviço não implementa CORS. No navegador, o acesso depende do gateway ou do repasse do playground.
- Os exemplos de validação em TypeScript e Go não são compilados no repositório.
- A especificação congelada tem duas divergências documentais conhecidas com o código, registradas e justificadas ([`90-registo.md`](../Etapa2/spec-v2/90-registo.md) §13).

### 9.2 Riscos

| ID | Risco | Impacto | Situação |
|---|---|---|---|
| R1 | As contas de demonstração da VPS usam senhas publicadas no repositório, num ambiente com dados reais | Alto se explorado | Aceito pelo grupo para a demonstração; revisitar antes de qualquer uso externo |
| R2 | O deploy da AWS (`deploy.yml`) não roda os testes antes de publicar e falha a cada push na `main`, porque a AWS foi desligada | Baixo hoje (sem ambiente); relevante se a AWS voltar | Observação: desligar ou ajustar o workflow antes de religar a AWS |
| R3 | Parte do planejamento das features mais recentes não está versionada no repositório | Médio: decisões sem rastro para quem chega | Aberto |
| R4 | Na VPS, o primeiro valor de `X-Forwarded-For` pode ser forjado, o que afeta os limites por IP e o IP gravado na auditoria | Médio (os limites por conta e o global continuam valendo) | Corrigido na AWS pela infraestrutura; pendente na VPS |
| R5 | O administrador da plataforma não tem tela no portal: o proxy de login do front descarta o campo `platform_role` | Médio para a operação | Com o grupo de front |
| R6 | O login do administrador da plataforma na VPS é recusado, e a causa não foi apurada | Médio | Aberto |
| R7 | Gestão de usuários: publicada e conferida na VPS (migração aplicada e leitura autenticada de papéis e membros, C-157); o evento `usuario_atualizado` fica desligado (`USUARIO_EVENT_ENABLED=false`) | Baixo | Escritas não exercitadas na VPS; a ligação do evento depende de um tópico que só faz sentido num ambiente com Kafka da infraestrutura (§9.3) |
| R8 | CORS: nem o serviço nem o gateway da AWS devolvem os cabeçalhos, e o certificado da AWS é autoassinado | Baixo a médio, só para testes no navegador | Com a infraestrutura |

### 9.3 Gestão de usuários (entregue)

Publicada na `main` pelo PR #70 (merge `f77b0a7`, em 16/12/2026) e implantada na VPS pelo workflow `deploy-vps.yml`. Ela traz 15 itens:

- listar, editar, suspender, excluir e restaurar usuários e membros;
- convites por e-mail;
- consulta e encerramento de sessões;
- histórico de ações (auditoria);
- proteção contra deixar uma empresa sem administrador.

O OpenAPI passa de 24 para 41 caminhos e a suíte, de 815 para 1.222 testes. Na VPS o serviço aplica a migração sozinho. Os dois pedidos externos que existiam, o DDL na AWS (BDSD#40) e o tópico `usuario_atualizado` (kit-infra#20), deixaram de bloquear qualquer coisa: com a AWS desligada, viram apenas observações sobre um ambiente que não existe mais. O evento `usuario_atualizado` só é gravado com `USUARIO_EVENT_ENABLED=true`, desligado por padrão. A fase de papéis personalizados por empresa (T-043 a T-048) foi adiada por decisão do grupo e é trabalho futuro.

### 9.4 Próximos passos, em ordem de impacto

1. O front lê o contrato no PR #70 e no OpenAPI.
2. Versionar todo o planejamento e manter o registo de estado atualizado a cada entrega (R3).
3. Trocar as credenciais de demonstração (R1) e corrigir o `X-Forwarded-For` na VPS (R4).
4. Fazer o deploy da AWS rodar os testes e estabilizar o disparo por push (R2).
5. Papéis personalizados por empresa (fase 4 adiada).
6. Tela do administrador da plataforma no portal (R5) e apuração do login dele na VPS (R6).
7. MFA e passkeys; auditoria com encadeamento criptográfico.

---

## 10. Como reproduzir e onde ler mais

- **Passo a passo para subir o serviço, rodar os testes e exercitar os fluxos:** [`Manual-Implementacao-Autenticacao.md`](Manual-Implementacao-Autenticacao.md).
- **Índice de toda a documentação, com o público de cada documento:** [`README.md`](README.md).
- **Variáveis de configuração:** [`../README.md`](../README.md), seção "Configuração opcional do serviço".
- **Contrato da API:** [`openapi.json`](../src/IdentityService/Modules/M15Docs/openapi.json) (também no Swagger UI do serviço).
- **Fluxos com `curl`:** [`Guia-Consumo-Testes-B2B.md`](Guia-Consumo-Testes-B2B.md).
- **Relatório interno da versão estável** (estado por feature e operação, escrito para a equipe): [`Relatorio-Tecnico-Versao-Estavel.md`](Relatorio-Tecnico-Versao-Estavel.md).

---

## Apêndice A — Autoavaliação de completude

Avaliação feita pelo grupo em 14/12/2026, só com leitura do repositório e dos registros. Escala de 0 a 100.

| Dimensão | Peso | Nota | Principais motivos |
|---|---|---|---|
| Escopo funcional | 30 | 80 | Nota da avaliação de 14/12, antes da publicação da gestão de usuários: MVP completo e melhorias publicadas; gestão de usuários ainda não publicada; papéis personalizados adiados; sem tela para o administrador da plataforma |
| Qualidade e testes | 20 | 85 | Suítes amplas, com dependências reais e aceite por critério; o deploy da AWS publica sem rodar os testes |
| Segurança | 20 | 72 | Base sólida (RS256, RLS, denylist com falha fechada, Argon2id, varredura de segredos); riscos aceitos de credenciais de demonstração; `X-Forwarded-For` na VPS |
| Operação e deploy | 15 | 72 | Blue/green na VPS com testes; deploy da AWS instável e sem testes |
| Documentação | 15 | 70 | Muito conteúdo, mas espalhado e com partes defasadas na época da avaliação |
| **Nota final (média ponderada)** | **100** | **77** | |

Na época, contando só o que estava publicado, a nota ficava perto de 74; com a gestão de usuários publicada, perto de 85 (estimativa da avaliação, não reavaliada depois da publicação). Este relatório e o índice da documentação foram escritos depois da avaliação, para atacar a dimensão Documentação.

---

## Apêndice B — Glossário

| Termo | Significado |
|---|---|
| ADR | *Architecture Decision Record*: registro de uma decisão de arquitetura, com contexto, decisão, alternativas e consequências |
| RFC (interno) | Documento que compara opções com critérios declarados antes de decidir; a decisão final vira um ADR |
| PRD / TDD | Documento de requisitos do produto / documento de desenho técnico |
| CA | Critério de aceite: condição verificável, com teste |
| Gate | Ponto de controle com condições de saída objetivas |
| Tenant | Uma empresa (um CNPJ) na plataforma |
| Grupo econômico | Conjunto de empresas sob o mesmo controle |
| Escopo operacional | Papel de negócio exercido num contexto: comprador, fornecedor, transportador ou administrador da empresa |
| JWKS | Conjunto público de chaves para verificar a assinatura dos tokens |
| RLS | *Row-Level Security*: filtro de linhas aplicado pelo próprio PostgreSQL |
| Denylist | Lista de tokens, usuários ou empresas revogados, no Redis |
| Outbox | Tabela onde o evento é gravado na mesma transação da mudança, para publicação posterior |
| *At-least-once* | Entrega que garante pelo menos uma entrega, podendo repetir; o consumidor deduplica |
| Fail-closed | Na dúvida (dependência fora do ar), recusar o pedido |
| Blue/green | Dois slots da aplicação: o novo só recebe tráfego depois de saudável |
| DDL / DML | Comandos que mudam a estrutura do banco / comandos que leem e gravam linhas |
| `D-nn` | Decisão do grupo registrada no `90-registo.md` §3 |
