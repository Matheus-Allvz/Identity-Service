# Tarefas — NEW-11 Sincronização das empresas do Identity para `public.empresa` e `public.empresa_perfil` (feature `003-empresa-public-sync`)

**Aprovado**: pendente

> **REVOGADA (2026-12-08, D-37):** a feature 003 foi parada sem publicação; o ADR-16 foi substituído pelo ADR-17 (feature 004, NEW-12). As tarefas T-001 a T-005 ficam como feitas na branch `feat/ma/empresa-public-sync` (só local, mantida como histórico); as T-006 a T-012 foram **canceladas**. O texto abaixo não foi apagado.

> **ENCERRADA (2026-12-10, D-39):** a zzMaverick/BDSD#27 foi fechada pelos DBAs. A equipe de Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`, de modo que a sincronização desta feature não tem mais como funcionar. Fornecimentos se atualiza pelo evento EV-06 `empresa_atualizada` da NEW-12 (feature 004), que **tomou o lugar** da NEW-11. A feature fica encerrada sem publicação: nada de merge, PR ou deploy da branch `feat/ma/empresa-public-sync`, que **não é apagada**, assim como o código (histórico).

> **Origem:** PRD (`.aracne/spec/003-empresa-public-sync/prd.md`, REQ-001 a REQ-008, AC-001.1 a AC-008.2), ADR-16 (`adr-016.md`, mesma pasta) e a adenda §6E de `Docs/Especificacao-Melhorias-Pos-MVP.md`. Decisões: D-36 em `Etapa2/spec-v2/90-registo.md`; issue #40 do Identity; BDSD #25 e #15.
> **Onde ficam os arquivos:** este `tasks.md` fica em `specs/003-empresa-public-sync/` porque o quadro da Aracne só lê `specs/*/tasks.md`; o PRD e o ADR ficam em `.aracne/spec/003-empresa-public-sync/`. Para rodar o `analyze`, copiar os três arquivos para uma pasta temporária fora do repositório.
> **Branch:** `feat/ma/empresa-public-sync`, criada **a partir da `main`** (padrão `<tipo>/ma/<texto>`, D-27). **Não** parte da `feat/ma/bootstrap-admin` nem a mistura: as duas UTs são independentes. Se a outra for mesclada antes, reconciliar só a contagem canônica de testes e o quadro §9 (T-011). **Commits e PR sem coassinatura de agente** (sem `Co-Authored-By`, sem "Generated with"); commit local com a identidade pessoal via `git -c user.name=... -c user.email=...`; push só com pedido explícito.
> **Dono sugerido:** back-end (.NET), Faraday, em sequência, uma tarefa por vez, um commit por tarefa. A T-009 é documentação; a T-010 e a T-012 são **pedidos e operação**, não código.
> **Regras que valem para todas:** nenhuma migração e nenhum DDL no Identity (as três tabelas do `public` são da equipe de banco); **nenhum `DELETE`** no `public`; nenhum SQL direto em produção; nenhum segredo, hash real, CNPJ real, razão social real ou dado pessoal no repositório, nos testes (usar valores gerados) nem nos documentos; nenhum dos 23 arquivos de `Etapa2/spec-v2/spec.sha256` alterado; nenhum evento novo ou alterado; nenhum endpoint novo e nenhuma mudança no EP-06 nem no EP-08.
> **Tags de teste:** `[e2e]` = teste automatizado de ponta a ponta em `tests/IdentityService.Tests` (banco e Redis reais por contêiner); `[unit]` = sem infraestrutura; `[manual]` = checklist de revisão. Nomes de teste começam pelo ID do AC (`AC_001_1_...`); o `_` depois do número evita que `AC_001_1_` pegue `AC_001_10_`.
> **Teste do destino:** o `public` dos testes não traz `empresa`, `empresa_perfil` nem `perfil`. A T-004 cria, **só no banco de teste**, as três tabelas com a estrutura do destino (BDSD `01_estrutura.sql`) e as permissões; isso não é migração do produto.
> **Gate padrão:** `dotnet build --warnaserror` limpo e `dotnet test` verde para os testes da tarefa **e** para os existentes (nenhum teste enfraquecido, apagado ou pulado).

## Repositórios

- identity-service: `.`

## Ordem e dependências

```
T-001 → T-002 → T-003 → T-004 → T-005 → T-006 → T-007 → T-008      (código e testes)
T-008 → T-009 → T-010 → T-011                                      (documentação, aviso, fecho)
T-011 → T-012                                                      (operação: só com confirmação explícita da pessoa)
```

Dependências reais: T-002←T-001; T-003←T-002; T-004←T-003; T-005←T-003,T-004; T-006←T-005; T-007←T-006; T-008←T-007; T-009←T-008; T-010←T-009; T-011←T-010; T-012←T-011.

---

### T-001 — Linha de base e branch a partir da `main`
- What: criar a branch `feat/ma/empresa-public-sync` a partir da `main` atualizada e rodar a suíte inteira antes de qualquer mudança, anotando o total real de testes.
- Where: repositório; registro do total em `.aracne/spec/STATE.md` (criar a seção se não existir).
- Satisfies: infra — a T-011 compara o total final com esta linha de base; a branch própria evita misturar com a `feat/ma/bootstrap-admin`.
- Depends on: —
- Reuses: comandos do G1 em `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` §2.4; limpar `ASPNETCORE_HTTP_PORTS` antes de testar (`Alinhamento-Respostas-Equipes.md` §3.3).
- Done when: `git branch --show-current` mostra `feat/ma/empresa-public-sync`; o ancestral comum com a `main` é o topo da `main` e a branch não contém nenhum commit de `feat/ma/bootstrap-admin`; a suíte está verde no commit base; o total (unitários + aceitação) está anotado com o hash do commit.
- Tests: —
- Repo: identity-service
- Gate: `dotnet build --warnaserror` e `dotnet test` verdes no commit base; Docker ativo.
- Status: done (só na branch local `feat/ma/empresa-public-sync`; sem publicação, sem merge e sem deploy; encerrada pela D-39)

### T-002 — Variáveis, validação e registro condicional do trabalhador
- What: ler `EMPRESA_SYNC_ENABLED` e `EMPRESA_SYNC_INTERVAL_SECONDS`, validar na subida e registrar o trabalhador **só quando ligado**.
- Where: `src/IdentityService/Modules/M04Tenants/` (classe de configuração da sincronização e `ModuleRegistration.cs`); testes em `tests/IdentityService.Tests/M04EmpresaSyncTests.cs` (criar o arquivo).
- Satisfies: AC-001.7, AC-006.1, AC-006.3.
- Depends on: T-001
- Reuses: o padrão de leitura e falha rápida de `TemporaryPasswordTtl` e das variáveis de `EnvironmentConfigResolver`; `StartupLog.Fatal` como no tratamento da chave JWT (A-03).
- Done when: sem a variável, vazia ou `false`/`0`, o trabalhador não é registrado e nenhuma tabela do `public` é consultada (comportamento idêntico ao atual); `true`/`1` registra; valor diferente de `true/false/1/0` falha a subida com saída diferente de zero, citando o **nome** da variável e nunca o valor; sem `EMPRESA_SYNC_INTERVAL_SECONDS` o intervalo é 30 s; valores inteiros de 5 a 3600 são aceitos; fora disso (inclusive não inteiro) a subida falha, citando só o nome.
- Tests: [unit] `AC_001_7_Intervalo_PadraoE30SegundosEConfiguravelDentroDosLimites`; [e2e] `AC_006_1_SemInterruptor_NaoRegistraNemAcessaOPublic`; [e2e] `AC_006_3_InterruptorInvalido_FalhaASubidaSemOValor`
- Repo: identity-service
- Gate: Gate padrão, com `AwsConfigAndHealthTests` e `QaRobustezTests` verdes.
- Status: done (só na branch local `feat/ma/empresa-public-sync`; sem publicação, sem merge e sem deploy; encerrada pela D-39)
- Restrições (ADR-16 §2): `EMPRESA_SYNC_ENABLED` ausente ou vazia = `false`; aceita `true/false/1/0`; `EMPRESA_SYNC_INTERVAL_SECONDS` padrão `30`, inteiro de `5` a `3600`; falha da subida só com o nome da variável.

### T-003 — Mapeamento do tenant para a empresa e os perfis
- What: criar o mapeamento em um único ponto testável: status, perfis (sem `TENANT_ADMIN`), e-mail e `senha_hash` fixos de empresa nova, id e CNPJ, e o corte da razão social em 150 caracteres.
- Where: `src/IdentityService/Modules/M04Tenants/` (classe de mapeamento da sincronização); testes em `tests/IdentityService.Tests/M04EmpresaSyncTests.cs`.
- Satisfies: AC-002.1, AC-002.2, AC-002.3, AC-002.4, AC-002.5, AC-002.6.
- Depends on: T-002
- Reuses: os enums `EntityStatus` e `TenantScopeType` (ou equivalentes) do `IdentityService.Modules.M11Esquema.Persistence.Enums`.
- Done when: `ACTIVE` mapeia para `ATIVA` e `SUSPENDED` para `SUSPENSA`; `BUYER`, `SUPPLIER` e `CARRIER` mapeiam para `COMPRADOR`, `FORNECEDOR` e `TRANSPORTADORA`; `TENANT_ADMIN` não gera perfil; o e-mail de empresa nova é `<id do tenant>@identity.invalid` e o `senha_hash` é `!IDENTITY_MANAGED!`; uma razão social de mais de 150 caracteres (inclusive com caracteres de dois bytes) é cortada em 150 **caracteres**, sem espaço final, e a do tenant fica intacta; o id e o CNPJ da empresa são os do tenant. O que o SQL do ciclo repetir (status, perfis, corte) é conferido no destino pelos testes da T-005.
- Tests: [unit] `AC_002_1_Mapeamento_IdECnpjSaoOsDoTenant`; [unit] `AC_002_2_RazaoSocialAcimaDe150_CortaNaCopiaSemAlterarOTenant`; [unit] `AC_002_3_Status_AtivaESuspensa`; [unit] `AC_002_4_EmpresaNova_EmailESenhaHashFixos`; [unit] `AC_002_5_Escopos_ParaPerfis`; [unit] `AC_002_6_TenantAdmin_NaoGeraPerfil`
- Repo: identity-service
- Gate: Gate padrão.
- Status: done (só na branch local `feat/ma/empresa-public-sync`; sem publicação, sem merge e sem deploy; encerrada pela D-39)
- Restrições: corte em **caracteres de texto**, não em bytes, e com `rtrim` depois do corte (ADR-16 §2, "Diferença sem tabela de controle"); e-mail `<tenant_id>@identity.invalid` (53 caracteres); `senha_hash = '!IDENTITY_MANAGED!'`. Nenhum desses valores entra em log.

### T-004 — Destino de teste: tabelas e permissões só no banco de teste
- What: criar o auxiliar de teste que monta, no banco do contêiner, `public.empresa`, `public.empresa_perfil` e `public.perfil` com a estrutura do destino, carrega os três perfis e concede ou revoga as permissões da `identity_app`.
- Where: `tests/IdentityService.Tests/Fixtures/` (auxiliar novo, por exemplo `EmpresaPublicDestino`); sem nenhum código de produção.
- Satisfies: infra — base dos testes das T-005 a T-008 (PRD §2 e ADR-16 §1: estrutura do destino).
- Depends on: T-003
- Reuses: `TestcontainersFixture` (aplica as migrações e limpa entre testes); o padrão de criação de papéis e permissões já usado nos testes de `M11EsquemaTests` e `M13IsolamentoTests`.
- Done when: o auxiliar cria `empresa` (`id` PK, `razao_social varchar(150)`, `cnpj varchar(14) UNIQUE`, `email varchar(150) UNIQUE NOT NULL`, `senha_hash NOT NULL`, `status` padrão `ATIVA`), `empresa_perfil` (`UNIQUE (empresa_id, perfil_id)`, `ativo`) e `perfil` (`nome UNIQUE`, ids gerados na carga, nunca fixos nos testes); tem operações para conceder e revogar `USAGE`, `SELECT, INSERT, UPDATE` e `SELECT` em `perfil` à `identity_app`, para apagar as três tabelas (cenário "destino ausente") e para pré-carregar uma empresa (carga provisória dos DBAs); é limpo entre testes; o teste confere que a estrutura criada aceita as gravações previstas e recusa um CNPJ repetido.
- Tests: [e2e] `T004_Destino_CriaEstruturaConcedeERevogaPermissoes`
- Repo: identity-service
- Gate: Gate padrão; nenhum arquivo de produção alterado.
- Status: done (só na branch local `feat/ma/empresa-public-sync`; sem publicação, sem merge e sem deploy; encerrada pela D-39)
- Restrições: estrutura conforme o ADR-16 §1 (BDSD `01_estrutura.sql`); só no banco de teste, **não** é migração do Identity (AC-005.4); ids de perfil gerados na carga do teste, nunca constantes no código de produção.

### T-005 — Ciclo de sincronização: diferença de estado e gravação por tenant
- What: criar o serviço que roda **um ciclo**: calcula o estado desejado a partir de `tenant` e `tenant_scope`, compara com `public`, e grava só o que difere, por tenant, com `SAVEPOINT` próprio, sem trava, sem trabalhador e sem tratar destino ausente (T-006 e T-007).
- Where: `src/IdentityService/Modules/M04Tenants/` (serviço de ciclo, com um método que roda um ciclo e devolve as contagens); testes em `tests/IdentityService.Tests/M04EmpresaSyncTests.cs`.
- Satisfies: AC-001.1, AC-001.2, AC-001.3, AC-001.4, AC-001.5, AC-001.6; AC-002.7; AC-003.1, AC-003.3; AC-005.1, AC-005.2; AC-008.1, AC-008.2.
- Depends on: T-003, T-004
- Reuses: o mapeamento da T-003; o `IdentityDbContext` com a role `identity_app` (`RlsConnectionInterceptor`); o padrão de transação e `SAVEPOINT` do código de gravação já existente; `TimeProvider` dos testes.
- Done when: um tenant novo vira uma empresa com o mesmo id, com os perfis dos escopos; suspender e reativar o tenant leva a empresa a `SUSPENSA` e de volta a `ATIVA`; na primeira execução com tenants já existentes todos são copiados; uma empresa pré-existente com o mesmo id (carga provisória) é atualizada sem duplicar e sem mudar `email` nem `senha_hash`; o perfil reflete `is_active` do escopo; uma linha que falha (por exemplo CNPJ já usado por outra empresa com outro id) é desfeita no `SAVEPOINT`, conta 1 erro, é registrada **sem CNPJ nem razão social** e as demais seguem; a mesma linha é tentada de novo no ciclo seguinte; a gravação usa a `identity_app` sem `BYPASSRLS`; nenhum `DELETE` acontece (tenant removido ou escopo desativado não apaga nada); com nada a mudar o ciclo não grava nenhuma linha, e repetir o ciclo deixa o mesmo estado.
- Tests: [e2e] `AC_001_1_TenantNovo_GravaEmpresaComMesmoId`; [e2e] `AC_001_2_Suspensao_RefleteSuspensa`; [e2e] `AC_001_3_Reativacao_RefleteAtiva`; [e2e] `AC_001_4_TenantsExistentes_SaoCopiadosNoPrimeiroCiclo`; [e2e] `AC_001_5_CargaProvisoria_AtualizaSemDuplicarENaoViolaUnicidade`; [e2e] `AC_001_6_EmpresaExistente_NaoAlteraEmailNemSenhaHash`; [e2e] `AC_002_7_PerfilAtivo_RefleteIsActiveDoEscopo`; [e2e] `AC_003_1_UmaLinhaFalha_AsDemaisSeguem`; [e2e] `AC_003_3_ErroPorLinha_LogSemCnpjNemRazaoSocialETentaDeNovo`; [e2e] `AC_005_1_Gravacao_UsaIdentityAppSemBypassRls`; [e2e] `AC_005_2_TenantRemovidoOuEscopoDesativado_NaoApagaNada`; [e2e] `AC_008_1_NadaMudou_NaoGravaNenhumaLinha`; [e2e] `AC_008_2_MesmoCicloDuasVezes_MesmoEstado`
- Repo: identity-service
- Gate: Gate padrão, com `M04TenantsTests`, `M12EstadoTenantTests` e `M13IsolamentoTests` verdes e sem mudança nesses arquivos.
- Status: done (só na branch local `feat/ma/empresa-public-sync`; sem publicação, sem merge e sem deploy; encerrada pela D-39)
- Restrições (ADR-16 §2): diferença calculada por `LEFT JOIN` entre o estado desejado e o atual, com `IS DISTINCT FROM` em `razao_social`, `cnpj` e `status`, e em `ativo` dos perfis; `perfil_id` obtido por `LEFT JOIN public.perfil ON nome = <mapeado>`; perfil ausente em `public.perfil` conta como erro de linha (`perfil ausente: <nome>`), nunca pulado em silêncio. Gravação por tenant: `INSERT INTO public.empresa (id, razao_social, cnpj, email, senha_hash, status) ... ON CONFLICT (id) DO UPDATE SET razao_social, cnpj, status` — **nunca** `email` nem `senha_hash` em empresa existente; `INSERT INTO public.empresa_perfil (empresa_id, perfil_id, ativo) ... ON CONFLICT (empresa_id, perfil_id) DO UPDATE SET ativo`. As tabelas do `public` vão sempre com o schema escrito por extenso; as do Identity seguem o `search_path`. O log de erro leva só id do tenant, SQLSTATE e nome da restrição.

### T-006 — Trava entre instâncias, destino ausente ou sem permissão, e leitura sob RLS
- What: acrescentar ao ciclo a trava entre instâncias, a verificação de destino e de permissão no início de cada ciclo e a leitura de `tenant_scope` sob o isolamento de linhas, sem privilégio novo.
- Where: `src/IdentityService/Modules/M04Tenants/` (serviço de ciclo da T-005); testes em `tests/IdentityService.Tests/M04EmpresaSyncTests.cs`.
- Satisfies: AC-003.5; AC-004.1, AC-004.2; AC-005.3, AC-005.5; AC-006.2.
- Depends on: T-005
- Reuses: o padrão de trava consultiva do `SchemaMigrator` (chave própria, distinta); o `RlsConnectionInterceptor`; a mesma liberação `app.auth_flow` do fluxo de autenticação, agora local à transação.
- Done when: duas instâncias rodando ciclos ao mesmo tempo terminam com uma empresa por tenant e um perfil por empresa e escopo, sem erro de unicidade visível, e a que não obtém a trava pula o ciclo sem erro; se uma instância é interrompida no meio de um ciclo, a outra conclui nos ciclos seguintes; sem as tabelas no destino (VPS e local) o ciclo registra um aviso, não escreve e o serviço segue atendendo; sem a permissão o ciclo registra um aviso por ciclo (`sem permissão: <tabela>`), conta o desfecho e não escreve; depois de a permissão ser concedida o ciclo seguinte sincroniza as linhas pendentes sem reiniciar o serviço; a leitura de `tenant_scope` de todos os tenants é feita com a liberação local à transação e a role não ganha nenhum privilégio novo sobre os dados do Identity; a liberação não vaza para a conexão do pool.
- Tests: [e2e] `AC_003_5_PermissaoConcedidaDepois_SincronizaNoCicloSeguinteSemReiniciar`; [e2e] `AC_004_1_DuasInstanciasJuntas_UmaEmpresaPorTenantSemErro`; [e2e] `AC_004_2_InstanciaInterrompida_AOutraConclui`; [e2e] `AC_005_3_SemPermissao_ServicoSobeAvisaEConta`; [e2e] `AC_005_5_LeituraDeEscopos_SemPrivilegioNovoELiberacaoLocalATransacao`; [e2e] `AC_006_2_DestinoAusente_ServicoSobeEAvisa`
- Repo: identity-service
- Gate: Gate padrão, com `M13IsolamentoTests` verde e sem mudança no arquivo.
- Status: cancelada (D-37: a feature 003 foi revogada e o ADR-16 foi substituído pelo ADR-17. Encerramento confirmado em 2026-12-10, D-39: com a BDSD#27 fechada, Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`, então a tarefa não tem mais como funcionar. O EV-06 `empresa_atualizada` da NEW-12 tomou o lugar dela. Não será construída; o texto fica como histórico)
- Restrições (ADR-16 §2): cada ciclo abre uma transação e chama `pg_try_advisory_xact_lock(<chave própria>)`, distinta das chaves da migração e dos bootstraps; sem a trava, pula o ciclo sem erro (desfecho `skipped_lock`). Início de cada ciclo: `to_regclass('public.empresa')`, `to_regclass('public.empresa_perfil')`, `to_regclass('public.perfil')` e `has_table_privilege` da role para `INSERT` e `UPDATE` nas duas primeiras e `SELECT` em `perfil`; faltando algo, um aviso por ciclo (`destino ausente` ou `sem permissão: <tabela>`), sem tentativa de escrita. Leitura de `tenant_scope`: `set_config('app.auth_flow', 'true', true)` (local à transação). Erro inesperado no ciclo: rollback, aviso com o SQLSTATE, desfecho `failed`.

### T-007 — Trabalhador em segundo plano e isolamento do cadastro
- What: criar o `EmpresaPublicSyncWorker` (`BackgroundService`) que roda o ciclo no intervalo configurado, fora de qualquer pedido, e provar que o cadastro e a mudança de status do tenant não dependem dele.
- Where: `src/IdentityService/Modules/M04Tenants/` (trabalhador e registro condicional da T-002); testes em `tests/IdentityService.Tests/M04EmpresaSyncTests.cs`.
- Satisfies: AC-003.2, AC-003.4.
- Depends on: T-006
- Reuses: o padrão do `OutboxPublisherWorker` (laço com `TimeProvider`, captura de exceção por ciclo, parada limpa); `TimeProvider` dos testes.
- Done when: com a sincronização ligada, o primeiro ciclo roda 5 s depois da subida e os seguintes a cada intervalo, contado do **fim** do ciclo anterior; uma exceção em um ciclo é registrada e não derruba o trabalhador nem o serviço; o EP-06 devolve 201 e o EP-08 devolve 200 com o mesmo corpo de hoje mesmo quando o destino não existe, falta permissão ou o ciclo falha; o cadastro não executa nenhuma consulta ao `public` dentro do pedido nem na mesma transação; com a sincronização desligada o trabalhador não existe.
- Tests: [e2e] `AC_003_2_FalhaNaSincronizacao_Ep06Ep08ContinuamIguais`; [e2e] `AC_003_4_Cadastro_NaoExecutaSincronizacaoNoPedidoNemNaTransacao`
- Repo: identity-service
- Gate: Gate padrão, com `M04TenantsTests`, `M12EstadoTenantTests` e `M14EventosTests` verdes e sem mudança nesses arquivos.
- Status: cancelada (D-37: a feature 003 foi revogada e o ADR-16 foi substituído pelo ADR-17. Encerramento confirmado em 2026-12-10, D-39: com a BDSD#27 fechada, Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`, então a tarefa não tem mais como funcionar. O EV-06 `empresa_atualizada` da NEW-12 tomou o lugar dela. Não será construída; o texto fica como histórico)
- Restrições (ADR-16 §2): primeiro ciclo 5 s depois da subida; intervalo contado do fim do ciclo anterior; nada roda dentro de pedido HTTP nem na transação do cadastro; o trabalhador é do M-04 (exceção declarada ao ADR-10, D-36).

### T-008 — Métricas e log
- What: emitir as métricas `identity.empresa_sync.rows` e `identity.empresa_sync.cycles` e o log por ciclo.
- Where: `src/IdentityService/Modules/M00Transversal/Telemetry/IdentityTelemetry.cs` (instrumentos novos); serviço de ciclo e trabalhador do M-04; testes em `tests/IdentityService.Tests/M04EmpresaSyncTests.cs`.
- Satisfies: AC-007.1, AC-007.2, AC-007.3, AC-007.4.
- Depends on: T-007
- Reuses: o `Meter` `IdentityService` e o padrão de contadores de `IdentityTelemetry`; `MeterListener` como nos testes de `TelemetryTests`.
- Done when: ao fim de cada ciclo o contador de linhas conta as sincronizadas (`result = synced`) e as com erro (`result = error`) e o contador de ciclos conta o desfecho (`ok`, `skipped_lock`, `no_target`, `no_permission`, `failed`); cada ciclo concluído registra um log `Information` com o desfecho e as duas quantidades (`skipped_lock` em `Debug`; erros por linha em `Warning`); nenhuma etiqueta usa id de tenant, CNPJ ou razão social; com a sincronização desligada nenhuma métrica da sincronização é emitida.
- Tests: [e2e] `AC_007_1_CicloTerminado_ContaLinhasSincronizadasEComErro`; [e2e] `AC_007_2_CicloTerminado_LogComQuantidades`; [e2e] `AC_007_3_Metrica_SemTenantCnpjNemRazaoSocialComoEtiqueta`; [e2e] `AC_007_4_SincronizacaoDesligada_NaoEmiteMetrica`
- Repo: identity-service
- Gate: Gate padrão, com `TelemetryTests` e `Observabilidade09Tests` verdes e sem mudança nesses arquivos.
- Status: cancelada (D-37: a feature 003 foi revogada e o ADR-16 foi substituído pelo ADR-17. Encerramento confirmado em 2026-12-10, D-39: com a BDSD#27 fechada, Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`, então a tarefa não tem mais como funcionar. O EV-06 `empresa_atualizada` da NEW-12 tomou o lugar dela. Não será construída; o texto fica como histórico)
- Restrições (ADR-16 §2): instrumentos `identity.empresa_sync.rows` (contador, etiqueta `result` = `synced` ou `error`) e `identity.empresa_sync.cycles` (contador, etiqueta `outcome` = `ok`, `skipped_lock`, `no_target`, `no_permission` ou `failed`); nenhum dado de empresa em etiqueta, log ou atributo de span.

### T-009 — Documentação e registro da UT
- What: documentar a sincronização (variáveis, ambientes, permissões, atraso de cerca de 30 s, métricas) e registrar a UT na adenda e no registo.
- Where: `README.md` (seção da sincronização); `docker-compose.yml` (variáveis comentadas, **desligada**, sem valor sensível); `Docs/Observabilidade.md` (as duas métricas e o log); `Docs/Alinhamento-Ecossistema-B2B.md` (contrato: o que o Identity grava em `public`, mapeamento, atraso de até um intervalo, limite sem exclusão, razão social cortada em 150); `Docs/Alinhamento-Respostas-Equipes.md` (resposta à #40 e à BDSD #25); `Docs/Especificacao-Melhorias-Pos-MVP.md` §6E (tarefas marcadas); `Etapa2/spec-v2/90-registo.md` §12 (estado da UT).
- Satisfies: AC-005.4, AC-006.4 (ambos `[manual]`).
- Depends on: T-008
- Reuses: o formato das seções da NEW-07 e da NEW-09 nesses documentos.
- Done when: a documentação diz que as variáveis são `EMPRESA_SYNC_ENABLED` (padrão desligada) e `EMPRESA_SYNC_INTERVAL_SECONDS` (padrão 30, de 5 a 3600); que a sincronização é ligada só na AWS "integracao" (pelo `environment` do bloco `usuarios-service`, pedido à infra) e fica desligada na VPS e no ambiente local; lista as permissões necessárias da `identity_app` (`USAGE` em `public`, `SELECT, INSERT, UPDATE` em `empresa` e `empresa_perfil`, `SELECT` em `perfil`); diz que não há `DELETE`, que cidade e UF ficam fora e que a empresa pode aparecer até cerca de 30 s depois do cadastro; confirma por revisão que nenhuma migração nem comando de estrutura foi criado no Identity; nenhum valor real em nenhum arquivo.
- Tests: —
- Repo: identity-service
- Gate: revisão do diff (G3); `git diff --quiet HEAD -- <os 23 caminhos do spec.sha256>` saindo 0 (não usar `sha256sum -c`, que falha no Windows por CRLF).
- Status: cancelada (D-37: a feature 003 foi revogada e o ADR-16 foi substituído pelo ADR-17. Encerramento confirmado em 2026-12-10, D-39: com a BDSD#27 fechada, Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`, então a tarefa não tem mais como funcionar. O EV-06 `empresa_atualizada` da NEW-12 tomou o lugar dela. Não será construída; o texto fica como histórico)

### T-010 — Aviso às equipes na issue #40 (SÓ COM CONFIRMAÇÃO EXPLÍCITA DA PESSOA)
- What: preparar o texto do aviso às equipes na issue #40 do Identity (e, se a pessoa quiser, na BDSD #25) e publicá-lo **somente depois** de a pessoa aprovar o texto.
- Where: issue #40 do Identity; texto-base em `Docs/Alinhamento-Respostas-Equipes.md`.
- Satisfies: infra — comunicação da decisão e do contrato às equipes de banco e de serviços (PRD §4, persona "Equipe de banco").
- Depends on: T-009
- Reuses: o texto de resposta já escrito na T-009; o mapeamento e as permissões do ADR-16.
- Done when: o texto diz o que o Identity grava (`empresa` e `empresa_perfil`, só `INSERT` e `UPDATE`), o mapeamento, o atraso de até um intervalo, o que fica fora (cidade e UF, exclusão), que a carga provisória dos DBAs é só para destravar agora e que depois de ligada o Identity é o único dono das duas tabelas, e repete as permissões pedidas (incluindo `SELECT` em `public.perfil`); a pessoa aprovou o texto; só então o comentário é publicado; sem nome de terceiro além dos já presentes na issue, sem IP, host interno nem segredo.
- Tests: —
- Repo: identity-service
- Gate: confirmação explícita da pessoa registrada no `STATE.md` antes de publicar; revisão do texto (G3).
- Status: cancelada (D-37: a feature 003 foi revogada e o ADR-16 foi substituído pelo ADR-17. Encerramento confirmado em 2026-12-10, D-39: com a BDSD#27 fechada, Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`, então a tarefa não tem mais como funcionar. O EV-06 `empresa_atualizada` da NEW-12 tomou o lugar dela. Não será construída; o texto fica como histórico)
- Restrições: o agente não publica nada sem o sim da pessoa.

### T-011 — Fecho: suíte inteira, contagem canônica e quadro §9
- What: rodar a suíte inteira e atualizar a contagem canônica de testes e o quadro §9 da adenda.
- Where: `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` (contagem canônica); `Docs/Especificacao-Melhorias-Pos-MVP.md` (§9: linha NEW-11 com branch, PR e testes novos); `Etapa2/spec-v2/90-registo.md` §12 (UT da NEW-11).
- Satisfies: gates G1 e G2; verificação final de AC-001.1 a AC-008.2.
- Depends on: T-010
- Reuses: o formato das linhas de UT concluídas no §9 e no §12.
- Done when: `dotnet build --warnaserror` limpo e `dotnet test` 100% verde; a contagem canônica é a linha de base da T-001 mais os testes novos realmente contados (se a `feat/ma/bootstrap-admin` já tiver sido mesclada, a contagem parte do total mesclado); o §9 mostra a NEW-11 concluída; os 23 arquivos de `spec.sha256` seguem sem mudança, conferido por `git diff --quiet HEAD -- <os 23 caminhos>` (sai 0).
- Tests: suíte inteira (G1)
- Repo: identity-service
- Gate: `dotnet build --warnaserror`, `dotnet test`, e `git diff --quiet HEAD -- <os 23 caminhos do spec.sha256>` saindo 0.
- Status: cancelada (D-37: a feature 003 foi revogada e o ADR-16 foi substituído pelo ADR-17. Encerramento confirmado em 2026-12-10, D-39: com a BDSD#27 fechada, Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`, então a tarefa não tem mais como funcionar. O EV-06 `empresa_atualizada` da NEW-12 tomou o lugar dela. Não será construída; o texto fica como histórico)

### T-012 — Operação: conferir as permissões dos DBAs, publicar e conferir na AWS (SÓ COM CONFIRMAÇÃO EXPLÍCITA DA PESSOA)
- What: conferir que os DBAs concederam as permissões, publicar a versão e ligar a sincronização na AWS "integracao", e conferir que as empresas aparecem no `public`. **Tarefa de operação, não de código. O agente NÃO a executa sozinho: ela só roda depois de a pessoa confirmar explicitamente, passo a passo.**
- Where: ambiente da AWS "integracao" (variáveis injetadas pela equipe de infraestrutura; permissões concedidas pelos DBAs, pelo pipeline deles); conferência feita pela pessoa.
- Satisfies: AC-006.4 (execução real); AC-001.1, AC-001.4 (conferência no ambiente real); infra — entrega da feature.
- Depends on: T-011
- Reuses: as métricas e o log da T-008 para a conferência; o pedido de permissões da #40 (incluindo `SELECT` em `public.perfil`).
- Done when: cada passo só depois de um sim da pessoa. (1) a pessoa confirma que os DBAs concederam `USAGE` em `public`, `SELECT, INSERT, UPDATE` em `empresa` e `empresa_perfil` e `SELECT` em `perfil` para a `identity_app`; (2) a pessoa aprova a publicação da versão (o deploy segue o pipeline normal); (3) a pessoa pede à infraestrutura que injete `EMPRESA_SYNC_ENABLED=true` no bloco `usuarios-service` do ambiente "integracao" (pedido à pessoa, via `precisa_de_voce`); (4) depois do deploy, a pessoa confere nas métricas que o desfecho dos ciclos é `ok` (e não `no_permission` nem `no_target`) e, com os DBAs, que cada tenant existente tem a empresa e os perfis em `public`; (5) a pessoa confere que o cadastro de um tenant novo faz a empresa aparecer em até cerca de 30 s.
- Tests: —
- Repo: identity-service
- Gate: confirmação explícita da pessoa registrada no `STATE.md` a cada passo; nenhum valor sensível escrito em lugar nenhum; nenhuma execução por agente sem esse sim.
- Status: cancelada (D-37: a feature 003 foi revogada e o ADR-16 foi substituído pelo ADR-17. Encerramento confirmado em 2026-12-10, D-39: com a BDSD#27 fechada, Fornecimentos assumiu `public.empresa` e `public.empresa_perfil` (migration 018) e revogou os acessos da `identity_app`, então a tarefa não tem mais como funcionar. O EV-06 `empresa_atualizada` da NEW-12 tomou o lugar dela. Não será construída; o texto fica como histórico)
- Restrições: **nenhum SQL direto em produção.** Qualquer conferência no banco é feita pelos DBAs pelo pipeline deles ou pela pessoa. O agente não lê `.env`, segredos nem credenciais da AWS, e não aplica SQL em banco nenhum.

---

## Provas

- Build: `dotnet build --warnaserror`
- AC-001.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_1_"`
- AC-001.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_2_"`
- AC-001.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_3_"`
- AC-001.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_4_"`
- AC-001.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_5_"`
- AC-001.6 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_6_"`
- AC-001.7 [unit]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_7_"`
- AC-002.1 [unit]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_1_"`
- AC-002.2 [unit]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_2_"`
- AC-002.3 [unit]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_3_"`
- AC-002.4 [unit]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_4_"`
- AC-002.5 [unit]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_5_"`
- AC-002.6 [unit]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_6_"`
- AC-002.7 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_7_"`
- AC-003.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_1_"`
- AC-003.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_2_"`
- AC-003.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_3_"`
- AC-003.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_4_"`
- AC-003.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_5_"`
- AC-004.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_1_"`
- AC-004.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_2_"`
- AC-005.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_1_"`
- AC-005.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_2_"`
- AC-005.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_3_"`
- AC-005.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_5_"`
- AC-006.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_1_"`
- AC-006.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_2_"`
- AC-006.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_3_"`
- AC-007.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_1_"`
- AC-007.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_2_"`
- AC-007.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_3_"`
- AC-007.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_4_"`
- AC-008.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_008_1_"`
- AC-008.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_008_2_"`

## Cobertura AC → tarefa (conferência)

Os ACs `[manual]` não têm linha em `## Provas`; são verificados por checklist de revisão na T-009: AC-005.4 e AC-006.4.

| AC | Implementa | Prova | Tag |
|---|---|---|---|
| AC-001.1 a .6 | T-005 | T-005 | [e2e] |
| AC-001.7 | T-002 | T-002 | [unit] |
| AC-002.1 a .6 | T-003 | T-003 | [unit] |
| AC-002.7 | T-005 | T-005 | [e2e] |
| AC-003.1, .3 | T-005 | T-005 | [e2e] |
| AC-003.2, .4 | T-007 | T-007 | [e2e] |
| AC-003.5 | T-006 | T-006 | [e2e] |
| AC-004.1, .2 | T-006 | T-006 | [e2e] |
| AC-005.1, .2 | T-005 | T-005 | [e2e] |
| AC-005.3, .5 | T-006 | T-006 | [e2e] |
| AC-005.4 | T-009 (revisão) | T-009 | [manual] |
| AC-006.1, .3 | T-002 | T-002 | [e2e] |
| AC-006.2 | T-006 | T-006 | [e2e] |
| AC-006.4 | T-009 (execução real na T-012) | T-009 | [manual] |
| AC-007.1 a .4 | T-008 | T-008 | [e2e] |
| AC-008.1, .2 | T-005 | T-005 | [e2e] |

Infra sem AC próprio: T-001 (linha de base e branch), T-004 (destino de teste), T-010 (aviso à #40), T-011 (fecho), T-012 (operação).

---

## Rastreabilidade

- **Consome:** PRD `003-empresa-public-sync` (REQ-001 a REQ-008, AC-001.1 a AC-008.2); ADR-16; decisão D-36; adenda §6E; BDSD #25 e #15; PR #18 da BDSD (mapeamento original); ADR-10; NEW-07 (métricas `identity.*`).
- **Emite:** T-001 a T-012, o mapa AC → tarefa e a lista de provas. Os IDs REQ e AC do PRD são usados **verbatim**; nenhum foi renumerado nem dividido.

## Constitution check

Sem `constitution.md`. Princípios aplicados e verificados nos gates: nenhuma migração e nenhum DDL no Identity (T-004 cria estrutura só no banco de teste; T-009 confere por revisão); nenhum `DELETE` no `public` (T-005); nenhum evento novo ou alterado; nenhum endpoint novo e nenhuma mudança no EP-06 nem no EP-08 (T-007); nenhum dos 23 arquivos do `spec.sha256` alterado (T-009, T-011); nenhum segredo, CNPJ real, razão social real ou dado pessoal em arquivo, log, métrica ou atributo de span (T-003, T-005, T-008, T-009); nenhum SQL direto em produção (T-012 só com a confirmação da pessoa, pelos DBAs ou pelo pipeline). **Exceção declarada ao ADR-10:** o Identity escreve em `public.empresa` e `public.empresa_perfil` (D-36, ADR-16 §5). Sem outra violação conhecida.

## Pendências fora das tarefas

- **Permissões dos DBAs:** `USAGE` em `public`, `SELECT, INSERT, UPDATE` em `empresa` e `empresa_perfil` e `SELECT` em `perfil` (o `SELECT` em `perfil` foi pedido na #40, C-054). Sem elas a sincronização só conta falha (AC-005.3).
- **Variável na AWS:** `EMPRESA_SYNC_ENABLED=true` no `usuarios-service` do ambiente "integracao", pedido à infra (T-012).
- **Carga provisória dos DBAs:** compatível com a sincronização (AC-001.5, AC-001.6); depois de ligada, os DBAs a retiram e o Identity é o único dono (D-1 do PRD).
- **Cidade e UF do endereço principal (D-5 do PRD):** fora desta feature; precisa de resposta à equipe de fornecimentos.
- **Limite conhecido:** tenant ou escopo que deixe de existir não gera exclusão em `public` (sem `DELETE`); escopo desativado vira `ativo = false`.
- **CNPJ já usado por outra empresa com outro id:** a linha fica falhando e é registrada a cada ciclo até os DBAs corrigirem (risco R1 do PRD).

## Próximo passo

1. Uma pessoa lê este texto e dá o sim; só então a linha `**Aprovado**` é preenchida (o agente não a escreve por inferência).
2. Rodar `/analyze --execute` na pasta da feature (PRD, ADR e `tasks.md` juntos, numa cópia fora do repositório).
3. Executar T-001 a T-009 e T-011, um commit por tarefa, sem coassinatura de agente e com a identidade pessoal. A T-010 e a T-012 só com confirmação explícita da pessoa.
4. `proofs.py` ao final e `/eval`.
