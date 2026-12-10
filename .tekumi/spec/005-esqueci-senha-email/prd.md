# PRD 005 — "Esqueci minha senha" com envio de e-mail pelo Resend

- **Feature:** `005-esqueci-senha-email`
- **Versão:** 1.3.0 · **Data:** 2026-12-08 · **Status:** Em revisão
- **Autor(es):** Curie (PO) · **Cartão:** C-064 · **Prioridade global:** P1
- **v1.3 (2026-12-08):** a pessoa confirmou a D-2 (remetente `nao-responda@matheus-alves.dev`) e a Q-2 (aviso de senha alterada: o REQ-011 fica valendo) e aprovou as tarefas. Só a D-4 (redação final dos textos) segue a confirmar. Nenhum AC mudou.
- **v1.2 (2026-12-08):** a migração saiu (decisão do Arquiteto): o pedido não grava auditoria, só log estruturado e métrica (AC-006.1 e AC-002.5); a conclusão grava `PASSWORD_CHANGED` com `{"origin":"reset"}` (AC-006.2); o código rejeitado de conta conhecida grava `LOGIN_FAILED` com `{"origin":"reset"}`, sem somar ao bloqueio (AC-006.3). Nenhuma migração nem DDL. Mesmos IDs.
- **v1.1 (2026-12-08):** a pessoa confirmou D-1, D-3, D-5, D-6, D-8 e D-9. O **link virou código digitável** (D-1) e a redefinição (EP-25) recebe e-mail, código e senha nova. Alinhado ao ADR-18 v1.1. Ficam **a confirmar**: D-2, D-4 e Q-2 (D-2 e Q-2 confirmadas depois, em 2026-12-08, ver v1.3; só a D-4 segue aberta). Os IDs de REQ e AC foram mantidos; entram o AC-003.9 e o REQ-011.

## 1. O que estamos construindo

Estamos construindo a recuperação de senha esquecida para que quem perdeu a senha consiga definir uma nova sozinho, por um código de 8 caracteres (`XXXX-XXXX`) enviado ao seu e-mail pelo Resend. O pedido e a redefinição são rotas anônimas, desligadas por padrão, e nunca revelam quais e-mails existem.

**Brownfield (reuso vs novo):**
- Reuso: `CredentialFormat` (formato de e-mail e política de senha), `PasswordHasher`, `SessionStore` (revoga as sessões de refresh do usuário), `IDenylist` (bloqueio do usuário), `AuditLog`, Redis já em uso, métricas de `M00Transversal/Telemetry` e o padrão de configuração por variável de ambiente.
- Novo: duas rotas anônimas (pedido do código e redefinição), o código de redefinição, o cliente de e-mail, os limites de tentativas e o uso da auditoria existente (`PASSWORD_CHANGED` e `LOGIN_FAILED`, sem tipo novo nem migração).
- Hoje a recuperação de senha esquecida e o envio de e-mail estão **fora** (RN-NEW08.8). O EP-16 só troca senha temporária de quem tem troca pendente; EP-17/EP-21 só reemitem senha temporária. Esta feature **revoga a exclusão da RN-NEW08.8 só para esses itens**; a adenda à especificação entra no handoff.
- Não há front-end no Identity hoje; por isso a pessoa escolheu **código digitável** no e-mail, e não link (D-1, confirmada em 2026-12-08). Não existe endereço-base de página.
- Não existe limitador de taxa nem código HTTP 429 no catálogo de erros. Este PRD não cria código novo: quando o limite estoura, a resposta do pedido continua igual à de sucesso (REQ-001).

## 2. Problema e evidência

**Problema:** quem esquece a senha não tem como recuperar a conta sozinho; depende de um administrador reemitir uma senha temporária, e isso só funciona para conta que ainda não trocou a senha. Evidência: RN-NEW08.8 (recuperação e e-mail fora do escopo), EP-16 (só troca pendente) e EP-17/EP-21 (só reemissão de temporária). `[PREMISSA]` Não há dado de quantos usuários esquecem a senha; a necessidade vem do pedido da pessoa de 2026-12-08.

**Job-to-be-done:** Quando esqueço a senha, quero receber no meu e-mail um jeito seguro de definir outra, para voltar a entrar sem pedir ajuda a um administrador.

**Hipótese da mudança:** Acreditamos que a recuperação por e-mail reduz os pedidos de reemissão manual porque o usuário resolve sozinho. Saberemos se a taxa de redefinições concluídas sobre os e-mails enviados ficar acima do limiar da §5 `[PREMISSA]`.

**Encaixe estratégico:** a pessoa já usa o Resend noutro serviço; reaproveitar o provedor evita contratar outro.

## 3. Usuários

### Persona: Usuário que esqueceu a senha
- **Contexto:** conta ativa que já trocou a senha inicial; sem sessão aberta.
- **Dor principal:** não consegue entrar e não há autoatendimento.
- **Jornada:** informa o e-mail → vê sempre a mesma mensagem → recebe o e-mail com o código → digita e-mail, código e a nova senha → entra com ela. O que dá errado: e-mail não chega (pede de novo; o código anterior deixa de valer), código errado, vencido, esgotado ou já usado (recebe o erro genérico e pede de novo), senha fora da política (corrige e envia de novo).

### Persona: Pessoa mal-intencionada
- **Contexto:** não tem conta ou tenta a de outro; anônima.
- **Dor (do sistema):** tenta descobrir quais e-mails existem, inundar a caixa de alguém ou adivinhar códigos.
- **Jornada:** repete pedidos com e-mails diferentes → recebe sempre a mesma resposta → estoura o limite sem sinal visível → tenta códigos aleatórios → recebe sempre o mesmo erro.

### Persona: Operador do Identity
- **Contexto:** liga a funcionalidade por ambiente (VPS e AWS).
- **Dor principal:** precisa ligar sem expor segredo e saber se os e-mails estão saindo.
- **Jornada:** configura a chave e o remetente como segredo → liga o interruptor → acompanha as métricas de pedidos, envios e falhas.

## 4. Requisitos e critérios de aceite

Tags: `[e2e]` = teste automatizado com requisição e subida reais do serviço (Resend simulado, sem chamada externa); `[unit]` = sem infraestrutura; `[manual]` = checklist de revisão. Rotas, variáveis e valores numéricos seguem o ADR-18 v1.1; o pedido do código é o EP-24 e a redefinição é o EP-25.

### REQ-001 (P0): Pedido de recuperação com resposta sempre igual
**User story:** Como usuário que esqueceu a senha, quero pedir a recuperação só com o meu e-mail, sem que um estranho descubra quais e-mails existem.

- `AC-001.1` `[e2e]` — QUANDO um pedido anônimo traz o e-mail de uma conta elegível ENTÃO o sistema DEVE responder com o status e o corpo fixos de sucesso do pedido (`202` com corpo fixo).
- `AC-001.2` `[e2e]` — QUANDO o pedido traz um e-mail sem conta ENTÃO o sistema DEVE responder com o mesmo status, o mesmo corpo e os mesmos cabeçalhos da AC-001.1.
- `AC-001.3` `[e2e]` — QUANDO o pedido traz o e-mail de uma conta inelegível (REQ-002) ENTÃO o sistema DEVE responder com o mesmo status, o mesmo corpo e os mesmos cabeçalhos da AC-001.1.
- `AC-001.4` `[unit]` — QUANDO o pedido traz um e-mail malformado ENTÃO o sistema DEVE rejeitá-lo pela validação do `CredentialFormat` com `ERR-VAL-003` e não enviar nada.
- `AC-001.5` `[e2e]` — QUANDO o corpo traz campo desconhecido ou falta o e-mail ENTÃO o sistema DEVE responder `400 ERR-VAL-001`, sem consultar o banco.
- `AC-001.6` `[e2e]` — QUANDO o e-mail é informado com maiúsculas ou espaços nas pontas ENTÃO o sistema DEVE tratá-lo como o mesmo e-mail normalizado do login.
- `AC-001.7` `[e2e]` — QUANDO o pedido é respondido ENTÃO a resposta NÃO DEVE esperar a chamada ao Resend, para que o tempo de e-mail existente e de inexistente não revele a conta `[PREMISSA: o limiar numérico do teste é definido no desenho]`.
- `AC-001.8` `[e2e]` — QUANDO a rota é chamada com `Authorization` ENTÃO o sistema DEVE ignorar o cabeçalho, como o EP-16.

### REQ-002 (P0): Quem pode recuperar (suspensa, travada, troca pendente)
**User story:** Como operador, quero que só conta em situação segura receba o e-mail, para que a recuperação não contorne bloqueios administrativos.

- `AC-002.1` `[e2e]` — QUANDO a conta está `ACTIVE` e sem troca de senha pendente ENTÃO o sistema DEVE enviar o e-mail com o código.
- `AC-002.2` `[e2e]` — QUANDO a conta está `SUSPENDED` ENTÃO o sistema NÃO DEVE gerar código nem enviar e-mail (suspensão é decisão administrativa; a resposta continua igual à do REQ-001).
- `AC-002.3` `[e2e]` — QUANDO a conta tem troca de senha pendente ENTÃO o sistema NÃO DEVE gerar código nem enviar e-mail `[D-5 confirmada pela pessoa em 2026-12-08]` (quem tem senha temporária usa o EP-16 ou pede reemissão ao administrador).
- `AC-002.4` `[e2e]` — QUANDO a conta está `LOCKED` por tentativas de login ENTÃO o sistema DEVE enviar o e-mail `[D-6 confirmada pela pessoa em 2026-12-08]`.
- `AC-002.5` `[e2e]` — QUANDO o pedido é de conta inelegível ENTÃO o sistema DEVE registrar o motivo codificado em log estruturado, sem e-mail nem dado pessoal, e NÃO DEVE gravar auditoria `[v1.2]`.

### REQ-003 (P0): Limite de tentativas por e-mail, por IP e por código
**User story:** Como operador, quero limitar os pedidos e os palpites para que ninguém inunde a caixa de um usuário, esgote a cota do Resend ou adivinhe um código.

- `AC-003.1` `[e2e]` — QUANDO o mesmo e-mail normalizado excede o limite de pedidos na janela (3 em 1 hora; D-3 confirmada em 2026-12-08) ENTÃO o sistema NÃO DEVE gerar código nem enviar e-mail e DEVE responder igual ao sucesso do REQ-001.
- `AC-003.2` `[e2e]` — QUANDO o mesmo IP de origem excede o limite de pedidos na janela (10 em 1 hora; D-3 confirmada) ENTÃO o sistema NÃO DEVE gerar código nem enviar e-mail e DEVE responder igual ao sucesso do REQ-001.
- `AC-003.3` `[e2e]` — QUANDO o limite é estourado ENTÃO a resposta NÃO DEVE conter `Retry-After` nem outro sinal que a distinga da resposta de sucesso.
- `AC-003.4` `[e2e]` — QUANDO a janela do limite termina ENTÃO o sistema DEVE voltar a aceitar pedidos do e-mail e do IP.
- `AC-003.5` `[e2e]` — QUANDO o limite é contado ENTÃO o contador DEVE guardar o e-mail só como hash, nunca em claro, e DEVE expirar sozinho com a janela.
- `AC-003.6` `[e2e]` — QUANDO o pedido é de e-mail sem conta ENTÃO o sistema DEVE contá-lo nos limites do e-mail e do IP do mesmo jeito que conta o de conta existente.
- `AC-003.7` `[e2e]` — QUANDO o mesmo IP excede o limite de tentativas de redefinição (20 em 15 minutos; D-3 confirmada) ENTÃO o sistema DEVE responder o erro genérico do REQ-005 sem processar o código.
- `AC-003.8` `[e2e]` — QUANDO o armazenamento do limite está indisponível ENTÃO o sistema DEVE responder ao pedido igual ao sucesso do REQ-001 e NÃO DEVE enviar e-mail, e DEVE responder à redefinição com o erro genérico do REQ-005 `[PREMISSA: falha fechada; o limite não pode ser contornado derrubando o armazenamento]`.
- `AC-003.9` `[e2e]` — QUANDO o quinto palpite errado do mesmo código é recebido (5 tentativas por código; D-1 confirmada) ENTÃO o sistema DEVE invalidar o código e responder o erro genérico do REQ-005, mesmo que o IP de origem mude a cada palpite.

### REQ-004 (P0): Código de redefinição seguro
**User story:** Como usuário, quero que o meu código só funcione uma vez e por pouco tempo, para que um e-mail antigo ou vazado não permita tomar a minha conta.

- `AC-004.1` `[unit]` — QUANDO o código é gerado ENTÃO o sistema DEVE usar gerador criptograficamente seguro e produzir 8 caracteres de um alfabeto sem letras ambíguas (`I`, `L`, `O`, `U`), exibidos como `XXXX-XXXX`.
- `AC-004.2` `[e2e]` — QUANDO o código é gravado ENTÃO o sistema DEVE guardar só um hash lento dele (o código tem pouca entropia), e o valor em claro NÃO DEVE aparecer em log, métrica nem auditoria.
- `AC-004.3` `[e2e]` — QUANDO o código é usado com sucesso ENTÃO o sistema DEVE torná-lo inválido para um segundo uso, inclusive em dois pedidos simultâneos (só um vence).
- `AC-004.4` `[e2e]` — QUANDO o prazo do código passa (30 minutos; D-3 confirmada) ENTÃO o sistema DEVE tratá-lo como inválido, e o dado vencido DEVE sair do armazenamento sem rotina manual.
- `AC-004.5` `[e2e]` — QUANDO o mesmo usuário faz um novo pedido elegível ENTÃO o sistema DEVE invalidar o código anterior e zerar as tentativas, e só o mais novo DEVE valer.
- `AC-004.6` `[e2e]` — QUANDO o código é gerado ENTÃO ele DEVE valer só para o usuário do pedido e NÃO DEVE servir para outro.
- `AC-004.7` `[e2e]` — QUANDO a senha do usuário muda por outro caminho (EP-16 ou outra redefinição) ENTÃO o sistema DEVE invalidar o código de redefinição pendente dele.
- `AC-004.8` `[manual]` — QUANDO o desenho técnico é entregue ENTÃO ele DEVE registrar o armazenamento escolhido para o código e os efeitos no banco, se houver (decidido no ADR-18; o PRD não decide o armazenamento) `[PREMISSA: perder códigos pendentes só obriga o usuário a pedir de novo]`.

### REQ-005 (P0): Redefinição da senha com e-mail, código e senha nova
**User story:** Como usuário, quero definir a nova senha informando e-mail, código e senha nova para voltar a entrar na minha conta.

- `AC-005.1` `[e2e]` — QUANDO a rota anônima de redefinição (EP-25) recebe e-mail, código válido e senha nova que cumpre a política ENTÃO o sistema DEVE gravar o novo hash e responder sucesso sem corpo (`204`).
- `AC-005.2` `[unit]` — QUANDO a senha nova não cumpre a política do `CredentialFormat` ENTÃO o sistema DEVE rejeitá-la com `ERR-VAL-003` sem consumir o código.
- `AC-005.3` `[e2e]` — QUANDO o código é errado, inexistente, vencido, esgotado, já usado ou de conta que deixou de ser elegível ENTÃO o sistema DEVE responder o mesmo status e o mesmo corpo de erro, sem dizer qual caso ocorreu (`401 ERR-AUTH-001`, decisão técnica D-7 do ADR-18).
- `AC-005.4` `[e2e]` — QUANDO a redefinição conclui ENTÃO o sistema DEVE revogar todas as sessões de refresh do usuário.
- `AC-005.5` `[e2e]` — QUANDO a redefinição conclui ENTÃO o sistema DEVE bloquear na denylist os tokens de acesso já emitidos ao usuário.
- `AC-005.6` `[e2e]` — QUANDO a redefinição conclui ENTÃO o login com a senha antiga DEVE falhar e o login com a senha nova DEVE autenticar.
- `AC-005.7` `[e2e]` — QUANDO a redefinição conclui ENTÃO o sistema DEVE zerar o contador de falhas de login do usuário.
- `AC-005.8` `[e2e]` — QUANDO a redefinição conclui sobre conta `LOCKED` ENTÃO o sistema DEVE deixá-la `ACTIVE` `[D-6 confirmada pela pessoa em 2026-12-08]`.
- `AC-005.9` `[e2e]` — QUANDO o código confere e a senha nova é igual à atual ENTÃO o sistema DEVE rejeitá-la com `ERR-VAL-003` sem consumir o código.
- `AC-005.10` `[e2e]` — QUANDO a conta foi suspensa depois do pedido e antes da redefinição ENTÃO o sistema DEVE responder como na AC-005.3 e NÃO DEVE trocar a senha.
- `AC-005.11` `[e2e]` — QUANDO o corpo traz campo desconhecido ou falta e-mail, código ou senha ENTÃO o sistema DEVE responder `400 ERR-VAL-001`, sem consultar o código.
- `AC-005.12` `[e2e]` — QUANDO a gravação da senha ou a revogação das sessões falha no meio ENTÃO o sistema NÃO DEVE deixar a senha trocada com as sessões antigas ainda válidas `[PREMISSA: atomicidade e ordem definidas no ADR-18]`.

### REQ-006 (P0): Auditoria sem dado pessoal
**User story:** Como auditor, quero rastrear pedidos e redefinições sem que o registro guarde e-mail, código ou senha.

- `AC-006.1` `[e2e]` — QUANDO um pedido é processado para uma conta conhecida ENTÃO o sistema NÃO DEVE gravar auditoria e DEVE gravar um log estruturado com `user_id`, resultado e `correlation_id`, sem e-mail, além de incrementar a métrica de pedidos `[v1.2: sem tipo novo de auditoria, por decisão do Arquiteto]`.
- `AC-006.2` `[e2e]` — QUANDO a redefinição conclui ENTÃO o sistema DEVE gravar na auditoria `PASSWORD_CHANGED` com `metadata` `{"origin":"reset"}`.
- `AC-006.3` `[e2e]` — QUANDO o código é rejeitado e a conta é conhecida ENTÃO o sistema DEVE gravar na auditoria `LOGIN_FAILED` com `metadata` `{"origin":"reset"}`, sem código, sem e-mail e sem indicar o motivo, e sem somar ao bloqueio de login; QUANDO a conta não existe ENTÃO o sistema NÃO DEVE gravar nenhuma linha.
- `AC-006.4` `[e2e]` — QUANDO qualquer evento desta feature é gravado ENTÃO o `metadata` NÃO DEVE conter e-mail, nome, senha, código nem IP completo.
- `AC-006.5` `[e2e]` — QUANDO o pedido é de e-mail sem conta ENTÃO o sistema NÃO DEVE gravar o e-mail informado na auditoria.

### REQ-007 (P0): Envio do e-mail pelo Resend
**User story:** Como usuário, quero receber o e-mail em português com o código para redefinir.

- `AC-007.1` `[e2e]` — QUANDO o pedido é elegível e a funcionalidade está ligada ENTÃO o sistema DEVE chamar a API HTTPS do Resend uma vez, com o e-mail do usuário como destinatário e o remetente configurado.
- `AC-007.2` `[e2e]` — QUANDO o e-mail é montado ENTÃO assunto e corpo DEVEM estar em português do Brasil e o corpo DEVE conter o código no formato `XXXX-XXXX` e a validade dele, sem link `[textos finais: D-4, a confirmar pela pessoa]`.
- `AC-007.3` `[e2e]` — QUANDO o e-mail é montado ENTÃO ele NÃO DEVE conter a senha atual, a nova nem o nome do usuário `[D-8 confirmada pela pessoa em 2026-12-08]`.
- `AC-007.4` `[e2e]` — QUANDO a chave da API e o remetente são lidos ENTÃO eles DEVEM vir de configuração de ambiente, nunca do repositório, e a chave NÃO DEVE aparecer em log, métrica, erro nem resposta `[D-2 confirmada pela pessoa em 2026-12-08: remetente nao-responda@matheus-alves.dev]`.
- `AC-007.5` `[e2e]` — QUANDO o Resend responde erro, estoura o tempo ou a rede falha ENTÃO o sistema DEVE responder ao solicitante igual ao sucesso (REQ-001).
- `AC-007.6` `[e2e]` — QUANDO o envio falha ENTÃO o sistema DEVE registrar a falha em log estruturado com o e-mail mascarado, nunca completo.
- `AC-007.7` `[e2e]` — QUANDO a chamada ao Resend demora ENTÃO o sistema DEVE aplicar um tempo máximo curto à chamada e NÃO DEVE reenviar sozinho `[valor definido no ADR-18]`.
- `AC-007.8` `[manual]` — QUANDO a feature é entregue ENTÃO a documentação DEVE trazer o pedido de domínio verificado no Resend (SPF e DKIM) à pessoa e a quem administra o DNS.

### REQ-008 (P0): Desligado por padrão e comportamento por ambiente
**User story:** Como operador, quero que nada mude sem eu ligar, para subir o código sem risco.

- `AC-008.1` `[e2e]` — QUANDO o interruptor está ausente, vazio ou desligado ENTÃO o sistema NÃO DEVE enviar e-mail nem gravar código, e o pedido DEVE responder igual ao sucesso do REQ-001.
- `AC-008.2` `[e2e]` — QUANDO o interruptor está ligado e a chave da API ou o remetente estão ausentes ENTÃO o sistema DEVE responder igual ao sucesso, não enviar e registrar aviso de configuração sem o valor.
- `AC-008.3` `[e2e]` — QUANDO o interruptor está desligado ENTÃO a rota de redefinição DEVE responder o erro genérico do REQ-005.
- `AC-008.4` `[e2e]` — QUANDO o interruptor tem valor inválido ENTÃO a aplicação DEVE falhar a subida com o nome da variável e sem o valor.
- `AC-008.5` `[manual]` — QUANDO a feature é entregue ENTÃO a documentação DEVE trazer as variáveis para a VPS (arquivo de ambiente) e para a AWS (fonte permanente de segredos da infra), sem valores.
- `AC-008.6` `[e2e]` — QUANDO a funcionalidade está desligada ENTÃO o sistema DEVE responder em login, EP-16, refresh e logout como hoje.

### REQ-009 (P1): Observabilidade sem e-mail
**User story:** Como operador, quero métricas de pedidos, envios e falhas para saber se a recuperação funciona.

- `AC-009.1` `[e2e]` — QUANDO um pedido é recebido ENTÃO o sistema DEVE incrementar o contador de pedidos com etiqueta de resultado (`enviado`, `inelegivel`, `limitado`, `desligado`).
- `AC-009.2` `[e2e]` — QUANDO o e-mail é enviado ou falha ENTÃO o sistema DEVE incrementar o contador de envios com a etiqueta `ok` ou `falha`.
- `AC-009.3` `[e2e]` — QUANDO a redefinição é tentada ENTÃO o sistema DEVE incrementar o contador de redefinições com a etiqueta `sucesso` ou `invalido`, sem distinguir vencido de usado.
- `AC-009.4` `[e2e]` — QUANDO métrica ou log desta feature é emitido ENTÃO ele NÃO DEVE conter e-mail completo, código nem senha.
- `AC-009.5` `[e2e]` — QUANDO a métrica é publicada ENTÃO o sistema DEVE usar etiquetas de cardinalidade fixa (sem e-mail, `user_id` nem IP).

### REQ-010 (P2): Nenhum evento novo para outros serviços
**User story:** Como equipe, quero registrar que não há evento novo, para não criar contrato sem consumidor.

- `AC-010.1` `[manual]` — QUANDO a feature é entregue ENTÃO o sistema NÃO DEVE gravar evento novo na Outbox nem alterar o catálogo de eventos `[D-9 confirmada pela pessoa em 2026-12-08; a revogação das sessões já vale nos outros serviços pela denylist]`.

### REQ-011 (P1): Aviso de senha alterada
**User story:** Como usuário, quero ser avisado por e-mail quando a minha senha for redefinida, para perceber uma redefinição que não fiz. `[Q-2 confirmada pela pessoa em 2026-12-08: sim]`

- `AC-011.1` `[e2e]` — QUANDO a redefinição conclui ENTÃO o sistema DEVE enviar ao e-mail da conta um aviso de senha alterada, em português, sem nome do usuário e sem senha.
- `AC-011.2` `[e2e]` — QUANDO o envio do aviso falha ENTÃO o sistema DEVE manter a resposta de sucesso da redefinição e registrar a falha sem o e-mail completo.

### Mapa REQ → AC

| REQ | ACs | Status |
|-----|-----|--------|
| REQ-001 | AC-001.1 a AC-001.8 | Pendente |
| REQ-002 | AC-002.1 a AC-002.5 | Pendente |
| REQ-003 | AC-003.1 a AC-003.9 | Pendente |
| REQ-004 | AC-004.1 a AC-004.8 | Pendente |
| REQ-005 | AC-005.1 a AC-005.12 | Pendente |
| REQ-006 | AC-006.1 a AC-006.5 | Pendente |
| REQ-007 | AC-007.1 a AC-007.8 | Pendente |
| REQ-008 | AC-008.1 a AC-008.6 | Pendente |
| REQ-009 | AC-009.1 a AC-009.5 | Pendente |
| REQ-010 | AC-010.* (um critério) | Pendente |
| REQ-011 | AC-011.1 a AC-011.2 | Pendente |

## 5. Métricas de sucesso

- **Redefinições concluídas sobre e-mails enviados:** acima de 40% em 30 dias `[PREMISSA: limiar estimado, sem baseline]`
  - Evento: contador de redefinições com `sucesso` dividido pelo de envios com `ok` (REQ-009)
  - Baseline: não existe (funcionalidade nova) `[PREMISSA]`
  - Ligada à hipótese: o usuário resolve sozinho.
- **Falhas de envio:** abaixo de 2% dos envios tentados por dia `[PREMISSA]`
  - Evento: contador de envios com `falha` sobre o total (AC-009.2)
  - Baseline: não existe `[PREMISSA]`
  - Ligada à hipótese: sem e-mail entregue, não há autoatendimento.
- **Enumeração de contas:** diferença zero entre a resposta de e-mail existente, inexistente e inelegível
  - Evento: teste automatizado de regressão (AC-001.1 a AC-001.3); não há evento de produção.
  - Baseline: não se aplica.

## 6. Fora de escopo

- **NÃO** implementaremos troca de senha autenticada a qualquer momento (usuário logado) — fica como pergunta Q-1.
- **NÃO** implementaremos MFA, verificação em duas etapas nem SMS.
- **NÃO** enviaremos link nem implementaremos página de redefinição: o e-mail leva um código digitável (D-1) e não existe endereço-base de página.
- **NÃO** enviaremos nenhum outro e-mail além do código e do aviso do REQ-011 (boas-vindas, convite, senha temporária); EP-15/EP-17/EP-21 continuam devolvendo a senha temporária pela API.
- **NÃO** criaremos evento novo na Outbox nem alteraremos o contrato congelado dos eventos.
- **NÃO** trocaremos o provedor de e-mail nem faremos fila de reenvio com várias tentativas.
- **NÃO** cobriremos conta de serviço (M16), que não tem senha de pessoa.
- **NÃO** alteraremos EP-16, login, refresh nem logout além do necessário para respeitarem a redefinição.

## 7. Decisões da pessoa, perguntas e riscos

### 7.1 Decisões que cabem à pessoa (produto)

| ID | Decisão | Estado |
|----|---------|--------|
| D-1 | **Código** no e-mail, e não link: 8 caracteres `XXXX-XXXX`, 5 tentativas por código, sem endereço-base de página. A redefinição (EP-25) recebe e-mail, código e senha nova. | **Confirmada pela pessoa em 2026-12-08** |
| D-2 | **Remetente e domínio** verificado no Resend. Remetente `nao-responda@matheus-alves.dev`, sempre por configuração (domínio em verificação no Resend). | **Confirmada pela pessoa em 2026-12-08** |
| D-3 | **Prazos e limites:** código vale 30 min; 3 pedidos/hora por e-mail; 10/hora por IP; 20 tentativas/15 min por IP na redefinição. | **Confirmada pela pessoa em 2026-12-08** |
| D-4 | **Textos**: assunto, corpo, assinatura, tom (texto curto em português do Brasil). | **A confirmar** (a pessoa aprova a redação final) |
| D-5 | Conta com **troca pendente** não recupera: usa o EP-16 ou a reemissão do administrador. | **Confirmada pela pessoa em 2026-12-08** |
| D-6 | Conta **travada** (`LOCKED`) recupera, e a redefinição a desbloqueia. | **Confirmada pela pessoa em 2026-12-08** |
| D-7 | Código inválido reutiliza `ERR-AUTH-001`, sem código de erro novo. | Decisão técnica do Arquiteto (ADR-18) |
| D-8 | O e-mail não inclui o nome do usuário. | **Confirmada pela pessoa em 2026-12-08** |
| D-9 | Nenhum evento de redefinição para outros serviços. | **Confirmada pela pessoa em 2026-12-08** |

### 7.2 Perguntas em aberto

| ID | Pergunta | Dono | Estado |
|----|----------|------|--------|
| Q-1 | Quer depois uma rota de troca de senha autenticada (usuário logado troca quando quiser)? É feature separada. | A pessoa | Aberta |
| Q-2 | Quer e-mail de aviso "sua senha foi alterada" após a redefinição (REQ-011)? Sim. | A pessoa | **Confirmada pela pessoa em 2026-12-08** |
| Q-3 | O domínio verificado no Resend serve a este serviço? Quem administra o DNS (SPF e DKIM)? | A pessoa | Aberta |
| Q-4 | O IP de origem vem de cabeçalho do proxy (VPS e AWS) que pode ser forjado; o limite por conta (AC-003.9) segura o código, mas quem corrige o cabeçalho? | Infraestrutura | Aberta |
| Q-5 | A cota do plano do Resend comporta o volume previsto (o ADR-18 propõe teto global de 200 por hora)? | A pessoa | Aberta |

### 7.3 Pontos técnicos (decididos no ADR-18, não neste PRD)

Armazenamento e hash do código; contadores de limite; atomicidade da redefinição; cliente HTTP do Resend e tempo máximo; envio depois da resposta; uso de `PASSWORD_CHANGED` e `LOGIN_FAILED` com `origin=reset` (sem migração).

### 7.4 Riscos

| Item | Tipo | Dono | Marcador |
|------|------|------|----------|
| Enumeração de e-mails por diferença de resposta ou de tempo | Risco | Arquiteto | `[PREMISSA]` mitigado por AC-001.1 a AC-001.3 e AC-001.7 |
| Código curto (pouca entropia) adivinhado por força bruta | Risco | Arquiteto | mitigado por AC-003.9, AC-004.2 e AC-004.4 |
| Tomada de conta por e-mail comprometido (sem MFA nesta fase) | Risco | A pessoa | `[PRECISA CLAREZA]` a pessoa decide se aceita |
| Entrega do e-mail (spam, domínio sem SPF/DKIM) | Risco | A pessoa | `[PRECISA CLAREZA: Q-3]` |
| Perda do armazenamento do código apaga códigos pendentes | Risco | Arquiteto | `[PREMISSA]` efeito: só pedir de novo |
| Inundação da caixa de um usuário por pedidos alheios | Risco | Arquiteto | mitigado pelo REQ-003 |
| Limite por IP burlado por cabeçalho forjado | Risco | Infraestrutura | `[PRECISA CLAREZA: Q-4]` |

---

## 8. Prontidão para eval

IDs **congelados** nesta versão. Pesos: P0=3, P1=2, P2=0.

**P0**
- AC-001.1 a AC-001.8 — resposta igual (existe, não existe, inelegível), validação, normalização, tempo
- AC-002.1 a AC-002.5 — elegibilidade por situação da conta
- AC-003.1 a AC-003.9 — limites por e-mail, IP e por código, falha fechada
- AC-004.1 a AC-004.8 — código aleatório, hash, uso único, prazo, invalidação
- AC-005.1 a AC-005.12 — redefinição com e-mail, código e senha, sessões e denylist, erro genérico
- AC-006.1 a AC-006.5 — auditoria sem dado pessoal
- AC-007.1 a AC-007.8 — envio pelo Resend, segredo, falha silenciosa
- AC-008.1 a AC-008.6 — desligado por padrão, sem chave, sem regressão

**P1**
- AC-009.1 a AC-009.5 — métricas sem e-mail
- AC-011.1 a AC-011.2 — aviso de senha alterada (Q-2 confirmada)

**P2** (reportados à parte, não contam na nota)
- REQ-010, único critério (sufixo .1), [manual] — nenhum evento novo

Total: 69 ACs (P0: 61 · P1: 7 · P2: 1).

## 9. Rastreabilidade

- **Upstream consumido:** pedido da pessoa (2026-12-08, cartão C-064); decisões da pessoa de 2026-12-08 (D-1, D-3, D-5, D-6, D-8, D-9); ADR-18 v1.1; RN-NEW08.8, EP-16, EP-17, EP-21; módulos M01Login, M02Refresh, M09Logout e M00; contrato de eventos congelado. Constitution: não existe no projeto.
- **Downstream emitido:** REQ-001 a REQ-011 e seus ACs (congelados nesta versão), para `spec`/`eval`.

## 10. Constitution check

Sem constitution no projeto — nada a checar.

## 11. Próximo passo

- [ ] Decisão técnica em aberto → **`rfc`**
- [x] Decisão já tomada, registrar → **`adr`** (ADR-18 v1.1)
- [ ] Desenho técnico (o "COMO") → **`tdd`**
- [x] Especificar e implementar → **`spec`**

Antes de ligar em produção, a pessoa confirma a D-4 (textos) e responde Q-3.

**Notas de handoff (o "COMO" fora dos requisitos):** o ADR-18 v1.1 já traz o armazenamento e o hash do código, os limites, a ordem da redefinição, o cliente do Resend, a auditoria com os tipos existentes (sem migração), a adenda à RN-NEW08.8 e as variáveis de ambiente para VPS e AWS.
