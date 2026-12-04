# Tarefas — NEW-08 Cadastro de usuário (feature `001-cadastro-usuario`, UT-6-07)

**Aprovado**: aprovado pela pessoa em 2026-12-03

> **Origem:** TDD (`.aracne/spec/001-cadastro-usuario/tdd.md`: §4 solução, §5 mapa, §7 testes, §11 fases, §12 G2), ADR-12 (`adr-012.md`), RFC-001 (`rfc-001.md`) e a §6A de `Docs/Especificacao-Melhorias-Pos-MVP.md` (RN-NEW08.1 a .11, CA-NEW08.1 a .21). Conferência de consistência entre §6A, ADR-12 e TDD feita antes de fechar este arquivo (ver "Consistência" no fim).
> **Branch sugerida:** `feat/ma/cadastro-usuario` (padrão `<tipo>/ma/<texto>`, D-27). **Commits e PR sem coassinatura de agente** (sem `Co-Authored-By`, sem "Generated with"). Push só com pedido explícito.
> **Dono sugerido:** todas as tarefas são de back-end (.NET), com o desenvolvedor back-end (Faraday); a T-011 é só documentação e `catalog.js`, no mesmo dono.
> **Dimensionamento:** 12 tarefas, pequenas e revisáveis, para **um** desenvolvedor back-end (Faraday), em sequência (sem paralelismo). Um commit por tarefa; lote sequencial de até ~7 se for delegar.
> **Tags de teste (TDD §5):** `[e2e]` = integração HTTP em `tests/IdentityService.Tests` contra PostgreSQL e Redis reais (Testcontainers); `[unit]` = sem infraestrutura. O projeto não usa `REQ-nnn`: "REQ" aqui é a `RN-NEW08.x` e "AC" é o `CA-NEW08.x`.
> **Nomes dos testes:** começam pelo ID do CA (`CA_NEW08_1_...`, `CA_NEW08_3b_...`). O `_` depois do número evita que `CA_NEW08_1_` pegue `CA_NEW08_10_`. Previsão do TDD: cerca de 36 testes novos.
> **Sem `constitution.md`.** Princípios aplicados nos gates: ADR-10 (cada tabela só é escrita pelo dono), spec congelada intacta (nenhum dos 23 arquivos de `Etapa2/spec-v2/spec.sha256`), catálogo de erros reaproveitado com a única exceção `ERR-AUTH-011`, `InitialCreate` e `AddServiceAccount` intocadas, sem `UPDATE`/`DELETE` em `auth_audit_log` (PRS-19), nenhuma senha, e-mail ou nome em auditoria, evento, log ou span.
> **Gate padrão** (citado abaixo): `dotnet build --warnaserror` limpo e `dotnet test` verde para os testes da tarefa **e** para os existentes (nenhum teste enfraquecido, apagado ou pulado).

## Repositórios

- identity-service: `.`

## Ordem e dependências

```
T-001 → T-002 → T-003 → T-004 → T-005 → T-006 → T-007 → T-008 → T-009 → T-010 → T-011 → T-012
(ordem de execução, uma por vez. Dependências reais, que prevalecem: T-002←T-001; T-003←T-002; T-004←T-003; T-005←T-004; T-006←T-005; T-007←T-003,T-004; T-008←T-007; T-009←T-006,T-008; T-010←T-009; T-011←T-010; T-012←T-011)
```

| Fase do TDD | Tarefas |
|---|---|
| 1 Esquema | T-001, T-002 |
| 2 Refatorações | T-003 |
| 3 M-01 | T-004, T-005, T-006 |
| 4 M-14 e 5 M-05 | T-007, T-008, T-009 |
| 6 Documentação da API e 7 G2 | T-010, T-011, T-012 |

---

### T-001 — Linha de base, branch e modelo de dados
- What: criar a branch, rodar a suíte inteira e anotar o total real de testes; acrescentar os três tipos novos ao enum de auditoria (só código; o CHECK do banco muda na T-002).
- Where: `.aracne/spec/STATE.md` (registro do total); `AuditEventType` em `src/IdentityService/Modules/M00Transversal/Audit/`.
- Satisfies: infra — linha de base que a T-012 compara; o enum é pré-requisito da RN-NEW08.6.
- Depends on: —
- Reuses: comandos do G1 em `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` §2.4; o mapeamento atual de `user_account` e o padrão de CHECK nomeado do `M11Esquema`. Limpar `ASPNETCORE_HTTP_PORTS` antes de testar (`Alinhamento-Respostas-Equipes.md` §3.3).
- Done when: a suíte está verde no commit base e o total (unitários + aceitação) está anotado no `STATE.md` com o hash (o cartão fala em 477, o Guia ainda diz 462: anotar a diferença); o enum tem `USER_CREATED`, `PASSWORD_CHANGED` e `TEMP_PASSWORD_REISSUED`; compila e a suíte existente continua verde. **Nada do modelo de `user_account` muda aqui:** mapear colunas sem migração derrubaria a suíte (o EF pediria colunas inexistentes).
- Tests: —
- Repo: identity-service
- Gate: Gate padrão.
- Status: done
- Restrições: nenhum e-mail, nome ou senha novo em `auth_audit_log`.

### T-002 — Modelo, migração `AddUserProvisioning` e script idempotente para os DBAs
- What: mapear as duas colunas e o CHECK na entidade `user_account` e gerar, **na mesma tarefa**, a migração EF única `AddUserProvisioning` (o snapshot sai gerado pelo EF), e entregar o script idempotente para os DBAs da AWS, com os testes de migração e de idempotência.
- Where: `src/IdentityService/Modules/M11Esquema/Persistence/` (entidade `UserAccount` e configuração EF); `src/IdentityService/Modules/M11Esquema/Persistence/Migrations/` (migração e snapshot); `Docs/DDL-AWS-AddUserProvisioning.sql` (novo); `tests/IdentityService.Tests/M05CadastroUsuarioTests.cs` (criar o arquivo).
- Satisfies: RN-NEW08.10; CA-NEW08.15.
- Depends on: T-001
- Reuses: padrão da `AddServiceAccount` (`DropCheckConstraint` + `AddCheckConstraint`, `Down` repondo a lista anterior); DDL de referência do TDD §4.6; `dotnet ef migrations script AddServiceAccount AddUserProvisioning --idempotent`; `TestcontainersFixture`.
- Done when: modelo, migração e snapshot entram no mesmo commit, com o snapshot **gerado por `dotnet ef migrations add`, nunca editado à mão** (por isso modelo e migração não podem ser separados: o EF compara o modelo com o snapshot anterior); a migração aplica em base que já tem as anteriores e dados; existem as colunas, os CHECKs novos e o `GROUP_MANAGER` tem `usuario:criar` no array ordenado; `git diff` sem mudança em `InitialCreate` e `AddServiceAccount`; o script existe, roda em uma transação, não cria `identity_app` nem faz `GRANT`, e rodá-lo duas vezes termina sem erro e sem diferença de esquema; o ID e a versão do EF no histórico são os reais.
- Tests: [e2e] `CA_NEW08_15_Migracao_AplicaEmBaseExistenteEConcedePermissao`; [e2e] `CA_NEW08_15b_ScriptDba_EhIdempotente`
- Repo: identity-service
- Gate: Gate padrão; revisão do diff para G3 (sem nome de organização privada nem infraestrutura privada).
- Status: todo
- Restrições: colunas `must_change_password BOOLEAN NOT NULL DEFAULT false` e `temporary_password_expires_at TIMESTAMPTZ NULL`; CHECK `ck_user_account_temporary_password`: `must_change_password = (temporary_password_expires_at IS NOT NULL)`; snake_case no banco. `GROUP_MANAGER` (id `01900000-0000-7000-8000-000000000004`) em ordem alfabética: `{mapa:visualizar,membro:listar,membro:vincular,tenant:criar,tenant:listar,usuario:criar,usuario:suspender}`; `UPDATE` idempotente (`WHERE NOT ('usuario:criar' = ANY(permissions))`). `event_type` aceita 16 valores: `LOGIN_SUCCESS`, `LOGIN_FAILED`, `USER_LOCKED`, `CONTEXT_SWITCHED`, `TOKEN_REFRESHED`, `TOKEN_REUSE_DETECTED`, `LOGOUT`, `IMPERSONATION_STARTED`, `TENANT_CREATED`, `MEMBER_ADDED`, `TENANT_STATUS_CHANGED`, `USER_STATUS_CHANGED`, `SERVICE_TOKEN_ISSUED`, `USER_CREATED`, `PASSWORD_CHANGED`, `TEMP_PASSWORD_REISSUED`. `topic` aceita 5: os 4 atuais mais `usuario_cadastrado`. Script sem qualificar nomes (roda no `search_path` do `DB_SCHEMA`), com `DROP CONSTRAINT IF EXISTS`, `ADD COLUMN IF NOT EXISTS` e `INSERT ... ON CONFLICT DO NOTHING` no `__EFMigrationsHistory`. `seed-demo.sql` não muda. Nenhum `GRANT` novo.

### T-003 — Refatorações sem mudar comportamento (EP-07 e login)
- What: extrair do `AddMemberEndpoint` a leitura estrita do JSON de vínculo e as checagens de `role_ids`, `is_owner`, `can_view_group` e RN-72 a RN-74 para um componente do M-05; extrair do `LoginEndpoint` a rotina de falha de credencial (contador e bloqueio na 5.ª falha) para um componente do M-01.
- Where: `src/IdentityService/Modules/M05Membros/` (`AddMemberEndpoint.cs` e componente novo); `src/IdentityService/Modules/M01Login/` (`LoginEndpoint.cs` e componente novo).
- Satisfies: infra — o EP-15 reaproveita a validação do EP-07 (RN-NEW08.1) e o EP-16 compartilha o bloqueio do login (CA-NEW08.12); TDD §4.1 e risco R1.
- Depends on: T-002
- Reuses: o código atual dos dois endpoints; nenhuma regra nova.
- Done when: `M05MembrosTests` e `M01LoginTests` passam **sem nenhuma alteração** nos arquivos de teste, e o `git diff` dos dois endpoints só move código (mesmas respostas e mesma ordem de avaliação).
- Tests: [e2e] suíte existente `M05MembrosTests` e `M01LoginTests`
- Repo: identity-service
- Gate: Gate padrão, com os dois arquivos de teste intactos e verdes.
- Status: todo
- Restrições: contrato do EP-07 inalterado (4 chaves exatas, erros e ordem atuais). Rotina de falha: na 5.ª falha, `LOCKED` por 900 s, `denylist:user`, revogação das famílias, EV-03 e `USER_LOCKED`. `LOGIN_FAILED` continua com `metadata = {}` (ENT-09 congelada).

### T-004 — Gerador de senha temporária, TTL e IF-02.2 / IF-02.3 (M-01)
- What: criar o gerador de senha temporária (uma estratégia por `credential_mode`), a leitura do TTL com `TEMP_PASSWORD_TTL_HOURS` e as operações `CreateUserAccount` (IF-02.2) e `ReissueTemporaryPassword` (IF-02.3) do M-01.
- Where: `src/IdentityService/Modules/M01Login/` (gerador, TTL, implementação, `ModuleRegistration.cs`) e `src/IdentityService/Modules/M01Login/Interface/` (contratos); testes em `tests/IdentityService.Tests/M01TrocaSenhaTests.cs` (criar o arquivo).
- Satisfies: RN-NEW08.1, RN-NEW08.2, RN-NEW08.4, RN-NEW08.5, RN-NEW08.11; base de CA-NEW08.1, .16, .17, .18; Q-177 (72 h por padrão).
- Depends on: T-003
- Reuses: `PasswordHasher` e a política de senha do login (12 a 128 caracteres, 4 classes); `UserAccountStatusWriter` como modelo de interface de escrita do M-01; padrão da IF-12 (grava na transação do chamador); `RandomNumberGenerator`.
- Done when: 1000 senhas geradas cumprem a política, têm 20 caracteres e não se repetem; sem a variável o TTL é 72 h; `TEMP_PASSWORD_TTL_HOURS=24` dá 24 h; `0`, `169` ou `abc` impedem a aplicação de subir; as duas IF compilam e o M-05 as enxerga só pela interface (ADR-10). O comportamento das IF é provado pelos testes das T-008 e T-009.
- Tests: [unit] `NEW08_GeradorSenhaTemporaria_CumprePoliticaEVaria`; [e2e] `NEW08_TtlSenhaTemporaria_PadraoOverrideEValorInvalido`
- Repo: identity-service
- Gate: Gate padrão; ADR-10.
- Status: todo
- Restrições: gerador: 20 caracteres de alfabeto sem ambíguos, ao menos 1 maiúscula, 1 minúscula, 1 dígito e 1 especial de um conjunto seguro (sem aspas, barra invertida nem espaço), posições embaralhadas, ~120 bits; `credential_mode` desconhecido → `ArgumentException`. TTL: inteiro de 1 a 168; ausente → 72; presente e inválido → falha ao subir. IF-02.2 recebe e-mail normalizado, nome aparado e `credential_mode`; adiciona ao contexto **sem gravar nem commitar**: `id` UUIDv7, `status = ACTIVE`, `platform_role = NONE`, `failed_login_attempts = 0`, `must_change_password = true`, `temporary_password_expires_at = agora + TTL`, hash Argon2id; devolve `user_id`, senha em claro (só em memória) e validade; unicidade pelo índice (corrida → `23505` → 409 global). IF-02.3: atualização condicional (compare-and-set) só se `must_change_password = true` e `status ≠ SUSPENDED`; grava novo hash, nova validade (agora + TTL), `failed_login_attempts = 0`, `status = ACTIVE` e `locked_until = NULL` se estava `LOCKED`, `updated_at`; saída `Ok`, `NotPending`, `Suspended` ou `NotFound`; fora do `Ok` nada muda. A senha nunca vai para log, auditoria, evento nem span.

### T-005 — `ERR-AUTH-011` e ajuste do login (EP-01)
- What: acrescentar `ERR-AUTH-011` ao catálogo e fazer o login tratar conta com troca pendente: 403 `ERR-AUTH-011` sem token (senha temporária válida) ou 401 `ERR-AUTH-001` (vencida).
- Where: `src/IdentityService/Modules/M00Transversal/Errors/` (catálogo); `src/IdentityService/Modules/M01Login/LoginEndpoint.cs`; testes em `tests/IdentityService.Tests/M01TrocaSenhaTests.cs`.
- Satisfies: RN-NEW08.9; CA-NEW08.10.
- Depends on: T-004
- Reuses: ordem atual de verificações do login e a rotina extraída na T-003. **Os testes criam a conta com troca pendente chamando a IF-02.2 direto (serviço resolvido da injeção de dependência, em transação própria do teste) ou por SQL na fixture:** o EP-15 só existe na T-007 e não deve ser antecipado.
- Done when: a verificação roda **depois** de "senha certa e `SUSPENDED` → 403 `ERR-AUTH-004`" e **antes** de zerar o contador e emitir a sessão; nenhuma família nem token é criada nos dois casos; conta com `must_change_password = false` se comporta como hoje.
- Tests: [e2e] `CA_NEW08_10_Login_SenhaTemporariaValida403Err011_Vencida401`; [e2e] `CA_NEW08_10b_Login_ContaLockedOuSuspensaComTrocaPendente_ErroDoEstado`; [e2e] `NEW08_Login_ContaSemTrocaPendente_ComportamentoInalterado`; [e2e] `NEW08_LoginFailed_MetadataContinuaVazio`
- Repo: identity-service
- Gate: Gate padrão, com `M01LoginTests` inalterado e verde.
- Status: todo
- Restrições: `ERR-AUTH-011` → 403, título "Troca de palavra-passe obrigatória", RFC 9457 com `code` e `correlation_id`. Vencida: `LOGIN_FAILED` com `metadata = {}`, 401 `ERR-AUTH-001`, contador **não** incrementado. Válida: contador zerado, `LOGIN_FAILED` com `metadata = {}`, 403 `ERR-AUTH-011`, auto-contexto (QW-01) nem avaliado. `LOCKED` dentro do prazo → 401; `SUSPENDED` com senha certa → 403 `ERR-AUTH-004`.

### T-006 — EP-16 `POST /api/v1/auth/change-password`
- What: criar o endpoint de troca de senha obrigatória no M-01 e incluí-lo na lista de rotas anônimas do middleware.
- Where: `src/IdentityService/Modules/M01Login/` (endpoint e registro); middleware de autenticação em `src/IdentityService/Modules/M00Transversal/Middleware/`; testes em `tests/IdentityService.Tests/M01TrocaSenhaTests.cs`.
- Satisfies: RN-NEW08.6; CA-NEW08.11, .12, .14 (parte `PASSWORD_CHANGED`).
- Depends on: T-005
- Reuses: validação de e-mail e política do login; rotina de falha da T-003; contas com troca pendente criadas nos testes pela IF-02.2 direto (como na T-005), sem depender do EP-15; hash fictício do login; IF-01.4 (`RevokeByUserAsync`); como o EP-01 e o EP-12 ignoram `Authorization`.
- Done when: o fluxo completo funciona (conta com troca pendente → trocar → login autentica); a senha temporária deixa de valer; as famílias do usuário são revogadas; senha atual errada conta no bloqueio de 5 falhas; conta sem troca pendente ou senha vencida → 401 sem incrementar o contador; a troca grava `PASSWORD_CHANGED` sem dado pessoal.
- Tests: [e2e] `CA_NEW08_11_Ep16_Troca204_LoginSeguinteAutentica_TemporariaDeixaDeValer`; [e2e] `CA_NEW08_12_Ep16_SenhaAtualErrada401ContaNoBloqueio_ContaSemTroca401`; [e2e] `CA_NEW08_14b_Ep16_GravaPasswordChangedSemDadosPessoais`; [e2e] `NEW08_Ep16_NovaSenhaIgualAtualOuForaDaPolitica_422`; [e2e] `NEW08_Ep16_EmailInexistente_401Indistinguivel`; [e2e] `NEW08_Ep16_IgnoraAuthorizationInvalido`; [e2e] `NEW08_Ep16_ReemissaoConcorrente_401SemTrocar`; [e2e] `NEW08_Ep16_SenhaCertaSemTrocaPendente_401NaoIncrementaContador`
- Repo: identity-service
- Gate: Gate padrão, com `M01LoginTests` e `M00TransversalTests` verdes.
- Status: todo
- Restrições: pedido com exatamente `email`, `current_password`, `new_password` (strings não nulas; chave extra ou ausente → 400 `ERR-VAL-001`). Resposta `204`, `Cache-Control: no-store`, sem corpo. Ordem (TDD §4.3): rota → tamanho/tipo → JSON e chaves (400) → formato (422 `ERR-VAL-003`, inclusive `new_password` igual a `current_password`, comparado antes de consultar o banco) → busca por e-mail normalizado (inexistente: hash fictício, `LOGIN_FAILED`, 401 `ERR-AUTH-001`) → `LOCKED` no prazo (401) → senha atual errada (rotina de falha; suspensa com senha errada → 401 sem mexer no contador) → senha certa e `SUSPENDED` → 403 `ERR-AUTH-004` → sem troca pendente (401, sem incrementar) → senha temporária vencida (401) → transação com atualização condicional pelo `id` e pelo **mesmo `password_hash` lido** (0 linhas → 401 `ERR-AUTH-001`). A atualização grava novo hash, `must_change_password = false`, `temporary_password_expires_at = NULL`, `failed_login_attempts = 0`, `updated_at`; depois IF-01.4 (todas as famílias), `PASSWORD_CHANGED` e commit. Sem `denylist:user`. `LOGIN_FAILED` com `metadata = {}`. Nova senha cumpre a política (12 a 128, 4 classes).

### T-007 — IF-07.6 / EV-05 e EP-15 `POST /api/v1/tenants/{tenant_id}/users`: cadastro e autorização
- What: acrescentar ao M-14 a operação `EnqueueUserCreated` (IF-07.6, tópico `usuario_cadastrado`) e criar o endpoint de cadastro no M-05, com C15, `AuthorizeTenantWrite`, validações de tenant, papéis e escopos e a transação única (conta, vínculo, papéis, auditoria, evento).
- Where: `src/IdentityService/Modules/M14Eventos/` (`EventOutbox.cs`, `Interface/`); `src/IdentityService/Modules/M05Membros/` (endpoint novo e `ModuleRegistration.cs`); testes em `tests/IdentityService.Tests/M05CadastroUsuarioTests.cs`.
- Satisfies: RN-NEW08.1, RN-NEW08.2, RN-NEW08.7 (gravação do evento); CA-NEW08.1, .2, .3, .4, .5, .6.
- Depends on: T-004, T-003
- Reuses: validação compartilhada da T-003; `AuthorizeTenantWrite` (IF-08.2); escrita de vínculo e auditoria `MEMBER_ADDED` do EP-07; `EnqueueTenantCreated` (EV-01) como modelo da IF-07.6.
- Done when: `TENANT_ADMIN` com `usuario:criar` e `PLATFORM_ADMIN` cadastram com 201 (campos do contrato, `no-store`, `Location`, sem hash); o usuário aparece como membro com os papéis pedidos; falha ao vincular não deixa `user_account`; sem permissão, outro tenant, `BUYER` ou token com `act` → 403; sem token → 401; o EV-05 é gravado na mesma transação (a verificação do conteúdo fica na T-008).
- Tests: [e2e] `CA_NEW08_1_TenantAdminComPermissao_Cadastra201ComSenhaTemporaria`; [e2e] `CA_NEW08_2_UsuarioCriado_EhMembroComPapeisPedidos`; [e2e] `CA_NEW08_3_PapelInexistente_404ENenhumUsuarioCriado`; [e2e] `CA_NEW08_3b_EscopoInativo_422ENenhumUsuarioCriado`; [e2e] `CA_NEW08_4_PlatformAdmin_CadastraEmQualquerTenant_E404TenantInexistente`; [e2e] `CA_NEW08_5_SemPermissaoOutroTenantBuyerOuAct_403`; [e2e] `CA_NEW08_6_SemToken_401`
- Repo: identity-service
- Gate: Gate padrão, com `M05MembrosTests` e `M14EventosTests` verdes e sem mudança nesses arquivos.
- Status: todo
- Restrições: `201` com `Location: /api/v1/tenants/{tenant_id}/members/{member_id}`, `Cache-Control: no-store`, `Pragma: no-cache`; corpo: `user_id`, `email`, `name`, `status = "ACTIVE"`, `platform_role = "NONE"`, `must_change_password = true`, `temporary_password`, `temporary_password_expires_at`, `member_id`, `tenant_id`, `is_owner`, `can_view_group`, `roles` (nomes em ordem ordinal), `created_at`. C15: `PLATFORM_ADMIN` **ou** (`active_scope = TENANT_ADMIN`, `usuario:criar` em `permissions`, `tenant_id` do path em `allowed_tenants`); token com `act` → 403 `ERR-CTX-007` (avaliado primeiro); `view_mode = NONE` sem `PLATFORM_ADMIN` → 403 `ERR-CTX-007`. Ordem (TDD §4.3): rota → corpo → JWT (401 `ERR-AUTH-002`) → denylist → JSON/chaves/UUID → `role_ids` → e-mail (422) → autorização (+ `AuthorizeTenantWrite` antes da primeira consulta) → tenant e papéis (404 `ERR-CTX-008`) → e-mail único (409) → escopos (422 `ERR-CTX-006`) → transação: IF-02.2, `tenant_member`, `member_role`, `USER_CREATED`, `MEMBER_ADDED`, IF-07.6, commit; qualquer falha desfaz tudo. EV-05: `event_id`, `user_id`, `tenant_id`, `group_id`, `created_by_user_id`, `created_at` (ISO 8601 UTC), cada um em snake_case e camelCase, chave da mensagem `user_id`, headers comuns (`40` §6) e `context_jws` do chamador; **sem e-mail, nome, senha nem papéis**.

### T-008 — EP-15: validação do corpo, e-mail repetido, evento e auditoria
- What: fechar o EP-15 com os testes e ajustes de validação do corpo (campos proibidos, `EMAIL_INVITE`, limites de `name`), e-mail repetido e malformado, e a verificação do EV-05 e da auditoria do cadastro.
- Where: `src/IdentityService/Modules/M05Membros/` (ajustes no endpoint, só se um teste apontar lacuna); testes em `tests/IdentityService.Tests/M05CadastroUsuarioTests.cs`.
- Satisfies: RN-NEW08.2, RN-NEW08.3, RN-NEW08.5, RN-NEW08.6, RN-NEW08.7; CA-NEW08.7, .8, .9, .13, .14 (parte `USER_CREATED` e `MEMBER_ADDED`).
- Depends on: T-007
- Reuses: tratamento global de `23505` → 409 `ERR-CTX-005`; leitura estrita de JSON do EP-07.
- Done when: os testes abaixo passam; nenhum cadastro inválido cria `user_account`; o EV-05 aparece na Outbox com `context_jws` válido e sem dado pessoal; a auditoria não leva e-mail, nome nem senha em `metadata`.
- Tests: [e2e] `CA_NEW08_7_EmailRepetidoComMaiusculas_409`; [e2e] `CA_NEW08_8_EmailMalformado_422`; [e2e] `CA_NEW08_9_CamposProibidosModoConviteNomeForaDosLimites_400`; [e2e] `CA_NEW08_13_Cadastro_GravaEv05ComContextJwsSemDadosPessoais`; [e2e] `CA_NEW08_14a_Cadastro_GravaUserCreatedEMemberAddedSemDadosPessoais`
- Repo: identity-service
- Gate: Gate padrão.
- Status: todo
- Restrições: `email` após `trim`: 5 a 320 caracteres, endereço válido e igual ao interpretado, normalizado para minúsculas (PRS-11); inválido → 422 `ERR-VAL-003`. `name`: 2 a 160 após `trim`, gravado aparado; fora disso → 400 `ERR-VAL-001`. `credential_mode`: só `TEMPORARY_PASSWORD`; `EMAIL_INVITE` ou outro → 400 `ERR-VAL-001`. `role_ids`: 1 a 10 UUID distintos. Sem chaves extras, duplicadas ou nulas e sem `\0`; `platform_role`, `status` e `password` → 400 `ERR-VAL-001`. E-mail já cadastrado (inclusive com maiúsculas) → 409 `ERR-CTX-005`.

### T-009 — EP-17 `POST /api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password` com C17
- What: criar o endpoint de reemissão da senha temporária no M-05, com C15, a condição C17 (todos os vínculos do alvo no mesmo grupo, lidos sob bypass) e auditoria `TEMP_PASSWORD_REISSUED`.
- Where: `src/IdentityService/Modules/M05Membros/` (endpoint novo e registro); testes em `tests/IdentityService.Tests/M05CadastroUsuarioTests.cs`.
- Satisfies: RN-NEW08.6, RN-NEW08.11; CA-NEW08.16, .17, .18, .19, .20, .21.
- Depends on: T-008, T-006
- Reuses: autorização C15 do EP-15; `ExecuteWithBypassAsync` (IF-11.3), como faz a IF-12.2; IF-02.3 (T-004); respostas de existência do `40` §5 (consequência 2).
- Done when: a reemissão devolve nova senha por 200, válida 72 h a partir da reemissão; a antiga deixa de valer no login e no EP-16; conta sem troca pendente ou suspensa → 403 sem mudar nada; alvo com vínculo em outro grupo → 403 para os dois `TENANT_ADMIN` e 200 para `PLATFORM_ADMIN`; conta `LOCKED` com C17 satisfeita volta a `ACTIVE`; conta `LOCKED` com vínculo em outro grupo continua `LOCKED`.
- Tests: [e2e] `CA_NEW08_16_Reemissao_TenantAdminEPlatformAdmin_200NovaSenha72h`; [e2e] `CA_NEW08_17_Reemissao_InvalidaSenhaAnteriorNoLoginENoEp16`; [e2e] `CA_NEW08_18_Reemissao_ContaSemTrocaPendenteOuSuspensa_403NadaMuda`; [e2e] `CA_NEW08_19_Reemissao_SemPermissaoOutroTenantAct_403_SemToken_401`; [e2e] `CA_NEW08_20_Reemissao_PessoaComVinculoEmOutroGrupo_403ParaAdmins_200PlatformAdmin`; [e2e] `CA_NEW08_21_Reemissao_ContaLockedComVinculoEmOutroGrupo_403ContinuaLocked`; [e2e] `NEW08_Reemissao_ContaLockedDoProprioGrupo_VoltaActive`; [e2e] `NEW08_Reemissao_Auditoria_TempPasswordReissuedSemSenha`
- Repo: identity-service
- Gate: Gate padrão.
- Status: todo
- Restrições: pedido: objeto JSON vazio `{}`; qualquer chave → 400 `ERR-VAL-001`. Resposta `200`, `Cache-Control: no-store`: `user_id`, `must_change_password = true`, `temporary_password`, `temporary_password_expires_at`. Ordem (TDD §4.3): passos 1 a 4 do EP-15 → UUIDs do path e corpo `{}` (400) → autorização (`act` → 403; `PLATFORM_ADMIN` ou C15, senão 403 `ERR-CTX-007`) → existência do tenant e do vínculo `ACTIVE` do alvo no tenant do path (faltando: 403 `ERR-CTX-007` para `TENANT_ADMIN`, 404 `ERR-CTX-008` para `PLATFORM_ADMIN`) → **C17** só para `TENANT_ADMIN` (alvo com `platform_role = NONE` e **todos** os `tenant_member` do alvo, em qualquer estado, em tenants com o mesmo `group_id` do token; leitura sob `ExecuteWithBypassAsync`; falhou → 403 `ERR-CTX-007`) → transação com IF-02.3 (`NotPending`/`Suspended` → 403 `ERR-CTX-007`; `NotFound` → 404; `Ok` → auditoria `TEMP_PASSWORD_REISSUED` com `user_id` do alvo, ator, `tenant_id`, `group_id` do tenant, e commit). Sem evento Kafka, sem `AuthorizeTenantWrite`, sem limite de taxa.

### T-010 — Fixture de aceitação, `openapi.json` e teste de deriva
- What: acrescentar `usuario:criar` ao literal do `GROUP_MANAGER` na `AcceptanceEnvironmentFixture`; acrescentar ao `openapi.json` os três paths novos com schemas e erros e o 403 `ERR-AUTH-011` no login; fazer o teste de deriva exigir os paths novos.
- Where: `tests/IdentityService.Acceptance/` (`AcceptanceEnvironmentFixture`); `src/IdentityService/Modules/M15Docs/openapi.json`; teste `CA_QW04_2` em `tests/IdentityService.Tests/M15DocsTests.cs`.
- Satisfies: gate G2 (RN-NEW08.9, RN-NEW08.11; contratos EP-15, EP-16, EP-17); infra — a aceitação não pode divergir do esquema real (TDD §4.7, risco R7).
- Depends on: T-009
- Reuses: formato dos `paths` já existentes; teste de deriva `CA_QW04_2`; o literal atual de 17 permissões da fixture.
- Done when: o literal tem 18 permissões, com `usuario:criar` entre `tenant:listar` e `usuario:suspender`, e a suíte de aceitação continua verde; `/openapi.json` lista `/api/v1/tenants/{tenant_id}/users`, `/api/v1/tenants/{tenant_id}/users/{user_id}/temporary-password` e `/api/v1/auth/change-password`; a deriva exige os três; `M15DocsTests` verde; o 403 do login cita `ERR-AUTH-011`; os três casos de 403 do EP-17 (sem permissão, sem troca pendente, vínculo em outro grupo) estão descritos.
- Tests: [e2e] `CA_QW04_2` (deriva, existente e estendido)
- Repo: identity-service
- Gate: Gate padrão, com `IdentityService.Acceptance` e `M15DocsTests` verdes.
- Status: todo
- Restrições: ordem do array do `GROUP_MANAGER`: `{mapa:visualizar,membro:listar,membro:vincular,tenant:criar,tenant:listar,usuario:criar,usuario:suspender}`. `temporary_password` só na resposta e nunca em exemplo com valor real (placeholder); respostas com senha documentam `Cache-Control: no-store`.

### T-011 — Documentos G2 completos
- What: atualizar os documentos do gate G2: Alinhamento, Guia-Consumo, Postman, `catalog.js`, README dos SDKs, documentação da variável `TEMP_PASSWORD_TTL_HOURS` e correção do `Pipeline-Acoes-Test-Page.md`.
- Where: `Docs/Alinhamento-Ecossistema-B2B.md` (EP-15, EP-16, EP-17, EV-05 para os consumidores Kafka, resposta nova do EP-01); `Docs/Alinhamento-Respostas-Equipes.md` (§3.5 e instruções do script aos DBAs); `Docs/Guia-Consumo-Testes-B2B.md` (passo novo: cadastrar → login 403 `ERR-AUTH-011` → trocar senha → login; reemissão; três casos de 403 do EP-17); `Docs/postman-collection-b2b.json` (pasta nova com EP-15, EP-16, EP-17 e testes de status); `pages/js/catalog.js` (A18 cadastrar, A19 trocar senha, A20 reemitir, no padrão da A17); `Docs/sdks/*/README.md` (só onde listarem erros do EP-01: `ERR-AUTH-011`); `README.md` e `docker-compose.yml` (variável, sem valor sensível); `Docs/Pipeline-Acoes-Test-Page.md` (trocar o `POST /api/v1/users` inexistente pelos paths reais).
- Satisfies: gate G2 (RN-NEW08.9, RN-NEW08.10, RN-NEW08.11; CA-NEW08.15 quanto às instruções do script).
- Depends on: T-010
- Reuses: seções da NEW-06 nesses documentos (§3.14 do Alinhamento, passo 7 do Guia, pasta 3.2 do Postman, ação A17).
- Done when: os documentos descrevem endpoints, evento (tópico, chave, payload sem dado pessoal), a resposta nova do login e como aplicar `Docs/DDL-AWS-AddUserProvisioning.sql`; a nota de deploy cita o efeito do rollback de código (conta com troca pendente entra sem troca forçada) e a pendência da regra do ALB para `/api/v1/tenants/*`; o Postman e o `catalog.js` têm as três ações; `TEMP_PASSWORD_TTL_HOURS` está documentada (1 a 168, padrão 72); sem nome de organização privada, infraestrutura privada, senha, chave nem dado pessoal reais.
- Tests: —
- Repo: identity-service
- Gate: JSON da coleção válido (`python -m json.tool Docs/postman-collection-b2b.json`); revisão do diff (G3); nenhum dos 23 arquivos de `spec.sha256` alterado (`git diff --quiet HEAD -- <os 23 caminhos>`).
- Status: todo

### T-012 — Fecho: suíte inteira, contagem canônica e quadro §9
- What: rodar a suíte inteira, atualizar a contagem canônica no Guia e o quadro §9 e a §6A da adenda, e registrar o estado da UT.
- Where: `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` (contagem em §2.4/Gate 1); `Docs/Especificacao-Melhorias-Pos-MVP.md` (§9: linha NEW-08 com branch, PR e testes novos; §6A.6); `Etapa2/spec-v2/90-registo.md` §12 (estado da UT-6-07).
- Satisfies: gates G1 e G2; RN-NEW08.10; verificação final de CA-NEW08.1 a .21.
- Depends on: T-011
- Reuses: formato das linhas de UT concluídas no §9 e no §12.
- Done when: `dotnet build --warnaserror` limpo e `dotnet test` 100% verde; a contagem canônica no Guia é a linha de base da T-001 (em princípio 477) mais os testes novos realmente contados (previsão do TDD: cerca de 36); o §9 mostra a NEW-08 concluída com testes novos e total; os 23 arquivos de `Etapa2/spec-v2/spec.sha256` continuam sem mudança, conferido por `git diff --quiet HEAD -- <os 23 caminhos listados no spec.sha256>` (sai 0). Não usar `sha256sum -c`: no Windows falha em todos por causa de CRLF.
- Tests: suíte inteira (G1)
- Repo: identity-service
- Gate: `dotnet build --warnaserror`, `dotnet test`, e `git diff --quiet HEAD -- <os 23 caminhos do spec.sha256>` saindo 0 (não usar `sha256sum -c`, que falha no Windows por CRLF).
- Status: todo

---

## Provas

> Cada linha usa o ID do critério como a adenda o escreve (`CA-NEW08.n`); o filtro seleciona só os testes daquele CA. O `analyze.py` do método só reconhece `REQ-nnn`, `AC-nnn.m` e `ADR-nnn`; o projeto usa `RN-NEW08.x`, `CA-NEW08.x` e `ADR-12` (congelados na adenda e no ADR). Por isso as checagens dele que dependem desses IDs (tarefa satisfaz AC, formato das provas, ADR liga a requisito) reprovam por limite de formato, não por lacuna; a cobertura foi conferida à mão na tabela abaixo. `proofs.py` também não casa estas linhas: a prova real é o `dotnet test` filtrado de cada uma.

- Build: `dotnet build --warnaserror`
- CA-NEW08.1 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_1_"`
- CA-NEW08.2 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_2_"`
- CA-NEW08.3 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_3"`
- CA-NEW08.4 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_4_"`
- CA-NEW08.5 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_5_"`
- CA-NEW08.6 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_6_"`
- CA-NEW08.7 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_7_"`
- CA-NEW08.8 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_8_"`
- CA-NEW08.9 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_9_"`
- CA-NEW08.10 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_10"`
- CA-NEW08.11 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_11_"`
- CA-NEW08.12 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_12_"`
- CA-NEW08.13 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_13_"`
- CA-NEW08.14 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_14"`
- CA-NEW08.15 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_15"`
- CA-NEW08.16 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_16_"`
- CA-NEW08.17 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_17_"`
- CA-NEW08.18 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_18_"`
- CA-NEW08.19 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_19_"`
- CA-NEW08.20 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_20_"`
- CA-NEW08.21 [e2e]: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~CA_NEW08_21_"`

---

## Cobertura CA → tarefa (conferência)

| CA | Implementa | Prova | Tag |
|---|---|---|---|
| CA-NEW08.1 | T-004, T-007 | T-007 | [e2e] ([unit] do gerador na T-004) |
| CA-NEW08.2, .3, .4, .5, .6 | T-007 | T-007 | [e2e] |
| CA-NEW08.7, .8, .9 | T-008 | T-008 | [e2e] |
| CA-NEW08.10 | T-005 | T-005 | [e2e] |
| CA-NEW08.11, .12 | T-006 | T-006 | [e2e] |
| CA-NEW08.13 | T-007 (gravação), T-008 (verificação) | T-008 | [e2e] |
| CA-NEW08.14 | T-006 (`PASSWORD_CHANGED`), T-007 (gravação de `USER_CREATED`/`MEMBER_ADDED`) | T-006, T-008 | [e2e] |
| CA-NEW08.15 | T-001, T-002 | T-002 | [e2e] |
| CA-NEW08.16 a .21 | T-004, T-009 | T-009 | [e2e] |

Infra sem CA próprio: T-001 (linha de base), T-003 (refatorações), T-010 a T-012 (fixture, `openapi.json`, G2, fecho). Casos de teste do TDD §7 sem CA próprio (`NEW08_...`) estão listados nas tarefas T-004, T-005, T-006 e T-009.

---

## Consistência entre §6A, ADR-12 e TDD (conferida em 2026-12-03)

- **Bate:** paths e donos de EP-15, EP-16 e EP-17; C15 e C17; códigos de erro (`ERR-AUTH-011` única exceção); IF-02.2, IF-02.3 e IF-07.6; EV-05 e payload; migração `AddUserProvisioning` com 3 tipos de auditoria; CA-NEW08.1 a .21; permissão `usuario:criar` só no `GROUP_MANAGER` (18 permissões); senha temporária de 20 caracteres, 72 h.
- **Corrigido na adenda nesta tarefa:** o quadro §9 dizia "19 previstos (CA-NEW08.1 a .19)", e a §6A já vai até .21; passou a "21 previstos". A §6A não citava `TEMP_PASSWORD_TTL_HOURS` (decisão Q-177, TDD §4.2); entrou na RN-NEW08.4.
- **Diferença de quantidade, sem conflito de requisito:** o cartão fala em 8 a 12 tarefas e o TDD §11 descreve 7 fases; as 12 tarefas deste arquivo agrupam as fases sem perder item (as duas extrações, o gerador com as IF e o EP-15 com a IF-07.6 ficam juntos).
- **Linha de base de testes:** o cartão diz 477 e o TDD diz 462 ("em `main`"); o Guia ainda diz 462. A T-001 fixa o número real rodando a suíte.

## Rastreabilidade

- **Consome:** `tdd.md` (§4, §5, §7, §11, §12), `adr-012.md`, `rfc-001.md`, §6A da adenda (RN-NEW08.1 a .11, CA-NEW08.1 a .21), D-29 e Q-170 a Q-177 em `Etapa2/spec-v2/90-registo.md`.
- **Emite:** T-001 a T-012 e o mapa CA → tarefa. IDs de CA e RN **verbatim** da adenda (nenhum renumerado ou dividido). Todo CA-NEW08.1 a .21 tem tarefa que o implementa e linha em `## Provas`.

## Constitution check

Sem `constitution.md`. Princípios aplicados e verificados nos gates: ADR-10 (T-004, T-007, T-009: o M-05 só chama o M-01 por IF); nenhum arquivo do `spec.sha256` alterado (T-011 e T-012); `InitialCreate` e `AddServiceAccount` intocadas (T-002); catálogo de erros com uma exceção aprovada (`ERR-AUTH-011`, T-005); sem `UPDATE`/`DELETE` em `auth_audit_log` (PRS-19); sem senha, e-mail ou nome em auditoria, evento, log ou span (T-004, T-006, T-007, T-008). Sem violação conhecida.

## Pendências fora das tarefas

- Regra do ALB da AWS para `/api/v1/tenants/*`: fora do repositório; a infraestrutura confirma antes do deploy na AWS (risco R2 do TDD).
- Os DBAs da AWS aplicam `Docs/DDL-AWS-AddUserProvisioning.sql` (entrega na T-002, instruções na T-011).
- Base legal do tratamento de dados pessoais (LGPD): do controlador, fora do escopo técnico (TDD §6).

## Próximo passo

1. Uma pessoa lê este texto e dá o sim; só então a linha `**Aprovado**` é preenchida (o agente não a escreve por inferência).
2. Rodar `/analyze` na pasta da feature (ver a nota de limite de formato em "Provas").
3. Executar T-001 em diante, um commit por tarefa, sem coassinatura de agente; depois `proofs.py` e `/eval`.
