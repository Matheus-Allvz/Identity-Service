# PRD — Evento de estado completo da empresa (CDC) para os outros serviços

> **PRD** (*Product Requirements Document*): o QUÊ e o PORQUÊ. O COMO (tabelas, comandos, bibliotecas) fica para o desenho técnico do Arquiteto.
> **Feature:** `004-empresa-evento-cdc` · **Cartão:** C-058 · **Data:** 2026-12-08 · **Autora:** Curie (PO) · **Estado:** requisitos propostos; as decisões da §9.1 aguardam a pessoa. **v1.1 (2026-12-08, Turing, revisão da C-060):** AC-002.7 e D-4 ajustados ao ADR-17; nenhum outro AC mudou.
> **Origem:** decisão da pessoa em 2026-12-07: o Identity **não escreve** no esquema de outros serviços; a D-36 e o ADR-16 (sincronização para `public.empresa`) ficam revogados e a feature 003 foi parada sem publicação. Os outros serviços leem, por evento, quando uma empresa é cadastrada ou atualizada, num modelo próximo de CDC (*change data capture*: o evento carrega o estado completo). A decisão está sendo registrada como issue na BDSD (cartão C-057).

## 1. Enunciado

Cada vez que uma empresa (tenant) é cadastrada ou muda de estado ou de escopos, o Identity publica um **evento novo de estado completo** (nome provisório EV-06 `empresa_atualizada`), na mesma transação da mudança, pela outbox atual. Os outros serviços constroem a sua cópia da empresa por esse evento, sem que o Identity escreva em nada que não seja dele. Uma **carga inicial** publica uma vez o estado atual de cada tenant que já existe.

## 2. Problema e evidência

- Os outros serviços precisam do dado da empresa (id, CNPJ, razão social, status, escopos) e hoje só têm o EV-01 `empresa_cadastrada` (só a criação) e o EV-02 `tenant_bloqueado` (só a suspensão). **A reativação (`SUSPENDED` → `ACTIVE`) não gera evento nenhum**, e os tenants que já existem nunca foram publicados. Evidência: `Etapa2/spec-v2/40-contratos.md` §3 e o código do EP-08 (M-12), em que a reativação só limpa a denylist.
- A tentativa anterior (gravar direto em `public.empresa` e `public.empresa_perfil`) foi revertida por decisão da pessoa: o Identity não escreve no esquema de outro serviço (D-36 e ADR-16 revogados). Evidência: cartão C-058 e issue #40 do Identity.
- `[PREMISSA]` Os grupos consumidores aceitam construir a cópia por evento (não temos como rodar o consumidor por eles); o texto da decisão vem da pessoa, não de uma resposta formal deles.
- O contrato dos eventos está congelado (`40-contratos.md`); qualquer acréscimo vai em **adenda**, não na edição do texto congelado.

## 3. Estado atual do código (brownfield)

Conferido em 2026-12-08 (`M04Tenants`, `M12EstadoTenant`, `M14Eventos`, `M11Esquema`):
- O EP-06 (M-04) grava o tenant e os escopos e enfileira o EV-01 na outbox, na mesma transação. O EP-08 (M-12) muda o status por `TenantStatusWriter`: na suspensão enfileira o EV-02; **na reativação não enfileira nada**.
- A outbox (M-14) grava a mensagem com a chave de partição `tenant_id`, os cabeçalhos comuns (`40` §6) e o `context_jws`, com payload em camelCase e em snake_case; o relé publica depois do commit, com entrega pelo menos uma vez e métricas por tópico (`identity.outbox.published` e `identity.outbox.failures`, etiqueta `topic`).
- O banco restringe os tópicos permitidos por uma regra de validação (`ck_outbox_message_topic`, hoje com 5 valores, incluindo `usuario_cadastrado`); um tópico novo exige migração aditiva, como a `AddUserProvisioning`. Na AWS, quem aplica o DDL são os DBAs.
- O tenant tem data de atualização (`updated_at`), que só muda quando o status muda; não há ainda rota que altere dados ou escopos depois da criação.
- **Risco:** como a mensagem entra na mesma transação da mudança, um tópico não permitido pelo banco faria a **gravação da outbox falhar e o cadastro (EP-06) falhar junto**. A ordem de deploy (DDL antes do código) ou um interruptor evita isso (REQ-005).

## 4. Personas e jornadas

| Persona | Jornada |
|---|---|
| **Desenvolvedor de outro serviço** | Assina o tópico, aplica cada evento por `tenant_id` (upsert), descarta versões antigas por `updated_at` e repetições por `event_id`; na primeira vez lê o tópico desde o início e recebe um estado por tenant |
| **Cadastrador de tenant** | Cria o tenant (EP-06) ou suspende e reativa (EP-08) e recebe a mesma resposta de hoje; não espera o consumo do evento |
| **Equipe de infraestrutura** | Cria o tópico compactado por `tenant_id` |
| **Equipe de banco (DBAs)** | Aplica o DDL incremental na AWS antes da publicação do código |
| **Operador do Identity** | Liga a publicação no ambiente certo, dispara a carga inicial uma vez e acompanha as métricas da outbox |

## 5. Requisitos e critérios de aceite

Tags: `[e2e]` = teste automatizado de ponta a ponta, com requisição e subida reais do serviço; `[unit]` = sem infraestrutura; `[manual]` = checklist de revisão. Nomes de variável são **propostas**; o Arquiteto confirma.

### REQ-001 — Evento de estado completo (P0)
- **AC-001.1** [e2e] QUANDO o evento é publicado ENTÃO o payload DEVE trazer `event_id`, `tenant_id`, `group_id`, `cnpj`, `legal_name`, `status`, `scopes`, `updated_at` e `occurred_at`, nas duas grafias (snake_case e camelCase) como os demais eventos.
- **AC-001.2** [e2e] QUANDO o evento é publicado ENTÃO `scopes` DEVE ser a lista completa dos escopos do tenant, cada item com `scope` e `is_active`, incluindo `TENANT_ADMIN` e os escopos inativos.
- **AC-001.3** [e2e] QUANDO o evento é gravado ENTÃO a chave da mensagem DEVE ser o `tenant_id` e o tópico DEVE ser `empresa_atualizada` `[PRECISA CLAREZA: decisão D-1, nome final]`.
- **AC-001.4** [e2e] QUANDO o evento é gravado ENTÃO o sistema DEVE gravar os mesmos cabeçalhos do EV-01 (`40` §6), incluindo `context_jws` válido e assinado com a chave do serviço.
- **AC-001.5** [e2e] QUANDO o evento é publicado ENTÃO `updated_at` DEVE ser a data de atualização do tenant (a versão do estado) e `occurred_at` DEVE ser o instante em que o evento foi gravado.
- **AC-001.6** [e2e] QUANDO o evento é publicado ENTÃO o payload NÃO DEVE conter dado de usuário, senha, token nem segredo, só dados da empresa.
- **AC-001.7** [e2e] QUANDO o evento é publicado ENTÃO `legal_name` DEVE ser o texto completo do tenant, sem corte.

### REQ-002 — Quando o evento sai (P0)
- **AC-002.1** [e2e] QUANDO o cadastro de um tenant retorna 201 ENTÃO o sistema DEVE gravar um evento com `status = ACTIVE` e os escopos do novo tenant.
- **AC-002.2** [e2e] QUANDO o tenant é suspenso ENTÃO o sistema DEVE gravar um evento com `status = SUSPENDED`.
- **AC-002.3** [e2e] QUANDO o tenant é reativado (`SUSPENDED` → `ACTIVE`) ENTÃO o sistema DEVE gravar um evento com `status = ACTIVE`.
- **AC-002.4** [e2e] QUANDO a transação da mudança é desfeita ENTÃO o sistema NÃO DEVE deixar nenhum evento gravado.
- **AC-002.5** [e2e] QUANDO a mudança confirmada é gravada ENTÃO o evento DEVE ser gravado na mesma transação, e não depois dela.
- **AC-002.6** [e2e] QUANDO o tenant é suspenso e depois reativado ENTÃO o `updated_at` do segundo evento DEVE ser maior que o do primeiro.
- **AC-002.7** [e2e] *(v1.1, 2026-12-08: invertido pelo ADR-17; texto original abaixo)* QUANDO o pedido repete o status que o tenant já tem ENTÃO o sistema NÃO DEVE gravar EV-06 (o EV-02 repetido da Q-17/D-26 continua igual) `[D-4 "não repetir", confirmada pela pessoa em 2026-12-07]`.
  - *Texto da v1.0:* "QUANDO o pedido repete o status que o tenant já tem ENTÃO o sistema DEVE gravar um evento com o mesmo `updated_at` do estado atual `[PREMISSA: decisão D-4]`". O ID foi mantido.
- **AC-002.8** [manual] QUANDO uma mudança futura passa a alterar dados ou escopos do tenant ENTÃO ela DEVE gravar o evento na mesma transação, e a revisão de código DEVE conferir isso.

### REQ-003 — EV-01 e EV-02 inalterados (P0)
- **AC-003.1** [e2e] QUANDO o tenant é criado ENTÃO o sistema DEVE continuar gravando o EV-01 com o mesmo payload, tópico, chave e cabeçalhos de hoje.
- **AC-003.2** [e2e] QUANDO o tenant é suspenso ENTÃO o sistema DEVE continuar gravando o EV-02 com o mesmo payload, tópico, chave e cabeçalhos de hoje.
- **AC-003.3** [e2e] QUANDO o tenant é reativado ENTÃO o sistema NÃO DEVE gravar nenhum EV-02 nem EV-01 (só o evento novo).
- **AC-003.4** [e2e] QUANDO o cadastro ou a mudança de status retorna ENTÃO o sistema DEVE devolver o mesmo corpo e os mesmos cabeçalhos de resposta de hoje.

### REQ-004 — Tópico novo no banco e DDL incremental (P0)
- **AC-004.1** [e2e] QUANDO a migração é aplicada ENTÃO o banco DEVE aceitar o tópico `empresa_atualizada` e continuar aceitando os cinco tópicos atuais.
- **AC-004.2** [e2e] QUANDO a migração é aplicada em base que já tem as migrações anteriores e dados ENTÃO ela DEVE concluir sem alterar as migrações anteriores.
- **AC-004.3** [e2e] QUANDO a versão anterior do serviço roda contra o banco já migrado ENTÃO ela DEVE continuar funcionando (a mudança é só aditiva).
- **AC-004.4** [e2e] QUANDO o script para os DBAs roda duas vezes ENTÃO o resultado DEVE ser o mesmo de uma execução, sem erro.
- **AC-004.5** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE trazer o pedido do tópico compactado por `tenant_id` à infraestrutura e o pedido do DDL aos DBAs.

### REQ-005 — Interruptor, para não mudar nada sem configuração (P0)
- **AC-005.1** [e2e] QUANDO o interruptor da publicação está ausente, vazio ou desligado ENTÃO o sistema NÃO DEVE gravar nenhum evento novo e o comportamento DEVE ser idêntico ao atual, inclusive com o banco ainda sem o tópico novo `[PRECISA CLAREZA: decisão D-3, padrão desligado]`.
- **AC-005.2** [e2e] QUANDO o interruptor está ligado ENTÃO o sistema DEVE gravar o evento em cada mudança prevista no REQ-002.
- **AC-005.3** [e2e] QUANDO o interruptor tem valor inválido ENTÃO a aplicação DEVE falhar a subida com o nome da variável e sem o valor.

### REQ-006 — Carga inicial (P0)
- **AC-006.1** [e2e] QUANDO a carga inicial roda ENTÃO o sistema DEVE gravar um evento por tenant existente, com o estado atual (status, escopos e `updated_at` do tenant).
- **AC-006.2** [e2e] QUANDO a carga roda de novo ENTÃO o sistema NÃO DEVE gravar evento para o tenant que já tem evento da mesma versão.
- **AC-006.3** [e2e] QUANDO duas instâncias rodam a carga ao mesmo tempo ENTÃO o resultado DEVE ser um evento por tenant e por versão, sem duplicata.
- **AC-006.4** [e2e] QUANDO um tenant muda depois da carga ENTÃO o sistema DEVE gravar o evento da mudança normalmente, com versão maior que a da carga.
- **AC-006.5** [e2e] QUANDO a gravação de um tenant falha na carga ENTÃO o sistema DEVE continuar com os demais, registrar o erro sem CNPJ nem razão social e tentar o tenant na próxima execução.
- **AC-006.6** [e2e] QUANDO a carga inicial não foi pedida ENTÃO o serviço NÃO DEVE executá-la.
- **AC-006.7** [e2e] QUANDO a carga grava o evento ENTÃO o sistema DEVE seguir nos cabeçalhos o mesmo contrato do evento normal, com `initiator_user_id` de origem de sistema `[PRECISA CLAREZA: técnico — valor do iniciador sem token]`.

### REQ-007 — Observabilidade (P1)
- **AC-007.1** [e2e] QUANDO o evento é confirmado pelo broker ENTÃO a métrica de publicados da outbox DEVE contá-lo com a etiqueta de tópico `empresa_atualizada`.
- **AC-007.2** [e2e] QUANDO a publicação do evento falha ENTÃO a métrica de falhas da outbox DEVE contá-la com a etiqueta de tópico `empresa_atualizada`.
- **AC-007.3** [e2e] QUANDO a carga inicial termina ENTÃO o sistema DEVE registrar uma linha de log com a quantidade de tenants publicados e ignorados.
- **AC-007.4** [e2e] QUANDO o sistema emite métrica ou log da carga ENTÃO NÃO DEVE usar `tenant_id`, CNPJ nem razão social como etiqueta.

### REQ-008 — Documentação do contrato para os consumidores (P1)
- **AC-008.1** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE dizer que o consumidor aplica o evento por `tenant_id` (upsert).
- **AC-008.2** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE dizer que a versão do estado é o `updated_at` e que o consumidor descarta evento com versão menor que a que já tem.
- **AC-008.3** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE dizer que a repetição se descarta por `event_id`, que a entrega é pelo menos uma vez e que a ordem não é garantida.
- **AC-008.4** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE trazer o mapeamento sugerido para o modelo do professor: `id` igual ao `tenant_id`; razão social cortada em 150 só na cópia; `ACTIVE` → `ATIVA` e `SUSPENDED` → `SUSPENSA`; `BUYER` → `COMPRADOR`, `SUPPLIER` → `FORNECEDOR`, `CARRIER` → `TRANSPORTADORA`, sem `TENANT_ADMIN`; e-mail e `senha_hash` com valores fixos que não servem para login.
- **AC-008.5** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE dizer que o tópico é compactado por `tenant_id` e que um consumidor novo lê o tópico desde o início para formar o estado.

### REQ-009 — O Identity só grava no que é dele (P0)
- **AC-009.1** [e2e] QUANDO o cadastro, a mudança de status e a carga inicial rodam com a role de aplicação sem nenhuma permissão fora do esquema do Identity ENTÃO o sistema DEVE concluir os três com sucesso.
- **AC-009.2** [manual] QUANDO a feature é entregue ENTÃO o código NÃO DEVE conter nenhuma escrita em estrutura de outro serviço nem um consumidor desse evento.

## 6. Métricas de sucesso

Ferramenta interna, sem telemetria de produto: métricas qualitativas, marcadas `[PREMISSA]`.
- `[PREMISSA]` Depois de ligada e feita a carga inicial, todo tenant tem um evento de estado no tópico. Verificação: AC-006.1.
- `[PREMISSA]` Toda mudança de status gera evento (inclusive a reativação, hoje sem evento). Verificação: AC-002.3.
- Zero cadastro de tenant desfeito por causa do evento. Verificação: AC-005.1 e AC-003.4.

## 7. Fora de escopo (positivo)

NÃO faremos nesta fase:
- qualquer escrita no esquema de outro serviço, ou um consumidor do evento (cada grupo constrói o seu);
- mudar o EV-01 ou o EV-02, ou os demais eventos existentes;
- evento de remoção (o Identity não remove tenants) nem mensagem de exclusão no tópico compactado;
- cidade, UF ou endereço principal da empresa;
- criar rota nova ou mudar o contrato do EP-06 e do EP-08;
- eventos de usuário, vínculo ou papel;
- aplicar o DDL ou criar o tópico (são pedidos à infraestrutura e aos DBAs).

## 8. Riscos

| # | Risco | Impacto | Mitigação proposta |
|---|---|---|---|
| R1 | Código publicado antes do DDL: a gravação da outbox falha e derruba o cadastro | Alto | Interruptor desligado por padrão (REQ-005) e ordem DDL, depois código, depois ligar |
| R2 | A ordem do evento não é garantida (reentrega e retentativa) | Médio | Versão por `updated_at` e dedup por `event_id` no consumidor (REQ-008) |
| R3 | A versão `updated_at` não cresce quando só os escopos mudam (rota futura) | Médio | AC-002.8: toda mudança de dados ou escopos atualiza a versão e grava evento |
| R4 | Carga inicial duplicada com duas instâncias | Médio | AC-006.2 e AC-006.3 |
| R5 | Consumidores novos não encontram o estado dos tenants antigos | Médio | Carga inicial e tópico compactado (AC-008.5) |
| R6 | O tópico compactado atrasa na infraestrutura | Médio | Pedido na operação; sem ele o evento ainda sai, mas sem o histórico compactado |
| R7 | Dois eventos para o mesmo fato (EV-01 e o novo, na criação) confundem o consumidor | Baixo | Documentação (AC-008.1 a .5): consumidores novos usam só o evento de estado |

## 9. Perguntas em aberto

### 9.1 Decisões da pessoa (produto e segurança)

| ID | Pergunta | Recomendação |
|---|---|---|
| **D-1** | O nome definitivo do evento e do tópico: `empresa_atualizada` (EV-06)? | Sim, no padrão dos tópicos atuais |
| **D-2** | O evento de estado completo inclui também `branch_type`, `geo_lat` e `geo_lng`, que o EV-01 já leva? O pedido lista só os campos acima | Incluir, para o estado ser completo e o consumidor não depender do EV-01; são dados da empresa, não pessoais |
| **D-3** | A publicação fica **desligada por padrão** e é ligada só depois de o DBA aplicar o DDL (e, na AWS, depois do tópico existir)? Ou liga sozinha? | Desligada por padrão, para não derrubar o cadastro se o DDL atrasar |
| **D-4** | Quando o pedido repete o status que o tenant já tem (suspender quem já está suspenso), o evento sai de novo com a mesma versão (segue a Q-17 do registo)? | *(v1.1)* **"Não repetir"**, confirmada pela pessoa em 2026-12-07 (ADR-17): sem repetição, versão igual significa estado idêntico. A Q-17/D-26 continua valendo para o EV-02. Recomendação original da v1.0: "Sim: repetição inofensiva pelo upsert e pela versão" |
| **D-5** | Quem pede à infraestrutura o tópico compactado e aos DBAs o DDL? | A pessoa, por serem pedidos externos; este PRD só descreve o que pedir |
| **D-6** | Quem dispara a carga inicial, quando e em que ambiente (só AWS "integracao")? | A pessoa, uma vez, depois de ligar a publicação |
| **D-7** | Registrar no `90-registo` a revogação da D-36 e do ADR-16 e a nova decisão do evento (nova D-nn)? | Sim, antes de construir |

**D-1 a D-7 confirmadas pela pessoa em 2026-12-07**, como no ADR-17 (inclusive a D-4, "não repetir"). O `tasks.md` da 004 também foi aprovado.

### 9.2 Pontos técnicos (vão ao Arquiteto)

- Forma do payload e do evento no código (nova operação na outbox ao lado de `EnqueueTenantCreated`), com camelCase e snake_case e a lista de escopos.
- Garantir que `updated_at` do tenant sirva de versão: hoje só muda com o status; a criação e qualquer mudança de escopo devem atualizá-lo.
- Onde o evento é gravado na reativação do EP-08 (hoje sem evento) e como não tocar no EV-02.
- Valor de `initiator_user_id` e de `acting_scope` nos eventos da carga inicial, sem token de usuário (padrão do EV-03 por login).
- Mecanismo de idempotência da carga sem tabela nova (por exemplo conferir na outbox se já há evento da mesma versão) e a exclusão mútua entre duas instâncias.
- Disparo da carga: variável na subida, como o primeiro admin, ou subcomando.
- Migração aditiva do `ck_outbox_message_topic` (6 valores), com `Down`, e o script idempotente para os DBAs (padrão da `AddUserProvisioning`).
- Interruptor da publicação: nome e padrão (proposta `EMPRESA_EVENT_ENABLED`, desligada) e o comportamento sem o tópico no banco.
- Tamanho do payload com muitos escopos e custo da carga para muitos tenants (lotes).
- Métricas existentes da outbox já têm a etiqueta de tópico; só confirmar que não é preciso instrumento novo.

## 10. Prontidão para eval

ACs pontuáveis (IDs congelados nesta versão):
- **P0:** AC-001.1 a .7; AC-002.1 a .8; AC-003.1 a .4; AC-004.1 a .5; AC-005.1 a .3; AC-006.1 a .7; AC-009.1, .2. Total: 7 + 8 + 4 + 5 + 3 + 7 + 2 = **36**.
- **P1:** AC-007.1 a .4; AC-008.1 a .5. Total: **9**.
- **P2:** nenhum.
- **Total: 45 ACs.** Os `[manual]` (AC-002.8, AC-004.5, AC-008.1 a .5 e AC-009.2) são verificados por checklist de revisão.

## 11. Rastreabilidade

- **Consome:** decisão da pessoa de 2026-12-07 (revogação da D-36 e do ADR-16); `Etapa2/spec-v2/40-contratos.md` §3 e §6 (congelado; mudança em adenda); a Q-17 do `90-registo` (repetição de estado); código de M-04, M-12, M-14 e M-11; a NEW-08 (migração aditiva do tópico, `AddUserProvisioning`); o PRD e o ADR da feature 003 (apenas como histórico do mapeamento).
- **Emite:** REQ-001 a REQ-009, AC-001.1 a AC-009.2, perguntas D-1 a D-7 e pontos técnicos.

## 12. Constitution check

Sem `constitution.md`. Princípios aplicados e respeitados: nenhum segredo, hash real ou dado pessoal neste documento; nenhum arquivo de `spec.sha256` alterado (o PRD vive fora da spec congelada, e o contrato novo vai em adenda); EV-01 e EV-02 inalterados; nenhuma escrita fora do esquema do Identity; nenhuma rota nova. **Tensão declarada:** o `40` §6 diz que a ordem não é garantida e não prevê evento de estado; o evento novo é um acréscimo por adenda, a registrar como decisão (D-7) antes de construir.

## 13. Quality gate

```
[x] Enunciado de 1–3 frases (§1)
[x] Problema com evidência ou [PREMISSA] (§2)
[x] Cada persona tem jornada (§4)
[x] Todo REQ tem P0/P1/P2 (§5)
[x] Todo REQ tem ao menos 1 AC atômico em EARS com tag [unit]/[e2e]/[manual]
[x] Fora de escopo escrito de forma positiva (§7)
[x] Riscos e perguntas com dono, separando decisão da pessoa e ponto técnico (§8, §9)
[x] Bloco de prontidão para eval (§10)
[x] validate_prd.py: sai 0 (0 erros; 1 aviso de métrica qualitativa, aceita por estar marcada [PREMISSA])
```

## 14. Próximo passo

1. A pessoa responde D-1 a D-7 (principalmente D-2 e D-3).
2. O Arquiteto faz o desenho técnico (pontos da §9.2) e registra a decisão no `90-registo` e o contrato novo na adenda.
3. Depois, `spec`/tarefas, em duas trilhas (publicação do evento; carga inicial e documentação).
