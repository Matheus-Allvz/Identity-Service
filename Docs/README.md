# Índice da documentação do Identity-Service

> Atualizado em 2026-12-16 (cartões C-142 e C-154). A versão entregue inclui a gestão de usuários (PR #70, na `main` e na VPS); a AWS foi desligada. Para uma visão de tudo num só lugar, comece pelo **[Relatório técnico da versão estável](Relatorio-Tecnico-Versao-Estavel.md)**.
>
> **Público:** **Dev** (quem mexe no código do serviço), **Op** (quem publica e opera VPS e AWS), **Front** (quem constrói telas ou chama a API de outro serviço), **QA** (quem testa). **Estado:** *atual* (confere com a `main`), *histórico* (vale como registro, não como referência do estado de hoje), *defasado* (tem partes desatualizadas, indicadas).

## 1. Comece por aqui

| Documento | Para quem | Estado | O que traz |
|---|---|---|---|
| [`Relatorio-Tecnico-Autenticacao.md`](Relatorio-Tecnico-Autenticacao.md) | Todos, avaliação | atual | Relatório técnico da disciplina: escopo, arquitetura, método, decisões e justificativas, testes, segurança, ambientes, riscos e próximos passos |
| [`Manual-Implementacao-Autenticacao.md`](Manual-Implementacao-Autenticacao.md) | Dev, QA | atual | Passo a passo para subir o serviço localmente, rodar os testes e exercitar os fluxos |
| [`Relatorio-Tecnico-Versao-Estavel.md`](Relatorio-Tecnico-Versao-Estavel.md) | Todos | atual | Visão geral, arquitetura, estado real das features, qualidade, segurança, operação, nota de completude, riscos e próximos passos |
| [`../README.md`](../README.md) | Dev, Op | atual | Variáveis de configuração, primeiro admin, contas de serviço e workflow de bootstrap na AWS |
| [`openapi.json`](../src/IdentityService/Modules/M15Docs/openapi.json) | Front, Dev, QA | atual | Contrato completo das rotas (OpenAPI 3.1), também servido com Swagger UI pelo serviço |

## 2. Integração (front e outros serviços)

| Documento | Para quem | Estado | O que traz |
|---|---|---|---|
| [`Guia-Front-Identity.md`](Guia-Front-Identity.md) | Front | atual | Endereços por ambiente, login, sessão, primeiro acesso e "esqueci minha senha" do ponto de vista da tela |
| [`Guia-Consumo-Testes-B2B.md`](Guia-Consumo-Testes-B2B.md) | Front, QA | atual | Fluxo completo com `curl`, dados do seed de demonstração (§2) e montagem de ambiente pela API |
| [`Alinhamento-Ecossistema-B2B.md`](Alinhamento-Ecossistema-B2B.md) | Dev, Op, outras equipes | atual | Contratos com as outras equipes: eventos, gateway, ordem de ligação do EV-06 (§3.17) |
| [`Alinhamento-Respostas-Equipes.md`](Alinhamento-Respostas-Equipes.md) | Dev, outras equipes | atual | Respostas às perguntas das equipes, diagramas, contas de serviço publicadas (§3.6), DDL do cadastro (§3.5) |
| [`Guia-RLS-Contexto-Banco.md`](Guia-RLS-Contexto-Banco.md) | Dev de outros serviços | atual | Como levar as claims do token para as variáveis da transação e usar RLS no banco |
| [`sdks/README.md`](sdks/README.md) | Dev de outros serviços | atual | Validação do token em C#, TypeScript, Python e Go (TS e Go não são compilados no repositório) |
| `postman-collection-b2b.json`, `postman-carga-contas-teste.json` | Front, QA, Op | atual | Coleção de rotas e carga das contas de teste pela API |

## 3. Operação

| Documento | Para quem | Estado | O que traz |
|---|---|---|---|
| [`Arquitetura-Alta-Disponibilidade-Blue-Green.md`](Arquitetura-Alta-Disponibilidade-Blue-Green.md) | Op, Dev | atual | Deploy blue/green na VPS com Caddy; evidência em `zero_downtime_evidence.json` |
| [`Esqueci-Senha-Operacao.md`](Esqueci-Senha-Operacao.md) | Op, Front | atual | Contrato, limites, variáveis, remetente por ambiente e pedidos à infra do "esqueci minha senha" |
| [`Textos-Email-Esqueci-Senha.md`](Textos-Email-Esqueci-Senha.md) | Op, produto | atual | Textos aprovados dos e-mails |
| [`Textos-Email-Gestao-Usuarios.md`](Textos-Email-Gestao-Usuarios.md) | Op, produto | atual | Textos aprovados dos e-mails de convite e de troca de e-mail |
| [`GestaoUsuarios-Pacote-Pedidos.md`](GestaoUsuarios-Pacote-Pedidos.md) | Op | histórico | Pedidos preparados à AWS (DBAs, tópico, front) e checklist de deploy; valem só se um ambiente AWS voltar |
| [`Observabilidade.md`](Observabilidade.md) | Op, Dev | atual | Ativação do OpenTelemetry, catálogo de métricas, `/metrics`, consultas |
| [`Politica-Seguranca-Segredos.md`](Politica-Seguranca-Segredos.md) | Todos | atual | Regras de segredos, barreiras contra vazamento e resposta a incidente de chave |
| `DDL-AWS-AddUserProvisioning.sql`, `DDL-AWS-AddEmpresaAtualizadaTopic.sql`, `DDL-AWS-GestaoUsuarios-Pedido1.sql` (e `-Volta`) | Op, DBAs | histórico | Scripts de banco para a AWS, onde o serviço não aplicava migração; a AWS foi desligada |
| [`Playground-Testes-AWS.md`](Playground-Testes-AWS.md) | QA, Front | defasado | Como usar a página de testes contra a AWS (certificado autoassinado); a AWS foi desligada, use a VPS ou o ambiente local |

## 4. Testes e QA

| Documento | Para quem | Estado | O que traz |
|---|---|---|---|
| [`Relatorio-QA-E2E-2026-12-06.md`](Relatorio-QA-E2E-2026-12-06.md) | QA, Dev | histórico | QA de ponta a ponta de 2026-12-06; achados de código já corrigidos (PRs #36 a #38) |
| [`Design-System-Test-Page.md`](Design-System-Test-Page.md) | Front, QA | atual | Design do playground `pages/` |
| [`Pipeline-Acoes-Test-Page.md`](Pipeline-Acoes-Test-Page.md) | QA | **defasado** | Descreve as ações A01 a A12; o código (`pages/js/catalog.js`) já tem A01 a A23 |
| `../Etapa2/spec-v2/70-ambiente-teste.md` | Dev, QA | atual (congelado) | Ambiente de testes com Testcontainers |

## 5. Especificação e decisões

| Documento | Para quem | Estado | O que traz |
|---|---|---|---|
| `../Etapa2/spec-v2/` (00 a 90 e `50-modulos/`) | Dev | congelado (Gate 4) | Especificação do MVP, módulos M-00 a M-14. Não se altera: mudanças passam por CR (`90-registo.md` §9) |
| `../Etapa2/spec-v2/90-registo.md` | Dev, produto | atual | Decisões, premissas, estado das UTs (§12) e divergências conhecidas entre spec e código (§13) |
| [`Especificacao-Melhorias-Pos-MVP.md`](Especificacao-Melhorias-Pos-MVP.md) | Dev | atual | Adenda viva: requisitos de QW-01 a QW-04 e NEW-06 a NEW-13; quadro de acompanhamento (§9) |
| `../specs/00N-*/tasks.md` | Dev | atual | Tarefas de cada feature pós-MVP (001 a 005) |
| `../.aracne/spec/` | Dev, arquitetura | atual | Pasta oficial do planejamento (método Aracne Spec): PRDs, RFC-001, TDDs e ADRs. Ainda não versionada; até lá, o conteúdo das features 001 a 006 está na pasta legada `.tekumi/spec/` (relatório, R3) |

## 6. Origem, método e apresentação

| Documento | Para quem | Estado | O que traz |
|---|---|---|---|
| `../Etapa1/` | Quem quer o método | histórico | Processo de especificação para LLMs, guia de preenchimento e templates |
| [`Apresentacao-Processo-e-Template.md`](Apresentacao-Processo-e-Template.md), `../Etapa1/apresentacao_processo_e_template_ponta_a_ponta.md` | Apresentação | histórico | Roteiro de apresentação do método (estado de 2026-10-19) |
| [`Ideia Base.md`](Ideia%20Base.md), `Arquitetura Base do Projeto.pdf` | Contexto | histórico | Requisitos e arquitetura iniciais |
| [`Relatorio-Analise-e-Melhorias-Identity.md`](Relatorio-Analise-e-Melhorias-Identity.md) | Contexto | histórico | Diagnóstico de 2026-11-05 que originou as melhorias pós-MVP |
| [`Guia-Onboarding-e-Matriz-Melhorias.md`](Guia-Onboarding-e-Matriz-Melhorias.md) | Contexto | histórico | Matriz de melhorias de 2026-11-16 (o estado atual está no relatório e na adenda §9) |
| [`Prompt-Melhorias-e-Onboarding.md`](Prompt-Melhorias-e-Onboarding.md) | — | histórico | Prompt usado para gerar a matriz acima; o link do cabeçalho aponta para um caminho local de outra máquina |
| `Modelos para inspiração no processo de Design/` | Contexto | histórico | PDFs de referência: normas, modelo de dicionário de dados e sugestão de arquitetura geral |

## 7. Onde ficam as credenciais de teste

Este índice não traz nenhum valor. VPS: `seed-demo.sql` e `Guia-Consumo-Testes-B2B.md` §2.3. AWS "integracao": arquivo local de estado da equipe, fora do Git; para outras equipes, só `client_id` e tenant (`Alinhamento-Respostas-Equipes.md` §3.6). Playground: digitadas pela pessoa, nada fixo no código.
