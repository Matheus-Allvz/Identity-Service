# Tarefas — NEW-12 Evento de estado completo da empresa, EV-06 `empresa_atualizada` (feature `004-empresa-evento-cdc`)

**Aprovado**: sim, pela pessoa em 2026-12-07

> **Origem:** PRD (`.aracne/spec/004-empresa-evento-cdc/prd.md`, REQ-001 a REQ-009, AC-001.1 a AC-009.2, com a nota v1.1 do AC-002.7), ADR-17 (`adr-017.md`, mesma pasta) e a adenda §6F de `Docs/Especificacao-Melhorias-Pos-MVP.md`. Decisão D-37 (revoga a D-36 e o ADR-16) em `Etapa2/spec-v2/90-registo.md`. As decisões D-1 a D-7 do PRD foram **confirmadas pela pessoa em 2026-12-07**; estas tarefas seguem o que o ADR registrou, inclusive a D-4 ("não repetir o evento quando o status não muda").
> **Onde ficam os arquivos:** este `tasks.md` fica em `specs/004-empresa-evento-cdc/` porque o quadro da Aracne só lê `specs/*/tasks.md`; o PRD e o ADR ficam em `.aracne/spec/004-empresa-evento-cdc/`. Para rodar o `analyze`, copiar os três arquivos para uma pasta temporária fora do repositório.
> **Nomes de variável (os do ADR-17):** `EMPRESA_EVENT_ENABLED` (interruptor da publicação) e `EMPRESA_EVENT_INITIAL_LOAD` (carga inicial). O cartão de tarefas citou `EMPRESA_ESTADO_CARGA`, que é o nome provisório da investigação C-059; vale o do ADR.
> **Duas trilhas paralelas** (Faraday e Maxwell), com poucos arquivos em comum:
> - **Trilha A (publicação do evento):** T-003 a T-006 — migração e DDL, contrato e payload, EP-06, EP-08.
> - **Trilha B (carga, métricas e documentação):** T-007 a T-009 (a T-008 espera a T-006) — documentação do contrato, carga inicial, métricas.
> - **Tronco comum (um dev, antes de abrir as trilhas):** T-001 e T-002. Fecho e operação: T-010 e T-011.
> **Branches e pasta de trabalho:** o tronco é `feat/ma/empresa-evento-cdc`, criado **a partir da `main` atual** (que já tem a NEW-10). Cada trilha trabalha numa **worktree separada**, com a sua branch criada a partir do tronco: `feat/ma/empresa-evento-cdc-a` e `feat/ma/empresa-evento-cdc-b`. Nunca dois escritores na mesma branch. As trilhas voltam para o tronco por merge (pontos de integração abaixo). Padrão `<tipo>/ma/<texto>` (D-27). **Commits e PR sem coassinatura de agente**; commit local com a identidade pessoal via `git -c user.name=... -c user.email=...`; push só com pedido explícito.
> **Arquivos por trilha (para evitar conflito):**
> - **Trilha A mexe em:** `M11Esquema` (migração e `IdentityDbContext`), `M14Eventos/EventOutbox.cs` e `Interface/` (IF-07.7), `M04Tenants` (IF-10.x, `CreateTenantEndpoint.cs`, registro), `M12EstadoTenant/TenantStatusEndpoint.cs`, `Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql`, e os testes `M04EmpresaEstadoTests.cs` e `M11EmpresaEstadoTopicoTests.cs`.
> - **Trilha B mexe em:** arquivos **novos** da carga inicial em `M14Eventos` (e o registro dela em `M14Eventos/ModuleRegistration.cs`), `Docs/*` do contrato, e os testes `EmpresaEstadoCargaTests.cs` e `EmpresaEstadoMetricasTests.cs`.
> - **Compartilhados e só no tronco:** `Program.cs` e a classe do interruptor (T-002), e, no fecho, `Docs/Especificacao-Melhorias-Pos-MVP.md`, `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` e `Etapa2/spec-v2/90-registo.md` (T-010).
> **Dono sugerido:** back-end (.NET). T-007 e T-010 são documentação; T-011 é **operação e pedidos**, não código.
> **Regras que valem para todas:** o Identity **não escreve no schema de nenhum outro serviço** e não cria consumidor desse evento; EV-01 e EV-02 **inalterados** (payload, tópico, chave e cabeçalhos); nenhuma rota nova e nenhuma mudança no contrato do EP-06 e do EP-08; nenhuma tabela, coluna ou privilégio novo (só a restrição de tópicos da outbox muda); nenhum segredo, CNPJ real, razão social real ou dado pessoal no repositório, nos testes (usar valores gerados) nem nos documentos; nenhum dos 23 arquivos de `Etapa2/spec-v2/spec.sha256` alterado; nenhum SQL direto em produção.
> **Tags de teste:** `[e2e]` = teste automatizado de ponta a ponta em `tests/IdentityService.Tests` (banco e Redis reais por contêiner); `[unit]` = sem infraestrutura; `[manual]` = checklist de revisão. Nomes de teste começam pelo ID do AC (`AC_001_1_...`); o `_` depois do número evita que `AC_001_1_` pegue `AC_001_10_`.
> **Gate padrão:** `dotnet build --warnaserror` limpo e `dotnet test` verde para os testes da tarefa **e** para os existentes (nenhum teste enfraquecido, apagado ou pulado).

## Repositórios

- identity-service: `.`

## Linha de base

Preenchido na T-001 (2026-12-08): commit base `2367a13` (topo da `origin/main`, PR #46, com a NEW-10). Suíte verde em Release: **452** em `IdentityService.Tests` + **211** em `IdentityService.Acceptance` = **663**; `dotnet build --configuration Release --warnaserror` com 0 avisos. Worktrees, todas no `2367a13` e sem upstream (para evitar push acidental na `main`): tronco `C:/Users/ACT/Projetos/Identity-Service-evento-cdc` (`feat/ma/empresa-evento-cdc`); trilha A `C:/Users/ACT/Projetos/Identity-Service-evento-cdc-a` (`feat/ma/empresa-evento-cdc-a`); trilha B `C:/Users/ACT/Projetos/Identity-Service-evento-cdc-b` (`feat/ma/empresa-evento-cdc-b`).

## Ordem, trilhas e dependências

```
Tronco:    T-001 → T-002
Trilha A:  T-003 → T-004 → T-005 → T-006        (Faraday; T-003 só precisa de T-001; T-004 precisa de T-002 e T-003)
Trilha B:  T-007  ,  T-009  ,  T-008             (Maxwell; T-007 só precisa de T-001; T-009 precisa de T-005; T-008 precisa de T-004 e T-006)
Fecho:     T-006, T-008, T-009, T-007 → T-010 → T-011   (T-011: operação, só com confirmação explícita da pessoa)
```

Dependências reais: T-002←T-001; T-003←T-001; T-004←T-002,T-003; T-005←T-004; T-006←T-005; T-007←T-001; T-009←T-005; T-008←T-004,T-006; T-010←T-006,T-007,T-008,T-009; T-011←T-010.

**Pontos de integração:** (1) depois de T-005 pronto, a trilha A faz merge no tronco e a trilha B atualiza a sua branch a partir do tronco, antes de começar a T-009; (2) depois de T-006 pronto, o mesmo, antes de começar a T-008 (a T-008 testa o EP-08 publicando e o cadastro, então precisa da T-005 e da T-006); (3) no fim, as duas trilhas voltam ao tronco e o fecho (T-010) roda no tronco. Enquanto espera, a trilha B faz a T-007 (só documentação) e, depois da T-005, a T-009.

---

## Tronco comum

### T-001 — Branch do tronco, worktrees e linha de base
- What: criar o tronco `feat/ma/empresa-evento-cdc` a partir da `main` atual, as duas worktrees e branches das trilhas, e rodar a suíte inteira antes de qualquer mudança, anotando o total real de testes.
- Where: repositório e worktrees; o total e o hash ficam **no resumo da tarefa** e numa nota no próprio `tasks.md` (seção "Linha de base" abaixo); o `STATE.md` é da Aracne e do Maestro, que o atualizam a partir do resumo.
- Satisfies: infra — a T-010 compara o total final com esta linha de base; as branches e worktrees evitam dois escritores na mesma pasta.
- Depends on: —
- Reuses: comandos do G1 em `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` §2.4; limpar `ASPNETCORE_HTTP_PORTS` antes de testar (`Alinhamento-Respostas-Equipes.md` §3.3).
- Done when: `git branch --show-current` no tronco mostra `feat/ma/empresa-evento-cdc`; o topo da `main` e da NEW-10 (bootstrap do admin) está no tronco; as branches `feat/ma/empresa-evento-cdc-a` e `-b` existem, cada uma numa worktree própria; a suíte está verde no commit base; o total (unitários + aceitação) está anotado com o hash do commit no resumo da tarefa e na seção "Linha de base" deste arquivo.
- Tests: —
- Repo: identity-service
- Gate: `dotnet build --warnaserror` e `dotnet test` verdes no commit base; Docker ativo.
- Status: done

### T-002 — Contratos, payload e interruptor (tronco)
- What: criar, no tronco, os **contratos** que as duas trilhas usam: o registro do payload `TenantStatePayload`, a assinatura da IF-07.7 `EnqueueTenantState` (no M-14) e da IF-10.x `GetTenantStateAsync` (no M-04), e a leitura e validação do interruptor `EMPRESA_EVENT_ENABLED` (e de `EMPRESA_EVENT_INITIAL_LOAD`), sem implementação do conteúdo.
- Where: `src/IdentityService/Modules/M14Eventos/Interface/` (IF-07.7); `src/IdentityService/Modules/M04Tenants/Interface/` (IF-10.x e o payload); classe de configuração do interruptor; `src/IdentityService/Program.cs` ou o registro do módulo (única vez que o tronco mexe nisso); testes em `tests/IdentityService.Tests/M04EmpresaEstadoTests.cs` (criar o arquivo).
- Satisfies: AC-005.3.
- Depends on: T-001
- Reuses: `EnvironmentConfigResolver` (`M00Transversal/Config`) e o padrão de leitura e validação das variáveis do bootstrap do admin (`PLATFORM_ADMIN_BOOTSTRAP_*`, NEW-10); `StartupLog.Fatal` como no tratamento da chave JWT (A-03); `IEventOutbox` e `EnqueueTenantCreated` como modelo de assinatura.
- Done when: o projeto compila com as três assinaturas e com os dois interruptores; sem `EMPRESA_EVENT_ENABLED` (ausente ou vazia) o valor é `false`; `true/false/1/0` são aceitos; qualquer outro valor falha a subida com saída diferente de zero, citando o **nome** da variável e nunca o valor; `EMPRESA_EVENT_INITIAL_LOAD=true` sem `EMPRESA_EVENT_ENABLED=true` gera um aviso e nada roda; nenhum EV-06 é gravado ainda; a suíte existente continua verde.
- Tests: [e2e] `AC_005_3_InterruptorInvalido_FalhaASubidaSemOValor`
- Repo: identity-service
- Gate: Gate padrão, com `AwsConfigAndHealthTests` e `QaRobustezTests` verdes.
- Status: done
- Restrições (ADR-17 §2): `EMPRESA_EVENT_ENABLED` ausente ou vazia = `false`; aceita `true/false/1/0`; outro valor falha a subida com o nome e sem o valor. `EMPRESA_EVENT_INITIAL_LOAD` com a mesma validação, só vale com `EMPRESA_EVENT_ENABLED=true`. Contratos: IF-07.7 `Guid EnqueueTenantState(TenantStatePayload payload)`; IF-10.x `Task<TenantStatePayload?> GetTenantStateAsync(Guid tenantId)`. Estas duas assinaturas e o payload não mudam depois desta tarefa sem aviso às duas trilhas.

---

## Trilha A — publicação do evento (Faraday)

### T-003 — Migração `AddEmpresaAtualizadaTopic` e DDL para os DBAs
- What: criar a migração EF aditiva que troca `ck_outbox_message_topic` para 6 tópicos e entregar o script idempotente para os DBAs, com os testes de migração e de idempotência.
- Where: `src/IdentityService/Modules/M11Esquema/Persistence/` (`IdentityDbContext.cs`, para a lista do `CHECK`) e `Migrations/` (migração e snapshot **gerados pelo `dotnet ef migrations add`, nunca editados à mão**); `Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql` (novo); testes em `tests/IdentityService.Tests/M11EmpresaEstadoTopicoTests.cs` (criar o arquivo).
- Satisfies: AC-004.1, AC-004.2, AC-004.3, AC-004.4.
- Depends on: T-001
- Reuses: o padrão da `AddUserProvisioning` e do `Docs/DDL-AWS-AddUserProvisioning.sql` (`SET search_path TO usuarios`, `DROP CONSTRAINT IF EXISTS`, `ADD CONSTRAINT`, `INSERT` em `__EFMigrationsHistory` com `ON CONFLICT DO NOTHING`, numa transação); `TestcontainersFixture`; os testes `M11EsquemaTests`.
- Done when: a migração aplica em base com as anteriores e dados e o banco aceita `empresa_atualizada` e os 5 tópicos atuais; `InitialCreate`, `AddServiceAccount` e `AddUserProvisioning` não têm diferença no `git diff`; uma inserção de cada um dos 5 tópicos antigos continua funcionando depois da migração (a versão anterior do serviço segue funcionando, a mudança é só aditiva); o script existe, roda numa transação, não cria tabela, coluna nem privilégio e rodá-lo duas vezes termina sem erro e sem diferença; o `Down` volta aos 5 e a documentação do arquivo avisa que ele falha se já houver linha `empresa_atualizada`.
- Tests: [e2e] `AC_004_1_Migracao_AceitaOTopicoNovoEOsCincoAntigos`; [e2e] `AC_004_2_Migracao_AplicaEmBaseExistenteSemAlterarAsAnteriores`; [e2e] `AC_004_3_TopicosAntigos_ContinuamAceitosAposAMigracao`; [e2e] `AC_004_4_ScriptDba_EhIdempotente`
- Repo: identity-service
- Gate: Gate padrão, com `M11EsquemaTests` e `M11MigracaoSomenteLeituraTests` verdes e sem mudança nesses arquivos; revisão do diff (G3).
- Status: done
- Restrições (ADR-17 §2, "Banco"): `ck_outbox_message_topic` com 6 valores: `empresa_cadastrada`, `tenant_bloqueado`, `usuario_bloqueado`, `sessao_comprometida`, `usuario_cadastrado`, `empresa_atualizada`. Nenhuma tabela, coluna ou privilégio novo. Script sem nome de organização privada nem detalhe de infraestrutura privada. O DDL dos DBAs vem **antes** da imagem nova (migração pendente com `AUTO_MIGRATE=false` impede a subida).

### T-004 — Payload completo e gravação do EV-06 na outbox (IF-07.7 e IF-10.x)
- What: implementar a leitura do estado completo do tenant direto do banco (`GetTenantStateAsync`) e a gravação do EV-06 na outbox (`EnqueueTenantState`), com o payload do ADR-17 e os cabeçalhos do EV-01.
- Where: `src/IdentityService/Modules/M04Tenants/` (implementação da IF-10.x e registro); `src/IdentityService/Modules/M14Eventos/EventOutbox.cs` (implementação da IF-07.7); testes em `tests/IdentityService.Tests/M04EmpresaEstadoTests.cs`.
- Satisfies: AC-001.1, AC-001.2, AC-001.3, AC-001.4, AC-001.5, AC-001.6, AC-001.7.
- Depends on: T-002, T-003
- Reuses: `EnqueueTenantCreated` como modelo de payload (camelCase e snake_case), cabeçalhos e `context_jws`; `CreateAndAddMessage` do `EventOutbox`; a liberação local `app.auth_flow` já usada no fluxo de autenticação para ler `tenant_scope`.
- Done when: o evento gravado tem tópico `empresa_atualizada`, chave igual ao `tenant_id` e os mesmos cabeçalhos do EV-01, com `context_jws` válido e verificável pelo JWKS; o payload traz `event_id`, `tenant_id`, `group_id`, `cnpj`, `legal_name` (completo, sem corte), `branch_type`, `geo_lat`, `geo_lng`, `status` (`ACTIVE` ou `SUSPENDED`), `scopes` (lista completa, com `TENANT_ADMIN` e os inativos, itens `{scope, is_active, isActive}`), `updated_at`, `occurred_at` e `schema_version = 1`, nas duas grafias; `updated_at` é o valor gravado no banco (lido depois de um `SaveChanges`, nunca da entidade em memória) e `occurred_at` é o instante da gravação; nenhum dado de usuário, senha ou token.
- Tests: [e2e] `AC_001_1_Payload_TrazTodosOsCamposNasDuasGrafias`; [e2e] `AC_001_2_Scopes_ListaCompletaComTenantAdminEInativos`; [e2e] `AC_001_3_Evento_TopicoEChave`; [e2e] `AC_001_4_Evento_MesmosCabecalhosDoEv01ComContextJwsValido`; [e2e] `AC_001_5_UpdatedAtEhOValorDoBancoEOccurredAtOInstanteDaGravacao`; [e2e] `AC_001_6_Payload_SemDadosDeUsuarioSenhaOuToken`; [e2e] `AC_001_7_LegalName_Completo`
- Repo: identity-service
- Gate: Gate padrão, com `M14EventosTests` e `M04TenantsTests` verdes e sem mudança nesses arquivos.
- Status: done
- Restrições (ADR-17 §2): camelCase `tenantId`, `groupId`, `cnpj`, `legalName`, `branchType`, `geoLat`, `geoLng`, `status`, `scopes`, `updatedAt`, `occurredAt`, `schemaVersion`; snake_case `event_id`, `tenant_id`, `group_id`, `legal_name`, `branch_type`, `geo_lat`, `geo_lng`, `updated_at`, `occurred_at`, `schema_version`; `cnpj`, `status` e `scopes` iguais nas duas. Datas ISO 8601 com fuso (formato `O`, como o EV-01). Cabeçalhos: `tenant_id`, `group_id`, `initiator_user_id`, `actor_user_id`, `acting_scope`, `correlation_id`, `context_jws`, mais o `traceparent` quando houver trace (D-30); **nenhum cabeçalho novo**. Sequência obrigatória nos pontos de publicação: gravar a mudança, `SaveChanges`, `GetTenantStateAsync` **lendo do banco**, `EnqueueTenantState`, `SaveChanges`, `Commit`. O EV-06 nunca é montado a partir da entidade em memória.

### T-005 — EP-06 publica o EV-06 (e prova do interruptor)
- What: fazer o cadastro de tenant (EP-06) gravar o EV-06 com `status = ACTIVE` e os escopos, na mesma transação, **só com o interruptor ligado**, sem mudar o EV-01 nem a resposta HTTP.
- Where: `src/IdentityService/Modules/M04Tenants/CreateTenantEndpoint.cs`; testes em `tests/IdentityService.Tests/M04EmpresaEstadoTests.cs`.
- Satisfies: AC-002.1, AC-002.4, AC-002.5; AC-003.1, AC-003.4; AC-005.1.
- Depends on: T-004
- Reuses: o ponto onde o `CreateTenantEndpoint` já grava tenant, escopos e o EV-01; `EnqueueTenantState` e `GetTenantStateAsync` da T-004; o interruptor da T-002.
- Done when: com o interruptor ligado, o 201 do cadastro deixa um EV-06 `ACTIVE` com os escopos do novo tenant na mesma transação, e o EV-01 continua com o mesmo payload, tópico, chave e cabeçalhos de hoje; a transação desfeita (falha forçada depois do EV-06) não deixa nenhum evento; a mensagem é gravada na mesma transação e não depois dela; a resposta HTTP tem o mesmo corpo e os mesmos cabeçalhos de hoje; com o interruptor ausente, vazio ou desligado nenhum EV-06 é gravado e o comportamento é idêntico ao atual, **mesmo com o banco ainda sem o tópico novo** (o teste restaura a lista antiga de tópicos no banco de teste).
- Tests: [e2e] `AC_002_1_CadastroDeTenant_GravaEv06ActiveComEscopos`; [e2e] `AC_002_4_TransacaoDesfeita_NaoDeixaEvento`; [e2e] `AC_002_5_Evento_NaMesmaTransacaoDaMudanca`; [e2e] `AC_003_1_Ep06_Ev01Inalterado`; [e2e] `AC_003_4_Ep06_RespostaHttpInalterada`; [e2e] `AC_005_1_InterruptorDesligado_NaoGravaEvento_NemComBancoSemOTopico`
- Repo: identity-service
- Gate: Gate padrão, com `M04TenantsTests` verde e sem mudança no arquivo.
- Status: done
- Restrições: `status = ACTIVE` na criação; `updated_at` = `created_at` do tenant como gravado no banco (ADR-17 §2, "Versão do estado"); nenhuma rota nova nem mudança no contrato do EP-06.

### T-006 — EP-08 publica o EV-06 na suspensão e na reativação, só quando o status muda
- What: fazer o EP-08 gravar o EV-06 na suspensão (junto ao EV-02) e na reativação (ramo `ACTIVE`, hoje sem evento), só quando o status muda de fato, na mesma transação, com o interruptor ligado.
- Where: `src/IdentityService/Modules/M12EstadoTenant/TenantStatusEndpoint.cs`; `src/IdentityService/Modules/M04Tenants/TenantStatusWriter.cs` apenas se for preciso devolver o status anterior; testes em `tests/IdentityService.Tests/M04EmpresaEstadoTests.cs`.
- Satisfies: AC-002.2, AC-002.3, AC-002.6, AC-002.7, AC-002.8 (`[manual]`); AC-003.2, AC-003.3, AC-003.4; AC-005.2.
- Depends on: T-005
- Reuses: o ramo `SUSPENDED` que já grava o EV-02 e o ramo `ACTIVE` que hoje só grava auditoria e limpa a denylist; `EnqueueTenantState` e `GetTenantStateAsync`; o que o `TenantStatusWriter` já devolve (`Previous`).
- Done when: a suspensão de um tenant `ACTIVE` grava um EV-06 `SUSPENDED` e continua gravando o EV-02 igual ao de hoje; a reativação de um tenant `SUSPENDED` grava um EV-06 `ACTIVE`, **sem** nenhum EV-02 nem EV-01; o `updated_at` do segundo evento (reativação) é maior que o do primeiro (suspensão); um pedido que repete o status atual **não** grava EV-06 (o EV-02 repetido da Q-17/D-26 continua igual); a limpeza da denylist continua depois do commit; o corpo e os cabeçalhos da resposta do EP-08 são iguais aos de hoje; com o interruptor ligado todas as mudanças previstas no REQ-002 gravam o evento; a revisão confere que toda rota futura que altere dados ou escopos do tenant avance `updated_at` e grave o EV-06 na mesma transação.
- Tests: [e2e] `AC_002_2_Suspensao_GravaEv06Suspended`; [e2e] `AC_002_3_Reativacao_GravaEv06Active`; [e2e] `AC_002_6_SuspensaoEReativacao_UpdatedAtCresce`; [e2e] `AC_002_7_StatusRepetido_NaoGravaEv06`; [e2e] `AC_003_2_Ep08Suspensao_Ev02Inalterado`; [e2e] `AC_003_3_Reativacao_NaoGravaEv01NemEv02`; [e2e] `AC_003_4_Ep08_RespostaHttpInalterada`; [e2e] `AC_005_2_InterruptorLigado_GravaEv06EmCadaMudancaPrevista`
- Repo: identity-service
- Gate: Gate padrão, com `M12EstadoTenantTests` verde e sem mudança no arquivo.
- Status: done
- Restrições (ADR-17 §2): suspensão publica quando o status anterior era `ACTIVE`; reativação quando era `SUSPENDED`; repetir o status **não** gera EV-06 (D-4 "não repetir", confirmada pela pessoa em 2026-12-07; o AC-002.7 do PRD v1.1 já reflete isso). `Previous != alvo` é a condição. EV-02 inalterado em tudo. AC-002.8 é `[manual]`, conferido por revisão de código.

---

## Trilha B — documentação, carga inicial e métricas (Maxwell)

### T-007 — Documentação do contrato para os consumidores e dos pedidos externos
- What: documentar o EV-06 para quem consome (upsert, versão, deduplicação, ordem, mapeamento, tópico compactado) e redigir os pedidos à infraestrutura e aos DBAs, sem nenhuma implementação.
- Where: `Docs/Alinhamento-Ecossistema-B2B.md` (contrato do EV-06 para os consumidores, ao lado do EV-01 e EV-02); `Docs/Alinhamento-Respostas-Equipes.md` (resposta e texto-base dos dois pedidos externos); `Docs/Observabilidade.md` (o EV-06 nas métricas da outbox); `README.md` (variáveis `EMPRESA_EVENT_ENABLED` e `EMPRESA_EVENT_INITIAL_LOAD`, desligadas por padrão, sem valor sensível).
- Satisfies: AC-004.5, AC-008.1, AC-008.2, AC-008.3, AC-008.4, AC-008.5 (todos `[manual]`).
- Depends on: T-001
- Reuses: o formato das seções do EV-05 (NEW-08) e do `traceparent` (NEW-09) nesses documentos; o texto do ADR-17 (§2 e "O que cabe a quem consome").
- Done when: a documentação diz que o consumidor aplica o evento por `tenant_id` (upsert); que a versão do estado é o `updated_at` e que o consumidor descarta evento com `updated_at` menor que o que já tem; que evento com `updated_at` **igual** pode ser ignorado (versão igual significa estado idêntico, e a carga inicial e a reentrega pelo menos uma vez caem aqui); que a repetição se descarta por `event_id`, que a entrega é pelo menos uma vez e que a ordem não é garantida; traz o mapeamento sugerido para o modelo do professor (`id` = `tenant_id`; razão social cortada em 150 só na cópia; `ACTIVE`/`SUSPENDED` → `ATIVA`/`SUSPENSA`; `BUYER`/`SUPPLIER`/`CARRIER` → `COMPRADOR`/`FORNECEDOR`/`TRANSPORTADORA`; sem `TENANT_ADMIN`; e-mail e `senha_hash` fixos, sem uso para login); diz que o tópico é compactado por `tenant_id` e que um consumidor novo lê desde o início; avisa que o `context_jws` expira em 300 s e que um evento atrasado ou lido do tópico compactado deve ser tratado como **estado**, não validado pelo `context_jws` em tempo real; traz o texto do pedido do tópico compactado à infraestrutura e do DDL aos DBAs, e a **ordem de deploy** (DDL, imagem com interruptor desligado, tópico compactado, ligar, carga inicial); nenhum valor real, nome de terceiro além dos já presentes em issues, IP, host interno ou segredo.
- Tests: —
- Repo: identity-service
- Gate: revisão do diff (G3); `git diff --quiet HEAD -- <os 23 caminhos do spec.sha256>` saindo 0 (não usar `sha256sum -c`, que falha no Windows por CRLF).
- Status: done
- Restrições (ADR-17 §2, §4): `cleanup.policy=compact`, chave `tenant_id`; sem tombstones; `schema_version = 1`; mudança que quebre compatibilidade = versão 2, nunca edição silenciosa; EV-01 continua para quem já o consome e os consumidores novos usam só o EV-06; a ordem de deploy é obrigatória (sem o tópico criado antes de ligar, o broker pode criá-lo sem compactação).

### T-008 — Carga inicial por variável na subida
- What: criar a tarefa única em segundo plano que publica um EV-06 por tenant existente, disparada por `EMPRESA_EVENT_INITIAL_LOAD=true`, idempotente e segura com duas instâncias, em lotes.
- Where: arquivos **novos** em `src/IdentityService/Modules/M14Eventos/` (serviço da carga e o `BackgroundService`) e o registro em `M14Eventos/ModuleRegistration.cs`; testes em `tests/IdentityService.Tests/EmpresaEstadoCargaTests.cs` (criar o arquivo).
- Satisfies: AC-006.1, AC-006.2, AC-006.3, AC-006.4, AC-006.5, AC-006.6, AC-006.7; AC-007.3, AC-007.4; AC-009.1.
- Depends on: T-004, T-006
- Reuses: `GetTenantStateAsync` (IF-10.x) e `EnqueueTenantState` (IF-07.7) da T-004; o EP-06 da T-005 e o EP-08 da T-006 (a carga e o teste de "muda depois da carga" precisam deles publicando); o padrão do `OutboxPublisherWorker` (laço, captura de exceção, parada limpa); o padrão de trava consultiva do `SchemaMigrator` e do bootstrap do admin (chave própria); `TimeProvider` dos testes.
- Done when: com a carga pedida e a publicação ligada, cada tenant existente recebe um EV-06 com o estado atual (status, escopos e `updated_at` do banco); rodar de novo não grava evento para o tenant que já tem EV-06 da mesma versão, **inclusive quando o último EV-06 do tenant veio do EP-08** (suspensão ou reativação seguida da carga: o `updated_at` em microssegundos do evento é o do banco e a comparação como data faz a carga pular o tenant, sem regravar); duas instâncias juntas terminam com um evento por tenant e por versão, sem duplicata; um tenant que muda depois da carga gera o EV-06 normal da mudança, com versão maior que a da carga; uma falha num tenant é desfeita no `SAVEPOINT`, registra aviso com o id do tenant e o SQLSTATE **sem CNPJ nem razão social**, e a carga segue com os demais (o tenant é tentado na próxima execução); sem `EMPRESA_EVENT_INITIAL_LOAD` a carga não roda; os cabeçalhos seguem o contrato do evento normal, com `initiator_user_id` igual ao `tenant_id` e `acting_scope = NONE`; ao fim a carga registra uma linha de log com publicados, ignorados e com erro, sem usar tenant, CNPJ ou razão social como etiqueta; o cadastro, a mudança de status e a carga concluem com sucesso com a role de aplicação sem nenhuma permissão fora do schema do Identity.
- Tests: [e2e] `AC_006_1_Carga_GravaUmEv06PorTenantExistente`; [e2e] `AC_006_2_CargaRepetida_NaoGravaParaOTenantComAMesmaVersao`; [e2e] `AC_006_2b_UltimoEv06VeioDoEp08_CargaNaoRegrava`; [e2e] `AC_006_3_DuasInstanciasJuntas_UmEventoPorTenantEVersao`; [e2e] `AC_006_4_TenantMudaDepoisDaCarga_GravaEventoComVersaoMaior`; [e2e] `AC_006_5_FalhaNumTenant_SeguePeloDemaisESemDadosDaEmpresaNoLog`; [e2e] `AC_006_6_SemVariavel_CargaNaoRoda`; [e2e] `AC_006_7_CargaSemToken_CabecalhosDoContrato`; [e2e] `AC_007_3_CargaTerminada_LogComQuantidades`; [e2e] `AC_007_4_CargaSemTenantCnpjNemRazaoSocialComoEtiqueta`; [e2e] `AC_009_1_CadastroStatusECarga_ComRoleSemPermissaoForaDoSchema`
- Repo: identity-service
- Gate: Gate padrão, com `M14EventosTests`, `M13IsolamentoTests` e `QaOutboxTests` verdes e sem mudança nesses arquivos.
- Status: done
- Restrições (ADR-17 §2, "Carga inicial" e "Cabeçalhos da carga"): `EMPRESA_EVENT_INITIAL_LOAD=true` só vale com `EMPRESA_EVENT_ENABLED=true`; sem ele, um aviso e nada roda. Tarefa única em segundo plano, 5 s depois da subida, que **não bloqueia a prontidão**. Lotes de até 100, ordenados por `id`; cada lote tem transação própria que chama `pg_advisory_xact_lock(<chave própria>)` (bloqueante, a mesma chave em todos os lotes e instâncias) e liga `set_config('app.auth_flow','true',true)` (local à transação). Por tenant, num `SAVEPOINT`: pular se já houver mensagem `empresa_atualizada` com `partition_key = tenant_id`, `(payload->>'updated_at')::timestamptz = t.updated_at` (comparação **como data**, não como texto) e `status <> 'FAILED'`; senão gravar o EV-06. Sem tabela nova. Sem token: `initiator_user_id` = `tenant_id`; `actor_user_id` ausente; `acting_scope = NONE`; `view_mode = NONE`; `allowed_tenants = []`; `correlation_id` novo por execução. Log só com quantidades; nenhum CNPJ nem razão social em log ou métrica. Depois a variável é removida; rodar de novo é inofensivo.

### T-009 — Métricas da outbox para o EV-06
- What: provar que as métricas da outbox já existentes contam o EV-06 pela etiqueta de tópico, sem instrumento novo.
- Where: testes em `tests/IdentityService.Tests/EmpresaEstadoMetricasTests.cs` (criar o arquivo); código de produção só se um teste apontar lacuna (a etiqueta `topic` já existe em `identity.outbox.published` e `identity.outbox.failures`).
- Satisfies: AC-007.1, AC-007.2.
- Depends on: T-005
- Reuses: `MeterListener` como nos testes de `TelemetryTests` e `QaOutboxTests`; o publicador da outbox com produtor simulado nos testes existentes.
- Done when: depois de um EV-06 ser confirmado pelo broker (produtor de teste), `identity.outbox.published` conta 1 com `topic = empresa_atualizada`; quando a publicação do EV-06 falha, `identity.outbox.failures` conta 1 com `topic = empresa_atualizada`; nenhuma etiqueta usa tenant, CNPJ ou razão social; nenhum instrumento novo foi criado.
- Tests: [e2e] `AC_007_1_Ev06Confirmado_ContaPublicadoComTopicoEmpresaAtualizada`; [e2e] `AC_007_2_Ev06Falha_ContaFalhaComTopicoEmpresaAtualizada`
- Repo: identity-service
- Gate: Gate padrão, com `TelemetryTests`, `Observabilidade09Tests` e `QaOutboxTests` verdes e sem mudança nesses arquivos.
- Status: done
- Restrições (ADR-17 §2, "Métricas e log"): reaproveitar `identity.outbox.published` e `identity.outbox.failures` pela etiqueta `topic`; **nenhum instrumento novo**; nenhuma etiqueta com tenant, CNPJ ou razão social.

---

## Fecho e operação

### T-010 — Fecho: suíte inteira, contagem canônica, quadro §9 e revisão final
- What: no tronco, juntar as duas trilhas, rodar a suíte inteira, atualizar a contagem canônica e o quadro §9, registrar a UT e conferir por revisão os critérios `[manual]` finais. Inclui trocar, nos comentários do código, "IF-07.6 do ADR-17" por "IF-07.7", porque a IF-07.6 é o EV-05 (renumeração de 2026-12-08), sem tocar no comentário da IF-07.6 do EV-05 em `IEventOutbox.cs`.
- Where: `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` (contagem canônica); `Docs/Especificacao-Melhorias-Pos-MVP.md` (§9: linha NEW-12 com branch, PR e testes novos; §6F com as tarefas marcadas); `Etapa2/spec-v2/90-registo.md` §12 (estado da UT).
- Satisfies: gates G1 e G2; AC-009.2 (`[manual]`); verificação final de AC-001.1 a AC-009.2.
- Depends on: T-006, T-007, T-008, T-009
- Reuses: o formato das linhas de UT concluídas no §9 e no §12.
- Done when: as branches das duas trilhas foram mescladas no tronco sem conflito nem teste enfraquecido; `dotnet build --warnaserror` limpo e `dotnet test` 100% verde; a contagem canônica é a linha de base da T-001 mais os testes novos realmente contados; o §9 mostra a NEW-12 concluída; a revisão confere que o código não tem nenhuma escrita em estrutura de outro serviço nem consumidor desse evento; os 23 arquivos de `spec.sha256` seguem sem mudança, conferido por `git diff --quiet HEAD -- <os 23 caminhos>` (sai 0).
- Tests: suíte inteira (G1)
- Repo: identity-service
- Gate: `dotnet build --warnaserror`, `dotnet test`, e `git diff --quiet HEAD -- <os 23 caminhos do spec.sha256>` saindo 0.
- Status: done

### T-011 — Operação: pedidos à infra e aos DBAs, publicar, ligar, carga inicial e aviso na BDSD#27 (SÓ COM CONFIRMAÇÃO EXPLÍCITA DA PESSOA)
- What: executar, na ordem do ADR-17, os passos externos de colocar o EV-06 no ar na AWS "integracao": pedir o tópico compactado à infraestrutura e o DDL aos DBAs por issue nos repositórios deles, publicar a imagem, ligar a publicação, rodar a carga inicial e avisar na BDSD#27. **Tarefa de operação, não de código. O agente NÃO a executa sozinho: ela só roda depois de a pessoa confirmar explicitamente, passo a passo.**
- Where: issues nos repositórios da infraestrutura e dos DBAs; ambiente da AWS "integracao" (variáveis injetadas pela equipe de infraestrutura); issue BDSD#27 para o aviso; conferência feita pela pessoa.
- Satisfies: AC-004.5 e AC-008.5 (execução real); AC-006.1 e AC-007.1 (conferência no ambiente real); infra — entrega da feature.
- Depends on: T-010
- Reuses: os textos dos pedidos escritos na T-007; as métricas da outbox e o log da carga (T-008 e T-009) para a conferência.
- Done when: cada passo só depois de um sim da pessoa. (1) a pessoa aprova o texto e o agente abre a issue aos DBAs com o `Docs/DDL-AWS-AddEmpresaAtualizadaTopic.sql`, e a pessoa confirma que o DDL foi aplicado (obrigatório **antes** da imagem nova); (2) a pessoa aprova a publicação da imagem com o interruptor desligado; (3) a pessoa aprova e o agente abre a issue à infraestrutura pedindo o tópico `empresa_atualizada` **compactado por `tenant_id`**, e a pessoa confirma que ele existe no broker (antes de ligar); (4) a pessoa pede à infraestrutura `EMPRESA_EVENT_ENABLED=true` no bloco `usuarios-service` do ambiente "integracao" (via `precisa_de_voce`), **na fonte permanente da infraestrutura**: o `.env.usuarios` é reescrito pelo `aws-sync-env.sh` da infra (Q-185), e uma variável posta só no arquivo gerado some no próximo sync; (5) com a publicação ligada, a pessoa pede `EMPRESA_EVENT_INITIAL_LOAD=true`, que é temporária e pode entrar pela infraestrutura **ou** por uma ação nova do workflow `identity-bootstrap-env` (hoje ele só aceita as variáveis do bootstrap do admin, então uma ação nova é código revisado à parte, fora desta tarefa), confirma pelo log o total de publicados, ignorados e com erro, e a variável da carga é removida; (6) a pessoa aprova o texto do aviso e o comentário é publicado na BDSD#27 com o contrato (EV-06, tópico, upsert, versão, deduplicação) e a ordem de deploy cumprida.
- Tests: —
- Repo: identity-service
- Gate: confirmação explícita da pessoa registrada no `STATE.md` a cada passo; nenhum valor sensível escrito em lugar nenhum; nenhuma execução por agente sem esse sim.
- Status: doing — feito na VPS (C-083 a C-085, 2026-12-10): tópico compactado (3 partições), publicação ligada, carga inicial de 9 empresas sem erro, variável temporária removida e aviso publicado na BDSD#27 e na Identity#40. **Pendente na AWS "integracao":** tópico compactado e `EMPRESA_EVENT_ENABLED` na fonte permanente dependem da infraestrutura (portal-b2b-kit-infra#15); depois a carga inicial (C-094). Um EV-06 novo, por suspensão e reativação de uma empresa de teste, ainda não foi conferido.
- Restrições: **nenhum SQL direto em produção.** O DDL é aplicado pelos DBAs pelo pipeline deles. Nada de escrita em schema de outro serviço. O agente não lê `.env`, segredos nem credenciais da AWS. Só no ambiente "integracao". Se o tópico não existir no broker antes de ligar, a mensagem pode ficar `FAILED` sem reenvio (a outbox não reprocessa `FAILED`), por isso o passo (3) vem antes do (4).

---

## Provas

- Build: `dotnet build --warnaserror`
- AC-001.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_1_"`
- AC-001.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_2_"`
- AC-001.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_3_"`
- AC-001.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_4_"`
- AC-001.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_5_"`
- AC-001.6 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_6_"`
- AC-001.7 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_7_"`
- AC-002.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_1_"`
- AC-002.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_2_"`
- AC-002.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_3_"`
- AC-002.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_4_"`
- AC-002.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_5_"`
- AC-002.6 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_6_"`
- AC-002.7 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_7_"`
- AC-003.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_1_"`
- AC-003.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_2_"`
- AC-003.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_3_"`
- AC-003.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_4_"`
- AC-004.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_1_"`
- AC-004.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_2_"`
- AC-004.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_3_"`
- AC-004.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_4_"`
- AC-005.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_1_"`
- AC-005.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_2_"`
- AC-005.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_3_"`
- AC-006.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_1_"`
- AC-006.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_2"`
- AC-006.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_3_"`
- AC-006.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_4_"`
- AC-006.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_5_"`
- AC-006.6 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_6_"`
- AC-006.7 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_7_"`
- AC-007.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_1_"`
- AC-007.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_2_"`
- AC-007.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_3_"`
- AC-007.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_4_"`
- AC-009.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_009_1_"`

## Cobertura AC → tarefa (conferência)

Os ACs `[manual]` não têm linha em `## Provas`; são verificados por checklist de revisão: AC-002.8 (T-006), AC-004.5 e AC-008.1 a AC-008.5 (T-007, execução real na T-011) e AC-009.2 (T-010).

| AC | Implementa | Prova | Trilha | Tag |
|---|---|---|---|---|
| AC-001.1 a .7 | T-004 | T-004 | A | [e2e] |
| AC-002.1, .4, .5 | T-005 | T-005 | A | [e2e] |
| AC-002.2, .3, .6, .7 | T-006 | T-006 | A | [e2e] |
| AC-002.8 | T-006 (revisão) | T-006 | A | [manual] |
| AC-003.1 | T-005 | T-005 | A | [e2e] |
| AC-003.2, .3 | T-006 | T-006 | A | [e2e] |
| AC-003.4 | T-005 e T-006 | T-005, T-006 | A | [e2e] |
| AC-004.1 a .4 | T-003 | T-003 | A | [e2e] |
| AC-004.5 | T-007 | T-007 | B | [manual] |
| AC-005.1 | T-005 | T-005 | A | [e2e] |
| AC-005.2 | T-006 | T-006 | A | [e2e] |
| AC-005.3 | T-002 | T-002 | tronco | [e2e] |
| AC-006.1 a .7 | T-008 | T-008 | B | [e2e] |
| AC-007.1, .2 | T-009 | T-009 | B | [e2e] |
| AC-007.3, .4 | T-008 | T-008 | B | [e2e] |
| AC-008.1 a .5 | T-007 | T-007 | B | [manual] |
| AC-009.1 | T-008 | T-008 | B | [e2e] |
| AC-009.2 | T-010 (revisão) | T-010 | fecho | [manual] |

Infra sem AC próprio: T-001 (branches, worktrees, linha de base), T-010 (fecho) e T-011 (operação).

---

## Rastreabilidade

- **Consome:** PRD `004-empresa-evento-cdc` (REQ-001 a REQ-009, AC-001.1 a AC-009.2, com a nota v1.1 do AC-002.7); ADR-17 (decisão D-37, que revoga a D-36 e o ADR-16); adenda §6F; BDSD#27; Identity#40; `40-contratos` §3 e §6 (congelado; mudança em adenda); NEW-07, NEW-08, NEW-09 e NEW-10 (padrões reaproveitados).
- **Emite:** T-001 a T-011, o mapa AC → tarefa → trilha e a lista de provas. Os IDs REQ e AC do PRD são usados **verbatim**; nenhum foi renumerado nem dividido.

## Constitution check

Sem `constitution.md`. Princípios aplicados e verificados nos gates: o Identity não escreve fora do próprio schema nem cria consumidor (T-008, T-010: AC-009.1 e AC-009.2); EV-01 e EV-02 inalterados (T-005, T-006); só uma migração aditiva de restrição, sem tabela, coluna ou privilégio novo (T-003); nenhuma rota nova nem mudança no contrato do EP-06 e do EP-08; nenhum dos 23 arquivos do `spec.sha256` alterado (T-007, T-010); nenhum segredo, CNPJ real, razão social real ou dado pessoal em arquivo, log, métrica ou atributo de span (T-004, T-007, T-008, T-009); nenhum SQL direto em produção (T-011 só com a confirmação da pessoa, DDL pelos DBAs). Sem violação conhecida.

## Pendências fora das tarefas

- **Decisões D-1 a D-7 do PRD: confirmadas pela pessoa em 2026-12-07** (inclusive a D-4, "não repetir o evento quando o status não muda", e a D-3, publicação desligada por padrão).
- **Ordem de deploy obrigatória:** DDL dos DBAs, depois a imagem com a publicação desligada, depois o tópico compactado, depois ligar, depois a carga inicial.
- **Tópico no broker antes de ligar:** sem ele, o broker pode criá-lo sem compactação e a mensagem pode ficar `FAILED` sem reenvio.
- **`context_jws` com 300 s de validade:** evento atrasado ou lido do tópico compactado é tratado como estado (T-007).
- **Consumidor dono:** quem consome o EV-06 para o modelo do professor está perguntado na BDSD#27; se ninguém consumir, `public.empresa` continua vazia.
- **Branches e worktrees:** dois escritores em worktrees separadas; os merges entre trilhas e o tronco são pontos de integração (acima).

## Próximo passo

1. Uma pessoa lê este texto e dá o sim; só então a linha `**Aprovado**` é preenchida (o agente não a escreve por inferência).
2. Rodar `/analyze --execute` na pasta da feature (PRD, ADR e `tasks.md` juntos, numa cópia fora do repositório).
3. Executar T-001 e T-002 no tronco; depois as trilhas A e B em paralelo, nas worktrees; depois T-010 no tronco. Um commit por tarefa, sem coassinatura de agente e com a identidade pessoal. A T-011 só com confirmação explícita da pessoa.
4. `proofs.py` ao final e `/eval`.
