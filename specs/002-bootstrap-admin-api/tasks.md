# Tarefas — NEW-10 Primeiro admin da plataforma pelo serviço e carga das contas de teste pela API (feature `002-bootstrap-admin-api`)

**Aprovado**: pendente

> **Origem:** PRD (`.aracne/spec/002-bootstrap-admin-api/prd.md`, REQ-001 a REQ-013, AC-001.1 a AC-013.3), ADR-15 (`adr-015.md`, mesma pasta; §2 mecanismo, §7 rotas EP-19, EP-20, EP-21 e D-34, §8 contas de serviço criadas na subida e D-35) e a adenda §6D de `Docs/Especificacao-Melhorias-Pos-MVP.md`. Decisões: D-32, D-33, D-34 e D-35 em `Etapa2/spec-v2/90-registo.md`.
> **Onde ficam os arquivos:** este `tasks.md` fica em `specs/002-bootstrap-admin-api/` porque o quadro da Aracne só lê `specs/*/tasks.md`; o PRD e o ADR ficam em `.aracne/spec/002-bootstrap-admin-api/`. Para rodar o `analyze`, copiar os três arquivos para uma pasta temporária fora do repositório.
> **Branch sugerida:** `feat/ma/bootstrap-admin` (padrão `<tipo>/ma/<texto>`, D-27). **Commits e PR sem coassinatura de agente** (sem `Co-Authored-By`, sem "Generated with"). Push só com pedido explícito.
> **Dono sugerido:** back-end (.NET), com o desenvolvedor back-end (Faraday), em sequência, uma tarefa por vez, um commit por tarefa. A T-015 é código (contas de serviço criadas na subida, D-35). A T-011 a T-013 e a T-017 são documentação e coleção, no mesmo dono. A T-014, a T-016 e a T-018 são **operação e pedidos**, não código: quem executa é a **equipe**, só depois da confirmação final da pessoa, que não executa nada (D-35).
> **Regras que valem para todas:** nenhum segredo, hash real, senha, token ou dado pessoal no repositório, nos testes (usar valores gerados no teste) nem nos documentos; nenhum dos 23 arquivos de `Etapa2/spec-v2/spec.sha256` alterado; `InitialCreate`, `AddServiceAccount` e `AddUserProvisioning` intocadas; **nenhuma migração** (ADR-15: nenhum DDL novo); **nenhum SQL direto em produção**. Catálogo de erros reaproveitado (nenhum código novo).
> **Tags de teste:** `[e2e]` = teste automatizado de ponta a ponta em `tests/IdentityService.Tests` (requisição e subida reais, banco e Redis reais por contêiner); `[unit]` = sem infraestrutura; `[manual]` = checklist de revisão. Nomes de teste começam pelo ID do AC (`AC_001_1_...`); o `_` depois do número evita que `AC_001_1_` pegue `AC_001_10_`.
> **Gate padrão:** `dotnet build --warnaserror` limpo e `dotnet test` verde para os testes da tarefa **e** para os existentes (nenhum teste enfraquecido, apagado ou pulado).

## Repositórios

- identity-service: `.`

## Ordem e dependências

```
T-001 → T-002 → T-003 → T-004 → T-005                       (primeiro admin: REQ-001 a REQ-006)
T-005 → T-015                                               (contas de serviço criadas na subida: D-35)
T-005 → T-006 → T-007 → T-008 → T-009                       (rotas EP-19, EP-20, EP-21 e OpenAPI)
T-009 → T-010 → T-011 → T-012                               (carga pela API, coleção, documentos)
T-012,T-015 → T-017 → T-013                                 (procedimento em duas rodadas; fecho)
T-009 → T-016                                               (regra de rota nos gateways: pedido à infraestrutura)
T-013,T-016 → T-014 → T-018                                 (operação pela equipe, só depois da confirmação final da pessoa)
```

Dependências reais: T-002←T-001; T-003←T-002; T-004←T-003; T-005←T-004; T-015←T-005; T-006←T-005; T-007←T-006; T-008←T-007; T-009←T-008; T-010←T-006,T-007,T-009; T-011←T-010; T-012←T-011; T-017←T-012,T-015; T-013←T-017; T-016←T-009; T-014←T-013,T-016; T-018←T-014 (os ids reais de tenant só existem depois da carga da rodada 1, na T-014).

---

### T-001 — Linha de base e branch
- What: criar a branch e rodar a suíte inteira antes de qualquer mudança, anotando o total real de testes.
- Where: repositório; registro do total em `.aracne/spec/STATE.md` (criar a seção se não existir).
- Satisfies: infra — a T-013 compara o total final com esta linha de base.
- Depends on: —
- Reuses: comandos do G1 em `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` §2.4; limpar `ASPNETCORE_HTTP_PORTS` antes de testar (`Alinhamento-Respostas-Equipes.md` §3.3).
- Done when: a suíte está verde no commit base e o total (unitários + aceitação) está anotado com o hash do commit.
- Tests: —
- Repo: identity-service
- Gate: `dotnet build --warnaserror` e `dotnet test` verdes no commit base; Docker ativo.
- Status: done

### T-002 — Analisador de hash e subcomando `hash-password`
- What: expor o analisador do hash Argon2id como `TryParse` no `PasswordHasher` (sem calcular nada com a senha) e criar o subcomando `hash-password` da imagem, que lê a senha da entrada padrão e imprime só o hash.
- Where: `src/IdentityService/Modules/M01Login/PasswordHasher.cs` (e `Interface/IPasswordHasher.cs`); `src/IdentityService/Program.cs` (subcomando, antes de subir o servidor); testes em `tests/IdentityService.Tests/M01PlatformAdminBootstrapTests.cs` (criar o arquivo).
- Satisfies: infra — pré-requisito do AC-001.2 e do AC-006.1 (formato do hash), que são provados nas T-004 e T-005.
- Depends on: T-001
- Reuses: o analisador do `PasswordHasher.Verify` (6 partes, sal e hash decodificáveis), sem duplicar a lógica; os parâmetros do `CHECK` de `password_hash`.
- Done when: `TryParse` aceita `$argon2id$v=19$m=19456,t=2,p=1$<sal>$<hash>` e recusa formato errado, parâmetros diferentes, sal ou hash não decodificável e texto vazio, sem lançar exceção; o `Verify` existente continua com o mesmo comportamento; `hash-password` imprime um hash que o `Verify` aceita para a mesma senha, sem eco, sem a senha em argumento e sem subir o servidor.
- Tests: [unit] `T002_TryParse_AceitaSomenteOFormatoDoBanco`; [unit] `T002_HashPassword_GeraHashQueOVerifyAceita`
- Repo: identity-service
- Gate: Gate padrão, com `M01LoginTests` inalterado e verde.
- Status: done
- Restrições: formato PHC `$argon2id$v=19$m=19456,t=2,p=1$<sal base64>$<hash base64>` (o `CHECK ck_user_account_password_hash`). A senha só é lida da entrada padrão; nunca de argumento nem de variável de ambiente; nada da senha em log. Tem de funcionar com a senha por pipe, sem terminal (`docker run -i`, `echo ... |`): sem terminal lê uma linha da entrada sem exigir TTY; com terminal, sem eco.

### T-003 — Leitura e validação das variáveis do primeiro admin
- What: criar a leitura das variáveis `PLATFORM_ADMIN_BOOTSTRAP_EMAIL`, `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH` e `PLATFORM_ADMIN_BOOTSTRAP_NAME`, com a normalização do e-mail e a classificação do resultado (sem variáveis, válidas, inválidas com o nome da variável e o motivo).
- Where: `src/IdentityService/Modules/M01Login/` (classe de configuração do bootstrap); testes em `tests/IdentityService.Tests/M01PlatformAdminBootstrapTests.cs`.
- Satisfies: AC-001.4, AC-001.5 (nome padrão, valor); base para AC-002.2, AC-006.1 e AC-006.2.
- Depends on: T-002
- Reuses: regra de e-mail do EP-15 (`trim()`, minúsculas, 5 a 320, `MailAddress`, PRS-11); `TryParse` da T-002; o padrão de leitura de configuração de `TemporaryPasswordTtl` e `EnvironmentConfigResolver`.
- Done when: sem as duas variáveis obrigatórias o resultado é "sem variáveis" e nenhum erro; e-mail com maiúsculas e espaços nas pontas sai normalizado; nome ausente vira `Administrador da plataforma`; só uma variável obrigatória, e-mail inválido, hash fora do formato ou nome fora de 2 a 160 caracteres após `trim()` saem como "inválido" citando só o **nome** da variável e nunca o valor.
- Tests: [unit] `AC_001_4_Email_NormalizadoEmMinusculasSemEspacos`; [unit] `T003_Configuracao_ClassificaSemVariaveisValidaEInvalida`
- Repo: identity-service
- Gate: Gate padrão.
- Status: done
- Restrições: nome padrão `Administrador da plataforma`; `name` de 2 a 160 caracteres após `trim()`; a mensagem de motivo nunca contém e-mail, nome, hash nem senha.

### T-004 — Criação do primeiro admin na subida, com trava, auditoria e ligação no `Program.cs`
- What: criar o `PlatformAdminBootstrapper`, que cria a conta `PLATFORM_ADMIN` quando não existe nenhuma, com trava consultiva, auditoria e sem evento, e ligá-lo no `Program.cs` depois das migrações e antes de aceitar tráfego.
- Where: `src/IdentityService/Modules/M01Login/` (`PlatformAdminBootstrapper` e registro); `src/IdentityService/Program.cs` (chamada depois de `MigrateDatabaseAsync` e antes de `app.Run`); testes em `tests/IdentityService.Tests/M01PlatformAdminBootstrapTests.cs`.
- Satisfies: AC-001.1, AC-001.2, AC-001.3, AC-001.5; AC-002.1, AC-002.2, AC-002.4; AC-003.1, AC-003.2; AC-004.2, AC-004.3, AC-004.4; AC-005.1, AC-005.2.
- Depends on: T-003
- Reuses: gravação do `UserAccountProvisioner` (IF-02.2) como padrão de criação de `user_account`; `AuditLog` do M-00 (IF-03); `RlsConnectionInterceptor` e o `IdentityDbContext` normal num escopo de DI próprio da subida; o padrão do `pg_advisory_lock` do `SchemaMigrator`.
- Done when: com variáveis válidas e nenhum admin, a conta existe com `ACTIVE`, `PLATFORM_ADMIN`, sem vínculo a tenant e sem troca obrigatória, e o login com a senha correspondente ao hash retorna 200; existindo admin, ou sem variáveis, nada é criado nem alterado, inclusive em reinício; duas subidas simultâneas terminam com exatamente uma conta de admin e uma linha de auditoria, e as duas sobem sem erro; com `AUTO_MIGRATE=false` e sem migração pendente a conta é criada sem DDL, pelo usuário de aplicação sem `BYPASSRLS`; nenhum evento é gravado na Outbox.
- Tests: [e2e] `AC_001_1_SemAdminComVariaveisValidas_CriaPlatformAdmin`; [e2e] `AC_001_2_ContaCriada_LoginComASenhaDoHash_200`; [e2e] `AC_001_3_ContaCriada_SemVinculoATenant`; [e2e] `AC_001_5_SemNome_GravaNomePadrao`; [e2e] `AC_002_1_JaExisteAdmin_NaoCriaNemAltera`; [e2e] `AC_002_2_SemVariaveis_NaoCriaESegueComoHoje`; [e2e] `AC_002_4_Reinicio_NaoCriaNemTrocaHash`; [e2e] `AC_003_1_DuasInstanciasJuntas_UmaContaDeAdmin`; [e2e] `AC_003_2_PerdeACorrida_TrataComoJaExisteEUmaAuditoria`; [e2e] `AC_004_2_Criacao_GravaAuditoriaSemDadosPessoais`; [e2e] `AC_004_3_Auditoria_DistingueCriadoPelaSubida`; [e2e] `AC_004_4_Criacao_NaoGravaEventoNaOutbox`; [e2e] `AC_005_1_AutoMigrateFalse_SemPendentes_CriaSemDdl`; [e2e] `AC_005_2_Criacao_UsaIdentityAppSemBypassRls`
- Repo: identity-service
- Gate: Gate padrão, com `M11MigracaoSomenteLeituraTests` e `M01LoginTests` verdes e sem mudança nesses arquivos.
- Status: done
- Restrições (ADR-15 §2): variáveis `PLATFORM_ADMIN_BOOTSTRAP_EMAIL`, `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH`, `PLATFORM_ADMIN_BOOTSTRAP_NAME`. Trava: transação com `SELECT pg_advisory_xact_lock(<chave própria, distinta da MigrationLockKey>)`; dentro dela (1) se existe conta com `platform_role = 'PLATFORM_ADMIN'` (qualquer status) não faz nada; (2) se o e-mail já pertence a outra conta, é configuração inválida e a conta não é elevada; (3) senão insere a conta e a auditoria e faz commit; um `23505` é tratado como "já existe" e a verificação é refeita. Conta: `status = ACTIVE`, `platform_role = PLATFORM_ADMIN`, `must_change_password = false`, `temporary_password_expires_at = null`, sem vínculo a tenant. Auditoria: uma linha `USER_CREATED` com `user_id` = conta criada, `actor_user_id` nulo, `tenant_id` e `group_id` nulos, `ip_address = 0.0.0.0`, `correlation_id` = GUID novo da subida, `metadata = {"origin":"bootstrap"}`; sem e-mail, nome nem hash. Nenhum DDL, nenhuma migração, nenhum evento. Um `23505` aborta a transação do Postgres: a nova verificação roda em outra transação (novo escopo), nunca na mesma. O escopo de DI da subida registra um `IAuthContext` explícito, sem tenants e com `BypassTenantFilter = false`, para o `RlsConnectionInterceptor` aplicar `SET ROLE identity_app` e `app.auth_flow = false`; não depender do fallback do `IdentityDbContext`, que tem `BypassTenantFilter = true`. Ordem no `Program.cs`: depois de `MigrateDatabaseAsync`, antes de `app.Run`; com migração pendente e `AUTO_MIGRATE=false` a subida já falha antes e o admin não é tentado.

### T-005 — Configuração inválida e logs sem segredo
- What: tratar a configuração inválida do primeiro admin (falhar a subida fora de `Development` e `Testing`; só alertar nesses dois) e garantir que nenhum log traga o segredo.
- Where: `src/IdentityService/Modules/M01Login/PlatformAdminBootstrapper.cs`; `src/IdentityService/Program.cs` (uso de `StartupLog.Fatal`); testes em `tests/IdentityService.Tests/M01PlatformAdminBootstrapTests.cs`.
- Satisfies: AC-002.3; AC-004.1; AC-005.3, AC-005.4; AC-006.1, AC-006.2, AC-006.3, AC-006.4.
- Depends on: T-004
- Reuses: `StartupLog.Fatal` e o padrão de falha rápida da chave JWT (A-03); resultado "inválido" da T-003.
- Done when: fora de `Development` e `Testing`, hash fora do formato, só uma variável obrigatória, e-mail inválido, nome fora do tamanho ou e-mail de conta que não é admin fazem a subida falhar com saída diferente de zero e mensagem com o **nome** da variável e sem o valor; nesses casos a conta que tinha o e-mail não é elevada; em `Development` e `Testing` o serviço sobe, não cria conta e registra alerta sem valores; com admin já existente, configuração inválida não impede a subida e sai um único alerta pedindo para remover as variáveis; erro de banco na criação falha a subida e não deixa conta parcial; migração pendente com `AUTO_MIGRATE=false` mantém a falha de hoje e o admin não é criado; em nenhum cenário (criação, "já existe", inválido) hash, senha ou e-mail completo aparecem no log, em texto ou em JSON.
- Tests: [e2e] `AC_002_3_EmailDeOutraConta_NaoEleva`; [e2e] `AC_004_1_Subida_NaoLogaHashSenhaNemEmail`; [e2e] `AC_005_3_MigracaoPendenteAutoMigrateFalse_NaoCriaEMantemMensagem`; [e2e] `AC_005_4_ErroDeBanco_FalhaESemContaParcial`; [e2e] `AC_006_1_HashInvalido_ForaDeDev_FalhaSemVazarOHash`; [e2e] `AC_006_2_UmaVariavelOuEmailInvalido_ForaDeDev_Falha`; [e2e] `AC_006_3_ConfigInvalidaEmDevOuTesting_SobeSemCriarEAlerta`; [e2e] `AC_006_4_ComAdminExistente_ConfigInvalidaNaoImpedeASubida`
- Repo: identity-service
- Gate: Gate padrão, com `QaRobustezTests` e `M00TransversalTests` verdes.
- Status: done
- Restrições: log só com `user_id` e o desfecho (`criado`, `já existe`, `ignorado: sem variáveis`, `inválido: <nome da variável>`); nunca e-mail, nome, hash nem senha. Falha fora de `Development` e `Testing`: `StartupLog.Fatal` e `Environment.Exit(1)`. Alerta único quando as variáveis ainda estão definidas com admin existente: "variáveis do primeiro admin ainda definidas; remova-as".

### T-006 — EP-19 `POST /api/v1/economic-groups` (M-04)
- What: criar a rota que cria grupo econômico, só para `PLATFORM_ADMIN`, e provar que o grupo criado é aceito pelo EP-06 por um admin criado na subida.
- Where: `src/IdentityService/Modules/M04Tenants/` (endpoint novo, registro em `ModuleRegistration.cs`); testes em `tests/IdentityService.Tests/M04GrupoEconomicoTests.cs` (criar o arquivo).
- Satisfies: AC-011.1, AC-011.2, AC-011.3, AC-011.4, AC-011.5, AC-011.6; AC-008.1; AC-001.6.
- Depends on: T-005
- Reuses: autorização de `PLATFORM_ADMIN` sem `act` do EP-15; leitura estrita de JSON e tratamento de 400 do EP-06; `AuditLog` (IF-03); o `TenantCreated`/auditoria como tipo existente.
- Done when: um `PLATFORM_ADMIN` sem impersonation cria o grupo (201, `ACTIVE`); nome repetido, sem diferenciar maiúsculas e depois do `trim()`, dá 409 e não cria outro; `SUPPORT_AGENT`, `NONE` e token com `act` dão 403, sem token dá 401; nome fora de 2 a 160, ausente ou propriedade desconhecida dá 400 e nada é criado; a auditoria é gravada sem dado pessoal; nenhuma mensagem na Outbox; o admin criado pela subida cria um tenant pelo EP-06 com esse grupo e recebe 201.
- Tests: [e2e] `AC_011_1_PlatformAdmin_CriaGrupo201`; [e2e] `AC_011_2_NomeRepetido_409ENadaCriado`; [e2e] `AC_011_3_SemPermissaoOuAct_403_SemToken_401`; [e2e] `AC_011_4_CorpoInvalido_400ENadaCriado`; [e2e] `AC_011_5_Criacao_GravaAuditoriaSemDadosPessoais`; [e2e] `AC_011_6_Criacao_NaoGravaEvento`; [e2e] `AC_008_1_GrupoCriado_EhAceitoPeloEp06`; [e2e] `AC_001_6_AdminDaSubida_CriaTenantPeloEp06`
- Repo: identity-service
- Gate: Gate padrão, com `M04TenantsTests` verde e sem mudança no arquivo.
- Status: done
- Restrições (adenda §6D.1): corpo `name` (2 a 160 após `trim()`), propriedade desconhecida → 400 `ERR-VAL-001`. Efeito: `economic_group` com `id` UUID gerado pelo serviço, `status = ACTIVE`, `created_at = updated_at = agora`. 201: `group_id`, `name`, `status`, `created_at`. Erros: 400 `ERR-VAL-001`, 401 `ERR-AUTH-002`, 403 `ERR-CTX-007`, 409 `ERR-CTX-005`. A unicidade é verificada no serviço (não há índice único; criar um exigiria migração). Auditoria: `TENANT_CREATED` com `tenant_id` nulo, `group_id` = grupo novo e `metadata = {"entity":"economic_group"}`; o chamador vai em `user_id` e `actor_user_id` fica nulo, como no EP-06. Negar `act` primeiro, como o EP-15 e o EP-17 (o `CreateTenantEndpoint` não nega; não copiar essa parte). **Nenhum evento.** O M-04 passa a ser o escritor de `economic_group` (ADR-10).

### T-007 — EP-20 `POST /api/v1/platform/users` (M-01)
- What: criar a rota que cria conta da equipe da plataforma (`PLATFORM_ADMIN` ou `SUPPORT_AGENT`), sem tenant, com senha temporária e troca obrigatória.
- Where: `src/IdentityService/Modules/M01Login/` (endpoint novo e registro; extensão do `UserAccountProvisioner` para aceitar o `platform_role`); testes em `tests/IdentityService.Tests/M01ContasPlataformaTests.cs` (criar o arquivo).
- Satisfies: AC-012.1, AC-012.2, AC-012.3, AC-012.4, AC-012.5, AC-012.6.
- Depends on: T-006
- Reuses: `UserAccountProvisioner` (IF-02.2) e o gerador de senha temporária (NEW-08); validação de e-mail e `name` do EP-15; autorização "só `PLATFORM_ADMIN` sem `act`" da T-006; EP-16 para a troca.
- Done when: um `PLATFORM_ADMIN` sem impersonation cria a conta (201, senha temporária devolvida uma vez, `no-store`, sem vínculo a tenant); o login da conta criada dá 403 `ERR-AUTH-011` e, depois da troca pelo EP-16, 200; e-mail existente dá 409 e a conta existente não muda; `platform_role` `NONE`, ausente ou inválido, ou propriedade desconhecida dá 400 e nada é criado; `SUPPORT_AGENT`, `NONE` e token com `act` dão 403, sem token 401; a auditoria não leva e-mail, nome nem senha; nenhum evento. O EP-15 e o `CreateUserAccount` atuais continuam criando `platform_role = NONE`, sem mudança de comportamento.
- Tests: [e2e] `AC_012_1_PlatformAdmin_CriaContaDaPlataforma201ComSenhaTemporaria`; [e2e] `AC_012_2_ContaCriada_Login403Err011_TrocaEp16_LoginSeguinte200`; [e2e] `AC_012_3_EmailExistente_409SemPromoverConta`; [e2e] `AC_012_4_PlatformRoleNoneOuInvalidoOuChaveDesconhecida_400`; [e2e] `AC_012_5_SemPermissaoOuAct_403_SemToken_401`; [e2e] `AC_012_6_Criacao_AuditoriaSemDadosPessoaisESemEvento`
- Repo: identity-service
- Gate: Gate padrão, com `M05CadastroUsuarioTests` e `M01TrocaSenhaTests` verdes e sem mudança nesses arquivos.
- Status: done
- Restrições (adenda §6D.1): corpo `email` (`trim()`, minúsculas, 5 a 320, `MailAddress`; inválido → 422 `ERR-VAL-003`), `name` (`trim()`, 2 a 160), `platform_role` (`PLATFORM_ADMIN` ou `SUPPORT_AGENT`). Efeito: `user_account` com o papel pedido, `ACTIVE`, sem vínculo a tenant, `must_change_password = true`, `temporary_password_expires_at = agora + TEMP_PASSWORD_TTL_HOURS` (72 h por padrão). 201: `user_id`, `email`, `name`, `platform_role`, `must_change_password` (`true`), `temporary_password`, `temporary_password_expires_at`, `Cache-Control: no-store`. Erros: 400 `ERR-VAL-001`, 401 `ERR-AUTH-002`, 403 `ERR-CTX-007`, 409 `ERR-CTX-005`, 422 `ERR-VAL-003`. Auditoria `USER_CREATED` com `actor_user_id` = chamador, `tenant_id` e `group_id` nulos, `metadata = {"platform_role":"<valor>"}`. Negar `act` primeiro, como o EP-15 (não copiar o `CreateTenantEndpoint`). **Nenhum evento** (o EV-05 é de cadastro em tenant). Nenhuma migração. Nota: `ERR-VAL-003` é 422 no catálogo; a adenda §6D.1 já foi alinhada na C-044.

### T-008 — EP-21 `POST /api/v1/platform/users/{user_id}/temporary-password` (M-01)
- What: criar a rota que reemite a senha temporária de conta da plataforma (sem tenant), só para `PLATFORM_ADMIN`.
- Where: `src/IdentityService/Modules/M01Login/` (endpoint novo e registro); testes em `tests/IdentityService.Tests/M01ContasPlataformaTests.cs`.
- Satisfies: AC-013.1, AC-013.2, AC-013.3.
- Depends on: T-007
- Reuses: `ReissueTemporaryPasswordAsync` (IF-02.3, compare-and-set); regras de resposta do EP-17.
- Done when: a reemissão para conta sem tenant, com `platform_role` diferente de `NONE` e troca pendente dá 200 com nova senha (uma vez) e a anterior deixa de valer; conta inexistente, com vínculo a tenant ou com `platform_role = NONE` dá 404 e nada muda; sem troca pendente ou suspensa dá 403 e nada muda.
- Tests: [e2e] `AC_013_1_Reemissao_ContaDaPlataforma200ENovaSenhaInvalidaAAnterior`; [e2e] `AC_013_2_ContaInexistenteComTenantOuNone_404NadaMuda`; [e2e] `AC_013_3_SemTrocaPendenteOuSuspensa_403NadaMuda`
- Repo: identity-service
- Gate: Gate padrão.
- Status: done
- Restrições: 404 `ERR-CTX-008` (inexistente, com vínculo a tenant ou `platform_role = NONE`); 403 `ERR-CTX-007` (sem troca pendente ou suspensa; também chamador que não é `PLATFORM_ADMIN` ou usa `act`); 400 `ERR-VAL-001` (`user_id` malformado). Pedido: objeto JSON vazio `{}` estrito (qualquer propriedade → 400 `ERR-VAL-001`). Resposta `200`, `Cache-Control: no-store` **e** `Pragma: no-cache`, como no EP-17 real. Negar `act` primeiro, como o EP-17. Auditoria `TEMP_PASSWORD_REISSUED` com `tenant_id` e `group_id` nulos. Nenhum evento.

### T-009 — OpenAPI e teste de deriva para as três rotas
- What: acrescentar ao `openapi.json` os três paths novos (EP-19, EP-20, EP-21) com schemas e erros e fazer o teste de deriva exigi-los.
- Where: `src/IdentityService/Modules/M15Docs/openapi.json`; teste de deriva `CA_QW04_2` em `tests/IdentityService.Tests/M15DocsTests.cs`.
- Satisfies: infra — documento de contrato das rotas novas (REQ-011 a REQ-013); gate G2.
- Depends on: T-008
- Reuses: formato dos `paths` já existentes; o teste de deriva existente.
- Done when: `/openapi.json` lista `/api/v1/economic-groups`, `/api/v1/platform/users` e `/api/v1/platform/users/{user_id}/temporary-password`, cada um com corpo, 2xx e erros; o teste de deriva passa e passaria a falhar se um dos três faltasse; `temporary_password` só aparece como placeholder, nunca como valor real; as respostas com senha documentam `Cache-Control: no-store`.
- Tests: [e2e] `CA_QW04_2` (deriva, existente e estendido)
- Repo: identity-service
- Gate: Gate padrão, com `M15DocsTests` verde.
- Status: done

### T-010 — Teste da carga das personas pela API
- What: escrever o teste automatizado que executa, só por HTTP, a sequência da carga das personas do seed (grupo, três tenants com escopos, usuários com papéis, comprador também na filial, troca de senha) e confere o resultado, a repetição e o EV-01.
- Where: `tests/IdentityService.Tests/CargaContasTesteTests.cs` (criar o arquivo); sem código de produção novo.
- Satisfies: AC-007.2, AC-007.3, AC-007.4.
- Depends on: T-006, T-007, T-009
- Reuses: rotas existentes EP-19, EP-06, EP-15, EP-07 e EP-16; as personas e escopos do `seed-demo.sql` (matriz HQ com BUYER, SUPPLIER e TENANT_ADMIN; filial BRANCH com BUYER; transportadora HQ com CARRIER; papéis `GROUP_MANAGER`, `SUPPLIER_SALES`, `BUYER_OPERATOR`, `CARRIER_DISPATCHER`); o admin criado pela subida (T-004). Usa senhas e e-mails gerados dentro do teste.
- Done when: numa base nova com um admin criado pela subida, a sequência termina com todas as personas criadas e o login de cada uma, com a senha definitiva, retorna 200; rodar a sequência de novo **retoma pelo estado guardado**: a carga persiste os ids capturados (grupo, tenants, usuários) num arquivo de estado e, na segunda rodada, cada passo cujo id já consta é pulado, sem chamar a rota; o teste da segunda rodada começa sem a memória da primeira, lendo só o arquivo de estado; sem o estado (ids desconhecidos), um 409 interrompe a carga com mensagem que diz qual id falta, porque não há rota de consulta de grupo, tenant ou usuário; nada é duplicado em nenhum dos casos; cada tenant criado deixa uma mensagem EV-01 na Outbox com `context_jws` válido. Nenhum UUID fixo do seed é usado.
- Tests: [e2e] `AC_007_2_CargaEmBaseNova_CriaTodasAsPersonasELoginFunciona`; [e2e] `AC_007_3_CargaRepetida_RetomaPeloEstadoGuardadoSemDuplicar`; [e2e] `AC_007_3b_CargaSemEstado_409InterrompeComMensagemSemDuplicar`; [e2e] `AC_007_4_CadaTenantCriado_GravaEv01ComContextJws`
- Repo: identity-service
- Gate: Gate padrão.
- Status: done
- Restrições: estratégia de retomada do AC-007.3: o estado da carga é um arquivo local (JSON, fora do repositório) com os ids capturados; passo com id no estado é pulado; passo sem id e com 409 interrompe e informa. Ordem da carga (ADR-15 §7): grupo (EP-19) → tenants (EP-06: matriz `HQ` com `BUYER`, `SUPPLIER`, `TENANT_ADMIN`; filial `BRANCH` com `BUYER`; transportadora `HQ` com `CARRIER`) → usuários e vínculos (EP-15 com `role_ids`; comprador na filial por EP-07, porque o EP-15 devolve 409 para e-mail repetido) → troca de senha (EP-16). CNPJ de teste com dígitos verificadores válidos (módulo 11), escopos ativos para os papéis (RN-74). Contas de serviço **fora da carga pela API**: são criadas pela rotina de subida da T-015, na rodada 2 (D-35).

### T-011 — Coleção do Postman da carga, com variáveis
- What: criar a coleção do Postman da carga das personas, parametrizada por variáveis, e acrescentar à coleção existente as pastas das rotas novas (EP-19, EP-20, EP-21), sem nenhum valor sensível.
- Where: `Docs/postman-carga-contas-teste.json` (novo); `Docs/postman-collection-b2b.json` (pastas novas); sem código de produção.
- Satisfies: AC-007.1, AC-007.5, AC-007.6, AC-007.7 (todos `[manual]`).
- Depends on: T-010
- Reuses: a sequência provada na T-010; o padrão de variáveis e testes de status das pastas existentes (pasta 3.2, NEW-06).
- Done when: a coleção **retoma pelas variáveis**: cada id capturado (grupo, tenants, usuários) é gravado em variável do ambiente local do Postman, cada passo é pulado (script de pré-requisição) quando o id já está preenchido, e um 409 sem o id interrompe a execução com mensagem dizendo qual variável preencher; a coleção cria as mesmas personas do seed (grupo; matriz, filial e transportadora; administrador do grupo, fornecedor, comprador na matriz e na filial, transportador); só usa as rotas EP-19, EP-06, EP-15, EP-07, EP-16 e login; não contém SQL; e-mails, senhas definitivas e o login do primeiro admin entram por variáveis de ambiente do Postman vazias no arquivo; a senha temporária devolvida pelo EP-15 é guardada só em variável temporária da execução, usada para a troca no EP-16 e apagada em seguida, nunca impressa; os ids dos tenants e usuários são capturados das respostas, sem UUID fixo; o JSON é válido.
- Tests: —
- Repo: identity-service
- Gate: JSON válido (`python -m json.tool` nos dois arquivos); revisão do diff (G3); busca por senha, hash ou token reais no diff sem resultado.
- Status: done

### T-012 — Documentação de operação e do gate G2
- What: documentar a operação do primeiro admin e da carga (variáveis, onde ficam por ambiente, remoção depois do uso) e atualizar os documentos do G2 para as rotas novas.
- Where: `README.md` (seção do primeiro admin, subcomando `hash-password`, variáveis); `docker-compose.yml` (variáveis comentadas, sem valor, com aspas simples para o `$` do hash); `Docs/Alinhamento-Ecossistema-B2B.md` (EP-19, EP-20, EP-21 e prefixos novos `/api/v1/economic-groups` e `/api/v1/platform/` para Nginx e ALB); `Docs/Alinhamento-Respostas-Equipes.md` (resposta sobre a carga e as contas de serviço criadas na subida, D-35); `Docs/Guia-Consumo-Testes-B2B.md` (passo novo: grupo, tenants, usuários, troca de senha); `pages/js/catalog.js` (ações das rotas novas, no padrão da A17); `Docs/Especificacao-Melhorias-Pos-MVP.md` §6D (tarefas marcadas) e `Etapa2/spec-v2/90-registo.md` §12 (estado da UT).
- Satisfies: AC-009.1, AC-010.1, AC-010.2, AC-010.3 (todos `[manual]`).
- Depends on: T-011
- Reuses: o formato das seções da NEW-06 e da NEW-08 nesses documentos.
- Done when: a documentação diz, por ambiente, onde as variáveis ficam e quem as injeta (AWS: a infraestrutura, no bloco do `usuarios-service`, mecanismo a confirmar, Q-185; VPS: `.env` do servidor, fora do Git, acesso restrito ao usuário do deploy); recomenda remover as variáveis depois de confirmar o admin; avisa sobre aspas simples no `$` do hash; registra as decisões D-33 (rotas de grupo e da equipe da plataforma), D-35 (contas de serviço fora da API, criadas na subida só no ambiente "integracao", com o `REVOKE` pedido depois; revê a D-34 / D-2) e D-34 / D-5 (`produtos:criar` no `BUYER_OPERATOR` fica fora, nenhuma mudança de papel) e o que a carga deixa de fora; o admin só é ligado no ambiente "integracao" da AWS; nenhum valor real em nenhum arquivo.
- Tests: —
- Repo: identity-service
- Gate: revisão do diff (G3); nenhum dos 23 arquivos de `spec.sha256` alterado (`git diff --quiet HEAD -- <os 23 caminhos do spec.sha256>`; não usar `sha256sum -c`, que falha no Windows por CRLF).
- Status: done

### T-013 — Fecho: suíte inteira, contagem canônica e quadro §9
- What: rodar a suíte inteira e atualizar a contagem canônica de testes e o quadro §9 da adenda.
- Where: `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` (contagem canônica); `Docs/Especificacao-Melhorias-Pos-MVP.md` (§9: linha NEW-10 com branch, PR e testes novos); `Etapa2/spec-v2/90-registo.md` §12 (UT da NEW-10).
- Satisfies: gates G1 e G2; verificação final de AC-001.1 a AC-013.3 e dos testes `T015_*`.
- Depends on: T-017
- Reuses: formato das linhas de UT concluídas no §9 e no §12.
- Done when: `dotnet build --warnaserror` limpo e `dotnet test` 100% verde; a contagem canônica é a linha de base da T-001 mais os testes novos realmente contados; o §9 mostra a NEW-10 concluída com testes novos e total; os 23 arquivos de `spec.sha256` seguem sem mudança, conferido por `git diff --quiet HEAD -- <os 23 caminhos>` (sai 0).
- Tests: suíte inteira (G1)
- Repo: identity-service
- Gate: `dotnet build --warnaserror`, `dotnet test`, e `git diff --quiet HEAD -- <os 23 caminhos do spec.sha256>` saindo 0.
- Status: todo

### T-014 — Operação, rodada 1: variáveis do admin na AWS, admin criado e carga pela API (equipe; SÓ DEPOIS DA CONFIRMAÇÃO FINAL DA PESSOA)
- What: preparar os segredos e rodar a rodada 1 no ambiente "integracao" da AWS: descobrir como o deploy injeta variáveis (Q-185), gerar senha e hash do admin e as senhas das personas, injetar as variáveis do admin, confirmar o admin e rodar a carga das personas pela API. **Tarefa de operação, não de código. Quem executa é a equipe (D-35); a pessoa não executa nada, mas nada começa antes da confirmação final dela.**
- Where: ambiente "integracao" da AWS (mecanismo de injeção descoberto no passo 1); coleção da T-011 ou script da carga, com variáveis locais; `.aracne/spec/STATE.md` (registro de cada passo, sem valores).
- Satisfies: AC-010.1, AC-010.2 (execução real); infra — entrega da feature no ambiente de integração.
- Depends on: T-013, T-016
- Reuses: o subcomando `hash-password` (T-002); a documentação da T-012 e o procedimento em duas rodadas da T-017.
- Done when: (0) a confirmação final da pessoa está registrada no `STATE.md`; (1) o mecanismo de injeção de variáveis no `usuarios-service` da AWS está descoberto e registrado (Q-185 respondida), lendo o repositório e o script de deploy da infraestrutura ou perguntando à infraestrutura na issue dela, sem expor valores; (2) a equipe gera a senha do admin e as senhas das personas, gera o hash do admin com `hash-password` e guarda as senhas **só num arquivo local fora do repositório**, nunca em issue, mensagem, log ou arquivo versionado; (3) `PLATFORM_ADMIN_BOOTSTRAP_EMAIL` (e-mail de função, D-6) e `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH` são injetados só no bloco do `usuarios-service` do ambiente "integracao", com aspas simples se o mecanismo interpolar `$`; (4) depois do deploy, o login do admin dá 200 e há uma linha de auditoria `USER_CREATED` com `origin = bootstrap`; (5) a carga pela API cria o grupo, os tenants, as personas e os vínculos, há um EV-01 por tenant, e os ids reais (grupo, tenants) ficam no arquivo de estado local da carga.
- Tests: —
- Repo: identity-service
- Gate: confirmação final da pessoa registrada no `STATE.md` antes do passo 1; cada passo registrado no `STATE.md` sem valores; nenhum valor sensível escrito em lugar versionado nem em mensagem.
- Status: todo
- Restrições: **nenhum SQL direto em produção.** O ambiente "integracao" é o único que recebe as variáveis (D-6). Se o deploy da AWS seguir falhando por credencial, ou se a injeção depender da infraestrutura, registrar como pendente e avisar o Maestro, sem contornar.

### T-015 — Contas de serviço criadas na subida, a partir de variáveis numeradas (M-16; D-35)
- What: criar a rotina que, na subida, cria as contas de serviço descritas em `SERVICE_ACCOUNT_BOOTSTRAP_<n>_*` quando o `client_id` ainda não existe. Grava com a conexão da role de login, sem `SET ROLE identity_app`, limitada ao tenant da conta. Ligar a rotina no `Program.cs` depois do primeiro admin.
- Where: `src/IdentityService/Modules/M16ContasServico/` (configuração e `ServiceAccountBootstrapper`); `src/IdentityService/Program.cs` (chamada depois do `PlatformAdminBootstrapper` e antes de `app.Run`); testes em `tests/IdentityService.Tests/M16ContasServicoBootstrapTests.cs` (criar o arquivo).
- Satisfies: infra — D-35 e ADR-15 §8 (contas de serviço da carga sem os DBAs). O PRD não tem AC próprio para isto; os testes usam o prefixo `T015_`.
- Depends on: T-005
- Reuses: `PasswordHasher.TryParse` (T-002); o padrão de falha rápida e de log sem segredo do primeiro admin (T-005, `StartupLog.Fatal`); a conexão própria sem interceptor do `SchemaMigrator`; as regras do `TokenEndpoint` (tenant e grupo ativos, escopo do papel ativo em `tenant_scope`); o `CHECK ck_service_account_client_id`.
- Done when: com variáveis válidas, tenant ativo e escopo do papel ativo, a conta é criada `ACTIVE`, com o hash recebido, e o `POST /api/v1/auth/token` com o segredo correspondente emite token; `client_id` existente não é alterado, nem em reinício; duas subidas simultâneas terminam com exatamente uma conta por `client_id` e uma linha de auditoria por conta, e as duas sobem; sem permissão de `INSERT` na tabela (role de teste sem o privilégio) a subida segue, nada é criado e sai um erro no log com o `client_id`; com uma role que ignora a RLS (superusuária, com `BYPASSRLS` ou dona de `service_account`, como o usuário do contêiner na VPS e no compose local) nada é gravado, sai "role ignora a RLS; contas de serviço não criadas" e a subida segue; um `client_id` que já existe noutro tenant (invisível pela RLS, `23505` no `INSERT`) não altera nada e sai o desfecho próprio "client_id já existe, possivelmente noutro tenant; nada alterado", distinto de "já existe"; formato errado, `<n>` incompleto, tenant inexistente ou suspenso, grupo suspenso ou escopo inativo fazem a subida falhar fora de `Development`/`Testing` (só com o nome da variável) e só alertar nesses dois; a transação nunca liga `app.auth_flow` e só libera o tenant da conta, provado por um caso em que o `tenant_id` da variável não bate com a sessão e a RLS recusa a gravação; nenhum evento na Outbox; nenhum hash no log.
- Tests: [e2e] `T015_VariaveisValidas_CriaContaEEmiteToken`; [e2e] `T015_ClientIdExistente_NaoAlteraNemEmReinicio`; [e2e] `T015_DuasInstanciasJuntas_UmaContaEUmaAuditoria`; [e2e] `T015_SemPermissaoDeInsert_SobeERegistraErro`; [e2e] `T015_ConfiguracaoInvalida_ForaDeDevFalha_EmDevAlerta`; [e2e] `T015_Rls_LimitadaAoTenantDaConta_SemAuthFlow`; [e2e] `T015_Criacao_AuditoriaComOrigemSemEventoESemHashNoLog`; [e2e] `T015_RoleQueIgnoraRls_SuperusuariaOuDona_NaoGravaESobe`; [e2e] `T015_ClientIdNoutroTenant_23505_DesfechoProprioSemAlterar`
- Repo: identity-service
- Gate: Gate padrão, com `M16ContasServicoTests` e `M01PlatformAdminBootstrapTests` verdes e sem mudança nesses arquivos.
- Status: done
- Restrições (ADR-15 §8):
  - **Variáveis:** `SERVICE_ACCOUNT_BOOTSTRAP_<n>_CLIENT_ID` (`^[a-z0-9][a-z0-9-]{2,63}$`), `_TENANT_ID` e `_ROLE_ID` (UUID) e `_SECRET_HASH` (`TryParse`). `<n>` começa em 1, e a leitura para no primeiro `<n>` sem nenhuma das quatro.
  - **Ordem:** (a) validar formato (falha rápida fora de `Development`/`Testing`); (a2) **guarda de RLS**: `SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname = current_user` e se `current_user` é dono de `service_account` (`pg_tables.tableowner`, no schema atual). Se for verdade, não grava, registra "role ignora a RLS; contas de serviço não criadas" e a subida segue. Na VPS e no compose local, o usuário do contêiner é superusuário e dono, tem `INSERT` e ignora a RLS mesmo com `FORCE`; esta guarda é o que prende a exceção à role não dona da AWS. (b) `has_table_privilege(current_user, 'service_account', 'INSERT')`: se for falso, erro no log e a subida segue; (c) para cada conta, uma transação com `pg_advisory_xact_lock(<chave própria, distinta da migração e do admin>)` e `set_config('app.allowed_tenants', <tenant>, true)`, `set_config('app.write_tenants', <tenant>, true)` e `set_config('app.auth_flow', 'false', true)`; `client_id` existente → nada; tenant e grupo `ACTIVE` e escopo do papel ativo, senão configuração inválida; insere a conta e a auditoria; `23505` (o `client_id` existe noutro tenant, invisível pela RLS) vira o desfecho próprio "client_id já existe, possivelmente noutro tenant; nada alterado", nunca "já existe"; `42501` vira o caso (b). Privilégios usados pela rotina: `INSERT` em `service_account` e em `auth_audit_log` e leituras em `tenant`, `economic_group`, `role` e `tenant_scope`.
  - **Conta:** `status = ACTIVE`, `created_at = updated_at = agora`.
  - **Auditoria:** `USER_CREATED` com `user_id` e `actor_user_id` nulos, `tenant_id` e `group_id` da conta, `ip_address = 0.0.0.0`, `correlation_id` novo, `metadata = {"origin":"bootstrap","entity":"service_account","client_id":"<valor>"}`.
  - **Log:** só o `client_id` e o desfecho (`criada`, `já existe`, `já existe, possivelmente noutro tenant`, `role ignora a RLS`, `sem permissão`, `inválida: <variável>`).
  - **Nada de** evento, rota, migração ou `SET ROLE identity_app`.
  - **Testes:** usar uma role de login de teste que **não** seja dona das tabelas nem tenha `BYPASSRLS` (a dona ignora a RLS e invalidaria o teste), com `SELECT, INSERT, UPDATE` diretos como a `svc_usuarios` da AWS. Para o caso sem permissão, uma role sem `INSERT`. Para a guarda de RLS, a role dona ou superusuária do banco de teste. Segredos e hashes gerados dentro do teste.

### T-016 — Regra de rota para os prefixos novos no Nginx da VPS e no gateway da AWS (pedido à infraestrutura pela equipe; SÓ DEPOIS DA CONFIRMAÇÃO FINAL DA PESSOA)
- What: preparar o texto exato da regra de rota para `/api/v1/economic-groups` e `/api/v1/platform/`, levá-lo à equipe de infraestrutura (Nginx da VPS e ALB ou gateway da AWS) e confirmar que as rotas chegam ao serviço. **Quem faz o pedido é a equipe (D-35), depois da confirmação final da pessoa; nenhum agente altera gateway de outra equipe.**
- Where: `Docs/Alinhamento-Ecossistema-B2B.md` (texto da regra, ao lado da regra de `/api/v1/tenants`); pedido na issue da infraestrutura; nenhum arquivo de configuração de gateway existe neste repositório.
- Satisfies: infra — sem a regra, EP-19, EP-20 e EP-21 não chegam ao serviço fora do contêiner (adenda §6D.1, "Documentação e gateway").
- Depends on: T-009
- Reuses: a regra já existente de `/api/v1/tenants` e `/api/v1/auth/`; o aviso de Nginx com barra no fim (`location /api/v1/users/`) para não repetir o 301 em rota sem barra (ADR-12).
- Done when: o texto da regra está no Alinhamento, diz que o prefixo `/api/v1/platform/` termina com barra e que `/api/v1/economic-groups` é caminho exato sem barra final; a infraestrutura confirma na issue que aplicou nos dois gateways; um `POST` sem token a cada rota nova responde 401 `ERR-AUTH-002` vindo do serviço (não 404 do gateway), conferido pela equipe.
- Tests: —
- Repo: identity-service
- Gate: confirmação final da pessoa registrada no `STATE.md` antes do pedido; nenhum IP, host interno nem segredo no texto (G3).
- Status: todo

### T-017 — Documentação do procedimento em duas rodadas e das variáveis das contas de serviço
- What: documentar a operação completa em duas rodadas (rodada 1: admin e carga pela API; rodada 2: contas de serviço na subida), as variáveis `SERVICE_ACCOUNT_BOOTSTRAP_<n>_*`, a remoção das variáveis e o pedido de `REVOKE` depois do uso.
- Where: `README.md` (seção das contas de serviço na subida, ao lado da do primeiro admin); `docker-compose.yml` (variáveis comentadas, sem valor, com aspas simples para o `$` do hash); `Docs/Alinhamento-Respostas-Equipes.md` (procedimento resumido e o que outras equipes recebem: `client_id` e tenant das contas, nunca o segredo); `Docs/Especificacao-Melhorias-Pos-MVP.md` §6D (tarefas marcadas).
- Satisfies: AC-009.1 (registro do que a carga cobre e de como as contas de serviço entram, `[manual]`); infra — operação da T-014 e da T-018.
- Depends on: T-012, T-015
- Reuses: a seção do primeiro admin escrita na T-012; ADR-15 §8; adenda §6D.1.
- Done when: o procedimento lista, na ordem, (1) variáveis do admin e subida, (2) carga pela API, guardando os ids reais, (3) variáveis das contas com os ids reais de tenant e de papel e reinício, (4) conferência pelo `POST /api/v1/auth/token`, (5) remoção de todas as variáveis, (6) pedido do `REVOKE INSERT, UPDATE ON usuarios.service_account FROM svc_usuarios` aos DBAs; explica que, sem permissão ou com uma role que ignora a RLS (VPS e compose local), a rotina só registra o desfecho e o serviço sobe; diz que só o ambiente "integracao" recebe as variáveis; não contém nenhum valor real.
- Tests: —
- Repo: identity-service
- Gate: revisão do diff (G3); nenhum dos 23 arquivos de `spec.sha256` alterado (`git diff --quiet HEAD -- <os 23 caminhos>`).
- Status: done

### T-018 — Operação, rodada 2: contas de serviço, remoção das variáveis, ids publicados e pedido do `REVOKE` (equipe; SÓ DEPOIS DA CONFIRMAÇÃO FINAL DA PESSOA)
- What: com os ids reais da rodada 1, criar as 2 contas de serviço (`order-service` e `catalog-service`) pela rotina da T-015, remover todas as variáveis, publicar os ids no Alinhamento e fazer aos DBAs o pedido único do `REVOKE`. **Tarefa de operação, não de código; executada pela equipe (D-35).**
- Where: ambiente "integracao" da AWS (mesmo mecanismo da T-014); `Docs/Alinhamento-Respostas-Equipes.md` (ids publicados); BDSD#3 (pedido aos DBAs); `.aracne/spec/STATE.md` (registro sem valores).
- Satisfies: infra — D-35 (contas de serviço da carga) e fechamento do risco aceito do `WITH CHECK` (ADR-15 §7 e §8).
- Depends on: T-014
- Reuses: o procedimento da T-017; o `hash-password` (T-002); os ids reais do arquivo de estado da carga (T-014); os ids fixos dos 4 papéis do `InitialCreate`.
- Done when: (1) a equipe gera os 2 segredos aleatórios longos e os hashes com `hash-password`, e guarda os segredos só no arquivo local fora do repositório; (2) as variáveis `SERVICE_ACCOUNT_BOOTSTRAP_1_*` e `SERVICE_ACCOUNT_BOOTSTRAP_2_*` (ids reais de tenant e de papel) são injetadas no `usuarios-service` do "integracao" e o serviço é reiniciado; (3) o log mostra `criada` para os dois `client_id` e o `POST /api/v1/auth/token` com cada segredo emite token; (4) todas as variáveis de bootstrap (admin e contas) são removidas e o serviço sobe sem elas; (5) os ids reais (grupo, tenants e `client_id` das contas) são publicados em `Docs/Alinhamento-Respostas-Equipes.md`, sem segredo, hash nem dado pessoal; (6) o pedido do `REVOKE INSERT, UPDATE ON usuarios.service_account FROM svc_usuarios` é publicado na BDSD#3, como pedido único que não trava a entrega, e o resultado é acompanhado no `STATE.md`.
- Tests: —
- Repo: identity-service
- Gate: confirmação final da pessoa registrada no `STATE.md`; cada passo registrado sem valores; nenhum segredo, hash real ou dado pessoal em arquivo versionado, issue ou mensagem (G3).
- Status: todo
- Restrições: **nenhum SQL direto em produção:** as contas nascem pela rotina da T-015, e o `REVOKE` é pedido aos DBAs, nunca aplicado pela equipe. Se a rotina registrar "sem permissão", "role ignora a RLS" ou "já existe, possivelmente noutro tenant", parar e avisar o Maestro, sem confirmar o passo (3): as contas não foram criadas como esperado.

---

## Provas

- Build: `dotnet build --warnaserror`
- AC-001.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_1_"`
- AC-001.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_2_"`
- AC-001.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_3_"`
- AC-001.4 [unit]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_4_"`
- AC-001.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_5_"`
- AC-001.6 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_6_"`
- AC-002.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_1_"`
- AC-002.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_2_"`
- AC-002.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_3_"`
- AC-002.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_4_"`
- AC-003.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_1_"`
- AC-003.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_2_"`
- AC-004.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_1_"`
- AC-004.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_2_"`
- AC-004.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_3_"`
- AC-004.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_4_"`
- AC-005.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_1_"`
- AC-005.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_2_"`
- AC-005.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_3_"`
- AC-005.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_4_"`
- AC-006.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_1_"`
- AC-006.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_2_"`
- AC-006.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_3_"`
- AC-006.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_4_"`
- AC-007.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_2_"`
- AC-007.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_3_"`
- AC-007.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_4_"`
- AC-008.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_008_1_"`
- AC-011.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_011_1_"`
- AC-011.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_011_2_"`
- AC-011.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_011_3_"`
- AC-011.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_011_4_"`
- AC-011.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_011_5_"`
- AC-011.6 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_011_6_"`
- AC-012.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_012_1_"`
- AC-012.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_012_2_"`
- AC-012.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_012_3_"`
- AC-012.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_012_4_"`
- AC-012.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_012_5_"`
- AC-012.6 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_012_6_"`
- AC-013.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_013_1_"`
- AC-013.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_013_2_"`
- AC-013.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_013_3_"`

## Cobertura AC → tarefa (conferência)

Os ACs `[manual]` não têm linha em `## Provas`; são verificados por checklist de revisão nas T-011 e T-012: AC-007.1, AC-007.5, AC-007.6, AC-007.7, AC-009.1, AC-010.1, AC-010.2, AC-010.3.

| AC | Implementa | Prova | Tag |
|---|---|---|---|
| AC-001.1, .2, .3, .5 | T-004 | T-004 | [e2e] |
| AC-001.4 | T-003 | T-003 | [unit] |
| AC-001.6 | T-006 | T-006 | [e2e] |
| AC-002.1, .2, .4 | T-004 | T-004 | [e2e] |
| AC-002.3 | T-005 | T-005 | [e2e] |
| AC-003.1, .2 | T-004 | T-004 | [e2e] |
| AC-004.1 | T-005 | T-005 | [e2e] |
| AC-004.2, .3, .4 | T-004 | T-004 | [e2e] |
| AC-005.1, .2 | T-004 | T-004 | [e2e] |
| AC-005.3, .4 | T-005 | T-005 | [e2e] |
| AC-006.1 a .4 | T-005 (com T-002 e T-003) | T-005 | [e2e] |
| AC-007.1, .5, .6, .7 | T-011 | T-011 | [manual] |
| AC-007.2, .3, .4 | T-010 | T-010 | [e2e] |
| AC-008.1 | T-006 | T-006 | [e2e] |
| AC-009.1 | T-012 e T-017 | T-012, T-017 | [manual] |
| AC-010.1, .2, .3 | T-012 (execução real na T-014) | T-012 | [manual] |
| AC-011.1 a .6 | T-006 | T-006 | [e2e] |
| AC-012.1 a .6 | T-007 | T-007 | [e2e] |
| AC-013.1 a .3 | T-008 | T-008 | [e2e] |

Infra sem AC próprio: T-001 (linha de base), T-002 (analisador e subcomando), T-009 (OpenAPI), T-013 (fecho), T-015 (contas de serviço na subida, D-35, testes `T015_*`), T-017 (procedimento em duas rodadas), T-014, T-016 e T-018 (operação e pedidos).

---

## Rastreabilidade

- **Consome:** PRD `002-bootstrap-admin-api` (REQ-001 a REQ-013, AC-001.1 a AC-013.3; REQ-011 a REQ-013 acrescentados nesta tarefa por decisão do ADR-15 §7); ADR-15 (§2, §7 e §8); decisões D-32, D-33, D-34 e D-35; adenda §6D e §6D.1; ADR-10, ADR-12.
- **Emite:** T-001 a T-018 (na C-045, a T-015 deixou de ser o pedido de SQL aos DBAs e passou a ser a rotina de subida das contas de serviço; entraram a T-017 e a T-018), o mapa AC → tarefa e a lista de provas. Os IDs REQ e AC do PRD são reutilizados **verbatim**; nenhum foi renumerado nem dividido.

## Constitution check

Sem `constitution.md`. Princípios aplicados e verificados nos gates: nenhuma migração e nenhum DDL (T-004, T-006, T-007); ADR-10 (M-04 passa a escrever `economic_group`; M-01 continua único escritor de `user_account`); nenhum arquivo do `spec.sha256` alterado (T-012, T-013); nenhum evento novo nem alterado; catálogo de erros sem código novo; nenhum segredo, hash real, senha ou dado pessoal em arquivo versionado (T-002, T-011, T-012, T-017, T-018); nenhum SQL direto em produção (as contas de serviço nascem pela rotina da T-015; o `REVOKE` é pedido aos DBAs na T-018). **Exceção declarada e aceita pela pessoa (D-35):** a T-015 grava `service_account` com a role de login, fora da `identity_app`, só na subida, só no ambiente "integracao" e limitada ao tenant da conta; o risco do `WITH CHECK` fica aberto até o `REVOKE` da T-018.

## Pendências fora das tarefas

- **D-5 decidida (D-34):** a permissão `produtos:criar` no `BUYER_OPERATOR` fica fora desta UT; nenhuma mudança de papel. Registrada na T-012.
- **Q-185:** o mecanismo de injeção das variáveis na AWS é descoberto pela equipe no passo 1 da T-014.
- **Prefixos novos nos gateways:** `/api/v1/economic-groups` e `/api/v1/platform/` precisam de regra no Nginx da VPS e no ALB ou gateway da AWS; virou a T-016 (pedido à infraestrutura pela equipe). Sem isso as rotas novas não chegam ao serviço fora do contêiner.
- **Risco aceito (D-35):** a política `p_service_account_isolation` sem `WITH CHECK` próprio (ADR-15 §7 e §8); usado de propósito pela T-015 e fechado pelo pedido de `REVOKE` da T-018.

## Próximo passo

1. Uma pessoa lê este texto e dá o sim; só então a linha `**Aprovado**` é preenchida (o agente não a escreve por inferência).
2. Rodar `/analyze --execute` na pasta da feature (PRD, ADR e `tasks.md` juntos, numa cópia fora do repositório).
3. Executar T-001 a T-013, a T-015 e a T-017, um commit por tarefa, sem coassinatura de agente. A T-014, a T-016 e a T-018 são executadas pela equipe só depois da confirmação final da pessoa (D-35).
4. `proofs.py` ao final e `/eval`.
