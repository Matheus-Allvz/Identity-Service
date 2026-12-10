# PRD — Sincronização das empresas do Identity para `public.empresa` e `public.empresa_perfil`

> **PRD** (*Product Requirements Document*): o QUÊ e o PORQUÊ. O COMO (tabelas, comandos, bibliotecas) fica para o desenho técnico do Arquiteto.
> **Feature:** `003-empresa-public-sync` · **Cartão:** C-051 · **Data:** 2026-12-07 · **Autora:** Curie (PO) · **Estado:** requisitos propostos; as decisões da §9.1 aguardam a pessoa.
> **Origem:** decisão da pessoa em 2026-12-07 na issue #40 do repositório do Identity ("Quem grava `public.empresa` e `public.empresa_perfil` no RDS"). Issues relacionadas: BDSD #25, #13 e #12; Identity #39.

## 1. Enunciado

O Identity passa a gravar `public.empresa` e `public.empresa_perfil` (tabelas do modelo do professor, mantidas pela equipe de banco) por uma **sincronização periódica em segundo plano**, em transação **separada** da criação do tenant. Assim os serviços de fornecimento, demanda, pedido, transportadora, lance e proposta deixam de falhar por falta da empresa, sem que um erro na cópia desfaça o cadastro do tenant.

## 2. Problema e evidência

- `public.empresa` está vazia. Fornecimento, demanda, pedido, endereço, transportadora, lance e proposta têm chave estrangeira para ela pelo id do tenant, então todo gravação desses serviços falha com violação de chave (23503). Evidência: issue #40 do Identity e a tabela de donos da BDSD #25 (`empresa` e `empresa_perfil`: "quem grava: ninguém").
- A equipe de banco **reverteu** os gatilhos do PR #18 (BDSD) depois de o Identity apontar que eles rodariam dentro da transação do cadastro e podiam derrubá-lo (razão social acima de 150 caracteres). Não dá para mudar as chaves estrangeiras (modelo do professor) nem rodar um consumidor de eventos (o banco não tem serviço na AWS). Evidência: texto da issue #40.
- O dado da empresa é do Identity (`usuarios.tenant` e `usuarios.tenant_scope`). `[PREMISSA]` os outros grupos só leem `public.empresa` (regra da BDSD #25: cada tabela tem um único serviço que grava).
- O fornecimentos-service exige cidade e UF no endereço principal da empresa; o tenant guarda só latitude e longitude. **Fora deste PRD** (ver §7 e a pergunta D-5).
- Existe uma carga provisória proposta pelos DBAs, que copia os tenants atuais uma única vez, só com a concordância do Identity.

## 3. Estado atual do código (brownfield)

Conferido em 2026-12-07 (`M04Tenants`, `M12EstadoTenant`, `M14Eventos`, `M00Transversal`):
- O EP-06 (M-04) cria o tenant e seus escopos; o EP-08 (M-12) muda o status por `TenantStatusWriter`. Nenhum dos dois escreve em `public`.
- O tenant guarda `id`, `group_id`, `cnpj` (14 dígitos), `legal_name` (até 200), `branch_type`, latitude, longitude, `status` (`ACTIVE` ou `SUSPENDED`) e datas; o escopo guarda `scope` (`BUYER`, `SUPPLIER`, `CARRIER`, `TENANT_ADMIN`) e `is_active`.
- A leitura de `tenant_scope` passa por isolamento de linhas (RLS) e hoje só se libera no fluxo de autenticação; `tenant` não tem RLS.
- Já existe um trabalhador em segundo plano (Outbox, ciclo de 500 ms, bloqueio de linhas entre instâncias) e métricas em `identity.*`; uma nova tarefa em segundo plano segue esse padrão.
- A role de execução `identity_app` **não** tem hoje acesso ao schema `public`; nesta decisão a equipe de banco libera USAGE em `public` e `SELECT, INSERT, UPDATE` nas duas tabelas (sem `DELETE`). O mapeamento do perfil exige consultar `public.perfil`, que **não está** na lista da #40 (ver D-4).

## 4. Personas e jornadas

| Persona | Jornada |
|---|---|
| **Cadastrador de tenant** (PLATFORM_ADMIN ou TENANT_ADMIN) | Cria o tenant pelo EP-06 e recebe 201 sem esperar a sincronização, mesmo que ela falhe |
| **Desenvolvedor de outro serviço do ecossistema** | Vê a empresa em `public.empresa` poucos segundos depois do cadastro, com o mesmo id, e grava demanda, oferta e pedido sem erro de chave |
| **Equipe de banco (DBAs)** | Concede as permissões, valida o mapeamento e pode remover a carga provisória quando a sincronização estiver ativa |
| **Operador do Identity** | Liga a sincronização no ambiente certo, acompanha as métricas e o log e vê o que falhou |

## 5. Requisitos e critérios de aceite

Tags: `[e2e]` = teste automatizado de ponta a ponta, com requisição e subida reais do serviço; `[unit]` = sem infraestrutura. Nomes de variável são **propostas**; o Arquiteto confirma.

### REQ-001 — Sincronizar criação, suspensão, reativação e tenants existentes (P0)
- **AC-001.1** [e2e] QUANDO um tenant é criado e a sincronização está ativa ENTÃO o sistema DEVE gravar, em até um ciclo, uma empresa com o mesmo id do tenant.
- **AC-001.2** [e2e] QUANDO o status do tenant muda para `SUSPENDED` ENTÃO o sistema DEVE refletir o status `SUSPENSA` na empresa em até um ciclo.
- **AC-001.3** [e2e] QUANDO o status do tenant volta para `ACTIVE` ENTÃO o sistema DEVE refletir o status `ATIVA` na empresa em até um ciclo.
- **AC-001.4** [e2e] QUANDO a sincronização é ligada e já existem tenants sem empresa correspondente ENTÃO o sistema DEVE criar a empresa e os perfis de todos eles no primeiro ciclo.
- **AC-001.5** [e2e] QUANDO a empresa já existe com o mesmo id (por exemplo, pela carga provisória dos DBAs) ENTÃO o sistema DEVE atualizá-la sem duplicar e sem violar a unicidade.
- **AC-001.6** [e2e] QUANDO a empresa já existe ENTÃO o sistema NÃO DEVE alterar o e-mail nem o `senha_hash` dela, só razão social, CNPJ e status.
- **AC-001.7** [unit] QUANDO o serviço sobe sem configuração do intervalo ENTÃO o sistema DEVE usar 30 segundos entre ciclos, e QUANDO há configuração dentro dos limites ENTÃO DEVE usá-la `[PRECISA CLAREZA: técnico — nome da variável e limites]`.

### REQ-002 — Mapeamento proposto pela equipe de banco (P0)
- **AC-002.1** [unit] QUANDO a empresa é gravada ENTÃO o `id` DEVE ser igual ao id do tenant e o CNPJ DEVE ser o do tenant.
- **AC-002.2** [unit] QUANDO a razão social do tenant tem mais de 150 caracteres ENTÃO o sistema DEVE gravar na empresa os primeiros 150 e NÃO DEVE alterar a razão social do tenant.
- **AC-002.3** [unit] QUANDO o status do tenant é `ACTIVE` ENTÃO a empresa DEVE ficar `ATIVA`, e QUANDO é `SUSPENDED` ENTÃO DEVE ficar `SUSPENSA`.
- **AC-002.4** [unit] QUANDO uma empresa nova é criada ENTÃO o e-mail DEVE ser `<id do tenant>@identity.invalid` e o `senha_hash` DEVE ser `!IDENTITY_MANAGED!`, valores que nunca servem para login.
- **AC-002.5** [unit] QUANDO o escopo é `BUYER`, `SUPPLIER` ou `CARRIER` ENTÃO o sistema DEVE gravar o perfil `COMPRADOR`, `FORNECEDOR` ou `TRANSPORTADORA`, respectivamente.
- **AC-002.6** [unit] QUANDO o escopo é `TENANT_ADMIN` ENTÃO o sistema NÃO DEVE gravar perfil.
- **AC-002.7** [e2e] QUANDO o escopo do tenant está ativo ou inativo ENTÃO o perfil da empresa DEVE refletir o mesmo valor de ativo.

### REQ-003 — Isolamento de falha (P0)
- **AC-003.1** [e2e] QUANDO a gravação de uma empresa falha ENTÃO o sistema DEVE continuar sincronizando as demais empresas do mesmo ciclo.
- **AC-003.2** [e2e] QUANDO a sincronização falha, inclusive por falta de acesso ao destino, ENTÃO o sistema DEVE manter o mesmo resultado de hoje no cadastro e na mudança de status do tenant (EP-06 com 201, EP-08 com 200).
- **AC-003.3** [e2e] QUANDO uma linha falha ENTÃO o sistema DEVE registrar o erro no log sem CNPJ, razão social nem outro dado da empresa, apenas o id do tenant e o motivo, e DEVE tentar a mesma linha no ciclo seguinte.
- **AC-003.4** [e2e] QUANDO o cadastro de um tenant é feito ENTÃO a sincronização NÃO DEVE rodar dentro do pedido nem na mesma transação do cadastro.
- **AC-003.5** [e2e] QUANDO a causa de uma falha desaparece (por exemplo, a permissão é concedida) ENTÃO o sistema DEVE sincronizar as linhas pendentes no ciclo seguinte, sem reiniciar o serviço.

### REQ-004 — Duas instâncias (P0)
- **AC-004.1** [e2e] QUANDO duas instâncias rodam ao mesmo tempo ENTÃO o resultado final DEVE ser uma empresa por tenant e um perfil por empresa e escopo, sem erro de unicidade visível ao usuário.
- **AC-004.2** [e2e] QUANDO uma instância cai no meio de um ciclo ENTÃO a outra DEVE concluir a sincronização nos ciclos seguintes.

### REQ-005 — Permissões e segurança (P0)
- **AC-005.1** [e2e] QUANDO o sistema grava nas tabelas públicas ENTÃO DEVE usar a role de aplicação (`identity_app`), sem `BYPASSRLS`.
- **AC-005.2** [e2e] QUANDO um tenant é removido ou um escopo é desativado ENTÃO o sistema NÃO DEVE apagar nenhum registro do destino.
- **AC-005.3** [e2e] QUANDO a role ainda não tem permissão nas tabelas públicas ENTÃO o serviço DEVE subir e atender normalmente, registrar o problema uma vez por ciclo e contar a falha na métrica.
- **AC-005.4** [manual] QUANDO a feature é entregue ENTÃO nenhuma migração nem comando de estrutura DEVE ter sido criado no Identity para as tabelas públicas (elas são da equipe de banco).
- **AC-005.5** [e2e] QUANDO a sincronização lê os escopos ENTÃO DEVE fazê-lo sem conceder à role nenhum privilégio novo sobre os dados do Identity.

### REQ-006 — Ambientes (P0)
- **AC-006.1** [e2e] QUANDO o interruptor da sincronização está ausente, vazio ou desligado ENTÃO o sistema NÃO DEVE acessar as tabelas públicas e o comportamento DEVE ser idêntico ao atual `[PRECISA CLAREZA: decisão D-3 — padrão desligado]`.
- **AC-006.2** [e2e] QUANDO o interruptor está ligado e o destino não existe no banco (VPS e execução local) ENTÃO o serviço DEVE subir, registrar aviso e não derrubar nenhuma rota.
- **AC-006.3** [e2e] QUANDO o interruptor tem valor inválido ENTÃO a aplicação DEVE falhar a subida com o nome da variável e sem o valor.
- **AC-006.4** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE dizer em que ambiente a sincronização é ligada (AWS "integracao") e que na VPS e no ambiente local ela fica desligada.

### REQ-007 — Observabilidade (P1)
- **AC-007.1** [e2e] QUANDO um ciclo termina ENTÃO o sistema DEVE contar em métrica as linhas sincronizadas e as linhas com erro.
- **AC-007.2** [e2e] QUANDO um ciclo termina ENTÃO o sistema DEVE registrar uma linha de log com as quantidades de linhas sincronizadas e com erro.
- **AC-007.3** [e2e] QUANDO o sistema emite a métrica ENTÃO NÃO DEVE usar identificador de tenant, CNPJ nem razão social como etiqueta.
- **AC-007.4** [e2e] QUANDO a sincronização está desligada ENTÃO nenhuma métrica da sincronização DEVE ser emitida.

### REQ-008 — Convergência e idempotência (P1)
- **AC-008.1** [e2e] QUANDO nada mudou desde o último ciclo ENTÃO o sistema NÃO DEVE gravar nenhuma linha.
- **AC-008.2** [e2e] QUANDO o mesmo ciclo roda duas vezes seguidas ENTÃO o estado final DEVE ser igual ao de uma execução.

## 6. Métricas de sucesso

Ferramenta interna, sem telemetria de produto: métricas qualitativas, marcadas `[PREMISSA]`.
- `[PREMISSA]` Depois de ligada, nenhuma gravação dos outros serviços falha por falta de empresa para tenants já sincronizados. Verificação: AC-001.1 e AC-001.4, e conferência dos grupos consumidores.
- `[PREMISSA]` Em condições normais, a empresa aparece em até 1 ciclo (cerca de 30 s) depois do cadastro. Verificação: AC-001.1.
- Zero cadastro de tenant desfeito por falha de sincronização. Verificação: AC-003.2.

## 7. Fora de escopo (positivo)

NÃO faremos nesta fase:
- gravar cidade, UF ou endereço principal da empresa (`public.endereco`);
- mudar o contrato do EP-06 (nenhum campo novo no cadastro de tenant);
- criar evento novo, ou mudar os eventos existentes;
- apagar linhas de `public` (a role não tem esse privilégio, e um tenant removido ou escopo retirado não é refletido);
- gravar `transportadora`, `solicitacao_frete` e `cotacao_frete` de `public` (a BDSD #25 registra que ninguém as usa);
- assumir a carga provisória dos DBAs: ela só precisa continuar compatível;
- sincronizar usuários, vínculos ou papéis.

## 8. Riscos

| # | Risco | Impacto | Mitigação proposta |
|---|---|---|---|
| R1 | O CNPJ de um tenant já existir em empresa com outro id (carga provisória diferente) | Médio | A linha falha, é registrada e reaparece a cada ciclo; os DBAs corrigem; as outras seguem (REQ-003) |
| R2 | Permissões do `public` demoram a chegar | Médio | AC-005.3: o serviço sobe e conta a falha; sincroniza sozinho depois (AC-003.5) |
| R3 | A sincronização lê `tenant_scope` fora do fluxo de login, o que exige liberar o isolamento de linhas naquela leitura | Médio | Decisão técnica (§9.2); sem privilégio novo (AC-005.5) |
| R4 | Escopo desativado ou tenant removido não some de `public` (sem exclusão) | Baixo | Fora de escopo (§7); desativado vira `ativo = false` (AC-002.7) |
| R5 | Dois donos para as mesmas tabelas (Identity e carga dos DBAs) | Médio | O Identity passa a ser o único dono depois de ligado; os DBAs removem a carga provisória |
| R6 | Razão social cortada em 150 pode confundir quem lê a empresa | Baixo | O tenant mantém o nome completo (AC-002.2) |

## 9. Perguntas em aberto

### 9.1 Decisões da pessoa (produto e segurança)

| ID | Pergunta | Recomendação |
|---|---|---|
| **D-1** | O Identity é de fato o único dono de `public.empresa` e `public.empresa_perfil` a partir de agora (os DBAs retiram a carga provisória e não gravam mais)? | Sim; é o que a BDSD #25 pede (um serviço grava, os outros leem) |
| **D-2** | Quem pede aos DBAs, na issue #40, as permissões da role `identity_app`: USAGE em `public` e `SELECT, INSERT, UPDATE` nas duas tabelas (sem `DELETE`)? | A pessoa, por ser pedido externo; este PRD só lista o que falta (D-4) |
| **D-3** | A sincronização fica **desligada por padrão** e só é ligada no ambiente AWS "integracao" (e não na VPS nem no ambiente local)? | Sim; combina com o fato de o `public` não ter as tabelas fora da AWS |
| **D-4** | Pedir também `SELECT` em `public.perfil`, para o Identity descobrir o id de cada perfil (`COMPRADOR`, `FORNECEDOR`, `TRANSPORTADORA`)? A #40 não lista essa tabela. Alternativa: os ids fixos entrarem por configuração | Pedir `SELECT` em `perfil`: não cria dado novo no Identity e acompanha a carga fixa da equipe de banco |
| **D-5** | Cidade e UF do endereço principal (pergunta aberta da #40): quem pede esse dado no cadastro? Fica fora desta feature; precisa de resposta à equipe de fornecimentos | Decisão de produto separada; sugestão: nova UT, com campo opcional no cadastro de tenant |
| **D-6** | O que fazer com empresa e perfil de um tenant que deixe de existir ou de ter um escopo (sem `DELETE`)? Recomendação: nada (fica como está) e registrar como conhecido | Nada; escopo desativado vira `ativo = false` |
| **D-7** | Aceitar que a empresa só aparece depois de até cerca de 30 s (e que o cadastro pode concluir antes de a empresa existir)? | Aceitar; o cadastro não pode esperar a cópia (decisão já dada pela pessoa) |

**Fechadas pela pessoa em 2026-12-07, todas como recomendado** (repassado pelo Maestro; registro na D-36 e no ADR-16 §6):
- **D-1:** o Identity é o único dono de `public.empresa` e `public.empresa_perfil`; a carga provisória dos DBAs serve só para destravar agora.
- **D-2:** o `GRANT` já foi pedido por nós na issue #40.
- **D-3:** desligada por padrão e ligada só na AWS "integracao".
- **D-4:** pedir também `SELECT` em `public.perfil`, sem ids por configuração (complemento na #40, cartão C-054).
- **D-5:** cidade e UF ficam fora.
- **D-6:** sem exclusão (limite conhecido). Escopo desativado vira `ativo = false`; tenant suspenso vira `status = SUSPENSA`.
- **D-7:** aceito atraso de até cerca de 30 s.

### 9.2 Pontos técnicos (vão ao Arquiteto)

- Nomes e limites das variáveis (interruptor e intervalo; proposta `EMPRESA_SYNC_ENABLED` e `EMPRESA_SYNC_INTERVAL_SECONDS`, padrão 30 s).
- Como comparar o estado entre `usuarios.tenant`/`tenant_scope` e `public` sem escrever quando nada mudou, e como ler `tenant_scope` com o isolamento de linhas sem dar privilégio novo.
- Exclusão mútua entre instâncias (a Outbox usa bloqueio de linhas; a migração usa trava consultiva) e o que fazer se a trava não for obtida.
- Detecção de "tabela ausente" (VPS e local) e de "sem permissão" para o aviso e a métrica, sem derrubar o serviço.
- Nomes das métricas (padrão `identity.*`), com contagem de linhas sincronizadas e com erro, e do evento de log.
- Atualização por upsert só de razão social, CNPJ e status na empresa existente, mantendo e-mail e `senha_hash`; conflito de CNPJ com outro id.
- Corte de 150 caracteres em número de caracteres de texto (não de bytes) e normalização igual à usada no tenant.
- Caminho do esquema: o serviço usa o schema do Identity no `search_path`; as escritas em `public` precisam qualificar o schema.
- Onde fica o trabalhador (M-04, dono de `tenant`) e como respeita o ADR-10 (o Identity é o escritor das tabelas públicas apenas nesta exceção).

## 10. Prontidão para eval

ACs pontuáveis (IDs congelados nesta versão):
- **P0:** AC-001.1 a .7; AC-002.1 a .7; AC-003.1 a .5; AC-004.1, .2; AC-005.1 a .5; AC-006.1 a .4. Total: 7 + 7 + 5 + 2 + 5 + 4 = **30**.
- **P1:** AC-007.1 a .4; AC-008.1, .2. Total: **6**.
- **P2:** nenhum.
- **Total: 36 ACs.** Os `[manual]` (AC-005.4 e AC-006.4) são verificados por checklist de revisão.

## 11. Rastreabilidade

- **Consome:** decisão da pessoa de 2026-12-07 (issue #40 do Identity); BDSD #25 (donos das tabelas do `public`); PR #18 da BDSD (mapeamento original e gatilhos revertidos); ADR-10; adenda da NEW-07 (métricas e tracing); código de M-04, M-12, M-14 e M-00.
- **Emite:** REQ-001 a REQ-008, AC-001.1 a AC-008.2, perguntas D-1 a D-7 e pontos técnicos.

## 12. Constitution check

Sem `constitution.md`. Princípios aplicados e respeitados: nenhum segredo, hash real ou dado pessoal neste documento; nenhum arquivo de `spec.sha256` alterado (o PRD vive fora da spec congelada); nenhum evento criado ou alterado; nenhum DELETE; nenhuma migração no Identity. **Tensão declarada:** o Identity passa a escrever em tabelas de outro grupo (exceção ao "cada serviço escreve só nas suas tabelas"); vale como decisão da pessoa (D-1), registrada no `90-registo` antes de construir.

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
[x] validate_prd.py: sai 0 (0 erros, 0 avisos)
```

## 14. Próximo passo

1. A pessoa responde D-1 a D-7 (principalmente D-2 e D-4, que dependem dos DBAs).
2. O Arquiteto faz o desenho técnico (pontos da §9.2) e, se D-1 for confirmada, registra a decisão no `90-registo`.
3. Depois, `spec`/tarefas: trabalhador de sincronização, mapeamento, observabilidade e documentação.
