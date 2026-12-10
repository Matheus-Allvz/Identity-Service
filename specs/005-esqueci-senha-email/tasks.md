# Tarefas — NEW-13 "Esqueci minha senha" com código por e-mail (Resend) (feature `005-esqueci-senha-email`)

**Aprovado**: sim, pela pessoa em 2026-12-08 (a D-4, a redação final dos textos, segue a confirmar na T-009)

> **Origem:** PRD v1.1 (`.aracne/spec/005-esqueci-senha-email/prd.md`, REQ-001 a REQ-011, AC-001.1 a AC-011.2) e ADR-18 v1.1 (`adr-018.md`, mesma pasta). Decisões da pessoa de 2026-12-08: D-1 (código `XXXX-XXXX` no e-mail, 5 tentativas por código, sem link), D-2 (remetente `nao-responda@matheus-alves.dev`), D-3, D-5, D-6, D-8 e D-9 e a Q-2 (aviso de senha alterada, valendo a T-010 e o REQ-011) **confirmadas**; só a D-4 (redação final dos textos) **a confirmar**, na T-009. Decisão a registrar: D-38 no `90-registo.md`.
> **Onde ficam os arquivos:** este `tasks.md` fica em `specs/005-esqueci-senha-email/` porque o quadro da Aracne só lê `specs/*/tasks.md`; o PRD e o ADR ficam em `.aracne/spec/005-esqueci-senha-email/`. Para rodar o `analyze`, copiar os três arquivos para uma pasta temporária fora do repositório.
> **Nomes de variável (os do ADR-18 §2.8):** `PASSWORD_RESET_ENABLED`, `RESEND_API_KEY`, `PASSWORD_RESET_EMAIL_FROM`, `PASSWORD_RESET_CODE_TTL_MINUTES`, `PASSWORD_RESET_MAX_ATTEMPTS`, `PASSWORD_RESET_LIMIT_PER_EMAIL`, `PASSWORD_RESET_LIMIT_PER_IP`, `PASSWORD_RESET_LIMIT_CONFIRM_PER_IP`, `PASSWORD_RESET_LIMIT_GLOBAL`.
> **Migração resolvida:** por decisão do Arquiteto (PRD v1.2), a T-003 original (migração `AddPasswordReset` e DDL) saiu; o número T-003 não é reutilizado. O pedido de recuperação não grava auditoria (só log estruturado e métrica); a redefinição grava `PASSWORD_CHANGED` com `{"origin":"reset"}`; o código rejeitado de conta conhecida grava `LOGIN_FAILED` com `{"origin":"reset"}`, sem somar ao bloqueio de login. Nenhum DDL, nenhum pedido aos DBAs.
> **Duas trilhas paralelas** (A e B), com poucos arquivos em comum:
> - **Trilha A (núcleo: código, armazenamento, limites, EP-24 e EP-25):** T-004 a T-007 (a T-003 foi retirada).
> - **Trilha B (e-mail, textos, aviso, métricas e documentação):** T-008 a T-012 (T-010 e T-011 esperam a trilha A).
> - **Tronco comum (um dev, antes de abrir as trilhas):** T-001 e T-002. Fecho e operação: T-013 e T-014.
> **Branches e pasta de trabalho:** o tronco é `feat/ma/esqueci-senha-email`, criado **a partir da `main` atual**, em worktree própria `C:/Users/ACT/Projetos/Identity-Service-esqueci-senha`, **separada da 004** (`Identity-Service-evento-cdc*`, que não é tocada). Cada trilha trabalha numa **worktree separada**, com branch criada a partir do tronco: `feat/ma/esqueci-senha-email-a` e `feat/ma/esqueci-senha-email-b`. Nunca dois escritores na mesma branch. As trilhas voltam ao tronco por merge (pontos de integração abaixo). Padrão `<tipo>/ma/<texto>` (D-27). **Commits e PR sem coassinatura de agente**; commit local com a identidade pessoal via `git -c user.name=... -c user.email=...`; push só com pedido explícito.
> **Arquivos por trilha (para evitar conflito):**
> - **Trilha A mexe em:** pasta nova `Modules/M01Login/PasswordReset/` (exceto `Mail/`), (nenhum arquivo de `M11Esquema`: sem migração), e os testes `PasswordResetCodigoTests.cs`, `PasswordResetLimitesTests.cs`, `PasswordResetPedidoTests.cs`, `PasswordResetConfirmaTests.cs`.
> - **Trilha B mexe em:** pasta nova `Modules/M01Login/PasswordReset/Mail/`, recursos dos modelos, `M00Transversal/Telemetry/IdentityTelemetry.cs` (só a seção nova de métricas), `M15Docs/openapi.json`, `Docs/*` da feature, e os testes `PasswordResetResendTests.cs`, `PasswordResetModelosTests.cs`, `PasswordResetAvisoTests.cs`, `PasswordResetMetricasTests.cs`.
> - **Compartilhados e só no tronco:** `Program.cs`, `M01Login/ModuleRegistration.cs`, a classe de configuração e as interfaces (T-002) e, no fecho, `Docs/Especificacao-Melhorias-Pos-MVP.md` (§6G), `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` e `Etapa2/spec-v2/90-registo.md` (T-013).
> **Contratos entre as trilhas (criados na T-002, só interface):** `IPasswordResetMailer` (envia o código e o aviso; o padrão é um dublê que não envia), `IPasswordChangedNotifier` (aviso depois do commit; o padrão não faz nada) e `IPasswordResetMetrics` (contadores; o padrão não faz nada). A trilha A **chama** essas interfaces; a trilha B as **implementa**. Os testes da trilha A usam dublês, e os da B usam o cliente real contra um `HttpMessageHandler` falso.
> **Dono sugerido:** back-end (.NET). T-009, T-012 e T-013 são documentação; T-014 é **operação e pedidos**, não código.
> **Regras que valem para todas:** nenhum envio real de e-mail em teste (sempre dublê ou manipulador HTTP falso); nenhuma chave, e-mail real, IP real, código nem dado pessoal no repositório, nos testes (valores gerados), em log, métrica, auditoria ou documento; sem código de erro novo (`ERR-AUTH-001`, `ERR-VAL-001`, `ERR-VAL-003`); sem evento novo na Outbox; EP-16, login, refresh e logout inalterados; nenhum dos 23 arquivos de `Etapa2/spec-v2/spec.sha256` alterado; nenhum SQL direto em produção.
> **Tags de teste:** `[e2e]` = teste automatizado de ponta a ponta em `tests/IdentityService.Tests` (banco e Redis reais por contêiner; Resend sempre falso); `[unit]` = sem infraestrutura; `[manual]` = checklist de revisão. Nomes de teste começam pelo ID do AC (`AC_001_1_...`); o `_` depois do número evita que `AC_001_1_` pegue `AC_001_10_`.
> **Gate padrão:** `dotnet build --warnaserror` limpo e `dotnet test` verde para os testes da tarefa **e** para os existentes (nenhum teste enfraquecido, apagado ou pulado).

## Repositórios

- identity-service: `.`

## Linha de base

Preenchida na T-001 (2026-12-08): commit base `2367a13` (topo da `origin/main`, PR #46). Suíte verde em Release: **452** em `IdentityService.Tests` + **211** em `IdentityService.Acceptance` = **663**; `dotnet build --configuration Release --warnaserror` com 0 avisos. Worktrees, todas no `2367a13` e sem upstream: tronco `C:/Users/ACT/Projetos/Identity-Service-esqueci-senha` (`feat/ma/esqueci-senha-email`); trilha A `C:/Users/ACT/Projetos/Identity-Service-esqueci-senha-a` (`feat/ma/esqueci-senha-email-a`); trilha B `C:/Users/ACT/Projetos/Identity-Service-esqueci-senha-b` (`feat/ma/esqueci-senha-email-b`). As worktrees da 004 não foram tocadas.

## Ordem, trilhas e dependências

```
Tronco:    T-001 → T-002
Trilha A:  T-004 , T-005  →  T-006 → T-007        (T-004 e T-005 só precisam do tronco; T-006 precisa das duas)
Trilha B:  T-008 , T-009  →  T-010 , T-011 , T-012        (T-008 e T-009 só precisam do tronco; T-010, T-011 e T-012 precisam da trilha A)
Fecho:     T-007, T-010, T-011, T-012 → T-013 → T-014      (T-014: operação, só com confirmação da pessoa)
```

Dependências reais: T-002←T-001; T-004←T-002; T-005←T-002; T-006←T-004,T-005; T-007←T-006; T-008←T-002; T-009←T-002; T-010←T-007,T-008,T-009; T-011←T-007,T-008; T-012←T-007,T-009; T-013←T-007,T-010,T-011,T-012; T-014←T-013.

**Pontos de integração:** (1) depois de T-006 pronto, a trilha A faz merge no tronco e a trilha B atualiza a sua branch a partir dele; (2) depois de T-007, o mesmo, antes de B começar T-010 e T-011; (3) no fim, as duas voltam ao tronco e o fecho (T-013) roda no tronco. Enquanto espera, a trilha B faz T-008 e T-009 (sem depender da A).

---

## Tronco comum

### T-001 — Branch do tronco, worktrees e linha de base
- What: criar o tronco `feat/ma/esqueci-senha-email` a partir da `main` atual, em worktree própria separada da 004, criar as duas branches e worktrees das trilhas e rodar a suíte inteira antes de qualquer mudança, anotando o total real.
- Where: repositório e worktrees (`Identity-Service-esqueci-senha`, `-a` e `-b`, fora da pasta da 004); o total e o hash vão no resumo da tarefa e na seção "Linha de base" deste arquivo.
- Satisfies: infra — a T-013 compara o total final com esta linha de base.
- Depends on: —
- Reuses: comandos do G1 em `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` §2.4; limpar `ASPNETCORE_HTTP_PORTS` antes de testar.
- Done when: `git branch --show-current` no tronco mostra `feat/ma/esqueci-senha-email`; as worktrees `-a` e `-b` existem, cada uma na sua branch e sem upstream (para evitar push acidental na `main`); nenhuma worktree da 004 foi tocada (`git worktree list` confere); a suíte está verde no commit base; o total e o hash estão anotados.
- Tests: —
- Repo: identity-service
- Gate: `dotnet build --warnaserror` e `dotnet test` verdes no commit base; Docker ativo.
- Status: done

### T-002 — Configuração, interruptor e contratos (tronco)
- What: criar a classe de configuração da feature (as variáveis do ADR-18 §2.8, com padrões e faixas), o interruptor `PASSWORD_RESET_ENABLED` (ausente ou vazio = desligado; `true/false/1/0`; outro valor falha a subida com o nome e sem o valor), o registro dos serviços no `Program.cs`, e as interfaces `IPasswordResetMailer`, `IPasswordChangedNotifier` e `IPasswordResetMetrics` com implementações padrão inertes. Nenhuma rota ainda.
- Where: `Modules/M01Login/PasswordReset/` (configuração, interfaces, registro), `Program.cs`, `Modules/M01Login/ModuleRegistration.cs`.
- Satisfies: AC-008.4 `[e2e]`; AC-008.6 `[e2e]` (rotas existentes inalteradas com a feature desligada); AC-007.4 (a chave e o remetente só por configuração; a chave nunca em log).
- Depends on: T-001
- Reuses: o padrão do interruptor do `PlatformAdminBootstrapSettings` e da `EnvironmentConfigResolver`.
- Done when: valor inválido do interruptor ou número fora da faixa falha a subida citando só o nome da variável; com tudo ausente a aplicação sobe e as rotas atuais respondem como hoje; as três interfaces existem com implementação inerte registrada; nenhuma classe da trilha A nem da B é necessária para compilar.
- Tests: `PasswordResetConfigTests.cs` — `AC_008_4_...`, `AC_008_6_...`, e um teste de que a chave não aparece no log de subida.
- Repo: identity-service
- Gate: padrão.
- Status: done

---

## Trilha A — núcleo (código, armazenamento, limites, EP-24 e EP-25)

### T-004 — Código `XXXX-XXXX`, hash e armazenamento no Redis
- What: criar o gerador do código (8 caracteres do alfabeto sem `I`, `L`, `O`, `U`, por `RandomNumberGenerator`), a normalização da entrada (retira hífen e espaço, maiúsculas, troca `O`→`0` e `I`/`L`→`1`), o hash com o `PasswordHasher` (Argon2id), e o armazenamento no Redis: `pwreset:code:{user_id}` com `{hash}|{fp}` e TTL, `pwreset:attempts:{user_id}`, substituição do código anterior num script atômico (zera as tentativas), contagem de tentativas com apagamento na quinta errada, e consumo atômico (apaga só se o valor ainda é o lido). `fp` = 16 caracteres hexadecimais de `sha256(password_hash atual)`.
- Where: `Modules/M01Login/PasswordReset/` (gerador, normalizador, `IPasswordResetCodeStore` e implementação com os scripts).
- Satisfies: AC-004.1 `[unit]`; AC-004.2, AC-004.3, AC-004.4, AC-004.5, AC-004.6, AC-004.7 `[e2e]`; AC-003.9 `[e2e]` (a regra das 5 tentativas no armazenamento).
- Depends on: T-002
- Reuses: `PasswordHasher` (`HashPassword`, `VerifyPassword`, `VerifyPasswordDummy`), a conexão Redis da `IDenylist`.
- Done when: o código gerado tem 8 caracteres só do alfabeto e é formatado `XXXX-XXXX`; entradas com hífen, espaço, minúsculas e `O`/`I`/`L` normalizam para o mesmo código; o Redis guarda só o hash (nunca o código em claro, conferido lendo as chaves); um segundo `StoreAsync` do mesmo usuário invalida o primeiro e zera as tentativas; dois consumos simultâneos do mesmo código: só um vence; o TTL expira o código sem rotina; a quinta tentativa errada apaga o código; trocar o hash da senha do usuário invalida o código (`fp` não bate); o código de um usuário não serve para outro.
- Tests: `PasswordResetCodigoTests.cs` — `AC_004_1_...` (`[unit]`), `AC_004_2_...` a `AC_004_7_...`, `AC_003_9_...` (`[e2e]`, Redis real).
- Repo: identity-service
- Gate: padrão.
- Status: done

### T-005 — Limites de tentativas (Redis, falha fechada)
- What: criar o limitador por contagem com janela, em script atômico (`INCR` com `EXPIRE` na primeira contagem): por e-mail (3 por hora, chave só com o hash do e-mail), por IP (10 por hora), global (200 por hora), e na redefinição por IP (20 por 15 minutos). Redis indisponível = limitado (falha fechada), sem exceção que vaze.
- Where: `Modules/M01Login/PasswordReset/` (`IPasswordResetLimiter` e implementação).
- Satisfies: AC-003.1, AC-003.2, AC-003.3 (o limitador não produz nenhum sinal; a resposta igual é verificada na T-006), AC-003.4, AC-003.5, AC-003.6, AC-003.7 (contagem da redefinição), AC-003.8 `[e2e]`.
- Depends on: T-002
- Reuses: a conexão Redis; o relógio injetável (`TimeProvider`) para testar a janela sem esperar.
- Done when: ao passar do limite o limitador diz "limitado"; ao terminar a janela volta a aceitar; a chave do e-mail é um hash e expira com a janela (conferido lendo as chaves e o TTL); e-mail sem conta conta igual a conta existente; com o Redis fora, o limitador diz "limitado" e não lança.
- Tests: `PasswordResetLimitesTests.cs` — `AC_003_1_...` a `AC_003_8_...` (`[e2e]`).
- Repo: identity-service
- Gate: padrão.
- Status: done

### T-006 — EP-24: pedido do código (anti-enumeração, elegibilidade, fila e log)
- What: criar `POST /api/v1/auth/password-reset/request`, anônima. Corpo estrito `{ "email" }`: campo desconhecido ou ausente → `400 ERR-VAL-001`; e-mail malformado → `422 ERR-VAL-003`. Qualquer outro caso (elegível, inexistente, inelegível, limite estourado, interruptor desligado, configuração ausente, Redis fora) → **`202` com o mesmo corpo fixo** e os mesmos cabeçalhos, sem `Retry-After`. O caminho da requisição é idêntico para todo e-mail: valida, normaliza, conta os limites, enfileira num `Channel` limitado (100 itens) e responde. O `PasswordResetWorker` faz a busca da conta, a elegibilidade (`ACTIVE` e `LOCKED` sem troca pendente; `SUSPENDED` e troca pendente não), a geração e o armazenamento do código, a auditoria e a chamada ao `IPasswordResetMailer`. Falha do envio é capturada e registrada com o e-mail mascarado.
- Where: `Modules/M01Login/PasswordReset/` (endpoint, fila, trabalhador, elegibilidade), registro da rota, `Docs` não (vai na T-012).
- Satisfies: AC-001.1 a AC-001.8; AC-002.1 a AC-002.5; AC-006.1 e AC-006.5; AC-008.1 e AC-008.2; AC-007.5 (a resposta não depende do envio); AC-007.7 (lado do trabalhador: uma chamada, sem reenvio); AC-007.6 (log com e-mail mascarado) `[e2e]`.
- Depends on: T-004, T-005
- Reuses: `CredentialFormat`, `IAuditLog`, os middlewares de IP e correlação, `IPasswordResetMailer` e `IPasswordResetMetrics` (dublês da T-002).
- Done when: as três respostas (existente, inexistente, inelegível) são idênticas em status, corpo e cabeçalhos (comparadas no teste byte a byte); a resposta não espera o envio (o dublê do envio demora e o teste mede que a resposta saiu antes); conta `SUSPENDED` e conta com troca pendente não geram código nem chamada ao envio, e **nenhum** pedido grava auditoria: o trabalhador grava só um log estruturado com `user_id`, resultado, motivo codificado e `correlation_id` (sem e-mail), e a métrica; conta `LOCKED` recebe o código; interruptor desligado ou sem chave/remetente responde `202` e não enfileira; limite estourado e Redis fora respondem `202` sem enfileirar; fila cheia descarta e registra log; o `Authorization` é ignorado; log sem e-mail, nome, código nem IP completo; as demais rotas não mudam.
- Tests: `PasswordResetPedidoTests.cs` — `AC_001_1_...` a `AC_001_8_...`, `AC_002_1_...` a `AC_002_5_...`, `AC_006_1_...`, `AC_006_5_...`, `AC_008_1_...`, `AC_008_2_...`, `AC_007_5_...`, `AC_007_6_...`, `AC_007_7_...` (dublê de envio, nunca o Resend real).
- Repo: identity-service
- Gate: padrão.
- Status: done

### T-007 — EP-25: redefinição (código, sessões, denylist e auditoria)
- What: criar `POST /api/v1/auth/password-reset/confirm`, anônima. Corpo estrito `{ "email", "code", "new_password" }`. Segue a ordem do ADR-18 §2.6: (1) valida corpo, e-mail e política da senha (`400`/`422`, sem consultar nada) e conta o limite por IP; (2) busca a conta e lê o código — se faltar, roda `VerifyPasswordDummy` e responde `401 ERR-AUTH-001`; (3) conta a tentativa (a quinta errada apaga o código); (4) confere o código, o `fp` e a elegibilidade; (5) senha igual à atual → `422 ERR-VAL-003` sem consumir o código; (6) consome o código atomicamente; (7) numa transação grava o hash novo, zera falhas e `locked_until`, passa `LOCKED` a `ACTIVE`, revoga as sessões (`RevokeByUserAsync`), grava a auditoria `PASSWORD_CHANGED` com `origin=reset`, bloqueia o usuário na denylist **antes do commit** e confirma; (8) depois do commit, chama `IPasswordChangedNotifier` (a falha não afeta o `204`). Código errado, vencido, usado, esgotado, conta inexistente ou inelegível, interruptor desligado, limite estourado ou Redis fora → sempre o mesmo `401 ERR-AUTH-001`. Código rejeitado com conta conhecida grava `LOGIN_FAILED` com `{"origin":"reset"}` (sem motivo, sem somar ao contador de bloqueio do login); sem conta, nenhuma linha.
- Where: `Modules/M01Login/PasswordReset/` (endpoint e serviço de redefinição), registro da rota.
- Satisfies: AC-005.1 a AC-005.12; AC-003.7 e AC-003.9 (efeito na rota); AC-004.3 (uso único em duas requisições simultâneas); AC-006.2, AC-006.3, AC-006.4; AC-008.3; AC-008.6.
- Depends on: T-006
- Reuses: `ISessionStore.RevokeByUserAsync`, `IDenylist.BlockUserAsync`, `PasswordHasher`, `CredentialFormat.ValidatePasswordPolicy`, a transação do `ChangePasswordEndpoint`, `IAuditLog`.
- Done when: redefinição válida responde `204`, o login com a senha antiga falha e com a nova autentica, o refresh antigo é recusado e o token de acesso antigo é recusado pela denylist; conta `LOCKED` volta a `ACTIVE`; senha fora da política dá `422` sem consumir o código; senha igual à atual dá `422` sem consumir; as seis causas de falha dão a mesma resposta em status e corpo; duas requisições simultâneas com o mesmo código: uma `204` e a outra `401`; suspensão entre o pedido e a redefinição dá `401` sem trocar a senha; falha no meio da transação não deixa a senha trocada com sessões ativas; a auditoria não tem e-mail, nome, senha, código nem IP completo; com o interruptor desligado a rota dá `401` e nada mais muda.
- Tests: `PasswordResetConfirmaTests.cs` — `AC_005_1_...` a `AC_005_12_...`, `AC_003_7_...`, `AC_003_9_...`, `AC_004_3_...`, `AC_006_2_...` a `AC_006_4_...`, `AC_008_3_...`, `AC_008_6_...` (`[e2e]`; o `AC_005_2_` é `[unit]`).
- Repo: identity-service
- Gate: padrão.
- Status: done

---

## Trilha B — e-mail, textos, aviso, métricas e documentação

### T-008 — Cliente do Resend com dublê nos testes
- What: criar o `HttpClient` tipado (`IHttpClientFactory`, base `https://api.resend.com`) que implementa `IPasswordResetMailer`: `POST /emails` com `Authorization: Bearer <RESEND_API_KEY>` e JSON `{from, to:[email], subject, html, text}`, timeout de 5 s, **nenhuma retentativa**, `Idempotency-Key` com GUID por envio. Qualquer falha (status de erro, tempo, rede) é capturada e devolvida como "falhou", sem lançar, com log do e-mail mascarado, do status e do `correlation_id`. Ligada sem chave ou remetente: aviso na subida e envio recusado, sem valores.
- Where: `Modules/M01Login/PasswordReset/Mail/` (cliente, mascaramento de e-mail, registro dos serviços).
- Satisfies: AC-007.1, AC-007.4, AC-007.5, AC-007.6, AC-007.7 `[e2e]`; AC-008.2 (lado do cliente).
- Depends on: T-002
- Reuses: o padrão de `HttpClient` tipado do projeto, se houver; `IPasswordResetMailer` da T-002.
- Done when: os testes usam um `HttpMessageHandler` falso e **nunca** a rede real; uma chamada por envio, com destinatário, remetente configurado e cabeçalho de autorização; erro `4xx`/`5xx`, estouro de 5 s e falha de rede viram "falhou" sem exceção e sem segunda chamada; o log traz o e-mail mascarado e nunca o completo, a chave nem o código (conferido no texto do log capturado); sem chave ou remetente não há chamada.
- Tests: `PasswordResetResendTests.cs` — `AC_007_1_...`, `AC_007_4_...` a `AC_007_7_...`, `AC_008_2_...` (`[e2e]` com manipulador falso).
- Repo: identity-service
- Gate: padrão.
- Status: done

### T-009 — Modelos dos e-mails e proposta de textos para aprovação (D-4)
- What: (1) escrever a **proposta de textos** num documento para a pessoa aprovar (D-4): assunto e corpo do e-mail do código e do aviso de senha alterada, em português do Brasil, em versão HTML e texto simples, sem link, sem nome do usuário, com o remetente `nao-responda@matheus-alves.dev` (D-2, confirmado pela pessoa em 2026-12-08); (2) implementar os modelos como arquivos de recurso do M-01 com a mesma redação, preenchendo o código `XXXX-XXXX` e a validade. A redação final **só vale depois do sim da pessoa**; até lá o texto é rascunho.
- Where: `Docs/Textos-Email-Esqueci-Senha.md` (proposta, para a pessoa); recursos e montador em `Modules/M01Login/PasswordReset/Mail/`.
- Satisfies: AC-007.2 `[e2e]` (português, código `XXXX-XXXX`, validade, sem link); AC-007.3 `[e2e]` (sem senha, sem nome); AC-011.1 (texto do aviso).
- Depends on: T-002
- Reuses: as frases do ADR-18 §2.10 como ponto de partida.
- Done when: o documento traz os dois modelos completos e a lista do que a pessoa decide (assunto, tom, assinatura, remetente); o montador gera o corpo com o código e a validade e **não contém** `http`, o nome do usuário nem senha (teste varre o texto gerado com dados de exemplo); o aviso traz data e hora e a orientação de procurar o administrador; a pessoa aprovou os textos (registrado no resumo) antes de a T-014 ligar a feature.
- Tests: `PasswordResetModelosTests.cs` — `AC_007_2_...`, `AC_007_3_...` (`[unit]` sobre o montador); a aprovação da pessoa é `[manual]`.
- Repo: identity-service
- Gate: padrão.
- Status: done

### T-010 — Aviso de "senha alterada" (Q-2 confirmada em 2026-12-08)
- What: implementar `IPasswordChangedNotifier`: depois do commit da redefinição, enfileirar e enviar o aviso pelo mesmo cliente, com a falha isolada (não afeta o `204`). A pessoa confirmou a Q-2 ("sim") em 2026-12-08.
- Where: `Modules/M01Login/PasswordReset/Mail/` (notificador e registro).
- Satisfies: AC-011.1, AC-011.2 `[e2e]`.
- Depends on: T-007, T-008, T-009
- Reuses: o cliente da T-008, o modelo da T-009.
- Done when: depois de uma redefinição bem-sucedida o dublê do envio recebe um aviso para o e-mail da conta, sem nome nem senha; se o envio do aviso falha, a resposta continua `204` e o log não traz o e-mail completo; o aviso não é enviado quando a redefinição falha.
- Tests: `PasswordResetAvisoTests.cs` — `AC_011_1_...`, `AC_011_2_...` (`[e2e]`).
- Repo: identity-service
- Gate: padrão.
- Status: done

### T-011 — Métricas
- What: implementar `IPasswordResetMetrics` em `IdentityTelemetry`: `identity.password_reset.requests{result=enviado|inelegivel|limitado|desligado}`, `identity.password_reset.emails{kind=code|changed, result=ok|falha}` e `identity.password_reset.confirms{result=sucesso|invalido}`, só com etiquetas fixas. Conferir que os pontos de chamada da trilha A e da trilha B incrementam cada contador.
- Where: `M00Transversal/Telemetry/IdentityTelemetry.cs` (seção nova), `PrometheusMeterBridge.cs` se precisar; nenhuma mudança nos arquivos da trilha A além de, se faltar um ponto de chamada, um pedido de ajuste a ela.
- Satisfies: AC-009.1 a AC-009.5 `[e2e]`.
- Depends on: T-007, T-008
- Reuses: o padrão dos contadores `identity.outbox.*` e o ADR-14.
- Done when: cada situação incrementa o contador certo com a etiqueta certa; as etiquetas têm cardinalidade fixa (sem e-mail, `user_id` nem IP); nenhum log ou métrica desta feature tem e-mail completo, código ou senha (varredura do texto exposto em `/metrics` e do log capturado).
- Tests: `PasswordResetMetricasTests.cs` — `AC_009_1_...` a `AC_009_5_...`.
- Repo: identity-service
- Gate: padrão.
- Status: done

### T-012 — OpenAPI e documentação
- What: acrescentar o EP-24 e o EP-25 ao `openapi.json` (sem valores, sem chaves); escrever a documentação da feature: variáveis para a **VPS** (arquivo de ambiente) e para a **AWS** (fonte permanente de segredos da infra, não o bloco temporário do `.env.usuarios`), os pedidos prontos (segredo e variáveis à infra), o pedido de domínio verificado no Resend (SPF e DKIM), a observação de que o IP vem de `X-Forwarded-For` e pode ser forjado (Q-4), e a nota de que nenhum evento novo é gravado.
- Where: `Modules/M15Docs/openapi.json`; `Docs/Esqueci-Senha-Operacao.md` (novo); adenda no `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` fica para a T-013.
- Satisfies: AC-007.8 `[manual]`; AC-008.5 `[manual]`; AC-004.8 `[manual]`; AC-010.1 `[manual]` (nenhum evento novo); contrato das duas rotas no OpenAPI.
- Depends on: T-007, T-009
- Reuses: o texto dos pedidos da 004 (T-007 da 004) como modelo.
- Done when: o `openapi.json` valida e traz as duas rotas com os status `202`, `204`, `400`, `401` e `422`; o documento lista cada variável com padrão e faixa e **sem nenhum valor**; os textos dos pedidos à infra e do domínio estão prontos para a pessoa aprovar; a revisão confirma que a Outbox e o catálogo de eventos não mudaram.
- Tests: teste existente que valida o OpenAPI continua verde; os critérios `[manual]` são conferidos por revisão.
- Repo: identity-service
- Gate: padrão.
- Status: done

---

## Fecho e operação

### T-013 — Fecho: suíte inteira, contagem canônica, quadro §9 e registro
- What: no tronco, juntar as duas trilhas, rodar a suíte inteira, atualizar a contagem canônica, registrar a UT NEW-13 (adenda §6G e quadro §9) e a decisão D-38, e conferir os critérios `[manual]`.
- Where: `Docs/Guia-Onboarding-e-Matriz-Melhorias.md` (contagem canônica); `Docs/Especificacao-Melhorias-Pos-MVP.md` (§6G e §9: NEW-13 com branch, PR e testes novos; adenda à RN-NEW08.8); `Etapa2/spec-v2/90-registo.md` (D-38 e §12).
- Satisfies: gates G1 e G2; verificação final de AC-001.1 a AC-011.2.
- Depends on: T-007, T-010, T-011, T-012
- Reuses: o formato das linhas de UT concluídas no §9 e no §12.
- Done when: as branches das duas trilhas estão no tronco sem conflito nem teste enfraquecido; `dotnet build --warnaserror` limpo e `dotnet test` 100% verde; a contagem canônica é a linha de base da T-001 mais os testes novos realmente contados; nenhum teste chama a rede real (revisão); os 23 arquivos do `spec.sha256` seguem sem mudança, conferido por `git diff --quiet HEAD -- <os 23 caminhos>` (sai 0).
- Tests: suíte inteira (G1)
- Repo: identity-service
- Gate: `dotnet build --warnaserror`, `dotnet test`, e `git diff --quiet HEAD -- <os 23 caminhos do spec.sha256>` saindo 0.
- Status: done

### T-014 — Operação: chave do Resend, publicar, ligar e testar com um e-mail de teste (SÓ COM CONFIRMAÇÃO EXPLÍCITA DA PESSOA)
- What: executar, na ordem, os passos externos de colocar o "esqueci minha senha" no ar. **Tarefa de operação, não de código. O agente NÃO a executa sozinho: cada passo só roda depois de a pessoa confirmar explicitamente.**
- Where: pedido à infra; VPS; ambiente da AWS "integracao"; conferência feita pela pessoa.
- Satisfies: AC-007.8 e AC-008.5 (execução real); infra — entrega da feature.
- Depends on: T-013
- Reuses: os textos dos pedidos escritos na T-012; os textos aprovados na T-009; as métricas da T-011 para a conferência.
- Done when: cada passo só depois de um sim da pessoa, registrado no `STATE.md`: (1) a pessoa aprova os textos do e-mail (D-4), e confirma o remetente já aprovado (D-2); (2) a pessoa confirma que o domínio `matheus-alves.dev` está verificado no Resend (SPF e DKIM); (3) **VPS:** a pessoa coloca ela mesma a `RESEND_API_KEY` e o remetente no arquivo de ambiente do servidor (o agente não lê, não pede e não escreve a chave); (4) **AWS:** o agente prepara o pedido à infra, e a pessoa o envia via `precisa_de_voce`, para guardar a `RESEND_API_KEY` na **fonte permanente** (segredo no Secrets Manager e `aws-sync-env.sh` escrevendo no `.env.usuarios`), nunca no bloco temporário do bootstrap, junto com `PASSWORD_RESET_EMAIL_FROM` e `PASSWORD_RESET_ENABLED`; (5) a pessoa aprova a publicação da imagem com o interruptor desligado; (6) com a pessoa de acordo, liga o `PASSWORD_RESET_ENABLED=true` por ambiente, um de cada vez; (7) a pessoa testa o fluxo inteiro com **um e-mail de teste dela** (pedido, recebimento do código, redefinição, login com a senha nova, sessão antiga recusada, aviso de alteração) e confere as métricas; qualquer falha, desliga o interruptor.
- Tests: —
- Repo: identity-service
- Gate: confirmação explícita da pessoa registrada no `STATE.md` a cada passo; nenhum valor sensível (chave, e-mail real, código) escrito em lugar nenhum; nenhuma execução por agente sem esse sim.
- Status: todo
- Restrições: **nenhum SQL direto em produção.** Esta feature não tem migração nem DDL. O agente não lê `.env`, segredos nem credenciais. A chave e as variáveis precisam estar na fonte permanente antes de ligar. Sem MFA nesta fase: quem controla o e-mail controla a conta, e a pessoa aceita ou não esse risco antes do passo (6).

---

## Provas

- Build: `dotnet build --warnaserror`
- REQ-001: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_001_"`
- REQ-002: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_002_"`
- REQ-003: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_003_"`
- REQ-004: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_004_"`
- REQ-005: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_005_"`
- REQ-006: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_006_"`
- REQ-007: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_007_"`
- REQ-008: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_008_"`
- REQ-009: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_009_"`
- REQ-011: `dotnet test tests/IdentityService.Tests --filter "FullyQualifiedName~AC_011_"`
- `[manual]` AC-004.8, AC-007.8, AC-008.5, AC-010.1: revisão na T-012 e na T-013.
- Suíte inteira: `dotnet test`
- Congelados: `git diff --quiet HEAD -- <os 23 caminhos do Etapa2/spec-v2/spec.sha256>` sai 0.

## Cobertura REQ → tarefa

| REQ | Tarefas |
|---|---|
| REQ-001 | T-006 |
| REQ-002 | T-006 |
| REQ-003 | T-004, T-005, T-006, T-007 |
| REQ-004 | T-004, T-007, T-012 |
| REQ-005 | T-007 |
| REQ-006 | T-006, T-007 |
| REQ-007 | T-006, T-008, T-009, T-012, T-014 |
| REQ-008 | T-002, T-006, T-007, T-008, T-012 |
| REQ-009 | T-011 |
| REQ-010 | T-012, T-013 |
| REQ-011 | T-009, T-010 |
