# Tarefas — Identity pessoal: login único dos projetos da VPS (feature `007-identity-pessoal`)

**Aprovado**: sim, pela pessoa em 2026-12-22 (PRD, ADR-27 e estas tarefas; F1 autorizada)

> **Origem:** `.tekumi/spec/007-identity-pessoal/prd.md` (REQ-001 a REQ-008) e `adr-027.md`. Quem executa lê os dois.
> **Objetivo:** uma pessoa entra uma vez e abre só os projetos liberados; o administrador controla projetos, contas e acessos.
> **Arquitetura:** `src/IdentityService` enxuto (sem Kafka e sem B2B) guarda contas, projetos e acessos. `src/AuthGateway`, novo, tem as telas, a sessão do navegador e a verificação que o Caddy chama.
> **Stack:** .NET 10, ASP.NET Core, EF Core com PostgreSQL 17, Redis 7, xUnit com Testcontainers, Caddy 2.11.
> **Execução por agente:** superpowers:subagent-driven-development ou superpowers:executing-plans, uma tarefa por vez.

## Regras que valem para todas

- Branch `ma/feat/identity-pessoal`, worktree `Identity-Service-pessoal`. Entra na `main` por PR ao fim de cada fatia, com o ok da pessoa. Commits locais autorizados na F1, um ou mais por tarefa, sem assinatura de ferramenta; push nunca sem pedido.
- A versão da faculdade está na tag `faculdade-v1`. `Etapa1/`, `Etapa2/`, `Docs/` e `pages/` não são editadas; saem na T-021.
- Repositório público: nenhum segredo, IP da VPS ou e-mail real em código, teste, log ou documento.
- Escrever o teste do critério antes do código e vê-lo falhar pelo motivo certo.
- **Teste existente:** só sai se testa um módulo removido na mesma tarefa. Se testa comportamento que continua, é adaptado sem perder asserção. Cada tarefa registra os removidos e o motivo em "Testes removidos", no fim deste arquivo.
- **Migração:** da T-002 à T-004, quem muda o esquema acrescenta uma migração gerada pelo EF, para a suíte seguir verde. A T-005 junta tudo na `PersonalInitial`. Dali até a F6, quem muda o esquema **regenera** a `PersonalInitial`; não acrescenta outra.
- Nenhum pacote NuGet novo no Identity. No gateway, só `StackExchange.Redis`, `Microsoft.AspNetCore.DataProtection.StackExchangeRedis` e `QRCoder`.
- O nome que a pessoa vê é **Portal Allvz** (decisão de 2026-12-23, ADR-27 §2.7): telas, e-mails e aplicativo autenticador. `Identity` continua só nos nomes técnicos.
- Erros seguem o `ErrorCatalog`. Código novo: só `ERR-AUTH-012` (401, "Segundo fator inválido ou expirado").
- Nome do teste começa pelo critério: `AC_003_2_...`. Tags `[e2e]`, `[unit]` e `[manual]` como no PRD.
- **Gate padrão:** `dotnet build IdentityService.slnx --warnaserror` com 0 avisos e `dotnet test IdentityService.slnx` verde, com `ASPNETCORE_HTTP_PORTS` vazio e Docker ativo.

## Pontos que o PRD não diz e que mais podem incomodar

Cada um tem teste na tarefa indicada.
1. Enviar formulário de um projeto com a sessão vencida: resposta `401`, nunca redirecionamento que descarte os dados em silêncio (T-013).
2. Reiniciar o gateway não desloga ninguém (T-012b).
3. Endereço de volta com consulta (`?a=1&b=2`) chega inteiro ao projeto (T-012b).
4. `slug` errado no Caddy: `403` e aviso no log, não `500` nem acesso liberado (T-013).
5. Tela de login aberta há horas: o envio mostra "tente de novo", não uma página de erro (T-012b).

## Ordem

```
F1: T-001 → T-002 → T-003 → T-022 → T-004 → T-005 → T-006 → T-021
F2: T-021 → T-007 → T-008 → T-009
F3: T-009 → T-010 → T-011
F4: T-011 → T-012a ;  T-009, T-012a → T-012b → T-013 ;  T-011, T-012a → T-014a ;  T-012b, T-014a → T-014b → T-014c
F5: T-013 → T-015 → T-016a → T-016b (T-016a também espera T-011)
F6: T-014c, T-016b → T-017 → T-018 → T-019 → T-020
```

---

## F1 — Identity enxuto

### T-001 — Linha de base
- What: rodar o gate no commit base e anotar os totais na seção "Linha de base". Apagar `deploy.yml`, `deploy-pages.yml`, `deploy-vps.yml` e `identity-bootstrap-env.yml`.
- Where: `.github/workflows/`, este arquivo.
- Satisfies: infra.
- Done when: totais e hash anotados; só `secret-scan.yml` na pasta.
- Gate: padrão.
- Status: done

### T-002 — Tirar o Kafka e a outbox
- What: remover `M14Eventos`, a entidade `OutboxMessage`, o enum `OutboxStatus`, os interruptores `EMPRESA_EVENT_*` e `USUARIO_EVENT_*`, o pacote `Confluent.Kafka` e a exigência de `KAFKA_BOOTSTRAP_SERVERS`. Apagar as chamadas a `IEventOutbox` nos chamadores, mantendo auditoria e transação como estão.
- Where: `Program.cs`, `IdentityService.csproj`, `M11Esquema`, chamadores em M01, M02, M04, M05, M10 e M12; `TestcontainersFixture` perde o `KafkaContainer`.
- Satisfies: AC-001.1 `[e2e]`, AC-001.2 `[unit]`.
- Depends on: T-001
- Done when: o serviço sobe só com Postgres e Redis e atende o login; `git grep -i kafka -- src tests` não acha nada.
- Tests: `PessoalSemKafkaTests.cs` — `AC_001_1_sobe_e_autentica_sem_variavel_kafka`, `AC_001_2_projeto_nao_referencia_confluent_kafka`.
- Gate: padrão.
- Status: done

### T-003 — Tirar personificação e contas de serviço
- What: remover M06 e M16, `IntrospectEndpoint`, a claim `act` e o papel `SUPPORT_AGENT`. `PlatformRole` fica `NONE` e `PLATFORM_ADMIN`.
- Where: módulos citados, `AuthContextMiddleware`, `AuthContext`, `AccessTokenClaims`, `TokenIssuer`, `WriteGuard`, `ArquiteturaEscritaTests`.
- Satisfies: ADR-27 §2.2, D-45.
- Depends on: T-002
- Done when: `/auth/impersonate`, `/auth/token` e `/auth/introspect` respondem `404`; token com claim `act` é recusado com `401`.
- Tests: `PessoalRotasRemovidasTests.cs`, uma linha de `[Theory]` por rota.
- Gate: padrão.
- Status: done

### T-022 — Contas criadas pelo administrador, sem tenant (EP-54, parte 1)
- What: levar a criação por convite, o reenvio e a senha temporária das rotas de tenant (EP-15, EP-17, EP-43) e de plataforma (EP-20, EP-21) para rotas únicas de conta, só para `PLATFORM_ADMIN`. As cinco rotas antigas saem. A conta nasce sem vínculo a tenant.
- Interfaces:
  - `POST /api/v1/users` com `{ email, name, platform_role }`, `platform_role` obrigatório em `NONE | PLATFORM_ADMIN` → `201 { id, invite_sent }`. Envio de e-mail ligado: convite como hoje, fila cheia desfaz tudo com `503`. Envio desligado: a conta nasce sem senha utilizável e com troca pendente, e `invite_sent` é `false`.
  - `POST /api/v1/users/{user_id}/invite` → `202 { invite_expires_at }`; envio desligado → `503`.
  - `POST /api/v1/users/{user_id}/temporary-password` → `200` com o corpo de hoje e `Cache-Control: no-store`; vale para qualquer conta com troca pendente e invalida o convite em aberto.
- Where: `Modules/M01Login/`; saem os arquivos equivalentes de M01 e M05.
- Satisfies: AC-005.2 (API: convidar, reenviar, senha temporária).
- Depends on: T-003
- Reuses: `IUserAccountProvisioner`, `IUserCodeStore`, `UserCodes`, `UserCodeTtls`, `ITransactionalMail`, `WriteGuard.RequirePlatformAdmin`.
- Done when: `" Ana@X.com "` e `ana@x.com` são a mesma conta (`409 ERR-CTX-005` na segunda); convite de ponta a ponta termina em login; conta comum recebe `403 ERR-CTX-007` nas três rotas; auditoria com ator e alvo, sem e-mail, nome, senha nem código.
- Tests: `M01ContasPessoalTests.cs` — `AC_005_2_convite_...`, `AC_005_2_reenvio_...`, `AC_005_2_senha_temporaria_...`; os testes das rotas antigas são adaptados, não descartados.
- Gate: padrão.
- Status: done

### T-004 — Tirar contexto, tenant, grupo, papéis e isolamento
- What: remover M03, M12, M13, as rotas de M04 e de membros e papéis em M05, e as entidades `EconomicGroup`, `Tenant`, `TenantScope`, `TenantMember`, `MemberRole`, `Role` e `ServiceAccount`. Login e refresh deixam de tratar contexto.
- Interfaces (o que fica):
  - `AccessTokenClaims(Guid Sub, Guid FamilyId, PlatformRole PlatformRole)`
  - `ISessionStore.CreateFamilyAsync(Guid userId, string? originIp, CancellationToken)`, `RevokeFamilyAsync`, `RevokeByUserAsync`, `GetRevocableFamilyIdsAsync(Guid userId, Guid? familyId, CancellationToken)` (este saiu na T-006: `RevokeByUserAsync` devolve quantas sessões caíram)
  - `IAccessQueries.CheckUserAsync` com a assinatura atual
  - `IAuditLog.Append(AuditEventType eventType, Guid? userId, Guid? actorUserId, Guid? projectId, object? metadata)`
  - Filtro `RequirePlatformAdmin`, aplicado ao grupo de rotas de administração; sem o papel, `403 ERR-CTX-007`
- Where: módulos citados; `RequireTransaction`, `LeavesNone` e `Refuse` saem de `MemberProtection` para `M10EstadoUsuario`.
- Satisfies: ADR-27 §2.2; base do AC-005.4.
- Depends on: T-022
- Done when: o login responde sem `available_contexts` e recusa `tenant_id` com `400`; o token só tem as claims acima e as de protocolo; `git grep -iE "cnpj|economic_group|OperationalScope" -- src` não acha nada.
- Tests: adaptar `M01LoginTests`, `M02RefreshTests` e `M08AcessosTests`; `PessoalAdministracaoTests.cs` — `AC_005_4_rota_de_administracao_recusa_quem_nao_e_admin`, que percorre todas as rotas do grupo.
- Gate: padrão.
- Status: done

### T-005 — Migração única e triagem da aceitação
- What: juntar todas as migrações na `PersonalInitial`, manter a criação do primeiro administrador e concluir a triagem de `IdentityService.Acceptance` pela regra de testes existentes (cada tarefa anterior já trata os que ela quebra). Saem os testes dos scripts de DDL da AWS, o texto do `SchemaMigrator` que aponta para eles e `seed-demo.sql`.
- Where: `M11Esquema/Persistence/Migrations/`, `tests/IdentityService.Acceptance/`.
- Satisfies: ADR-27 §2.3.
- Depends on: T-004
- Done when: banco vazio sobe com uma linha em `__EFMigrationsHistory`; subir de novo não muda nada; a lista de testes removidos está completa.
- Tests: `M11EsquemaTests` adaptado; `M01PlatformAdminBootstrapTests` sem mudança de asserção.
- Gate: padrão; `dotnet ef migrations has-pending-model-changes` sem pendência.
- Status: done

### T-006 — Revogação, trava e janela do refresh
- What: aplicar a tabela da ADR-27 §2.5. Revogar uma sessão não grava `denylist:user`. Cinco senhas erradas travam o login por 15 min sem revogar sessão. `CheckUserAsync` aceita `LOCKED` para sessão aberta. Token consumido há menos de 30 s, com sucessor não usado, revoga o sucessor e emite outro; fora disso, revoga só aquela sessão e audita `TOKEN_REUSE_DETECTED`.
- Where: `RevocationMatrix`, `CredentialCheck` (antes `CredentialFailureHandler`), `RefreshEndpoint`, `AccessQueries`.
- Satisfies: AC-002.8 `[e2e]`, AC-004.2 `[e2e]`.
- Depends on: T-005
- Done when: os testes abaixo passam com duas sessões da mesma pessoa.
- Tests: `PessoalRevogacaoTests.cs` — `AC_002_8_trava_nao_derruba_sessao_aberta`, `AC_004_2_revogar_uma_sessao_preserva_a_outra`, `Refresh_repetido_em_10s_emite_novo_par`, `Refresh_repetido_apos_31s_revoga_so_a_sessao`, `Refresh_repetido_com_sucessor_ja_usado_revoga_a_sessao`, `Dois_refresh_simultaneos_deixam_um_token_ativo`. Tempo pelo `TestTimeProvider`.
- Gate: padrão.
- Status: done

### T-021 — Documentos da edição pessoal
- What: apagar `Etapa1/`, `Etapa2/`, `Docs/`, `pages/`, `scripts/montar-entrega.ps1`, `deploy.sh`, `docker-compose.yml` e `docker-compose.infra.yml` (a T-017 cria o compose novo). Reescrever o `README.md`: o que é, como testar, onde estão as specs, e link para a tag `faculdade-v1`. Alinhar `.env.example` ao que o código lê e `secret-scan.yml` às pastas que existem.
- Satisfies: infra.
- Depends on: T-006
- Done when: `git grep -nE "Etapa[12]|Docs/|pages/|seed-demo|deploy\.sh"` só acha `.tekumi/`, `specs/` e a menção à tag no README; toda variável do `.env.example` é lida pelo código e vice-versa.
- Gate: padrão.
- Status: done

---

## F2 — Projetos, acessos e contas

### T-007 — Projetos (EP-52)
- What: entidade `Project` e rotas `GET, POST /api/v1/projects` e `PATCH /api/v1/projects/{id}`. `slug` casa com `^[a-z0-9][a-z0-9-]{1,39}$`, é único e não muda depois de criado. `url` é `https` absoluta, sem usuário nem fragmento. `status` é `ACTIVE` ou `SUSPENDED`.
- Interfaces: corpo `{ slug, name, url, icon, sort_order }`; resposta acrescenta `id`, `status`, `created_at` e `updated_at`. Auditoria: `PROJECT_CREATED`, `PROJECT_UPDATED`, `PROJECT_STATUS_CHANGED`.
- Where: módulo novo `Modules/M04Projetos/`.
- Satisfies: AC-005.1 `[e2e]` (API), parte do AC-005.6.
- Depends on: T-021
- Done when: `slug` repetido dá `409 ERR-CTX-005`; `slug` ou `url` inválidos dão `400 ERR-VAL-001`; `id` desconhecido dá `404 ERR-CTX-008`.
- Tests: `M04ProjetosTests.cs` — `AC_005_1_...`, `AC_005_6_projeto_audita_ator_e_alvo`; `[Theory]` com `http://`, `javascript:`, `https://u:p@x`, vazio.
- Gate: padrão.
- Status: done

### T-008 — Acessos e lista da pessoa (EP-53, EP-51)
- What: entidade `ProjectAccess` e as rotas de liberar, listar e remover. `GET /api/v1/auth/me/projects` devolve conta e projetos ativos; administrador recebe todos, com papel `ADMIN`. O EP-51 confere **no banco** se a família da sessão e a conta seguem ativas.
- Interfaces:
  - `PUT /api/v1/projects/{id}/access/{user_id}` com `{ "role": "USER" | "ADMIN" }`, idempotente; `DELETE` idempotente, `204`
  - EP-51 → `{ user: { id, email, name, platform_role }, projects: [ { slug, name, url, icon, role } ] }`, por `sort_order` e nome
- Where: módulo novo `Modules/M05Acessos/`; EP-51 em `M08Acessos`.
- Satisfies: AC-003.1 e AC-005.3 (API), base do AC-004.1.
- Depends on: T-007
- Done when: remover acesso, suspender projeto, suspender conta ou revogar a sessão muda a resposta seguinte do EP-51, com o mesmo access token ainda válido.
- Tests: `M05AcessosTests.cs` — `AC_003_1_...`, `AC_005_3_...`, `[Theory] AC_004_1_ep51_reflete_corte` com os quatro casos.
- Gate: padrão.
- Status: done

### T-009 — Lista de contas (EP-54, parte 2) e último administrador
- What: `GET /api/v1/users` paginada e com busca. Suspender passa a usar `PlatformAdminProtection`.
- Interfaces: item da lista `{ id, email, name, platform_role, status, pending_password_change, last_login_at, projects: [{ slug, role }] }`; omitir campo que o banco não tenha.
- Where: `Modules/M01Login/` e `M10EstadoUsuario/UserStatusEndpoint.cs`.
- Satisfies: AC-005.2 (API), AC-005.4, AC-005.5 e AC-005.6 `[e2e]`.
- Depends on: T-008
- Reuses: `PagedResult`, `PageRequest`, `SearchTerm`.
- Done when: suspender o último administrador dá `409 ERR-CTX-009`, inclusive com duas suspensões simultâneas de dois administradores.
- Tests: `M01ContasPessoalTests.cs` — `AC_005_4_...`, `AC_005_5_ultimo_admin_nao_e_suspenso`, `AC_005_5_suspensoes_simultaneas_deixam_um_admin`, `AC_005_6_...`.
- Requisito: `LockUserAccountAsync` exige transação aberta (`ProtectionRules.RequireTransaction`); os testes que revogam fora de transação são adaptados.
- Requisito, em commit próprio: corpo JSON com texto Unicode inválido (`"\ud800"`), em valor ou nome de chave, responde 400 em todas as rotas, inclusive as anônimas; hoje dá 500.
- Requisito: `UpdateUserEndpoint.cs:43` usa `FOR UPDATE` e causa deadlock e 500 quando dois administradores renomeiam um ao outro; usar `LockUserAccountAsync`.
- Gate: padrão.
- Status: done

---

## F3 — Segundo fator

### T-010 — TOTP no login (EP-55, EP-56)
- What: login de conta com segundo fator, ou de administrador sem ele, responde `200 { mfa_required: true, mfa_token, enroll }` sem tokens. `enroll` gera o segredo, `confirm` ativa, devolve 10 códigos e **cria a sessão**; `verify` aceita código TOTP ou de recuperação.
- Interfaces:
  - `static class Totp { static string Compute(ReadOnlySpan<byte> secret, long step); static long? Match(ReadOnlySpan<byte> secret, string code, DateTimeOffset now, long lastStep); }` — devolve o passo aceito em ±1, sempre maior que `lastStep`
  - `interface ISecretProtector { byte[] Protect(byte[] plain, Guid userId); byte[] Unprotect(byte[] data, Guid userId); }` — AES-GCM com a conta como dado associado, `MFA_ENCRYPTION_KEY` com 32 bytes em base64; ausente ou inválida encerra a subida citando só o nome
  - `POST /auth/mfa/enroll { mfa_token }` → `{ secret_base32, otpauth_uri }`; `/confirm { mfa_token, code }` → sessão e `recovery_codes`; `/verify { mfa_token, code }` → sessão
- Where: `Modules/M01Login/SegundoFator/`; colunas de `user_account` e tabela `recovery_code`.
- Satisfies: AC-006.1 a AC-006.4 `[e2e]`, AC-006.5 (login).
- Depends on: T-009
- Done when: as regras da ADR-27 §2.6 valem, com `last_totp_step` atualizado por condição no banco.
- Tests: `SegundoFatorTotpTests.cs` `[unit]` com os vetores da RFC 6238, segredo ASCII `12345678901234567890`: instante 59 → `287082`, 1111111109 → `081804`, 1234567890 → `005924`. `SegundoFatorLoginTests.cs` `[e2e]` — `AC_006_1_...` a `AC_006_4_...`, `Mesmo_codigo_em_paralelo_so_um_entra`, `Cinco_codigos_errados_encerram_e_contam_falha`, `Segredo_nao_aparece_em_claro_no_banco`.
- Requisito: senha certa sem o segundo fator não grava `LOGIN_SUCCESS`; o evento sai só quando a sessão nasce, senão o `last_login_at` da lista de contas mostra um acesso que não houve.
- Gate: padrão.
- Status: done

### T-011 — Gerir o segundo fator (EP-57, EP-58) e comando de socorro
- What: administrador zera o de alguém; a pessoa gera novos códigos, troca de aparelho ou desliga, com senha e código atual. Comando `dotnet IdentityService.dll recuperar-conta <email>` zera o segundo fator, destrava e revoga as sessões, com auditoria.
- Where: `SegundoFator/`, `Program.cs`, no molde do `HashPasswordCommand`.
- Satisfies: AC-005.2 (zerar), AC-006.5, AC-006.6 `[e2e]`.
- Depends on: T-010
- Done when: administrador não desliga o próprio (`409 ERR-CTX-009`); gerar códigos invalida os antigos; o aparelho antigo só para de valer depois do `confirm` do novo.
- Tests: `SegundoFatorGestaoTests.cs` — `AC_005_2_zerar_revoga_sessoes`, `AC_006_5_...`, `AC_006_6_...`, `Comando_recuperar_conta_...`.
- Requisito: com o e-mail desligado, continua havendo caminho para trocar ou recuperar a senha de uma conta ativa. Decidido: `recuperar-conta <email> --nova-senha` gera uma senha temporária, trocada no `change-password`, que não mudou.
- Gate: padrão.
- Status: done

---

## F4 — Gateway

### T-012a — Trava por origem no Identity
- What: a contagem de senhas erradas leva em conta a origem da tentativa, para o titular manter sempre um caminho de entrada. Regra na ADR-27 §2.5: 5 falhas da mesma origem em 15 minutos bloqueiam a origem para a conta; 50 somadas travam a conta.
- Where: `src/IdentityService/Modules/M01Login/LoginThrottle.cs` e quem conta ou zera falhas; coluna `login_failures` na `PersonalInitial`.
- Satisfies: AC-002.4 (mesma resposta) e AC-002.8 `[e2e]`.
- Depends on: T-011
- Done when: com a origem de um atacante bloqueada, o dono entra de outra; uma origem só nunca trava a conta; cada forma de zerar solta tudo.
- Tests: `PessoalTravaPorOrigemTests.cs` — `AC_002_8_...`, `AC_002_4_...`; `SegundoFatorLoginTests.cs` e `SegundoFatorGestaoTests.cs` — `AC_002_8_...`.
- Gate: padrão.
- Status: done

### T-012b — Projeto, sessão, login, portal e saída
- What: criar `src/AuthGateway` (Razor Pages) e `tests/AuthGateway.Tests`. Telas `/entrar`, `/` e `POST /sair`; sessão da ADR-27 §2.7; antiforgery, conferência de `Origin`, `RateLimiter` e CSP sem script embutido.
- Interfaces:
  - `record GatewaySession(Guid UserId, string Email, string Name, bool IsAdmin, string AccessToken, DateTimeOffset AccessExpiresAt, string RefreshToken, IReadOnlyList<ProjectView> Projects, DateTimeOffset CheckedAt, DateTimeOffset CreatedAt)`
  - `record ProjectView(string Slug, string Name, Uri Url, string Icon, string Role)`
  - `interface IGatewaySessions { Task<string> CreateAsync(GatewaySession s, CancellationToken ct); Task<GatewaySession?> GetAsync(string cookie, CancellationToken ct); Task SaveAsync(string cookie, GatewaySession s, CancellationToken ct); Task DeleteAsync(string cookie, CancellationToken ct); }`
  - `interface IIdentityClient`, um método por rota usada; resultado distingue **recusado**, **indisponível** e **ok**
  - `static Uri? ReturnUrl.Resolve(string? raw, IReadOnlyList<ProjectView> projects)` — só `https`, com host igual ao de um projeto da lista
- Satisfies: AC-002.1 a AC-002.4 e AC-002.6 `[e2e]`, AC-003.1 (tela).
- Depends on: T-009, T-012a
- Done when: os testes rodam contra o Identity real em processo, com Postgres e Redis em contêiner; as chaves de proteção de dados do ASP.NET ficam no Redis.
- Tests: `LoginTests.cs` — `AC_002_1_...` a `AC_002_4_...`, `AC_002_6_...`; `ReturnUrlTests.cs` `[unit]` com `//mal.com`, `https://projeto.com.mal.com`, `https://projeto.com@mal.com`, `javascript:`, e `https://projeto/x?a=1&b=2` devolvido inteiro; `Sessao_sobrevive_ao_reinicio_do_gateway`; `Formulario_vencido_mostra_tente_de_novo`; `Post_de_outro_subdominio_e_recusado`; `Redis_guarda_so_o_hash_do_cookie`.
- Requisito: o Identity recebe um valor só em `X-Forwarded-For`, definido pelo gateway (ADR-27 §2.7): ele sobrescreve o cabeçalho, nunca acrescenta ao que veio do cliente.
- Requisito: o gateway lê o IP do cliente só de `X-Real-IP`, e só quando a conexão vem da rede configurada em `TRUSTED_PROXY`. Quem o define é o Caddy, com o `CF-Connecting-IP`; o IP da conexão não serve, porque o `sslh` na frente do Caddy o esconde.
- Requisito: o valor enviado é um IP válido, sem porta. Sem IP válido, ou com a conexão vinda de outra rede, o gateway responde `400`, exceto em `/health`, em vez de omitir o cabeçalho.
- Requisito: testes pelo gateway provam que `X-Forwarded-For` e `CF-Connecting-IP` são ignorados, e que um cliente bloqueado não barra outro.
- Requisito: a cota de 20 pedidos por origem do segundo fator (IPv4, ou prefixo /48 do IPv6) vale para o IP que o gateway repassar; os testes contra o Identity real variam a origem.
- Requisito: decidir pelo `code` do erro, não só pelo status. Na gestão do segundo fator, um `401` pode ser senha errada (`ERR-AUTH-001`) ou código errado (`ERR-AUTH-012`) e não desloga a pessoa.
- Gate: padrão.
- Status: done

### T-013 — `/verificar`
- What: implementar os 6 passos da ADR-27 §2.7. Conferência única por sessão em memória, esperada pelas outras requisições. `GET` que aceita HTML recebe `302`; **qualquer outro método** recebe `401`. Nome em `X-Auth-User` vai codificado de modo seguro para cabeçalho. `/verificar` responde `404` quando o `Host` é o endereço público.
- Where: `src/AuthGateway/Verificacao/`.
- Satisfies: AC-003.2 a AC-003.6, AC-004.1, AC-007.1 e AC-007.2 `[e2e]`.
- Depends on: T-012b
- Done when: 50 requisições paralelas após a validade geram **uma** chamada ao EP-51 e no máximo um refresh; nenhuma passa com permissão já removida.
- Tests: `VerificarTests.cs` — `AC_003_2_...` a `AC_003_6_...`, `[Theory] AC_004_1_corte_vale_apos_60s`, `AC_007_1_identity_fora_por_59min_libera`, `AC_007_2_identity_fora_por_61min_da_503`, `AC_007_2_redis_fora_da_503`, `Post_sem_sessao_recebe_401`, `Slug_desconhecido_da_403_e_registra_aviso`, `Nome_com_acento_e_quebra_de_linha_nao_quebra_cabecalho`.
- Requisito: `CheckedAt` é a hora de início da chamada ao EP-51. Testar recusa com 401 e com 403.
- Requisito: a tela "sem acesso" sai no domínio do projeto, então o estilo, os links e a CSP dela usam o endereço público do gateway.
- Requisito: o portal e `/entrar` passam pela mesma conferência de 60 s do `/verificar`, para quem foi suspenso não seguir vendo a lista.
- Requisito: todo bloco do Caddy que use `(login)` exige o certificado de cliente da Cloudflare; sem ele, um acesso direto chega sem `CF-Connecting-IP` e recebe `400`.
- Gate: padrão.
- Status: done

### T-014a — O que a tela "minha conta" exige do Identity
- What: a troca do próprio e-mail pede a senha atual; a exportação de dados (EP-45) mostra o IP só dos eventos da própria pessoa ou sem ator, e inclui os acessos atuais (projeto, papel e data).
- Where: `RequestEmailChangeEndpoint.cs`, `ConfirmEmailChangeEndpoint.cs`, `OwnerPassword.cs`, `AccessRevoker.cs` e `UserDataExportEndpoint.cs`.
- Satisfies: requisitos prévios da T-014c `[e2e]`.
- Depends on: T-011, T-012a
- Done when: a senha errada na troca conta como no login e não diz se o e-mail está em uso; um pedido feito antes de trocar a senha, revogar todas as sessões ou suspender a conta não se confirma; a exportação não traz o IP de quem administra nem quem deu o acesso.
- Tests: `M01PedirTrocaEmailTests.cs`, `M01ConfirmarTrocaEmailTests.cs`, `M00ExportarDadosTests.cs` e `M02AccessRevokerTests.cs` — `T014a_...`.
- Gate: padrão.
- Status: done

### T-014d — Senha certa sem segundo fator, endereço no convite e conta suspensa
- What: a senha certa que para no segundo fator grava `LOGIN_MFA_REQUIRED`; o e-mail de convite traz o link da tela de convite do portal, vindo de `PORTAL_URL`; a conta suspensa conta senhas erradas e respeita o bloqueio da origem e o teto da conta, sem mudar de estado.
- Where: `LoginEndpoint.cs`, `AuditEventType.cs`, `CredentialCheck.cs`, `LoginThrottle.cs`, `AccountStatusRule.cs`, `PasswordResetSettings.cs`, `PasswordResetEmailTemplates.cs`, `InviteCode.html` e `InviteCode.txt`. A `PersonalInitial` foi regerada, porque o banco lista os tipos de evento.
- Satisfies: AC-002.8 na conta suspensa; pedidos da pessoa de 2026-12-23 `[e2e]`.
- Depends on: T-014a
- Done when: o evento sai só quando o login pede o código ou o cadastro do segundo fator, e a consulta da auditoria o filtra; só o convite tem link, e o serviço não sobe com o envio ligado sem `PORTAL_URL` válida; em conta suspensa, a 5ª senha errada da origem ou a 50ª da conta faz a certa responder `401`, e a conta continua `SUSPENDED`.
- Tests: `SegundoFatorLoginTests.cs`, `PasswordResetConfigTests.cs`, `PasswordResetModelosTests.cs`, `M01ContasPessoalTests.cs` e `PessoalTravaPorOrigemTests.cs` — `T014d_...`.
- Gate: padrão.
- Status: done

### T-014b — Demais telas de acesso
- What: `/entrar/codigo`, `/entrar/configurar` (QR em SVG gerado no servidor com `QRCoder`, e a chave em texto para digitar), `/trocar-senha`, `/esqueci`, `/redefinir` e `/convite`.
- Where: `src/AuthGateway/Pages/`, `PendingLogins.cs` e `BrowserSession.cs`.
- Satisfies: AC-002.5, AC-002.7 `[e2e]`; telas de acesso do REQ-006.
- Depends on: T-011, T-012b
- Done when: um administrador novo vai do login à sessão configurando o segundo fator; um convidado vai do convite ao portal; as telas funcionam sem JavaScript, no teclado e em 375 px de largura.
- Tests: `TelasDeAcessoTests.cs` — `AC_002_5_...`, `AC_002_7_convite_...`, `AC_002_7_redefinicao_...`, `AC_006_1_tela_...`; `Esqueci_mostra_a_mesma_mensagem_para_email_inexistente`.
- Requisito: decidir pelo `code` do erro (ver T-012b).
- Requisito: toda tela nova que recebe senha, código ou e-mail entra no limite de envios (`IsForm`, em `Program.cs`, que vale para todo envio de página).
- Requisito: a tela impede o envio duplo do `confirm`, porque só a primeira resposta traz os códigos de recuperação.
- Decidido: o `change-password` só aceita conta com senha temporária. Quem quer trocar uma senha comum usa o código por e-mail, e `/trocar-senha` aponta para `/esqueci`.
- Gate: padrão.
- Status: done

### T-014c — Minha conta
- What: `/conta`, com as sessões abertas da pessoa (ver e encerrar), o segundo fator (cadastrar, trocar o aparelho, gerar novos códigos de recuperação e desligar, para quem pode) e a troca do próprio e-mail, com a senha atual e o código enviado ao endereço novo.
- Where: `src/AuthGateway/Pages/Conta*`, `AccountChanges.cs` e `ShortMemory.cs`.
- Satisfies: AC-006.5, AC-006.6 (telas), para quem já entrou.
- Depends on: T-014a, T-014b
- Done when: a pessoa encerra outra sessão, cadastra e troca o segundo fator e muda o próprio e-mail sem sair do portal; a tela funciona sem JavaScript, no teclado e em 375 px de largura.
- Tests: `ContaTests.cs` — `AC_006_...`, `Errar_a_senha_ou_o_codigo_em_conta_nao_desloga`.
- Requisito: decidir pelo `code` do erro (ver T-012b); errar a senha ou o código em `/conta` não desloga a pessoa.
- Requisito: o que recebe senha, código ou e-mail entra no limite de envios (`IsForm`, em `Program.cs`).
- Requisito: a tela impede o envio duplo onde só a primeira resposta traz os códigos de recuperação, como na T-014b.
- Gate: padrão.
- Status: done

---

## F5 — Painel

### T-015 — Projetos
- What: `/admin/projetos` lista, cria, edita, suspende e reativa. Mostra o trecho de Caddy pronto para copiar, com o `slug`.
- Where: `src/AuthGateway/Pages/Admin*`, `_CamposProjeto.cshtml`, `CaddySite.cs`, `IdentityClient.cs` e `Program.cs`; no Identity, `StrictJson.cs`, `ApiErrorException.cs` e as rotas que validam campo.
- Satisfies: AC-005.1 (tela), AC-005.4.
- Depends on: T-013
- Done when: quem não é administrador recebe `403`; o erro do Identity aparece ao lado do campo certo e o que foi digitado permanece.
- Tests: `AdminProjetosTests.cs` — `AC_005_1_...`, `AC_005_4_...`, `Trecho_de_caddy_usa_o_slug`; `M04ProjetosTests.cs` — `T015_...`.
- Decidido: os envios ao painel com sessão de administrador têm 60 por minuto por origem, separados dos 20 do login; os sem ela contam nos 20. O teto de 300 soma todos.
- Requisito, no Identity: `ERR-VAL-001` diz qual campo falhou, em `field`, opcional no corpo do erro; hoje todo campo inválido dá a mesma resposta.
- Gate: padrão.
- Status: done

### T-016a — Pessoas e acessos
- What: `/admin/pessoas` com lista, busca, convite, reenvio, nome e liberação de projetos, com papel. A tela do projeto mostra e muda quem tem acesso. Também os ajustes da revisão da T-015: `405` para método que a tela não atende, resposta perdida ao criar projeto, projeto fora do domínio do cookie fora do portal e folga nos testes que não medem prazo.
- Where: `src/AuthGateway/Pages/AdminPessoa*`, `AdminAcesso*`, `_Acessos.cshtml`, `AdminProjeto*`, `IdentityClient.cs` e `Program.cs`. Nada muda no Identity.
- Satisfies: AC-005.2 (convidar e reenviar), AC-005.3 (telas), AC-005.4.
- Depends on: T-011, T-015
- Done when: remover acesso pede confirmação; a senha de quem age só é pedida quando o alvo é administrador; nome e e-mail não vão para log nem endereço.
- Tests: `AdminPessoasTests.cs` — `AC_005_2_...`, `AC_005_3_...`, `AC_005_4_...`.
- Decidido: a busca é feita no gateway, porque o `?q=` do Identity iria para o log de pedidos dele.
- Gate: padrão.
- Status: done

### T-016b — Ações sobre a conta
- What: na ficha da T-016a, senha temporária (mostrada uma vez), suspender, reativar, destravar, excluir, anonimizar, sessões, segundo fator, troca de e-mail e os logins que merecem atenção. `/admin/pessoas/excluidas` lista e restaura. Também os ajustes da revisão da T-016a: papel guardado de quem administra, projeto suspenso recadastrado, busca sem acento e e-mail com caractere invisível.
- Where: `src/AuthGateway/Pages/AdminPessoaAcao*`, `AdminPessoaSessoes*`, `AdminPessoasExcluidas*`, `AdminPessoa.*`, `AdminPessoaNova.*`, `LoginHighlights.cs`, `AccountChanges.cs` e `IdentityClient.cs`; no Identity, `ListUsersEndpoint.cs`, `CredentialFormat.cs`, as duas rotas que recebem e-mail novo e `openapi.json`. Nada muda no banco.
- Satisfies: AC-005.2 (telas), AC-005.5 (o aviso na tela; a regra é da T-009).
- Depends on: T-016a
- Done when: suspender, excluir, anonimizar, encerrar todas as sessões, zerar o segundo fator e gerar senha temporária pedem confirmação; a senha temporária não vai para log nem fica acessível ao recarregar.
- Tests: `AdminAcoesTests.cs` — `AC_005_2_...`, `AC_005_4_...`, `AC_005_5_...`, `Senha_temporaria_aparece_uma_vez...`; `AdminDestaquesTests.cs` e `LoginHighlightsTests.cs`, os logins; `M01ContasPessoalTests.cs` — `T016b_...`.
- Decidido: os logins aparecem só na ficha. A marca na lista pediria um pedido por pessoa, porque a auditoria do Identity é por conta; faltaria uma rota só de administrador com os eventos de todas, por tipo e período.
- Requisito, se um dia houver promoção a administrador (hoje nenhuma rota promove): ela revoga as sessões da conta.
- Gate: padrão.
- Status: done

---

## F6 — VPS

> Cada tarefa desta fatia muda produção e pede confirmação da pessoa antes de começar. Conferências anotadas aqui, sem valores sensíveis.

### T-017 — Subir ao lado do atual
- What: `compose.pessoal.yml` com os 4 containers da ADR-27 §2.9, `Dockerfile` do gateway, `deploy-pessoal.sh` e runbook com o túnel SSH e o `recuperar-conta`. Segredos novos gerados no servidor. Backup do `pessoal-postgres` com restauração testada. Registro DNS `portal` criado pela pessoa.
- Satisfies: AC-001.3, AC-001.4, AC-007.3 `[manual]`.
- Depends on: T-014c, T-016b
- Done when: `portal.` abre o login com certificado válido; `portal./verificar` responde `404`; soma de memória após 1 h até 450 MB; só `127.0.0.1:8100` publicada; backup completo sem erro; monitor criado no Kuma.
- Requisito, antes de publicar: a política de contagem de senhas erradas da T-012a está em vigor, e a conferência manual, com o Caddy de verdade, inclui o IP do cliente:
  - pela Cloudflare, chega ao gateway o IP real em `X-Real-IP`, e ao Identity o mesmo valor, único, em `X-Forwarded-For`;
  - `X-Real-IP`, `CF-Connecting-IP` e `X-Forwarded-For` mandados pelo cliente não chegam ao gateway;
  - o acesso direto ao servidor, sem o certificado de cliente da Cloudflare, falha no TLS;
  - uma conexão aberta para outro host, que não pede certificado de cliente, com o `Host` do portal, é recusada;
  - um cliente bloqueado não barra outro.
- Requisito: `TRUSTED_PROXY` é só o endereço de onde o Caddy chega ao container, o da bridge do Docker (`/32`), e não a rede dela: os outros containers não valem como Caddy.
- Requisito: as imagens rodam com usuário sem root.
- Requisito: a imagem do gateway tem as bibliotecas ICU e não usa globalização invariante. Sem elas a busca de pessoas não ignora acento, e nada falha para avisar. Conferir que "jose" acha "José".
- Decidido: sem regra de limite na Cloudflare para `/entrar`. O gateway limita cada origem, mas isso não protege o limite global: cerca de 15 redes juntas ainda param os envios do portal. O risco fica aceito (ADR-27 §4, "Limite global de logins").
- Requisito: `MFA_ENCRYPTION_KEY` entra na configuração do servidor e no backup, guardada à parte do banco; perdê-la obriga a zerar o segundo fator de todos.
- Requisito: o dono do banco não precisa de `CREATEROLE`: o `pessoal/criar-banco.sh` cria o papel `identity_app` antes da primeira migração. O runbook só o pede para um Postgres preparado de outro jeito.
- Requisito, antes de versionar o `compose.pessoal.yml`: `secret-scan.yml` também reconhece senha literal em YAML, como `POSTGRES_PASSWORD: valor`, e o hook de pre-commit confere arquivo renomeado (`--diff-filter=ACMR`).
- Requisito: alerta no Kuma quando os dados do Redis passarem de 28 MB, 70% dos 40 MB em que ele recusa gravação. O comando está no runbook. As sessões não têm teto por conta, e, cheio, ele recusa gravação e tudo responde `503` (ADR-27 §4).
- Requisito: repetir a rajada de logins no container real do Identity, com 512 MB (heap de 288 MB) e Linux: 280 logins de 14 origens, com o `/auth/me` em paralelo. Passa se o container não reinicia, se o `/auth/me` responde sempre em menos de 2 s, o prazo do gateway, e se todo login recebe a resposta certa ou `503`. As medições até aqui são no Windows, com o heap limitado a 288 MB. Se a fila de 48 passar dos 10 s que o gateway espera, diminuí-la (`HashLimit.Queue`), mas não abaixo de 36: com as 4 vagas, uma origem só consegue juntar 40.
- Requisito: o certificado do Authenticated Origin Pulls é o compartilhado da Cloudflare, que os outros sites do servidor já exigem (ADR-27 §2.8, revista em 2026-12-25). Nenhum certificado é enviado à Cloudflare, nem por zona nem por endereço.
- Requisito: a imagem do gateway define `WORKDIR` na pasta publicada; fora dela, o `wwwroot` não é achado e as telas saem sem estilo. Conferir que `/site.css` responde `200`.
- Requisito: o runbook diz o que acontece com o Redis apagado: todos saem e entram de novo, os convites e códigos pendentes se perdem, a contagem de códigos errados zera e, para guardar de novo as chaves dos formulários, o gateway precisa reiniciar.
- Requisito: o runbook diz o que acontece com o relógio do servidor adiantado: os códigos do aplicativo falham, e os de recuperação não. Depois de corrigido, a pessoa pode ser recusada até a hora alcançar o último código aceito e o corte de sessões, gravados no futuro. Conferir que o servidor sincroniza por NTP.
- Requisito: a subida recusa `DB_SCHEMA` com nome que o banco não usaria igual (maiúscula, hífen) e parâmetro desconhecido em `DATABASE_URL`.
- Parte local feita em 2026-12-24, provada no Docker desta máquina: compose, imagens, `deploy-pessoal.sh`, `backup-pessoal.sh`, runbook, `secret-scan.yml`, hook, recusa de `DB_SCHEMA` e `DATABASE_URL`, e a busca por "jose" achando "José" na imagem do gateway.
- Rajada medida em 2026-12-24, duas vezes, com 4 CPUs e 384 MB: 280 logins, 60 e 57 atendidos, o resto `503`, nenhuma resposta errada; `/auth/me` em até 320 ms; nenhum reinício. O pico do Identity foi 370 dos 384 MB (ADR-27 §2.9).
- Decidido pelo coordenador em 2026-12-24, por causa dessa folga: o Identity passa a 512 MB, com o heap do .NET preso em 288 MB. Rajada repetida duas vezes: mesmo critério atendido, pico de 387 MB, folga de 125.
- Falta a parte da VPS: certificado por endereço, Caddy, conferência do IP pela Cloudflare, memória após 1 h, reboot, NTP, monitores e cron do backup.
- Gate: padrão; conferência manual.
- Status: em andamento

### T-018 — Caddy e Planner
- What: snippet `(login)` testado da ADR-27 §2.8 e remoção do cookie em **todos** os `reverse_proxy`. Migrar só o Planner. `caddy validate`, cópia do arquivo atual e `reload`.
- Satisfies: AC-008.1, AC-003.6 `[manual]` na VPS.
- Depends on: T-017
- Done when: o Planner abre pelo portal; `X-Auth-Email` forjado não passa; um eco temporário não recebe o cookie; voltar ao gateway antigo e retornar foi feito uma vez; os demais sites respondem como antes.
- Requisito: a Cloudflare não guarda em cache as respostas dos projetos protegidos, porque um arquivo em cache sairia sem passar pelo login. Conferir com um arquivo estático, sem sessão.
- Requisito: todo bloco com `(login)` exige o certificado de cliente da Cloudflare (`import cloudflare`); conferir que o acesso direto falha no TLS.
- Requisito: o `(login)` tira o `X-Real-IP` do cliente e responde `400` a `Connection` que cite `X-Auth-`; conferir os dois no eco, com o `Connection` também em duas linhas.
- Requisito: a versão mínima do Caddy é a 2.11.9, que descarta nomes de cabeçalho com `_` e `.`; conferir com `caddy version` antes do `reload`.
- Requisito: nenhum `trusted_proxies` no Caddy, porque com ele o `X-Forwarded-Host` do cliente entra na conferência do `Origin` (ADR-27 §2.8). Conferir com um `POST` que mande `X-Forwarded-Host` e `Origin` de outro endereço: `403`.
- Requisito: no Planner, conferir que nenhum `GET` muda dado, porque o `/verificar` só barra envio e WebSocket vindos de outro subdomínio (ADR-27 §4), e que nenhuma resposta libera outra origem por CORS. Toda página dele responde com `frame-ancestors 'self'`, posto pelo projeto ou pelo Caddy, para outro subdomínio não a abrir dentro da sua e induzir um clique. Conferir também, com o Caddy de verdade: salvar pelo navegador funciona, e um `POST` com `Origin` de outro subdomínio dá `403`.
- Requisito: o Planner, e qualquer projeto que reconheça o dono pelo `X-Auth-Email`, passa a comparar o `X-Auth-UserId`, o identificador da conta, que não muda: um e-mail pode trocar de dono, por troca ou por anonimização seguida de conta nova. O `X-Auth-User` não serve, porque leva o nome da pessoa. É o que diz a tabela da ADR-27 §2.8.
- Feito em 2026-12-25: aplicado, desfeito e aplicado de novo na VPS, com os demais sites respondendo como antes. O Planner abre e salva pelo portal; identificador forjado, acesso direto e `Host` trocado são recusados; as respostas dele não ficam em cache; um cookie marcado, enviado a 15 sites, só chegou ao portal. O `400` ao `Connection` que cita `X-Auth-` foi medido só no ensaio local, com a mesma versão do Caddy: pela Cloudflare, o pedido sem sessão deu `401`.
- Status: done

### T-019 — Grafana, Kuma e Forca
- What: um por vez, com um dia entre eles. Grafana com `auth.proxy` restrito à rede do Caddy e leitor por padrão; promover o dono à mão. Kuma com as rotas públicas atuais intactas. Forca só em `/ops*` e `/api/admin/*`, com `/logout` apontando para o novo. `stream_timeout 1h` nos três.
- Satisfies: AC-002.9, AC-004.3, AC-008.1, AC-008.2 `[manual]`.
- Depends on: T-018
- Done when: a lista de rotas públicas, medida antes e depois, é igual; o Grafana não pede segundo login; o jogo segue aberto ao público.
- Requisito: como na T-018, o Grafana e a Forca reconhecem a pessoa pelo `X-Auth-UserId`, nunca pelo `X-Auth-Email` nem pelo `X-Auth-User`. No Grafana, ele é o usuário do `auth.proxy`; conferir que trocar o e-mail da conta não cria outra e que uma conta nova com o e-mail antigo não entra na de antes.
- Requisito, em cada um: conferir que nenhum `GET` muda dado e que nenhuma resposta libera outra origem por CORS, como na T-018. Isso inclui o `/logout`. O `frame-ancestors 'self'` da T-018 também vale aqui. No Kuma e no Grafana, conferir que o WebSocket abre pelo navegador e que, com `Origin` de outro subdomínio, dá `403`. Na Forca, o mesmo em `/ops*` e `/api/admin/*`; se a página do jogo, em outro endereço, chamar essas rotas, a chamada para de funcionar.
- Status: todo

### T-020 — Aposentar o antigo
- What: depois de 7 dias sem voltar atrás, desligar o login próprio do Kuma, redirecionar `auth.` para `portal.`, parar o gateway antigo com backup final e atualizar runbook, README desta branch e `STATE.md`.
- Satisfies: AC-008.3, AC-002.9 (Kuma) `[manual]`, métricas da §7 do PRD.
- Depends on: T-019
- Done when: nenhum bloco do Caddy cita a porta 8099; o container antigo está parado, com volume e dump guardados; os 7 dias estão registrados.
- Status: todo

---

## Linha de base

- Commit base: `eda202b` (o mesmo da tag `faculdade-v1`).
- `dotnet build IdentityService.slnx --warnaserror`: 0 avisos, 0 erros.
- `dotnet test IdentityService.slnx`: verde. 1.011 em `IdentityService.Tests` + 211 em `IdentityService.Acceptance` = **1.222**.

## Testes removidos

| Tarefa | Teste ou arquivo | Módulo removido |
|---|---|---|
| T-002 | `F00AceitacaoTests.cs`: `CA_14_1_EnfileiramentoEPublicacaoEV01EmpresaCadastrada`, `CA_14_2_PublicacaoEV02TenantBloqueadoComPersonificacaoAtiva`, `CA_14_3_PublicacaoEV03UsuarioBloqueadoTentativasLoginIncorretas`, `CA_14_4_PublicacaoEV03UsuarioBloqueadoSuspensaoAdministrativa`, `CA_14_5_PublicacaoEV04SessaoComprometidaAFamiliContext`, `CA_14_6_LimiarTemporalPublicacaoOutboxRNF05EmLote`, `CA_14_7_CicloRetentativasETransicaoFailedApos5TentativasFalhadas`, `CA_14_8_ResilienciaWorkerSobIndisponibilidadeBrokerKafka` | M14Eventos |
| T-002 | `AwsProntidaoTests.cs`: `Kafka_SemVariaveis_NaoAlteraAConfiguracao`, `Kafka_SaslSsl_ScramSha256_MapeiaTudo`, `Kafka_Ssl_ComCa_SemSasl`, `Kafka_ProtocoloInvalido_Falha`, `Kafka_MecanismoInvalido_Falha`, `Kafka_SaslIncompleto_FalhaSemVazarSenha`, `Kafka_VariaveisSaslSemProtocoloSasl_Falha`, `Kafka_RegistroDoModulo_FalhaCedoComConfiguracaoInvalida` | M14Eventos (`KafkaClientSettings`) |
| T-002 | `EmpresaEstadoCargaTests.cs` (arquivo inteiro): `AC_006_1_Carga_GravaUmEv06PorTenantExistente`, `AC_006_2_CargaRepetida_NaoGravaParaOTenantComAMesmaVersao`, `AC_006_2b_UltimoEv06VeioDoEp08_CargaNaoRegrava`, `AC_006_3_DuasInstanciasJuntas_UmEventoPorTenantEVersao`, `AC_006_3_TravaOcupadaAlemDoTimeoutDeComando_CargaEsperaENaoAborta`, `AC_006_4_TenantMudaDepoisDaCarga_GravaEventoComVersaoMaior`, `AC_006_5_FalhaNumTenant_SeguePeloDemaisESemDadosDaEmpresaNoLog`, `AC_006_6_SemVariavel_CargaNaoRoda`, `AC_006_7_CargaSemToken_CabecalhosDoContrato`, `AC_007_3_CargaTerminada_LogComQuantidades`, `AC_007_4_CargaSemTenantCnpjNemRazaoSocialComoEtiqueta` | M14Eventos (carga inicial do EV-06). `AC_009_1` continua, sem a carga, em `M04TenantRoleRestritaTests.cs` |
| T-002 | `EmpresaEstadoMetricasTests.cs` (arquivo inteiro): `AC_007_1_Ev06Confirmado_ContaPublicadoComTopicoEmpresaAtualizada`, `AC_007_2_Ev06Falha_ContaFalhaComTopicoEmpresaAtualizada` | M14Eventos (métricas da publicação) |
| T-002 | `M01ExcluirUsuarioTests.cs`: `AC_005_8_ComOEventoDesligado_ExclusaoNaoGravaNoOutbox`, `AC_005_14_ComEventoLigado_RestauracaoGravaRestoredComOStatusRestaurado` | Outbox (evento de usuário) |
| T-002 | `M01PlatformAdminBootstrapTests.cs`: `AC_004_4_Criacao_NaoGravaEventoNaOutbox` | Outbox (só conferia que não havia evento) |
| T-002 | `M04EmpresaEstadoTests.cs` (arquivo inteiro): `T002_Interruptores_AusenteOuVazioDesliga_TrueFalseUmZeroAceitos`, `T002_CargaInicial_SoValeComAPublicacaoLigada`, `T002_CargaSemPublicacao_AvisaENadaRoda_SemEv06Gravado`, `AC_005_3_InterruptorInvalido_FalhaASubidaSemOValor`, `AC_001_1_Payload_TrazTodosOsCamposNasDuasGrafias`, `AC_001_2_Scopes_ListaCompletaComTenantAdminEInativos`, `AC_001_3_Evento_TopicoEChave`, `AC_001_4_Evento_MesmosCabecalhosDoEv01ComContextJwsValido`, `AC_001_5_UpdatedAtEhOValorDoBancoEOccurredAtOInstanteDaGravacao`, `AC_001_6_Payload_SemDadosDeUsuarioSenhaOuToken`, `AC_001_7_LegalName_Completo`, `AC_002_1_CadastroDeTenant_GravaEv06ActiveComEscopos`, `AC_002_4_TransacaoDesfeita_NaoDeixaEvento`, `AC_002_5_Evento_NaMesmaTransacaoDaMudanca`, `AC_003_1_Ep06_Ev01Inalterado`, `AC_003_4_Ep06_RespostaHttpInalterada`, `AC_005_1_InterruptorDesligado_NaoGravaEvento_NemComBancoSemOTopico`, `AC_002_2_Suspensao_GravaEv06Suspended`, `AC_002_3_Reativacao_GravaEv06Active`, `AC_002_6_SuspensaoEReativacao_UpdatedAtCresce`, `AC_002_7_StatusRepetido_NaoGravaEv06`, `AC_003_2_Ep08Suspensao_Ev02Inalterado`, `AC_003_3_Reativacao_NaoGravaEv01NemEv02`, `AC_003_4_Ep08_RespostaHttpInalterada`, `AC_005_2_InterruptorLigado_GravaEv06EmCadaMudancaPrevista` | M14Eventos (EV-06 `empresa_atualizada` e interruptores `EMPRESA_EVENT_*`). As asserções do formato da resposta HTTP de `AC_003_4_*` passaram para `CA_07_1` (M04TenantsTests) e `CA_09_1` (M12EstadoTenantTests) |
| T-002 | `M04GrupoEconomicoTests.cs`: `AC_011_6_Criacao_NaoGravaEvento` | Outbox (só conferia que não havia evento) |
| T-002 | `M05CadastroUsuarioTests.cs`: `CA_NEW08_13_Cadastro_GravaEv05ComContextJwsSemDadosPessoais` | Outbox (EV-05) |
| T-002 | `M11EmpresaEstadoTopicoTests.cs` (arquivo inteiro): `AC_004_1_Migracao_AceitaOTopicoNovoEOsCincoAntigos`, `AC_004_2_Migracao_AplicaEmBaseExistenteSemAlterarAsAnteriores`, `AC_004_3_TopicosAntigos_ContinuamAceitosAposAMigracao`, `AC_004_4_ScriptDba_EhIdempotente`, `AC_004_1b_Down_VoltaAosCincoEFalhaComLinhaNova` | Outbox (tópico permitido em `outbox_message` e script DDL desse tópico) |
| T-002 | `M11GestaoUsuariosEsquemaTests.cs`: `RT_5_Outbox_AceitaUsuarioAtualizadoEMantemOsAnteriores` | Outbox (tópicos aceitos por `outbox_message`) |
| T-002 | `M14EventoUsuarioAtualizadoTests.cs` (arquivo inteiro): `Interruptor_AusenteOuVazioDesligado_AceitaTrueFalse10`, `Interruptor_ValorInvalido_FalhaCitandoSoONome`, `AC_005_8_InterruptorDesligado_ExclusaoNaoGravaNada`, `AC_005_8_InterruptorLigado_ExclusaoGravaDeletedSemDadoPessoal`, `AC_005_14_Restored_TrazOStatusRestauradoEPayloadSemCampoPessoal`, `EnqueueUserUpdated_Desligado_DevolveNullENaoAdicionaLinha` | M14Eventos (evento de usuário e interruptor `USUARIO_EVENT_ENABLED`) |
| T-002 | `M14EventosTests.cs` (arquivo inteiro): `CA_14_1_Borda_EnfileiramentoEPublicacao_EV01_EmpresaCadastrada`, `CA_14_2_Borda_Publicacao_EV02_TenantBloqueado_PersonificacaoAtiva`, `CA_14_3_Borda_Publicacao_EV03_UsuarioBloqueado_TentativasLogin`, `CA_14_4_Borda_Publicacao_EV03_UsuarioBloqueado_SuspensaoAdministrativa`, `CA_14_5_Borda_Publicacao_EV04_SessaoComprometida_FamilyContext`, `CA_14_6_Borda_LimiarTemporalPublicacaoOutbox_Lote`, `CA_14_7_Borda_CicloRetentativasETransicaoFailed_AposCincoFalhas`, `CA_14_8_Borda_ResilienciaWorker_IndisponibilidadeBrokerKafka` | M14Eventos (outbox e worker Kafka) |
| T-002 | `Observabilidade09Tests.cs`: `CA_NEW09_11_ComOtlpETraceAtivo_EventoLevaTraceparentDoPedido`, `CA_NEW09_12_SemOtlp_PedidoHttpRealComTraceparent_EventoSaiSemTraceparent`, `CA_NEW09_12b_OutboxDireto_ComActivityMasSemOtlp_NaoGravaTraceparent` | Outbox (`traceparent` no evento) |
| T-002 | `QaObservabilidadeTests.cs`: `A05_LogsDoKafka_PassamPeloILogger` | M14Eventos (log do cliente Kafka) |
| T-002 | `QaOutboxTests.cs` (arquivo inteiro): `A01_QuedaCurtaDoBroker_NaoGastaTentativaEEntregaCadaEventoUmaVez`, `A01_QuedaLonga_RetentaSemFailedPrematuroEEntregaUmaVezAoVoltar`, `A01_Lote_ComBrokerFora_NaoSegura_N_VezesOTimeout`, `A01_TimeoutDeEntrega_PadraoEConfiguravel`, `A01_TimeoutDeEntregaInvalido_ImpedeASubida` | M14Eventos (publicador contra o broker) |
| T-002 | `ArquiteturaStatusContaTests.cs`: linha de `[InlineData]` `message.Status = OutboxStatus.PUBLISHED` | Outbox |
| T-002 | `M11GestaoUsuariosPedido1ScriptTests.cs`: linha de `[Theory]` `outbox` de `RT_5_VoltaPedido1_ComDadoNovo_*` | Outbox |
| T-003 | `M06ImpersonationTests.cs` (arquivo inteiro): `CA_06_1_Borda_*`, `CA_06_2_Borda_*`, `CA_06_3_Borda_*`, `CA_06_4_Borda_*`, `CA_06_5_Borda_*`, `CA_06_6_Borda_*`, `CA_06_7_Borda_*` | M06Impersonation |
| T-003 | `M16ContasServicoTests.cs` (arquivo inteiro): `CA_NEW06_1` a `CA_NEW06_9`, `SeedDemo_ContasDeServico_AplicamNoEsquemaEConferemComOSegredoDocumentado`, `TokenIssuer_TokenDeServico_NaoAceitaFamiliaNemImpersonation`. A prova de que o `seed-demo.sql` aplica no esquema passou para `SeedDemo_AplicaNoEsquemaMigrado` (M11EsquemaTests) | M16ContasServico |
| T-003 | `M16ContasServicoBootstrapTests.cs` (arquivo inteiro): os 9 `T015_*` | M16ContasServico |
| T-003 | `AuthIntrospectTests.cs` (arquivo inteiro): os 8 `Introspect_*` | `IntrospectEndpoint` |
| T-003 | `F00AceitacaoTests.cs`: `CA_11_6_EmissaoTokenImpersonationOmissaoFidEPresencaActViaIF06` e o caso `act` + `fid` de `CA_11_7` | Claim `act` |
| T-003 | `F01AceitacaoTests.cs`: `CA_06_1_*`, `CA_06_2_*`, `CA_06_3_*`, `CA_06_4_*`, `CA_06_5_*`, `CA_06_6_*`, `CA_06_7_*` | M06Impersonation |
| T-003 | `F01AceitacaoTests.cs`: `CA_02_2_RejeicaoDeTokenSobImpersonation`, `CA_05_2_LogoutDeSessaoSobImpersonationComCorpoVazioETicketNoLimiteDeTamanho` | Claim `act` |
| T-003 | `M03ContextoTests.cs`: `CA_02_2_Borda_RejeicaoDeTokenSobImpersonation`; `M09LogoutTests.cs`: `CA_05_2_Borda_LogoutDeSessaoSobImpersonationComCorpoVazioETicketNoLimite`; `M08ContaExcluidaSessaoTests.cs`: `RT_6_Impersonation_AlvoExcluido_RecusadoComoInexistente`; `M07ChavesTests.cs`: `CA_11_4_Borda_ValidacaoInvariantes_Impersonation`; `AuthMeTests.cs`: `CA_QW02_3_TokenDeImpersonation_DevolveAct` | Claim `act` e M06Impersonation |
| T-003 | `M01AnonimizarUsuarioTests.cs`: `AC_015_13_TokenComAct_Recebe403SemAnonimizar`; `M01DesbloquearUsuarioTests.cs`: `AC_009_8_ComAct_403_ENadaMuda`; `M01ExcluirUsuarioTests.cs`: `AC_005_3_TokenComAct_Recebe403`; `M02RevogarSessoesTests.cs`: `AC_012_8_ComAct_403NasDuasRotas`; `M05PapeisMembroTests.cs`: `AC_003_13_TokenComAct_403`; e os trechos com token `act` dentro dos testes que continuam (o `401` é provado em `T003_TokenComAct_Recusado401`) | Claim `act` |
| T-003 | `ArquiteturaEscritaTests.cs`: `Detector_de_negacao_de_act_reconhece_o_guarda` virou `Detector_reconhece_o_guarda`; `M00GestaoUsuariosGuardiaoTests.cs`: casos de `act` e a coluna `isWrite` | Claim `act` |
| T-003 | `M01ExcluirUsuarioTests.cs`: linha `[InlineData("SUPPORT_AGENT")]` de `AC_005_2` (o caso `NONE` já existia); `AC_005_13` deixa de ser `[Theory]` e prova a conta `NONE` | Papel `SUPPORT_AGENT` |
| T-003 | `TelemetryTests.cs`: casos de token de personificação e de serviço de `CA_NEW07_1` | M06Impersonation e M16ContasServico |
| T-003 | `F01AceitacaoTests.cs`: `CA_Introspect_TokenValido_RetornaActiveTrueEWarningEHeader`, `CA_Introspect_TokenInvalidoOuRevogado_RetornaActiveFalse` | `IntrospectEndpoint` |
| T-003 | `M01ContasPlataformaTests.cs`: casos `SUPPORT_AGENT` de `AC_012_1` (segunda conta do laço), `AC_012_5` (chamador), `AC_013_1` (reemissão cobre um papel) e `AC_013_2` (chamador, junto do caso `act`) | Papel `SUPPORT_AGENT` |
| T-003 | `M04GrupoEconomicoTests.cs`: chamadores `SUPPORT_AGENT` e `act` de `AC_011_3` | Papel `SUPPORT_AGENT` e claim `act` |
| T-003 | `M12EstadoTenantTests.cs` e `F03AceitacaoTests.cs`: linha `SUPPORT_AGENT` de `CA_09_3` trocada por conta sem papel | Papel `SUPPORT_AGENT` |
| T-003 | `M07ChavesTests.cs`: asserção de `FamilyId` nulo em `CA_11_5` (o tipo não permite mais) | M16ContasServico |
| T-022 | `M05CadastroUsuarioTests.cs`: `CA_NEW08_2_UsuarioCriado_EhMembroComPapeisPedidos`, `CA_NEW08_3b_EscopoInativo_422ENenhumUsuarioCriado`, `CA_NEW08_4_PlatformAdmin_CadastraEmQualquerTenant_E404TenantInexistente`; o caso `CA_NEW08_3` de papel inexistente e, nos demais, as asserções de `member_id`, vínculo, papéis, `is_owner`, `can_view_group`, `MEMBER_ADDED` e `tenant_id`/`group_id` na auditoria. A atomicidade de `CA_NEW08_3` passou para `AC_005_2_convite_FalhaNaGravacao_500ENadaFica` | Vínculo, papel e tenant na criação (EP-15) |
| T-022 | `M05CadastroUsuarioTests.cs`: `CA_NEW08_20_Reemissao_PessoaComVinculoEmOutroGrupo_403ParaAdmins_200PlatformAdmin`, `CA_NEW08_21_Reemissao_ContaLockedComVinculoEmOutroGrupo_403ContinuaLocked`; os 404 de tenant inexistente e de alvo sem vínculo em `CA_NEW08_16`, o 403 de `TENANT_ADMIN` sem vínculo do alvo, e os 200 de `TENANT_ADMIN` (agora 403) | Escopo de tenant e grupo na senha temporária (EP-17, C17) |
| T-022 | `M01ContasPlataformaTests.cs`: em `AC_013_2`, o 404 para conta com vínculo a tenant e para conta `NONE`; em `AC_012_4`, o 400 para `platform_role = NONE`; a senha temporária na resposta da criação (`AC_012_1`), provada agora na rota de senha temporária | Rotas de conta da plataforma (EP-20, EP-21): a rota nova vale para qualquer conta e a criação não devolve senha |
| T-022 | `M05CadastroUsuarioTests.cs`: em `AC_014_6`, o `503` na criação com o envio desligado e o `credential_mode`; em `CA_NEW08_9`, os casos de `credential_mode`, `role_ids`, `is_owner` e `can_view_group` | Modo de credencial e vínculo no corpo (EP-15). O envio desligado agora cria com `invite_sent: false` (`AC_005_2_convite_EnvioDesligado_...`) |
| T-022 | `M05CadastroUsuarioTests.cs`: os casos de 403 por permissão (`membro:vincular`), outro tenant e escopo `BUYER` de `CA_NEW08_5`, `CA_NEW08_19` e `AC_014_8`, e os de outro tenant e permissão de `AC_014_5_Reenvio_SemTrocaPendente404_ActEOutroTenant403_SemEnviar`. A recusa de quem não é `PLATFORM_ADMIN` está em `AC_005_2_convite_ContaComum403_SemToken401_NasTresRotas_SemCriarNemEnviar` | Autorização por permissão, tenant e escopo (C15): as rotas de conta só aceitam `PLATFORM_ADMIN` |
| T-004 | `F02AceitacaoTests.cs` (arquivo inteiro): `CA_07_1_SucessoPorTenantAdminAcrescentandoEscopoAdministrativo`, `CA_07_1_Borda_SucessoPorTenantAdminAcrescentandoEscopoAdministrativo`, `CA_07_2_SucessoPorPlatformAdminSemVinculoDeMembro`, `CA_07_2_Borda_SucessoPorPlatformAdminSemVinculoDeMembro`, `CA_07_3_ConflitoDeUnicidadeAoCadastrarCnpjExistenteOuReenvio`, `CA_07_3_Borda_ConflitoDeUnicidadeAoCadastrarCnpjExistenteOuReenvio`, `CA_07_4_RejeicaoPorDadosInvalidosDeCnpjOuGeolocalizacao`, `CA_07_4_Borda_RejeicaoPorDadosInvalidosDeCnpjOuGeolocalizacao`, `CA_07_5_RollbackTotalNaCriacaoDeTenantAposFalhaSimulada`, `CA_07_5_Borda_RollbackTotalNaCriacaoDeTenantAposFalhaSimulada`, `CA_07_6_NegacaoDeAutorizacaoParaChamadoresSemPrivilegio`, `CA_07_6_Borda_NegacaoDeAutorizacaoParaChamadoresSemPrivilegio`, `CA_07_7_RejeicaoDeGrupoEconomicoInexistenteOuSuspenso`, `CA_07_7_Borda_RejeicaoDeGrupoEconomicoInexistenteOuSuspenso`, `CA_07_8_RejeicaoDeFormatoDeEntradaMalformada`, `CA_07_8_Borda_RejeicaoDeFormatoDeEntradaMalformada`, `CA_08_1_VinculacaoDeMembroComSucessoPorTenantAdmin`, `CA_08_1_Borda_VinculacaoDeMembroComSucessoPorTenantAdmin`, `CA_08_2_VinculacaoComSucessoPorPlatformAdmin`, `CA_08_2_Borda_VinculacaoComSucessoPorPlatformAdmin`, `CA_08_3_ConflitoDeUnicidadeAoVincularMembroJaExistente`, `CA_08_3_Borda_ConflitoDeUnicidadeAoVincularMembroJaExistente`, `CA_08_4_RejeicaoAoAtribuirPapelComEscopoInativoNoTenant`, `CA_08_4_Borda_RejeicaoAoAtribuirPapelComEscopoInativoNoTenant`, `CA_08_5_RollbackTotalNaVinculacaoDeMembroAposFalhaSimulada`, `CA_08_5_Borda_RollbackTotalNaVinculacaoDeMembroAposFalhaSimulada`, `CA_08_6_NegacaoDeAutorizacaoParaChamadoresSemPermissao`, `CA_08_6_Borda_NegacaoDeAutorizacaoParaChamadoresSemPermissao`, `CA_08_7_RejeicaoAoReferenciarRecursoInexistente`, `CA_08_7_Borda_RejeicaoAoReferenciarRecursoInexistente`, `CA_08_8_RejeicaoDeFormatoDeEntradaMalformada`, `CA_08_8_Borda_RejeicaoDeFormatoDeEntradaMalformada` | M04 e M05 (tenants e vínculos) |
| T-004 | `AuthLoginAutoContextTests.cs` (arquivo inteiro): `CA_QW01_1_SemCamposNovos_MantemRespostaETokenNone`, `CA_QW01_2_AlvoExplicito_EmiteTokenSingleEPersisteContextoNaFamilia`, `CA_QW01_3_AutoContextoComUmUnicoContexto_EmiteTokenSingle`, `CA_QW01_4_AutoContextoAmbiguo_CaiNoLoginPadrao`, `CA_QW01_5_AlvoSemVinculo_Devolve403ENaoCriaSessao`, `CA_QW01_6_CamposNovosMalformados_Devolvem400`, `CA_QW01_7_PalavraPasseErradaComAlvoValido_Devolve401` | Contexto automático no login. As chaves da resposta passaram para `PessoalAdministracaoTests` |
| T-004 | `CargaContasTesteTests.cs` (arquivo inteiro): `AC_007_2_CargaEmBaseNova_CriaTodasAsPersonasELoginFunciona`, `AC_007_3_CargaRepetida_RetomaPeloEstadoGuardadoSemDuplicar`, `AC_007_3b_CargaSemEstado_409InterrompeComMensagemSemDuplicar`, `AC_007_4_CadaTenantCriado_GravaEv01ComContextJws` | Carga de contas por tenant, papel e contexto |
| T-004 | `M03ContextoTests.cs` (arquivo inteiro): `CA_02_1_Borda_TrocaParaSingleNoUltimoSegundoDoToken`, `CA_02_3_Borda_RejeicaoDePayloadInvalido`, `CA_02_4_Borda_InelegibilidadeEmSingle`, `CA_03_1_Borda_TrocaParaMacroGroupNoLimiteDe50Tenants`, `CA_03_2_Borda_InelegibilidadeEmMacroGroup`, `CA_03_3_Borda_Rejeicao401SemRtAtivo`, `CA_03_4_Borda_ConcorrenciaComMesmoToken` | M03 (troca de contexto) |
| T-004 | `M04GrupoEconomicoTests.cs` (arquivo inteiro): `AC_011_1_PlatformAdmin_CriaGrupo201`, `AC_011_2_NomeRepetido_409ENadaCriado`, `AC_011_2b_DuasCriacoesSimultaneas_UmaCriaOutraRecebe409`, `AC_011_3_SemPermissao_403_SemToken_401`, `AC_011_4_CorpoInvalido_400ENadaCriado`, `AC_011_5_Criacao_GravaAuditoriaSemDadosPessoais`, `AC_008_1_GrupoCriado_EhAceitoPeloEp06`, `AC_001_6_AdminDaSubida_CriaTenantPeloEp06` | M04 (grupo econômico) |
| T-004 | `M04TenantRoleRestritaTests.cs` (arquivo inteiro): `AC_009_1_CadastroEStatus_ComRoleSemPermissaoForaDoSchema` | M04 e RLS |
| T-004 | `M04TenantsTests.cs` (arquivo inteiro): `CA_07_1_SucessoPorTenantAdminAcrescentandoEscopoAdministrativo`, `CA_07_2_SucessoPorPlatformAdminSemVinculoDeMembro`, `CA_07_3_ConflitoDeUnicidadeAoCadastrarCnpjExistente`, `CA_07_4_RejeicaoPorDadosInvalidosDeCnpjOuGeolocalizacao`, `CA_07_4_Borda_LimitesGeolocalizacaoValidos`, `CA_07_5_RollbackTotalNaCriacaoDeTenantAposFalhaSimulada`, `CA_07_6_NegacaoDeAutorizacaoParaChamadoresSemPrivilegio`, `CA_07_7_RejeicaoDeGrupoEconomicoInexistenteOuSuspenso`, `CA_07_8_RejeicaoDeFormatoDeEntradaMalformada`, `CA_07_8_Borda_ComprimentoLegalName`, `ITenantStatusWriter_SetStatusAsync_AlteraStatusEUpdatedAt`, `ITenantStatusWriter_SetStatusAsync_EstadoRepetidoNaoAltera`, `ITenantStatusWriter_SetStatusAsync_TenantInexistenteRetornaNull` | M04 (tenants) |
| T-004 | `M05CatalogoPapeisTests.cs` (arquivo inteiro): `AC_008_1_Catalogo_RetornaOsPapeisGlobaisSemeados_OrdenadosPorEscopoENome`, `AC_008_2_Catalogo_ComTenantAtivo_AceitaOTenantDoToken_ESoTrazGlobaisAntesDaFase4`, `AC_008_3_Catalogo_TenantForaDoAlcance_Retorna404_EInexistenteTambem`, `AC_008_4_Catalogo_SemToken_Retorna401`, `AC_008_5_Catalogo_SemPermissaoDeLeitura_Retorna403` | M05 (papéis) |
| T-004 | `M05DetalharMembroTests.cs` (arquivo inteiro): `AC_002_1_Detalhe_Retorna200_ComCamposDoItem_MaisTrocaDeSenha_Bloqueio_E_Atualizacao`, `AC_002_2_MemberIdInexistenteNoTenant_Retorna404`, `AC_002_3_MemberIdDeOutroTenant_Retorna404`, `AC_002_4_UsuarioComSoftDelete_Retorna404`, `AC_002_5_DetalheSemHashNemSegredo`, `AC_002_6_SemMembroListarESemSerPlatformAdmin_Retorna403` | M05 (vínculos) |
| T-004 | `M05EditarVinculoTests.cs` (arquivo inteiro): `AC_006_1_AC_006_3_AC_006_6_IsOwner_AtualizaRevogaSessoesDoTenantEAudita`, `AC_006_2_CanViewGroup_AtualizaESemMudancaDevolve200SemRevogarNemAuditar`, `AC_006_4_CorpoInvalido_400SemGravarNada`, `AC_006_5_UltimoDono_409SemGravarNada`, `AC_006_7_AC_006_9_SemPermissaoOuComAct_403SemGravarNada`, `AC_006_8_VinculoDeOutroTenantInexistenteOuExcluido_404` | M05 (vínculos) |
| T-004 | `M05ListarMembrosTests.cs` (arquivo inteiro): `AC_001_1_Lista_Item_ComCamposDoTdd_PapeisOrdenados_Ordenada`, `AC_001_2_Paginacao_Pagina2ETotais`, `AC_001_3_FiltroDeStatusDoVinculo_E_ValoresInvalidos`, `AC_001_4_BuscaPorNomeOuEmail_SemDiferenciarMaiusculas_Trim_E_Literais`, `AC_001_5_NenhumMembroCasa_Retorna200ComListaVazia`, `AC_001_6_TenantAlheioOuInexistente_Retorna404`, `AC_001_7_SemPermissaoOuSemToken_Retorna403Ou401`, `AC_001_8_UsuarioExcluido_NaoApareceNaLista_NemPelaBusca`, `AC_001_9_RespostaSemSegredo`, `AC_001_10_TamanhoPadrao20_LimiteMaximo100`, `Desempenho_EP26_P95Abaixo500msCom1000Membros` | M05 (vínculos) |
| T-004 | `M05MembrosTests.cs` (arquivo inteiro): `CA_08_1_VinculacaoDeMembroComSucessoPorTenantAdmin`, `CA_08_2_VinculacaoComSucessoPorPlatformAdmin`, `RT_6_VincularContaExcluida_404ComoInexistenteENadaGravado`, `CA_08_3_ConflitoDeUnicidadeAoVincularMembroJaExistente`, `CA_08_4_RejeicaoAoAtribuirPapelComEscopoInativoNoTenant`, `CA_08_5_RollbackTotalNaVinculacaoDeMembroAposFalhaSimulada`, `CA_08_6_NegacaoDeAutorizacaoParaChamadoresSemPermissao`, `CA_08_7_RejeicaoAoReferenciarRecursoInexistente`, `CA_08_8_RejeicaoDeFormatoDeEntradaMalformada`, `CA_08_Boundary_Exatamente10PapeisDistintos_Sucesso201`, `IMembershipWriter_AddCreatorMembership_AdicionaEntidadesNoChangeTracker`, `IMembershipWriter_SetGroupMembershipsStatusAsync_AlteraApenasNaoOwnersERetornaTenantsAfetados` | M05 (vínculos) |
| T-004 | `M05PapeisMembroTests.cs` (arquivo inteiro): `AC_003_1_TrocaDePapeis_SubstituiAListaEDevolveODetalhe`, `AC_003_2_PapelInexistente400_EscopoInativo422_SemGravarNada`, `AC_003_3_ListaVaziaRepetidaOuCorpoInvalido_400`, `AC_003_4_TrocaEncerraAsSessoesDoUsuarioNoTenant_EDerrubaOAccessTokenAntigo`, `AC_003_5_TrocaMantemAsSessoesDoUsuarioNosOutrosTenants`, `AC_003_6_RefreshAnteriorATroca_Recusado401`, `AC_003_7_NovoLoginAposATroca_TrazAsPermissoesNovas`, `AC_003_8_TrocaGravaAuditoriaComPapeisAnterioresENovos`, `AC_003_9_SemMembroEditarESemSerPlatformAdmin_403`, `AC_003_10_AntiEscalada_AdministrativoComPermissaoAMais403_OperacionalLiberado`, `AC_003_11_UltimoAdministrador_409_EDuasTrocasConcorrentes_SoUmaPassa`, `AC_003_12_MembroDeOutroTenant_TenantAlheio_OuContaExcluida_404` | M05 (papéis) |
| T-004 | `M05RemoverMembroTests.cs` (arquivo inteiro): `AC_004_1_AC_004_2_AC_004_3_AC_004_4_RemoveVinculoEPapeis_MantemContaEOutrosTenants_EncerraSessoesNoTenant`, `AC_004_5_UltimoAdministrador_409SemGravarNada`, `AC_004_6_Auditoria_GravaAtorUsuarioTenantEMetadados`, `AC_004_7_VinculoInexistenteOuDeOutroTenant_404_ESegundoDelete404`, `AC_004_8_AC_004_10_SemPermissaoOuComAct_403SemGravarNada`, `AC_004_9_MesmoUsuarioVinculadoDeNovo_201` | M05 (vínculos) |
| T-004 | `M05StatusMembroTests.cs` (arquivo inteiro): `AC_010_1_AC_010_2_AC_010_3_AC_010_6_Suspender_MarcaVinculoMantemOutroTenantRevogaSessoesEAudita`, `AC_010_4_AC_010_5_VinculoSuspenso_LoginNegadoEReativarLibera`, `AC_010_7_StatusInvalido_400SemGravarNada`, `AC_010_8_VinculoDeOutroTenantInexistenteOuExcluido_404`, `AC_010_9_SuspensaoGlobalManda_ReativarVinculoNaoLiberaLogin`, `AC_010_10_AC_010_11_SemPermissaoOuComAct_403SemGravarNada`, `UltimoAdministrador_Suspender_409SemGravarNada` | M05 (vínculos) |
| T-004 | `M11GestaoUsuariosPedido1ScriptTests.cs` (arquivo inteiro): `RT_5_ScriptPedido1_IgualAMigracaoEF_EIdempotente`, `RT_5_VoltaPedido1_SemDadoNovo_DevolveOEsquemaAnteriorERemoveOHistorico`, `RT_5_VoltaPedido1_ComDadoNovo_EhRecusadaSemAlterarNada`, `REQ_015_FuncaoDoScript_SoAlteraIpEMetadata`, `REQ_015_ScriptNoSchemaUsuarios_FuncaoUsaOSchemaDoServico` | Scripts `Docs/DDL-AWS-*`. A prova de que a função usa o schema do serviço passou para `REQ_015_ForaDoPublic_FuncaoUsaOSchemaDoServico` |
| T-004 | `M12EstadoTenantTests.cs` (arquivo inteiro): `CA_09_1_SuspensaoTenantComSucessoPorPlatformAdmin`, `CA_09_2_SuspensaoRepetidaTenantJaSuspensoIdempotente`, `CA_09_3_ValidacaoBordasMotivoEAutorizacao`, `CA_09_4_FalhaDependenciaRedisSuspensaoAbortaOperacao`, `CA_12_1_ReativacaoTenantSuspensoComRemocaoDenylist`, `CA_12_2_ReativacaoRepetidaTenantJaAtivoNaoRemoveRedis`, `CA_12_3_TentativaComTenantInexistenteOuUuidInvalido`, `CA_09_1_Borda_SuspensaoPorTenantAdminOwnerComSucesso`, `CA_09_3_Borda_SuspensaoPorTenantAdminNaoOwnerRejeitada` | M12 (status do tenant) |
| T-004 | `M13IsolamentoTests.cs` (arquivo inteiro): `CA_16_1_Borda_Camada2_FiltragemLeituraLinqOmiteRegistosForaDeAllowedTenants`, `CA_16_2_Borda_Camada2_LeituraComMultiplosTenantsEmVisaoMacroEModoBypass`, `CA_16_3_Borda_Camada3_InterceptorBloqueiaEscritaForaDeWriteTenantsOuGuidVazio`, `CA_16_4_Borda_Camada4_PoliticaRlsNoPostgreSqlRejeitaEscritaForaDeWriteTenants`, `CA_16_5_Borda_Camada4_AtualizacaoCruzadaAfetaZeroLinhasOuFalhaPorRls`, `CA_16_6_Borda_IF11_3_ExecucaoComBypassEReposicaoDeVariaveisNoEncerramento`, `CA_16_7_Borda_IF11_3_ReposicaoSobExcecaoEmTransacaoAbortadaSuprime25P02`, `CA_16_8_Borda_ReutilizacaoDeConexaoDoPoolOperaComIsolamentoLimpo` | M13 (RLS e filtros de tenant) |
| T-004 | `F00AceitacaoTests.cs`: `CA_11_4_EmissaoTokenViewModeSingleEOrdenacaoColecoesViaIF06`, `CA_11_5_EmissaoTokenViewModeMacroGroupFronteirasTenantsViaIF06`, `CA_11_7_RejeicaoCombinacoesInconsistentesClaimsITokenIssuer`, `CA_18_1_ResolucaoPapeisEPermissoesProprietarioTenantSingle`, `CA_18_2_ResolucaoContextoMacroGroupIntersecaoPermissoesEBordaVazio`, `CA_18_3_ValidacaoBordasListaTenantsMacroGroup`, `CA_18_5_ConsultaFiliacaoGrupoGetGroupMembershipAsyncComBypass` | Claims de contexto e resolução de papéis |
| T-004 | `F00AceitacaoTests.cs`: `CA_16_1_Camada2_FiltragemLeituraLinqOmiteRegistosForaAllowedTenants`, `CA_16_2_Camada2_LeituraMultiplosTenantsVisaoMacroEModoBypass`, `CA_16_3_Camada3_InterceptorBloqueiaEscritaForaWriteTenantsOuGuidVazio`, `CA_16_4_Camada4_PoliticaRlsPostgresRejeitaEscritaForaWriteTenants`, `CA_16_5_Camada4_AtualizacaoCruzadaAfetaZeroLinhasOuFalhaPorRls`, `CA_16_6_IF11_3_ExecucaoComBypassEReposicaoVariaveisEncerramento`, `CA_16_7_IF11_3_ReposicaoSobExcecaoTransacaoAbortadaSuprime25P02`; `CA_16_8` virou `CA_16_8_ReutilizacaoConexaoPool_NaoHerdaOPapelDaAplicacao` | M13 (RLS) |
| T-004 | `F00AceitacaoTests.cs`: partes de seed de papéis, tabelas de tenant e RLS de `CA_19_1`, `CA_19_2`, `CA_19_4` e `CA_19_5`; `CA_17_2` prova a unicidade pelo e-mail em vez do CNPJ | Esquema de tenant |
| T-004 | `F01AceitacaoTests.cs`: `CA_02_1_TrocaParaSingleNoUltimoSegundoDoToken`, `CA_02_3_RejeicaoDePayloadInvalido`, `CA_02_4_InelegibilidadeEmSingle`, `CA_03_1_TrocaParaMacroGroupNoLimiteDe50Tenants`, `CA_03_2_InelegibilidadeEmMacroGroup`, `CA_03_3_Rejeicao401SemRtAtivo`, `CA_03_4_ConcorrenciaComMesmoToken`; casos de tenant suspenso de `CA_04_4` e de denylist de tenant de `CA_05_8` | M03 e estado do tenant |
| T-004 | `F03AceitacaoTests.cs`: `CA_09_1_SuspensaoDeTenantComSucessoPorPlatformAdmin`, `CA_09_2_SuspensaoRepetidaDeTenantJaSuspensoEIdempotenteERepeteEfeitos`, `CA_09_3_ValidacaoDeBordasDoMotivoEAutorizacaoNaSuspensao`, `CA_09_4_FalhaDeDependenciaDoRedisNaSuspensaoAbortaOperacao`, `CA_12_1_ReativacaoDeTenantSuspensoComRemocaoDaDenylist`, `CA_12_2_ReativacaoRepetidaDeTenantJaAtivoNaoRemoveNoRedis`, `CA_12_3_TentativaComTenantInexistenteOuUuidInvalido` e o par `_Borda_` de cada um | M12 |
| T-004 | `F03AceitacaoTests.cs`: `CA_10_2_SuspensaoEmGrupoPorTenantAdminAlteraNaoDonos`, `CA_10_2_Borda_SuspensaoEmGrupoPorTenantAdminAlteraNaoDonos`, `CA_10_3_Borda_RejeicaoSeC9ForViolada`, `CA_13_2_ReativacaoEmGrupoPorTenantAdminSemAlteracao`, `CA_13_2_Borda_ReativacaoEmGrupoPorTenantAdminSemAlteracao`; `CA_10_3_RejeicaoSeC9ForViolada` virou `CA_10_3_ContaComumNaoAlteraStatus` | Admin de tenant no status da conta |
| T-004 | `M10EstadoUsuarioTests.cs`: `CA_10_2_SuspensaoEmGrupoPorTenantAdminAlteraNaoDonos`, `CA_13_2_ReativacaoEmGrupoPorTenantAdminSemAlteracao`; `CA_10_3_RejeicaoSeC9ForViolada` virou `CA_10_3_ContaComumNaoSuspendeNinguem` | Admin de tenant no status da conta |
| T-004 | `M05GestaoUsuariosProtecaoTests.cs` (agora `M10ProtecaoPlataformaTests.cs`): `RT_4_ChaveDaTrava_EhEstavelPorTenant`, `AC_003_11_AdministradorDoTenant_ContaSoVinculoAtivoUsuarioAtivoOuLockedComPapelAdmin`, `AC_003_11_UltimoAdministrador_Da409_EComDoisPassa`, `RT_4_TenantLegadoSemAdministrador_NaoBloqueiaOQueNaoPiora`, `AC_006_5_UltimoDono_Da409_SemDonoNaoTrava`, `RT_4_TravaDeUmTenant_NaoBloqueiaOutroTenant`; `AC_003_11_DuasTrocasSimultaneasNoUltimoAdministrador_SoUmaPassa` virou `AC_005_17_DuasMutacoesSimultaneasNosDoisUltimos_SoUmaPassa` | Último administrador e último dono do tenant |
| T-004 | `M02AccessRevokerTests.cs`: `UserInTenants_RevogaPorTenantsEGravaDenylist`, `UserInTenants_SemTenantsNaoRevogaRefreshMasGravaDenylist`; `M02RefreshEscopoTests.cs`: `RevogacaoPorTenant_RefreshFuncionaNosOutrosTenantsEFalhaNoDoEscopo`; `M02RefreshTests.cs`: caso de tenant suspenso de `CA_04_4`; `M09LogoutTests.cs`: caso de denylist de tenant de `CA_05_8` | Revogação e denylist por tenant |
| T-004 | `M00GestaoUsuariosGuardiaoTests.cs`: `RT_1_Matriz_AdminNoTenant`, `RT_1_PermissaoComparadaExata`, `AC_003_10_PapelAdministrativoComPermissaoAMais_Da403`, `AC_003_10_PapelAdministrativoContidoNoToken_EhLiberado`, `AC_003_10_PapelOperacional_EhLiberadoMesmoSemAsPermissoesNoToken`, `AC_013_3_PlatformAdmin_NaoTemTravaDeEscalada`; `M00GestaoUsuariosCatalogosTests.cs`: `REQ_013_CatalogoDePermissoes_IgualAoTddPorEscopo`, `REQ_013_CatalogoDePermissoes_NovasSoNoAdminEFormatoAceitoPeloBanco` | Permissões e papéis de tenant |
| T-004 | `M07ChavesTests.cs`: `CA_11_2_Borda_EmissaoToken_RepresentacaoCanonicaListasVazias`, `CA_11_3_Borda_EmissaoTokenAcesso_MacroGrupo`, `CA_11_6_Borda_OrdenacaoDeterministica_Listas`; `AuthMeTests.cs`: `CA_QW02_2_TokenNone_DevolveNulosEListasVazias` (junto de `CA_QW02_1_DevolveClaimsDoTokenENoStore`) | Claims de contexto |
| T-004 | `M08AcessosTests.cs`: `CA_18_1_Borda_ResolucaoPapeisEPermissoes_ProprietarioTenant_Single`, `CA_18_2_Borda_ResolucaoContextoMacroGroup_IntersecaoPermissoesEBordaVazio`, `CA_18_3_Borda_ValidacaoBordasListaTenants_MacroGroup`, `CA_18_5_Borda_ConsultaFiliacaoGrupo_GetGroupMembershipAsync_ComBypass`; `M08ContaExcluidaSessaoTests.cs`: `AC_005_6_TrocaDeContexto_TokenDeAcessoAindaValidoDeContaExcluida_Recusada` | Resolução de contexto e papéis |
| T-004 | `M01DesbloquearUsuarioTests.cs`: `AC_009_6_TenantAdmin_NoAlcanceDesbloqueia_ForaDoAlcance404`; `M01ExcluirUsuarioTests.cs`: `AC_005_7_ContaExcluida_SomeDaListagemEDoDetalhe` e o caso `TENANT_ADMIN` de `AC_005_2`; `M01PlatformAdminBootstrapTests.cs`: `AC_001_3_ContaCriada_SemVinculoATenant` | Admin de tenant, lista de membros e vínculo |
| T-004 | `M02ListarSessoesTests.cs`: `AC_012_4_PlatformAdminETenantAdminListam_GravaSessionsListed_TitularNao` virou `AC_012_4_PlatformAdminLista_GravaSessionsListed_TitularNao_ContaComum403`; `M02RevogarSessoesTests.cs`: `AC_012_5_TenantAdminRevogaSoNoAlcance_ForaDoAlcance404` virou `AC_012_5_ContaComumNaoRevogaSessaoDeOutro_403`; `M00AuditoriaUsuarioTests.cs` (`AC_011_3`, `AC_011_5`, `AC_011_6`) e `M00ExportarDadosTests.cs` (`AC_015_1`, `AC_015_3`): casos de admin de tenant e de vínculos | Admin de tenant |
| T-004 | `M05CadastroUsuarioTests.cs`: `CA_NEW08_15b_ScriptDba_EhIdempotente` e, em `CA_NEW08_15`, a permissão do papel `GROUP_MANAGER` | Script `Docs/DDL-AWS-*` e papéis |
| T-004 | `M11EsquemaTests.cs`: `SeedDemo_AplicaNoEsquemaMigrado` e as partes de seed de papéis e RLS de `CA_19_1`, `CA_19_2`, `CA_19_4` e `CA_19_5` | `seed-demo.sql`, papéis e RLS |
| T-004 | `M11GestaoUsuariosEsquemaTests.cs`: `RT_5_GroupManager_Ganha4PermissoesEMantemAsAtuais`; em `RT_5_IdentityApp_ApagaMembroEPapelMasNaoAuditoriaNemConta` (agora `RT_5_IdentityApp_NaoApagaAuditoriaNemConta`), a permissão de apagar vínculo e papel | Papéis e vínculos |
| T-004 | `IdentityService.Acceptance`, renomes: `CA_11_3_EmissaoTokenViewModeNoneViaIF06` virou `CA_11_3_EmissaoTokenViaIF06`; `CA_04_1_RotacaoComSucessoERecalculoDePermissoes` virou `CA_04_1_RotacaoComSucesso`; `CA_10_1_SuspensaoGlobalPorPlatformAdmin` virou `CA_10_1_SuspensaoPorPlatformAdmin`; `CA_10_5_RepeticaoDeSuspendedEmGlobalReexecutaEfeitos` virou `CA_10_5_RepeticaoDeSuspendedReexecutaEfeitos`; `CA_13_1_ReativacaoGlobalPorPlatformAdminDesbloqueiaLocked` virou `CA_13_1_ReativacaoPorPlatformAdminDesbloqueiaLocked` (os três últimos também no par `_Borda_`) | Contexto, permissões e escopo de grupo saíram do cenário |
| T-004 | `IdentityService.Tests`, renomes e cortes: `CA_04_1_Borda_RotacaoComSucessoERecalculoDePermissoes` virou `CA_04_1_Borda_RotacaoComSucesso_MantemAFamiliaNoToken`; `T009_RedisForaDoArDesfazASuspensaoPorGrupoCom503` virou `T009_RedisForaDoArDesfazASuspensaoCom503`; `T009_SuspensaoPorGrupoDerrubaOAccessTokenAntigoNoMe` virou `T009_SuspensaoDerrubaOAccessTokenAntigoNoMe`; `AC_007_8_TrocaDeEmail_EncerraSessoesEmTodosOsTenants` virou `AC_007_8_TrocaDeEmail_EncerraTodasAsSessoes`; `AC_005_12_AC_005_14_Restauracao_VoltaAoStatusDeAntesComVinculoEAuditoria` virou `AC_005_12_AC_005_14_Restauracao_VoltaAoStatusDeAntesComAuditoria`; `AC_009_5_RT_6_PatchDeStatusPorGrupo_ContaExcluida_403IgualAInexistenteENadaMuda` virou `AC_009_5_RT_6_PatchDeStatusPorContaComum_ContaExcluida_403IgualAInexistenteENadaMuda`; `RT_6_LoginComContextoUnico_ContaExcluida_RecusadoComoInexistenteSemSessao` virou `RT_6_Login_ContaExcluida_RecusadoComoInexistenteSemSessao`; `RT_3_RotaDeTeste_UsaOGuardiaoEResponde403E404NoFormatoDeErro` virou `RT_3_RotaDeTeste_UsaOGrupoEOGuardiaoEResponde403NoFormatoDeErro`; `RT_5_Auditoria_Aceita34TiposERecusaTipoDesconhecido` virou `RT_5_Auditoria_AceitaOsTiposDoServicoERecusaTipoDesconhecido`; `CA_QW04_2b_Contrato_RotasDeContaEGrupo_CorpoSucessoErrosECabecalhosDeSenha` virou `CA_QW04_2b_Contrato_RotasDeConta_CorpoSucessoErrosECabecalhosDeSenha`; `CA_NEW07_1_EmissaoDeTokens_IncrementaTokensIssuedPorViewMode` virou `CA_NEW07_1_EmissaoDeTokens_IncrementaTokensIssued`; `CA_11_1_Borda_EmissaoTokenAcesso_SingleTenant` virou `CA_11_1_Borda_EmissaoTokenAcesso`; `Toda_rota_de_escrita_nova_passa_pelo_C14` virou `Toda_rota_autenticada_e_de_administracao_ou_do_titular`. Cortes: caso `UserInTenants` de `T009_RevogadorContaFamiliasEmVezDeLinhas`; em `GestaoUsuariosMetricasTests.cs`, os eventos `MEMBER_ROLES_CHANGED` e `MEMBER_REMOVED` com a métrica `identity.member_change`; em `M15DocsTests.cs`, a rota `POST /api/v1/economic-groups` e a checagem de que a descrição dos erros de conta não cita tenant ou grupo | Contexto, permissões, grupo e vínculos saíram do cenário |
| T-004 | `AC_005_2_convite_201ComIdEInviteSent_ContaSemTenantEPrazoDeConvite` virou `AC_005_2_convite_201ComIdEInviteSent_ContaEPrazoDeConvite` | Tenants |
| T-004 | `CA_18_4_Borda_VerificacaoUtilizadorSuspenso_CheckUserAsync` virou `CA_18_4_Borda_VerificacaoUtilizadorSuspensoOuExcluido_CheckUserAsync` | Escopo de tenant |
| T-004 | Em `CA_10_4`, o caso `TENANT_ADMIN` virou `NONE` | Admin de tenant |
| T-005 | `M11MigracaoSomenteLeituraTests.cs`: `Migracao_Padrao_MigraComoAntes_EPulaQuandoJaMigrado` virou `T005_BancoVazio_SobeComUmaMigracao_ESubirDeNovoNaoMudaNada`; o caso de base parcial (migrar só a pendente) e, em `Migracao_AutoMigrateFalse_ComPendente_FalhaClaraSemAplicar`, a lista só com as pendentes | Migrações antigas: não há mais caminho de upgrade |
| T-005 | `M05CadastroUsuarioTests.cs`: `CA_NEW08_15_Migracao_AplicaEmBaseExistente` virou `CA_NEW08_15_Migracao_SenhaTemporariaEAuditoria`; saem o upgrade de base com dados e a contagem de 16 tipos de auditoria (a lista completa segue em `RT_5_Auditoria_AceitaOsTiposDoServicoERecusaTipoDesconhecido`) | `AddUserProvisioning` |
| T-005 | `M11GestaoUsuariosEsquemaTests.cs`: em `RT_5_Migracao_AplicaEDesfazNoBancoDeTeste`, a comparação da volta com a migração anterior (a volta agora é para o banco sem tabelas) | `AddUserManagement` |
| T-006 | `M01LoginTests.cs` (`CA_01_4_Borda_BloqueioDaContaApos5TentativasFalhadasConsecutivas`) e `F01AceitacaoTests.cs` (`CA_01_4_BloqueioDaContaApos5TentativasFalhadasConsecutivas`): `denylist:user` passa de presente a ausente e, no segundo, a sessão aberta passa de `REVOKED` a `ACTIVE` | A trava não derruba sessão (ADR-27 §2.5) |
| T-006 | `M02RefreshTests.cs`: `CA_04_3_Borda_ReusoDeTokenConsumidoRevogaFamiliaAcionaDenylistEEmiteEV04` virou `CA_04_3_Borda_ReusoDeTokenConsumidoRevogaSoAFamiliaEEmiteEV04`; `F01AceitacaoTests.cs`: `CA_04_3_ReusoDeTokenConsumidoRevogaFamiliaEAcionaDenylist` virou `CA_04_3_ReusoDeTokenConsumidoRevogaSoAFamilia_SemDenylist`. As duas afirmam a ausência da denylist | O reuso derruba só a sessão |
| T-006 | `M02RefreshTests.cs`: `CA_04_6_Borda_ConcorrenciaSimultaneaTrataColisaoDeRotacaoComoReuso` virou `CA_04_6_Borda_ConcorrenciaSimultanea_OsDoisRenovamEFicaUmTokenAtivo`; `F01AceitacaoTests.cs`: `CA_04_6_ConcorrenciaSimultaneaTrataColisaoDeRotacaoComoReuso` virou `CA_04_6_ConcorrenciaSimultanea_OsDoisRenovamEFicaUmTokenAtivo`. Sai o `ERR-AUTH-006` do perdedor; entra a prova de um só token `ACTIVE` | Quem perde a corrida cai na janela de 30 s |
| T-006 | `M02AccessRevokerTests.cs`: `FamilyByAdmin_RevogaAFamiliaEGravaDenylist` virou `FamilyByAdmin_RevogaAFamiliaSemDenylist`, e a linha dela na matriz; `M02RefreshEscopoTests.cs`: `RevogacaoTotal_TodasAsFamiliasContinuamCaindo` virou `Revogacao_TotalDerrubaTodasAsFamilias_DeUmaSoPreservaAOutra`; `M02RevogarSessoesTests.cs`: `AC_012_4_PlatformAdminRevogaUmaETodas_Refresh401_AuditaComActorAdmin` só espera a denylist depois de revogar todas | Revogar uma sessão não grava `denylist:user` |
| T-006 | `M08AcessosTests.cs`: `CA_18_4_Borda_VerificacaoUtilizadorSuspensoOuExcluido_CheckUserAsync` ganhou o caso `LOCKED`, aceito | Acréscimo, nada saiu |
| T-006 | `M02AccessRevokerTests.cs`: o `FakeStore` perde `GetRevocableFamilyIdsAsync` e a lista `Families`; as contagens esperadas (2 sessões ao revogar todas, 1 ao revogar uma) não mudam | A contagem passou para depois da trava, dentro de `RevokeByUserAsync` |
| T-006 | `ArquiteturaStatusContaTests.cs`: na lista fechada, `LoginEndpoint.cs`, `ChangePasswordEndpoint.cs` e `CredentialFailureHandler.cs` dão lugar a `CredentialCheck.cs` | Login e EP-16 decidem o status em um ponto só; a lista ficou menor |
| T-021 | Nenhum removido. `AwsProntidaoTests` virou `SslModeESchemaTests`; `Schema_Inexistente_FalhaClaraSemDdl` confere a mensagem nova. Os assuntos de e-mail esperados em 5 arquivos trocaram "Portal B2B" por "Identity" | Adaptação |
| Revisão da F1 | `Observabilidade09Tests.cs`: `CA_NEW09_16_ComOtlp_IdsDeTraceTemCarimboDoXRay` | O formato de ID do X-Ray e o pacote `OpenTelemetry.Extensions.AWS` saíram |
| Revisão da F1 | `Observabilidade09Tests.cs`: o rótulo esperado passa de `usuarios-service` a `identity-service`; `CA_NEW09_9c_EtiquetaService_SegueOtelServiceNameComPadraoUsuariosService` virou `CA_NEW09_9c_EtiquetaService_SegueOtelServiceName` | Nome do serviço único |
| Revisão da F1 | `M00TransversalTests.cs`: em `CA_15_3_Borda_TratamentoGlobalExcecoes_RFC9457`, a rota inexistente do `404` sai de `/api/v1`; o par `401` sem token e `404` com token está em `Rota_desconhecida_da_api_nega_sem_token_e_da_404_com_token` | A API nega por padrão |
| Revisão da F1 | `M01PlatformAdminBootstrapTests.cs`: as asserções de `IsValid` passam a olhar `Status`; a de `NotConfigured` já existia | `IsValid` só tinha chamador em teste |
| Revisão da F1 | `PasswordResetPedidoTests.cs` usa `EmailMask`; `M10EstadoUsuarioTests.cs` perde a chamada a `AddM10EstadoUsuario`; `ArquiteturaStatusContaTests.cs` ganha `AcceptInviteEndpoint.cs` na lista fechada | Uma máscara de e-mail só, registro vazio e aceite que destrava a conta |
| Revisão da F1 | `REQ_015_ForaDoPublic_FuncaoUsaOSchemaDoServico` não concede mais o `USAGE`; `CA_01_4_Borda_...` virou `[Theory]` com 4 e 5 falhas anteriores; `AC_005_2_senha_temporaria_RedisForaNaLimpezaDoConvite_...` espera `503 ERR-SYS-002` exatos | Acréscimo ou aperto, nada saiu |
| Revisão da F1 | `M09LogoutTests.cs`, `PessoalRotasRemovidasTests.cs`, `F03AceitacaoTests.cs` e `TokenHelper.cs`: `aud` passa de `b2b-platform` a `identity` | Público padrão novo |
| T-007 | Nenhum removido. `PessoalAdministracaoTests.cs`: a lista fechada ganha as 3 rotas de projeto, `{id}` é preenchido como `{user_id}` e `GET /api/v1/projects` espera `200` do administrador. `M11EsquemaTests.cs`, `M11GestaoUsuariosEsquemaTests.cs` e `M00GestaoUsuariosCatalogosTests.cs` passam a listar a tabela `project`, as permissões dela e os 3 tipos `PROJECT_*` | Acréscimo, nada saiu |
| T-008 | Nenhum removido. `PessoalAdministracaoTests.cs` e `ArquiteturaEscritaTests.cs`: as listas fechadas ganham as 3 rotas do EP-53 e o EP-51. `M11EsquemaTests.cs`: a tabela `project_access` e as permissões dela; `identity_app` passa a ter `DELETE` só nessa tabela e `UPDATE` só na coluna `role`. `M11GestaoUsuariosEsquemaTests.cs` e `M00GestaoUsuariosCatalogosTests.cs`: os 3 tipos `PROJECT_ACCESS_*`. `TestcontainersFixture.cs` limpa também `project_access` | Acréscimo, nada saiu |
| T-008, rodada 1 | Nenhum removido. Mudam de sentido: `M01ExcluirUsuarioTests.cs`: `AC_005_13_SoPlatformAdmin_SenaoRecebe403` pede com uma conta comum, não com um token `NONE` da conta do administrador, que agora passa; `AC_005_17_...` e `M01AnonimizarUsuarioTests.cs`: `AC_015_6_...`: o ator nasce ativo e é suspenso entre o filtro e o handler, não antes do pedido; `M00GestaoUsuariosGuardiaoTests.cs`: `RT_1_Matriz_SoPlatformAdmin` confere o papel recebido, sem o caso de contexto vazio, e o filtro roda com banco. Só montagem: `CA_10_4_...` de `M10EstadoUsuarioTests.cs` cria a conta do ator, e os testes que emitem token direto gravam a sessão dele (`OpenSession`), inclusive em `F03AceitacaoTests.cs` | A administração confere conta, sessão e papel no banco |
| T-009 | `M00GestaoUsuariosGuardiaoTests.cs`: `RT_1_Matriz_SoPlatformAdmin` | A regra que recebia o papel pronto saiu; `T004_FiltroDeAdministracao_SemToken401_SemPapel403` cobre os dois casos com o papel do banco |
| T-009 | Mudam de sentido: em `M00GestaoUsuariosGuardiaoTests.cs`, `RT_1_Matriz_Titular` põe o papel no banco e o contrário dele no token, e `RT_3_...` deixa de pôr papel no token; em `ArquiteturaEscritaTests.cs`, o detector exige `await WriteGuard.RequireSelfAsync(httpContext, ...)` | As rotas do titular conferem conta, sessão e papel no banco |
| T-009 | Só montagem. Revogam ou mudam status dentro de transação: `M02RefreshTests.cs`, `M02RefreshEscopoTests.cs`, `M10EstadoUsuarioTests.cs` (`T009_RevogadorContaFamiliasEmVezDeLinhas`), `M01LoginTests.cs` (`CA_01_7_Borda_...`) e `F01AceitacaoTests.cs` (`CA_04_7_...`). Gravam a sessão do token (`OpenSession`): `M00ExportarDadosTests.cs`, `M01EditarNomeTests.cs`, `M01PedirTrocaEmailTests.cs`, `M01ConfirmarTrocaEmailTests.cs`, `M02ListarSessoesTests.cs` e `M02RevogarSessoesTests.cs`, onde `AC_012_6_AC_012_7_...` pede com uma das duas sessões contadas. As listas fechadas de rotas ganham `GET /api/v1/users` | A trava da conta exige transação; token sem sessão no banco dá 401 |
| Revisão da F2 | `M01RegraStatusContaTests.cs`: só as asserções de `CountsPasswordFailureFilter` em `P2_conta_falha_de_senha` e de `CanReceiveCodeFilter` em `P4_recebe_codigo`; os dois testes seguem com a versão em memória | Os dois filtros só tinham chamador em teste e saíram |
| Revisão da F2 | Nenhum removido. `M01ExcluirUsuarioTests.cs` (`AC_005_17_...`) e `M01AnonimizarUsuarioTests.cs` (`AC_015_6_...`) ganham um administrador com convite pendente, que não conta | Acréscimo, nada saiu |
| T-010 | Nenhum removido. Entram como administrador e passam a fazer o segundo passo pelo auxiliar `Fixtures/SegundoFator.cs`, com as mesmas asserções: `M01PlatformAdminBootstrapTests.cs`, `M05AcessosTests.cs`, `M08ContaExcluidaSessaoTests.cs`, `PasswordResetConfigTests.cs`, `PasswordResetConfirmaTests.cs`, `PessoalAdministracaoTests.cs`, `PessoalRevogacaoTests.cs` e `PessoalSemKafkaTests.cs`. Em `M01ContasPessoalTests.cs`, `AC_005_2_senha_temporaria_ContaCriada_...` confere também que o administrador recebe `mfa_token` e o convidado, a sessão | Administrador não recebe sessão só com a senha |
| T-010 | Nenhum removido. Listas fechadas: `ArquiteturaEscritaTests.cs` ganha as 3 rotas; `M11EsquemaTests.cs`, a tabela `recovery_code` e as permissões dela (`identity_app` tem `DELETE` nela e `UPDATE` só em `used_at`); `M11GestaoUsuariosEsquemaTests.cs` e `M00GestaoUsuariosCatalogosTests.cs`, o tipo `MFA_ENABLED`; `M00ExportarDadosTests.cs`, o campo `mfa_enabled`. `TestcontainersFixture.cs` limpa `recovery_code` e `AcceptanceEnvironmentFixture.cs` define `MFA_ENCRYPTION_KEY` | Acréscimo, nada saiu |
| T-010, rodada 1 | Nenhum removido. Mudam de sentido em `SegundoFatorLoginTests.cs`: `AC_006_1_enroll_repetido_vale_o_ultimo_segredo` vira `..._ou_simultaneo_devolve_o_mesmo_segredo`, e `Limite_por_IP_e_o_das_outras_rotas_anonimas` vira `Acima_da_cota_por_IP_responde_429_sem_gastar_o_token` | Repetir o `enroll` invalidava o QR já lido; o segundo fator tem cota própria, com `429` acima dela |
| T-011 | Nenhum removido. Listas fechadas: `ArquiteturaEscritaTests.cs` ganha as 4 rotas de `/api/v1/auth/me/mfa`; `PessoalAdministracaoTests.cs`, `DELETE /api/v1/users/{user_id}/mfa`, também entre as que não leem corpo; `M11GestaoUsuariosEsquemaTests.cs` e `M00GestaoUsuariosCatalogosTests.cs`, os tipos `MFA_DEVICE_CHANGED`, `MFA_DISABLED` e `MFA_RECOVERY_CODES_GENERATED`; `M02AccessRevokerTests.cs`, a operação `OtherFamilies`, com o `FakeStore` recebendo a família que fica | Acréscimo, nada saiu |
| T-011 | Nenhum removido. `SegundoFatorLoginTests.cs`: `AC_006_1_enroll_repetido_ou_simultaneo_devolve_o_mesmo_segredo` baixa o prazo do token para 2 minutos antes do `enroll` | Com o prazo cheio, não provava que o `enroll` não o estende |
| T-011, rodada 1 | Nenhum removido. `M05AcessosTests.cs` e `M01ContasPessoalTests.cs` esperam `mfa_enabled` no contrato exato; `M01ExcluirUsuarioTests.cs`, as chaves `mfa:device*` entre as apagadas | Acréscimo, nada saiu |
| F3, revisão final | Nenhum removido. `SegundoFatorGestaoTests.cs`: `Excluir_e_anonimizar_apagam_o_cadastro_pendente` confere também `mfa:wrong`, e o teste do `recuperar-conta`, a contagem zerada. `Fixtures/SegundoFator.cs`: com o relógio real, o código começa no passo atual | Acréscimo, e fim da falha na virada dos 30 segundos |
| T-012a | Nenhuma asserção removida: a 5ª falha deixa de travar a conta, e a 50ª trava. `M01LoginTests.cs`: `CA_01_4_Borda_BloqueioDaContaApos5TentativasFalhadasConsecutivas` virou `CA_01_4_Borda_BloqueioDaContaApos50TentativasFalhadas`, com 49 e 50 falhas anteriores; `F01AceitacaoTests.cs`: `CA_01_4_BloqueioDaContaApos5TentativasFalhadasConsecutivas` virou `CA_01_4_BloqueioDaContaApos50TentativasFalhadas`; `PessoalRevogacaoTests.cs`: `Quinta_senha_errada_nao_trava_conta_suspensa_ou_excluida_no_meio` virou `Quinquagesima_senha_errada_...` | Trava por origem (ADR-27 §2.5) |
| T-012a | Nenhum removido. Partem de 45 ou 49 falhas de outras origens, postas por `SeedLoginFailuresAsync`: `M01TrocaSenhaTests.cs` (`CA_NEW08_12_...`, que ganha o bloqueio só da origem), `M01ContasPessoalTests.cs` (`AC_005_2_convite_ContaTravada_...`), `PessoalRevogacaoTests.cs` (`AC_002_8_trava_...` e `Senhas_erradas_simultaneas_...`), `SegundoFatorLoginTests.cs` (`Ciclo_de_senha_certa_...`, `Parar_no_quarto_codigo_...` e `Travas_sucessivas_...`) e `SegundoFatorGestaoTests.cs` (`Senha_errada_conta_...` e `Codigo_errado_soma_...`). Em `Senhas_erradas_simultaneas_...`, a falha que trava também bloqueia a origem e passa a somar um `LOGIN_FAILED` | Trava por origem (ADR-27 §2.5) |
| T-012a | Só montagem: `M01TrocaSenhaTests.cs` (`CA_NEW08_10_...`) põe as 2 falhas anteriores pela contagem nova, não por `UPDATE` em `failed_login_attempts` | A coluna virou resumo da contagem |
| T-012a, rodada 1 | Nenhum removido. A origem IPv6 passa de /64 a /48: em `PessoalTravaPorOrigemTests.cs`, `..._ou_o_prefixo_64_...` virou `..._ou_o_prefixo_48_...`, com dois /64 do mesmo /48 agora na mesma origem. `SegundoFatorLoginTests.cs`: `Acima_da_cota_por_IP_...` confere a chave da origem, e `AC_002_8_codigos_errados_bloqueiam_a_origem_...` chega à 5ª falha com 4 senhas e 5 códigos errados, não com 25 códigos. `Fixtures/SegundoFator.cs`: `NovoIp` sorteia na faixa 3fff::/20 | A cota do segundo fator vale por origem, e 25 códigos da mesma origem passam dos 20 pedidos |
| T-012a, ajuste final | Nenhum removido. `PasswordResetLimitesTests.cs`: `NewIp` dá um IP válido, de origem nova; `SegundoFatorLoginTests.cs`: `Cota_das_outras_rotas_...` lê a chave da origem | Os limites da redefinição e do convite contam por origem, e texto que não é IP cai todo na "desconhecida" |
| T-012b, correção | `LoginTests.cs`: `Cookie_plantado_com_outra_grafia_...` perde os casos `x__Secure-ma_sessao` e `__SECURE-MA_SESSAO="...`, e fica só `__secure-ma_sessao`. `Cookie_plantado_com_o_nome_exato_...` é novo | Os dois casos passavam também no código antigo e não provavam a correção |
| T-013 | Nenhum removido. `LoginTests.cs`: `AC_002_6_sair_encerra_...` abre o portal antes de adiantar o relógio e confere a renovação na saída; `GatewaySessionsTests.cs` confere também o retorno de `SaveAsync` | O portal agora renova o token, e a saída com o token vencido deixaria de ser testada |
| T-014a, rodada 5 | Nenhum removido. `M01AnonimizarUsuarioTests.cs`: `AC_015_6_UltimoPlatformAdminAtivo_Recebe409_ERedisForaDoAr_...` virou `AC_015_6_UltimoPlatformAdminAtivo_NaoEAnonimizado_ERedisForaDoAr_...` e espera `403 ERR-AUTH-004` no lugar de `409 ERR-CTX-009`. `M01ContasPessoalTests.cs` manda `current_password` ao anonimizar administrador. `PessoalCredencialDeAdministradorTests.cs`: a rota de anonimizar passa a pedir a senha, e a lista fechada cobre toda rota de escrita. `PessoalRevogacaoTests.cs`: suspender no meio da trava espera a contagem preservada, não zerada | Anonimizar administrador pede a senha, e o ator suspenso para nela, antes da proteção do último; suspender não zera a contagem |
| T-014d | `PessoalTravaPorOrigemTests.cs`: `AC_002_8_conta_suspensa_nao_conta_nem_bloqueia_origem` saiu; `T014d_conta_suspensa_conta_a_falha_e_bloqueia_a_origem_sem_mudar_de_estado` prova a regra contrária. `M01RegraStatusContaTests.cs`: `P2_conta_falha_de_senha` virou `P2_trava_no_teto_de_falhas`. `M01TrocaSenhaTests.cs`: a senha errada na conta suspensa passa a somar | A conta suspensa conta senhas erradas |
| T-014d | `PasswordResetModelosTests.cs`: `T026_ModelosNovos_ComCodigoEValidade_SemLinkESemDadoPessoal` virou `T026_ModelosNovos_ComCodigoEValidade_SemDadoPessoal`; a ausência de link nos outros modelos está em `T014d_SoOConviteTemLink_MesmoComOEnderecoDoPortalConfigurado` | O convite passou a ter link |
| T-014c, rodada 1 | Nenhum removido. `PessoalTravaPorOrigemTests.cs` (`T014d_teto_da_conta_suspensa_...`) conta os `LOGIN_FAILED` sem `reason`, e `M01TrocaSenhaTests.cs` (`metadata` vazio) espera `reason` só no último, o da senha certa em conta suspensa | A senha certa em conta suspensa passou a ficar na auditoria |
| F4, revisão final | Nenhum removido. `PessoalRevogacaoTests.cs` (`Senhas_erradas_simultaneas_...`) e `PessoalTravaPorOrigemTests.cs` (`..._falhas_simultaneas_...`): a barreira solta as conferências de quatro em quatro, não todas juntas | O Identity confere no máximo quatro senhas ao mesmo tempo; o limite de falhas cai no meio da segunda leva |
| F4, revisão final | `M01TrocaSenhaTests.cs`: `NEW08_LoginFailed_MetadataContinuaVazio` virou `NEW08_LoginFailed_SoASenhaCertaTemMotivo`, e a senha temporária vencida no `change-password` passa a ter motivo | A senha temporária certa passou a ficar na auditoria |
| F4, revisão final | Nenhum removido. `M01ContasPessoalTests.cs`, `PasswordReset*Tests.cs`, `SegundoFatorLoginTests.cs` e `SegundoFatorGestaoTests.cs`: os assuntos, a assinatura e o `otpauth` esperados trocaram "Identity" por "Portal Allvz" | O nome visível mudou |
| T-016b | Nenhum removido. `AdminPessoasTests.cs`: `Acessos_contam_...` deixa de esperar "continua entrando" para quem administra, e `Papel_de_quem_administra_o_portal_fica_guardado_sem_efeito` prova o texto novo; `E_mail_que_ja_existe_diz_o_que_se_sabe` espera o caminho das excluídas; `Telas_de_pessoas_...` deixa de exigir que a ficha não tenha "Suspender". Os apoios da classe passaram para a base `PessoasTests` | O texto se contradizia; a busca nas excluídas e as ações agora existem |
| T-016b, revisão | Nenhum removido. `AdminAcoesTests.cs`: `O_que_ja_esta_feito_da_a_mesma_resposta` espera outro aviso para o segundo fator já desligado; `Papel_de_quem_administra_...`, `Dois_administradores_...` e `Projeto_alterado_por_outra_pessoa_...` esperam os textos novos; `Destaques_vao_ate_30_dias_...` precisa de 1.000 senhas erradas, e não 900, para esconder um destaque; `Login_que_parou_...` perde a conferência na ficha de `UserId`, que não provava nada (a prova está em `Evento_de_outra_conta_...`). Perderam a marca `AC_005_5` os testes que não provam o último administrador, e a ganhou `AC_005_5_recusa_por_ficar_sem_administrador_diz_isso` | Os textos afirmavam o que a tela não sabe; as senhas erradas passaram a ser lidas à parte |
| T-016b | Nenhum removido. `M01PedirTrocaEmailTests.cs` e `ContaTests.cs`: mais casos de e-mail recusado, com caractere invisível | Acréscimo, nada saiu |
