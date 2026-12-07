# PRD — Primeiro admin da plataforma criado pelo serviço e carga das contas de teste pela API

> **PRD** (*Product Requirements Document*): o QUÊ e o PORQUÊ. O COMO (arquitetura, tabelas, bibliotecas) fica para o desenho técnico do Arquiteto.
> **Feature:** `002-bootstrap-admin-api` · **Cartão:** C-040 · **Data:** 2026-12-07 · **Autora:** Curie (PO) · **Estado:** requisitos propostos, aguardam as decisões da §9.
> **Origem:** pedido da pessoa em 2026-12-07, repassado pelo Maestro. Substitui o script SQL preparado no C-039, que não será aplicado.

## 1. Enunciado

O ambiente da AWS precisa de contas de teste sem depender dos DBAs. A decisão da pessoa é: **o próprio serviço cria o primeiro administrador da plataforma na subida, e todo o resto é criado pela API que já existe.** Assim o EV-01 `empresa_cadastrada` sai correto (assinado com a chave privada do serviço), o que o `seed-demo.sql` não consegue fazer por gravar direto no banco.

## 2. Problema e evidência

- Hoje SQL no RDS só passa pelo pipeline dos DBAs (repositório de infraestrutura/dados do ecossistema). Isso bloqueia cada carga de dados de teste. Evidência: o pedido da pessoa de 2026-12-07 e o contexto repassado pelo Maestro.
- O `seed-demo.sql` grava `economic_group`, `tenant`, `tenant_scope`, `user_account`, `tenant_member`, `member_role` e `service_account` direto no banco (`seed-demo.sql`, lido nesta tarefa). Nada disso gera evento Kafka. `[PREMISSA]` os outros serviços dependem do EV-01 para conhecer as empresas, então empresas criadas por SQL ficam "invisíveis" para eles (pedido da pessoa; não medido aqui).
- Descoberta da C-039: o único caminho de SQL no RDS é o pipeline dos DBAs (`deploy-rds.yml`, via SSM, ambiente "integracao"). O usuário de runtime do serviço tem `SELECT`, `INSERT` e `UPDATE`, sem `DELETE`; a RLS existe só em `tenant_scope`, `tenant_member`, `member_role` e `service_account`, liberada por `app.auth_flow`. Não foi possível conferir se os ids ou e-mails do seed já existem no ambiente real `[PRECISA CLAREZA: DBAs]`.
- O `EV-01` leva o header `context_jws`, assinado com a chave privada do serviço: só a rota `POST /api/v1/tenants` gera um EV-01 válido.
- O `deploy.sh` do repositório já proíbe o seed em produção por padrão (`APPLY_DEMO_SEED`), então não há caminho seguro de dados iniciais fora dos DBAs.

## 3. Estado atual do código (brownfield: o que já existe e o que falta)

Conferido no código em 2026-12-07 (`src/IdentityService/Modules/*/ModuleRegistration.cs`):

| Passo da carga (personas do `seed-demo.sql`) | Rota que já existe | Situação |
|---|---|---|
| Grupo econômico (`AgroBrasil Participações S.A.`) | **Nenhuma.** `economic_group` "nenhum RF escreve" (`30` ENT-01; PRS-13, PRS-49; D-03) | **LACUNA BLOQUEANTE:** o EP-06 exige um `group_id` que já exista (grupo inexistente → 404 `ERR-CTX-008`, CA-07.7) |
| Tenants: matriz (HQ), filial (BRANCH), transportadora (HQ), com escopos | EP-06 `POST /api/v1/tenants`; `PLATFORM_ADMIN` cria sem vínculo (CA-07.2) | Existe. Emite o EV-01. O `id` do tenant é gerado pelo serviço (não reproduz os UUIDs fixos do seed) |
| Usuários (admin do grupo, fornecedor, comprador, transportador) | EP-15 `POST /api/v1/tenants/{tenant_id}/users` (NEW-08; `PLATFORM_ADMIN` ou `TENANT_ADMIN` com `usuario:criar`) | Existe. Cria usuário + vínculo + papéis, com senha temporária |
| Papéis e vínculos, inclusive o comprador também na filial | `role_ids` no EP-15; EP-07 `POST /api/v1/tenants/{tenant_id}/members` para a segunda filiação | Existe. O seed usa os 4 papéis fixos (`BUYER_OPERATOR`, `SUPPLIER_SALES`, `CARRIER_DISPATCHER`, `GROUP_MANAGER`) |
| Senha definitiva das personas | EP-16 `POST /api/v1/auth/change-password` (troca da senha temporária) | Existe |
| `platform-admin@` do seed (membro da matriz) | — | Substituída pelo admin criado na subida (REQ-001); não precisa ser membro de tenant |
| 2 contas de serviço (`order-service`, `catalog-service`) | **Nenhuma, nem de criação nem de suspensão** (RN-NEW06.7); usuários e tenants têm `PATCH` de status, contas de serviço não | **LACUNA** (candidata a nova UT) |
| Permissão `produtos:criar` no papel `BUYER_OPERATOR` (seção 8 do seed) | **Nenhuma** (permissões de papel só mudam por migração/SQL) | **LACUNA** |

**Deploy hoje (contexto, não requisito).** na **AWS** o workflow (`deploy.yml`) só envia `SERVICE_NAME` e a tag da imagem; as variáveis do contêiner vêm do script de deploy da própria infraestrutura nas EC2 (`/opt/portal-b2b/scripts/aws-deploy-service.sh`), então **quem injeta as variáveis do admin na AWS é a equipe de infraestrutura** `[PRECISA CLAREZA: infraestrutura confirma o mecanismo]`. Na **VPS**, o `deploy-vps.yml` usa segredos do GitHub só para o SSH, e as variáveis do serviço vêm do `.env` do servidor (como a chave de assinatura JWT).

## 4. Personas e jornadas

| Persona | Jornada |
|---|---|
| **Operador da integração** (quem sobe o serviço na AWS/VPS) | Define as variáveis de ambiente do primeiro admin, sobe o serviço, confirma que o admin existe e **remove as variáveis** depois |
| **Administrador da plataforma** (primeiro admin) | Faz login com a senha que só ele conhece e roda a carga das contas de teste pela API |
| **Equipe de testes/integração de outro serviço** | Recebe as contas de teste com os eventos Kafka corretos e faz login com as senhas combinadas por canal seguro |
| **Equipe de infraestrutura** | Injeta as variáveis no ambiente da AWS e confirma o encaminhamento das rotas |

## 5. Requisitos e critérios de aceite

Convenção das tags: `[e2e]` = teste automatizado de ponta a ponta, com requisição e subida reais do serviço; `[unit]` = sem infraestrutura; `[manual]` = revisão documentada. Os nomes de variável abaixo são **propostas** (o Arquiteto confirma).

### REQ-001 — Criar o primeiro administrador na subida (P0)
Variáveis propostas: `PLATFORM_ADMIN_BOOTSTRAP_EMAIL`, `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH` (hash Argon2id, **nunca a senha em texto**) e, opcional, `PLATFORM_ADMIN_BOOTSTRAP_NAME`.
- **AC-001.1** [e2e] QUANDO o serviço sobe, não existe conta com `platform_role = PLATFORM_ADMIN` e e-mail e hash válidos estão definidos ENTÃO o sistema DEVE criar uma conta com esse e-mail, `status = ACTIVE` e `platform_role = PLATFORM_ADMIN`.
- **AC-001.2** [e2e] QUANDO a conta foi criada pela subida ENTÃO o login com o e-mail e a senha correspondente ao hash DEVE retornar 200.
- **AC-001.3** [e2e] QUANDO a conta foi criada pela subida ENTÃO ela DEVE permanecer sem vínculo a nenhum tenant.
- **AC-001.4** [unit] QUANDO o e-mail definido tem maiúsculas ou espaços nas pontas ENTÃO o sistema DEVE gravá-lo em minúsculas e sem os espaços, como no cadastro de usuário (PRS-11).
- **AC-001.5** [e2e] QUANDO `PLATFORM_ADMIN_BOOTSTRAP_NAME` está ausente ENTÃO o sistema DEVE gravar um nome fixo de pelo menos 2 caracteres, sem dado pessoal.
- **AC-001.6** [e2e] QUANDO o admin criado pela subida cria um tenant pelo EP-06 com um grupo existente ENTÃO a resposta DEVE ser 201.

### REQ-002 — Não fazer nada quando não deve (P0)
- **AC-002.1** [e2e] QUANDO já existe ao menos uma conta com `platform_role = PLATFORM_ADMIN` ENTÃO o sistema NÃO DEVE criar nem alterar nenhuma conta, mesmo com as variáveis definidas.
- **AC-002.2** [e2e] QUANDO nenhuma das duas variáveis obrigatórias está definida ENTÃO o sistema NÃO DEVE criar conta e a subida DEVE seguir como hoje (sem aviso de erro).
- **AC-002.3** [e2e] QUANDO existe uma conta com o mesmo e-mail e `platform_role` diferente de `PLATFORM_ADMIN` ENTÃO o sistema NÃO DEVE elevar essa conta e DEVE tratar o caso como configuração inválida (REQ-006).
- **AC-002.4** [e2e] QUANDO o serviço reinicia depois de o admin existir ENTÃO o sistema NÃO DEVE criar outra conta nem trocar o hash da existente.

### REQ-003 — Idempotente e seguro com duas instâncias (P0)
- **AC-003.1** [e2e] QUANDO duas instâncias sobem ao mesmo tempo com a mesma configuração e nenhum admin existe ENTÃO o banco DEVE terminar com exatamente uma conta de admin e as duas instâncias DEVEM subir sem erro.
- **AC-003.2** [e2e] QUANDO a criação perde a corrida para outra instância ENTÃO o sistema DEVE tratar como "já existe" (AC-002.1) e DEVE gravar auditoria uma única vez no total.

### REQ-004 — Segredos fora do log e auditoria obrigatória (P0)
- **AC-004.1** [e2e] QUANDO o serviço sobe em qualquer cenário (criação, "já existe", configuração inválida) ENTÃO o sistema NÃO DEVE gravar o hash, a senha nem o e-mail completo em nenhuma linha de log, em texto ou em JSON.
- **AC-004.2** [e2e] QUANDO o admin é criado ENTÃO o sistema DEVE gravar uma linha em `auth_audit_log` com `user_id` da conta criada e sem e-mail, nome, hash nem senha em `metadata`.
- **AC-004.3** [e2e] QUANDO o admin é criado ENTÃO a auditoria DEVE permitir distinguir "criado pela subida" de "criado por pessoa" `[PRECISA CLAREZA: técnico, Arquiteto — usar um tipo de evento existente com marca em metadata evita migração, e na AWS migração é dos DBAs]`.
- **AC-004.4** [e2e] QUANDO a subida cria o admin ENTÃO o sistema NÃO DEVE publicar nenhum evento, e os eventos existentes DEVEM continuar iguais.

### REQ-005 — Funciona no caminho só de leitura de migração e respeita a RLS (P0)
- **AC-005.1** [e2e] QUANDO `AUTO_MIGRATE=false` e não há migração pendente ENTÃO o sistema DEVE criar o admin sem executar nenhum DDL.
- **AC-005.2** [e2e] QUANDO o admin é criado ENTÃO o sistema DEVE usar o usuário de aplicação (`identity_app`, sem `BYPASSRLS`), sem alterar políticas nem privilégios do banco.
- **AC-005.3** [e2e] QUANDO há migração pendente e `AUTO_MIGRATE=false` ENTÃO o sistema NÃO DEVE criar o admin (a subida já falha pelo caminho atual) e DEVE manter a mensagem de erro de hoje.
- **AC-005.4** [e2e] QUANDO a criação do admin falha por erro de banco ENTÃO o sistema DEVE tratar como falha de subida (REQ-006) e NÃO DEVE deixar conta parcial.

### REQ-006 — Configuração inválida (P0, proposta de segurança a confirmar)
Proposta: **falha rápida fora de desenvolvimento**, como a chave JWT (`ASPNETCORE_ENVIRONMENT` fora de `Development` e `Testing`); em desenvolvimento e teste, **ignora com alerta**.
- **AC-006.1** [e2e] QUANDO o hash definido não é um Argon2id válido nos parâmetros que o banco aceita (`$argon2id$v=19$m=19456,t=2,p=1$…`) fora de desenvolvimento ENTÃO o serviço DEVE falhar a subida com código de saída diferente de zero e mensagem sem o hash.
- **AC-006.2** [e2e] QUANDO só uma das duas variáveis obrigatórias está definida, ou o e-mail é inválido, fora de desenvolvimento ENTÃO o serviço DEVE falhar a subida com mensagem sem os valores.
- **AC-006.3** [e2e] QUANDO a mesma configuração inválida ocorre em `Development` ou `Testing` ENTÃO o serviço DEVE subir, não criar conta e registrar um alerta sem os valores.
- **AC-006.4** [e2e] QUANDO já existe admin ENTÃO configuração inválida das variáveis NÃO DEVE impedir a subida `[PREMISSA]` (não há o que criar; evita derrubar o ambiente por variável esquecida depois da carga).

### REQ-007 — Carga das contas de teste pela API (P0)
Entrega: uma **coleção do Postman com variáveis** (alinhada à coleção existente) **ou** um script, a escolher no desenho técnico. Só usa rotas que já existem.
- **AC-007.1** [manual] QUANDO a carga é executada ENTÃO ela DEVE criar as mesmas personas do `seed-demo.sql`: 1 grupo (ver REQ-008), matriz (HQ; BUYER, SUPPLIER, TENANT_ADMIN), filial (BRANCH; BUYER), transportadora (HQ; CARRIER), e as contas administrador do grupo (`GROUP_MANAGER`), fornecedor (`SUPPLIER_SALES`), comprador (`BUYER_OPERATOR`, na matriz **e** na filial) e transportador (`CARRIER_DISPATCHER`).
- **AC-007.2** [e2e] QUANDO a carga roda numa base nova com um admin e um grupo existentes ENTÃO DEVE terminar com todas as personas criadas e o login de cada uma funcionando com a senha definitiva.
- **AC-007.3** [e2e] QUANDO a carga roda de novo com os ids da rodada anterior guardados (estado da carga) ENTÃO o sistema DEVE pular os passos cujo id já consta e NÃO DEVE duplicar nada, e QUANDO o estado não existe e uma rota devolve 409 ENTÃO a carga DEVE interromper com mensagem que diz qual id falta (não há rota de consulta de grupo, tenant nem usuário para recuperá-lo).
- **AC-007.4** [e2e] QUANDO a carga cria cada tenant ENTÃO DEVE existir uma mensagem EV-01 `empresa_cadastrada` na Outbox com `context_jws` válido.
- **AC-007.5** [manual] QUANDO a carga é entregue ENTÃO nenhuma senha, hash real, token nem dado pessoal real DEVE constar no repositório, e senhas e e-mails das personas DEVEM entrar só por variáveis do ambiente do operador.
- **AC-007.6** [manual] QUANDO a carga é executada ENTÃO ela NÃO DEVE usar SQL.
- **AC-007.7** [manual] QUANDO a senha temporária é devolvida pelo EP-15 ENTÃO a carga DEVE usá-la só em memória para trocar pela definitiva (EP-16) e NÃO DEVE gravá-la em arquivo nem imprimi-la.

### REQ-008 — Grupo econômico existe para a carga (P0, depende de decisão)
O EP-06 só aceita um `group_id` existente, e não há rota para criar grupo. Sem resolver isso a carga não roda. Opções na §9 (D-1).
- **AC-008.1** [e2e] QUANDO a carga começa ENTÃO DEVE existir um grupo econômico `ACTIVE` pelo qual o EP-06 aceita criar os tenants `[PRECISA CLAREZA: decisão D-1]`.

### REQ-009 — Contas de serviço e permissão do comprador (P1, depende de decisão)
Hoje não há rota para as 2 contas de serviço nem para dar `produtos:criar` ao `BUYER_OPERATOR`.
- **AC-009.1** [manual] QUANDO a carga é considerada completa ENTÃO as decisões D-2 (contas de serviço) e D-5 (permissão) DEVEM estar registradas, e, sem elas, a carga DEVE declarar explicitamente o que ficou de fora.

### REQ-010 — Segredos e variáveis no deploy (P1)
- **AC-010.1** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE dizer, por ambiente (AWS e VPS), onde as variáveis do admin ficam e quem as injeta, sem nenhum valor escrito no repositório.
- **AC-010.2** [manual] QUANDO a feature é entregue ENTÃO a documentação DEVE recomendar remover as variáveis depois do primeiro admin criado.
- **AC-010.3** [manual] QUANDO a feature é entregue ENTÃO nenhum valor real DEVE constar nos arquivos de ambiente, nos segredos versionados nem no `seed-demo.sql`.

### REQ-011 — Rota para a plataforma criar grupo econômico (P0; decisão D-33, ADR-15 §7)
Rota de criação de grupo (EP-19; caminho e contrato na adenda §6D.1), só para `PLATFORM_ADMIN`; resolve a D-1 e o REQ-008.
- **AC-011.1** [e2e] QUANDO um `PLATFORM_ADMIN` sem impersonation envia um nome de 2 a 160 caracteres ENTÃO o sistema DEVE criar um grupo `ACTIVE` e retornar 201 com `group_id`, `name`, `status` e `created_at`.
- **AC-011.2** [e2e] QUANDO o nome já existe, sem diferenciar maiúsculas e depois de aparado, ENTÃO o sistema DEVE retornar 409 `ERR-CTX-005` e NÃO DEVE criar outro grupo.
- **AC-011.3** [e2e] QUANDO o chamador é `SUPPORT_AGENT`, `NONE` ou usa token de impersonation ENTÃO o sistema DEVE retornar 403 `ERR-CTX-007`, e QUANDO não há token ENTÃO DEVE retornar 401 `ERR-AUTH-002`.
- **AC-011.4** [e2e] QUANDO o corpo tem nome fora de 2 a 160 caracteres, nome ausente ou propriedade desconhecida ENTÃO o sistema DEVE retornar 400 `ERR-VAL-001` e NÃO DEVE criar grupo.
- **AC-011.5** [e2e] QUANDO o grupo é criado ENTÃO o sistema DEVE gravar uma linha de auditoria com o grupo, sem dado pessoal em `metadata`.
- **AC-011.6** [e2e] QUANDO o grupo é criado ENTÃO o sistema NÃO DEVE publicar nenhum evento.

### REQ-012 — Rota para a plataforma criar a equipe da plataforma (P0; decisão D-33)
Rota de criação de conta da plataforma (EP-20; caminho e contrato na adenda §6D.1), só para `PLATFORM_ADMIN`; cria conta `PLATFORM_ADMIN` ou `SUPPORT_AGENT`, sem tenant, com senha temporária.
- **AC-012.1** [e2e] QUANDO um `PLATFORM_ADMIN` sem impersonation envia e-mail, nome e `platform_role` `PLATFORM_ADMIN` ou `SUPPORT_AGENT` ENTÃO o sistema DEVE criar a conta sem vínculo a tenant e retornar 201 com a senha temporária uma única vez e `Cache-Control: no-store`.
- **AC-012.2** [e2e] QUANDO a conta criada tenta login com a senha temporária ENTÃO o sistema DEVE retornar 403 `ERR-AUTH-011`, e QUANDO a troca é feita pelo EP-16 ENTÃO o login seguinte DEVE retornar 200.
- **AC-012.3** [e2e] QUANDO o e-mail já pertence a outra conta ENTÃO o sistema DEVE retornar 409 `ERR-CTX-005` e NÃO DEVE promover nem alterar essa conta.
- **AC-012.4** [e2e] QUANDO `platform_role` é `NONE`, ausente ou inválido, ou o corpo tem propriedade desconhecida ENTÃO o sistema DEVE retornar 400 `ERR-VAL-001` e NÃO DEVE criar conta.
- **AC-012.5** [e2e] QUANDO o chamador é `SUPPORT_AGENT`, `NONE` ou usa token de impersonation ENTÃO o sistema DEVE retornar 403 `ERR-CTX-007`, e QUANDO não há token ENTÃO DEVE retornar 401 `ERR-AUTH-002`.
- **AC-012.6** [e2e] QUANDO a conta é criada ENTÃO o sistema DEVE gravar auditoria sem e-mail, nome nem senha em `metadata` e NÃO DEVE publicar nenhum evento.

### REQ-013 — Reemissão da senha temporária de conta da plataforma (P1; complemento técnico da criação da equipe da plataforma, ADR-15 §7)
Rota de reemissão da senha temporária de conta da plataforma (EP-21; caminho e contrato na adenda §6D.1), só para `PLATFORM_ADMIN`.
- **AC-013.1** [e2e] QUANDO um `PLATFORM_ADMIN` reemite para conta sem tenant, com `platform_role` diferente de `NONE` e troca pendente ENTÃO o sistema DEVE retornar 200 com a nova senha uma única vez, e a senha anterior DEVE deixar de valer.
- **AC-013.2** [e2e] QUANDO a conta não existe, tem vínculo a tenant ou tem `platform_role = NONE` ENTÃO o sistema DEVE retornar 404 `ERR-CTX-008` e NÃO DEVE alterar nada.
- **AC-013.3** [e2e] QUANDO a conta não tem troca pendente ou está suspensa ENTÃO o sistema DEVE retornar 403 `ERR-CTX-007` e NÃO DEVE alterar nada.

> **Atualização de 2026-12-07 (C-042):** o ADR-15 (§7, D-33 e D-34) decidiu a D-1 (rota de grupo, REQ-011 e REQ-008), a D-2 (contas de serviço ficam fora da API: um pedido único aos DBAs pelo pipeline deles) e acrescentou a equipe da plataforma (REQ-012, REQ-013). Os REQ e AC já numerados não mudaram; REQ-011 a REQ-013 e seus AC são novos.

## 6. Métricas de sucesso

Ferramenta interna, sem telemetria de produto: métricas qualitativas, marcadas `[PREMISSA]`.
- `[PREMISSA]` Em até 1 deploy depois de aprovado, o admin existe e a carga termina sem pedir nada aos DBAs. Verificação: AC-001.1 e AC-007.2.
- `[PREMISSA]` Zero ocorrência de hash, senha ou e-mail completo nos logs da subida. Verificação: AC-004.1.

## 7. Fora de escopo (positivo)

NÃO faremos nesta fase:
- SQL livre em produção, nem aplicar o `seed-demo.sql` no ambiente AWS;
- reenvio de EV-01 para empresas já existentes;
- mudança nos eventos existentes (EV-01 a EV-05) e nenhum evento novo;
- troca de senha do admin criado na subida por rota nova (usa o EP-16/fluxos existentes quando aplicável) nem rotação automática de segredo;
- criar mais de um admin pela subida, ou promover conta existente a admin;
- editar, remover ou listar usuários e tenants;
- reproduzir os UUIDs fixos do seed (ver D-4).

## 8. Riscos

| # | Risco | Impacto | Mitigação proposta |
|---|---|---|---|
| R1 | Variáveis do admin esquecidas no ambiente depois da carga | Médio | AC-010.2; AC-006.4 evita derrubar o serviço depois |
| R2 | Hash do admin no ambiente é segredo sensível (permite ataque offline) | Alto | Entra só por mecanismo de segredo; nunca no repositório (AC-010.3) |
| R3 | Criação do admin na subida depende da ordem com migração e RLS | Médio | REQ-005 e REQ-003 com testes de concorrência |
| R4 | O primeiro admin é conta global com poder sobre todos os tenants | Alto | Hash por canal seguro; e-mail corporativo; remover variáveis; auditoria (REQ-004) |
| R5 | Sem grupo econômico pela API, a carga não roda | Alto | D-1 antes de construir |

## 9. Perguntas em aberto

### 9.1 Decisões da pessoa (produto e segurança)

> **Todas decididas em 2026-12-07** (resposta na última coluna). D-1 → D-33 (rota de grupo, EP-19); D-2 a D-7 → D-34, ambas em `Etapa2/spec-v2/90-registo.md` §3. O texto das perguntas fica como histórico.

| ID | Pergunta | Recomendação |
|---|---|---|
| **D-1** | Como o grupo econômico passa a existir sem DBA? (a) o serviço também cria **um** grupo na subida a partir de variável (nome), com o admin; (b) nova rota só do `PLATFORM_ADMIN` para criar grupo (revoga mais um pedaço de PRS-13/D-03, nova UT); (c) um DBA cria o grupo uma única vez | (a) é o menor passo e não cria rota nova; (b) se outras equipes precisarem criar grupos depois. **Decidido (D-33): opção (b), rota EP-19 só do `PLATFORM_ADMIN`.** |
| **D-2** | As 2 contas de serviço (`order-service`, `catalog-service`) entram nesta carga? (a) não, ficam fora até haver rota (RN-NEW06.7); (b) nova rota de gestão do `PLATFORM_ADMIN` (nova UT); (c) por variáveis na subida | (a), se nenhum serviço precisa de client credentials agora. **Decidido (D-34): ficam fora da API; um pedido único aos DBAs, pelo pipeline deles, depois dos tenants.** |
| **D-3** | Hash inválido: falhar a subida fora de desenvolvimento (recomendado, REQ-006) ou só alertar? | Falhar: erro silencioso deixaria o ambiente sem admin. **Decidido (D-34): falha rápida fora de `Development` e `Testing`.** |
| **D-4** | Os outros serviços dependem dos UUIDs fixos do seed (`…0010`, `…0020`, `…0030`)? Pela API os ids são gerados pelo serviço | Não depender; combinar os ids reais depois da carga. **Decidido (D-34): ids gerados pela carga, publicados no Alinhamento depois dela.** |
| **D-5** | O `BUYER_OPERATOR` precisa de `produtos:criar` (seção 8 do seed, alinhamento com o professor de 2026-11-12)? Isso muda dados de papel, que hoje só mudam por migração | Decisão de produto; se sim, o Arquiteto avalia a migração (na AWS, DBAs). **Decidido (D-34): fica fora; nenhuma mudança de papel.** |
| **D-6** | O bootstrap vale só para integração/homologação ou também produção? E qual e-mail corporativo será o primeiro admin (não escrever aqui)? | Só onde a carga de teste for necessária; ambiente final só com a pessoa responsável. **Decidido (D-34): só no ambiente "integracao" da AWS, com e-mail de função; o ambiente final é outro passo, com nova decisão.** |
| **D-7** | Quem guarda e repassa o hash do admin e as senhas das personas (canal seguro)? | A pessoa define o responsável. **Decidido (D-34): a pessoa gera o hash com `hash-password` e o entrega pelo canal de segredos da infraestrutura; senhas das personas em gerenciador de senhas.** |

### 9.2 Pontos técnicos (vão ao Arquiteto)

- Nomes finais das variáveis e do `service` de logs; leitura da configuração em `Program.cs` na ordem: depois da migração, antes de aceitar tráfego.
- Mecanismo de exclusão mútua entre instâncias (a migração já usa `pg_advisory_lock`) e como tratar a corrida do índice único de e-mail.
- Linha de auditoria: `ip_address` e `correlation_id` são obrigatórios em `auth_audit_log`; definir valores para um evento sem pedido HTTP. Usar tipo de evento existente (`USER_CREATED`) com marca em `metadata` evita nova migração; um tipo novo exige DDL dos DBAs.
- Validação do hash (formato PHC e os parâmetros que o `CHECK` de `password_hash` aceita) e do e-mail sem expor valores.
- Formato da carga: coleção Postman ou script; como a coleção lê senhas só do ambiente e encadeia a troca de senha temporária (EP-15 → EP-16).
- Conferir se os CNPJ e coordenadas das personas passam nas validações do EP-06 (módulo 11) e se o escopo dos papéis está ativo em cada tenant (RN-74).
- A coleção do Postman atual usa a senha antiga de demonstração e ids fixos: precisa ser parametrizada por variáveis e pelas senhas novas, que ficam em arquivo local do operador (fora do repositório; o PRD não cita nem abre o arquivo).
- Comprador na filial: usar EP-07 (conta já existente), pois o EP-15 devolve 409 para e-mail repetido.
- O `identity_app` tem `INSERT` em `user_account` e `auth_audit_log` e `user_account` não tem RLS (PRS-07): confirmar que nenhuma operação do bootstrap precisa de `BYPASSRLS`.

## 10. Prontidão para eval

ACs pontuáveis (IDs congelados nesta versão):
- **P0:** AC-001.1 a .6; AC-002.1 a .4; AC-003.1, .2; AC-004.1 a .4; AC-005.1 a .4; AC-006.1 a .4; AC-007.1 a .7; AC-008.1; AC-011.1 a .6; AC-012.1 a .6. Total: 6 + 4 + 2 + 4 + 4 + 4 + 7 + 1 + 6 + 6 = **44**.
- **P1:** AC-009.1; AC-010.1 a .3; AC-013.1 a .3. Total: **7**.
- **P2:** nenhum.
- **Total: 51 ACs.** Os `[manual]` (AC-007.1, .5, .6, .7, AC-009.1, AC-010.1 a .3) têm verificação por checklist de revisão.

## 11. Rastreabilidade

- **Consome:** pedido da pessoa (2026-12-07); `Etapa2/spec-v2/10-nucleo.md` §2.2 e PRS-13/D-03 (cadastro e grupo fora); `30-dados.md` ENT-01, ENT-04, ENT-09 e §5 (privilégios de `identity_app`); EP-06, EP-07, EP-15, EP-16 e RN-NEW06.7 (adenda); código dos módulos M01, M04, M05, M11; `deploy.sh`, `deploy.yml`, `deploy-vps.yml`, `seed-demo.sql`.
- **Emite:** REQ-001 a REQ-010, AC-001.1 a AC-010.3, perguntas D-1 a D-7 e pontos técnicos.

## 12. Constitution check

Sem `constitution.md`. Princípios aplicados e respeitados: nenhuma senha, hash real ou dado pessoal no documento; nenhum arquivo de `spec.sha256` alterado (este PRD vive fora da spec congelada); `seed-demo.sql` não recebe valor real; evento existente inalterado. **Tensão declarada:** se a pessoa escolher D-1(b), D-2(b) ou D-5, isso revoga mais um pedaço de PRS-13/D-03 ou muda dados de papel, e vira decisão registrada no `90-registo` (D-nn) antes de construir.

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

1. A pessoa responde D-1 a D-7 (principalmente D-1: sem ele a carga não roda).
2. O Arquiteto faz o desenho técnico (pontos técnicos da §9.2); se D-1(b), D-2(b) ou D-5 forem escolhidos, antes disso registra-se a decisão no `90-registo`.
3. Depois, `spec`/tarefas: variáveis e bootstrap (REQ-001 a REQ-006), carga pela API (REQ-007), documentação (REQ-010).
