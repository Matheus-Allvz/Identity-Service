# PRD 006 — Playground de testes consumindo o Identity na AWS, com o fluxo feliz e opções de teste

- **Feature:** `006-front-testes-aws`
- **Versão:** 1.2.0 · **Data:** 2026-12-09 · **Status:** Aprovado/Entregue (exceto C-078 em andamento: rótulos da Q-5; decisões fechadas; entrega registrada na §7.5)
- **v1.2 (2026-12-09), decisões da pessoa e entrega:** D-3 decidida (trocar a senha de demonstração exposta e tirar as credenciais do código); Q-3 (o administrador cria as contas de teste dos parceiros e envia a senha temporária por canal seguro); Q-4 (a VPS fica no seletor, como legado); Q-5 (rótulos "PRD (AWS, integração)", padrão, e "VPS (legado)"). Q-1 e Q-2 resolvidas pelos cartões C-072, C-074 e C-076: o CORS foi evitado por um repasse `/aws-api` no Caddy da VPS, sem CORS no serviço e sem depender do gateway. O que os cartões C-071 a C-076 entregaram está na §7.5. Nenhum AC foi criado, alterado nem renumerado: os IDs seguem congelados.
- **v1.1 (2026-12-08), decisões da pessoa:** D-1 aceita (hospedagem em `pages-identity.matheus-alves.dev`); **D-2: sem CORS no serviço** (AC-003.3 a AC-003.9 deprecados; se o bloqueio se confirmar, o pedido vai à infra, para o gateway); a **validação do bloqueio** (preflight `OPTIONS` e teste no navegador) é o primeiro passo da implementação (AC-003.10 a AC-003.13); D-4: o ambiente padrão e preferido é a AWS de integração (AC-001.7 e AC-001.8; a pessoa chama esse ambiente de "PRD", ver Q-5); D-3 segue a confirmar.
- **Autor(es):** Curie (PO) · **Cartão:** C-070 · **Prioridade global:** P1

## 1. O que estamos construindo

Estamos construindo, **sobre o playground que já existe em `pages/`**, o acesso ao ambiente AWS de integração, um fluxo feliz guiado com o estado visível (token, contexto e escopo) e um conjunto de opções de teste, para que a equipe de Fornecimento e Produtos (e qualquer equipe parceira) consiga testar o acesso que o Identity oferece sem montar chamadas à mão. A página também detecta e explica os dois bloqueios de navegador que hoje impedem o teste na AWS: o certificado autoassinado do balanceador e o CORS.

**Brownfield (reuso vs novo):**
- Reuso: `pages/index.html` e `pages/js/` (`api.js` com os ambientes, `app.js`, `catalog.js` com as ações A01 a A23, `runner.js` com as jornadas J-01 a J-08, `personas.js`, `chaos.js`, `crypto.js` com a validação do JWKS), o especificado em `Docs/Pipeline-Acoes-Test-Page.md`, e a sessão guardada no armazenamento de sessão do navegador.
- O catálogo atual **já cobre** as chamadas: login, contexto, refresh, logout, `me`, troca de senha (EP-16), usuário (EP-15), reemissão (EP-17 e EP-21), grupo (EP-19), equipe da plataforma (EP-20), empresa (EP-06), vínculo (EP-07) e status de empresa e de usuário (EP-08 e EP-10). Falta: o ambiente AWS, a **detecção** do certificado e do CORS, o **fluxo guiado** com o tratamento do `403 ERR-AUTH-011`, as ações de recuperação de senha (EP-24 e EP-25), o armazenamento das credenciais fora do código e a hospedagem acessível à equipe externa.
- **Investigação (2026-12-08):** o código do serviço **não tem CORS** (nenhuma política de origens em `src/`), e o repositório não traz a configuração do gateway (fica no kit de infraestrutura). Portanto, hoje uma página servida de outro domínio **só funciona se o gateway devolver os cabeçalhos de CORS**, e isso não estava confirmado na v1.0; a Q-1 foi respondida em 2026-12-08 (§7.2).
- `Docs/Pipeline-Acoes-Test-Page.md` descreve só as ações A01 a A12 e quatro ambientes; está defasado em relação ao código (A01 a A23).
- **Problema de segurança existente:** `personas.js` e `runner.js` trazem e-mails e senhas de seed escritos no código do repositório. Isso contraria o item 5 do pedido e é tratado no REQ-009.

## 2. Problema e evidência

**Problema:** a equipe de Fornecimento e Produtos relatou que não conseguiu testar o acesso fornecido (Identity-Service#41 e #47 e Sistema-MicServ-SD#69). `[PREMISSA]` As causas prováveis são o certificado autoassinado do balanceador da AWS e a ausência de CORS, porque o navegador falha nas duas situações com a mesma mensagem genérica de rede; isso não foi reproduzido. Evidência: o pedido da pessoa de 2026-12-08, a ausência de CORS em `src/` e o endereço do ambiente AWS ser o nome do próprio balanceador, que não tem certificado público.

**Job-to-be-done:** Quando preciso testar o Identity na AWS, quero abrir uma página, escolher o ambiente e seguir o fluxo passo a passo, para saber se o meu acesso funciona sem escrever código nem ler a especificação inteira.

**Hipótese da mudança:** Acreditamos que um playground que diagnostica o certificado e o CORS e guia o fluxo feliz permite que a equipe externa conclua o primeiro login com contexto sem pedir ajuda. Saberemos se, em até 30 dias, as equipes parceiras concluírem o fluxo feliz na AWS sem novo chamado de acesso (§5) `[PREMISSA]`.

**Encaixe estratégico:** o ambiente AWS de integração é onde as outras equipes validam o consumo do Identity; sem teste possível, a integração para.

## 3. Usuários

### Persona: Desenvolvedor de equipe parceira (Fornecimento e Produtos)
- **Contexto:** consome o Identity pela AWS; não conhece o serviço por dentro.
- **Dor principal:** o teste falha no navegador sem explicação.
- **Jornada:** abre a página → escolhe o ambiente AWS → vê o aviso do certificado e o link para aceitá-lo → aceita e volta → informa e-mail e senha recebidos → faz o primeiro acesso com a senha temporária (troca a senha) → faz login com contexto, consulta `me`, troca o contexto, renova e encerra a sessão. O que dá errado: certificado não aceito, CORS recusado, senha errada, escopo errado, token revogado.

### Persona: Administrador do Identity / QA
- **Contexto:** configura a plataforma e valida regras.
- **Dor principal:** montar grupos, empresas e usuários de teste à mão.
- **Jornada:** faz login como administrador da plataforma → cria grupo, equipe da plataforma, empresa, usuário e vínculo → reemite senha temporária → suspende e reativa → dispara os erros esperados e confere as respostas.

### Persona: Equipe de infraestrutura
- **Contexto:** mantém o balanceador e o gateway da AWS.
- **Dor principal:** precisa saber exatamente o que ajustar (CORS, certificado, endereço oficial).
- **Jornada:** recebe o pedido pronto, aplica o ajuste e confirma o endereço oficial.

## 4. Requisitos e critérios de aceite

Tags: `[unit]` = lógica pura do playground (módulos sem tela), rodável em Node sem navegador; `[e2e]` = teste automatizado do serviço .NET na suíte existente (infraestrutura real); `[manual]` = conferência em navegador real, por checklist. `[PREMISSA: o repositório não tem hoje testes automatizados de `pages/`; os `[unit]` exigem um executor mínimo a definir no desenho.]`

### REQ-001 (P0): Ambiente AWS selecionável
**User story:** Como desenvolvedor parceiro, quero escolher o ambiente AWS ao lado dos que já existem, para testar onde a minha equipe integra.

- `AC-001.1` `[unit]` — QUANDO a lista de ambientes é montada ENTÃO o sistema DEVE incluir um ambiente AWS de integração além de produção, stage, dev e local.
- `AC-001.2` `[unit]` — QUANDO o ambiente AWS é selecionado ENTÃO o sistema DEVE usar a base configurada para ele em todas as chamadas e na busca do JWKS.
- `AC-001.3` `[unit]` — QUANDO a base do ambiente AWS é definida ENTÃO ela DEVE vir de um único ponto de configuração, para ser trocada quando a infraestrutura confirmar o endereço oficial (Q-2 resolvida, ver §7.2).
- `AC-001.4` `[manual]` — QUANDO o seletor é exibido ENTÃO ele DEVE mostrar, para o ambiente AWS e para o da VPS, rótulos, selos e descrições que os distingam sem ambiguidade (rótulos decididos em Q-5: "PRD (AWS, integração)" e "VPS (legado)").
- `AC-001.7` `[unit]` — QUANDO a página abre sem ambiente salvo pela pessoa ENTÃO o sistema DEVE selecionar o ambiente AWS de integração como padrão (D-4).
- `AC-001.8` `[manual]` — QUANDO a pessoa já escolheu outro ambiente ENTÃO a página DEVE manter a escolha dela na próxima abertura.
- `AC-001.5` `[unit]` — QUANDO o ambiente selecionado muda ENTÃO o sistema DEVE descartar tokens e contexto da sessão anterior.
- `AC-001.6` `[unit]` — QUANDO uma chamada é feita ENTÃO o sistema NÃO DEVE enviar o token de acesso a uma base diferente da do ambiente selecionado.

### REQ-002 (P0): Certificado autoassinado detectado e explicado
**User story:** Como desenvolvedor parceiro, quero que a página me diga que o certificado do ambiente não foi aceito e como aceitá-lo, para não ficar diante de um erro de rede sem explicação.

- `AC-002.1` `[unit]` — QUANDO o ambiente é selecionado ou a verificação de saúde falha por erro de rede ENTÃO o sistema DEVE executar um diagnóstico que distingue "certificado ou rede" de "CORS" `[PREMISSA: uma chamada sem leitura da resposta (modo opaco) é concluída quando o certificado é aceito e o CORS bloqueia, e é rejeitada quando o certificado não é aceito; validar no navegador]`.
- `AC-002.2` `[manual]` — QUANDO o diagnóstico conclui "certificado não aceito" ENTÃO a página DEVE exibir uma mensagem em português com um link que abre a base do ambiente em outra aba, para a pessoa aceitar o certificado, e um botão "Já aceitei, testar de novo".
- `AC-002.3` `[manual]` — QUANDO a pessoa aceita o certificado e volta ENTÃO a verificação de saúde DEVE passar a mostrar o ambiente como disponível sem recarregar a página.
- `AC-002.4` `[unit]` — QUANDO o diagnóstico não consegue distinguir a causa ENTÃO a página DEVE mostrar as duas causas possíveis (certificado e CORS) com o passo de cada uma.
- `AC-002.5` `[manual]` — QUANDO o ambiente tem certificado público válido ENTÃO a página NÃO DEVE exibir o aviso de certificado.
- `AC-002.6` `[manual]` — QUANDO o aviso é exibido ENTÃO ele DEVE explicar que aceitar o certificado vale só para aquele navegador e que o endereço do ambiente de testes não é o definitivo.

### REQ-003 (P0): CORS validado primeiro e, se preciso, pedido ao gateway
**User story:** Como desenvolvedor parceiro, quero que a página funcione a partir do domínio em que foi publicada, ou me diga claramente por que não funciona, para não depender de adivinhação. (Decisão D-2: o serviço não terá CORS; a solução, se necessária, é no gateway.)

- `AC-003.1` `[manual]` — QUANDO a investigação é concluída ENTÃO o resultado DEVE registrar, para o gateway da AWS, se a origem da página é aceita e se a requisição de verificação prévia (`OPTIONS`) é respondida com os cabeçalhos exigidos para `Authorization` e `Content-Type`.
- `AC-003.2` `[unit]` — QUANDO o diagnóstico conclui "CORS bloqueado" ENTÃO a página DEVE mostrar a origem atual da página, a base chamada e o texto do pedido pronto para a infraestrutura (gateway).
- ~~AC-003.3 a AC-003.9~~ `[DEPRECADOS na v1.1: a pessoa decidiu em 2026-12-08 que o serviço NÃO terá CORS (D-2); os IDs não são reutilizados]`.
- `AC-003.10` `[manual]` — QUANDO a implementação começa ENTÃO o primeiro passo DEVE ser validar o bloqueio: enviar ao gateway da AWS uma requisição de verificação prévia (`OPTIONS`) com a origem do playground, `Access-Control-Request-Method` e `Access-Control-Request-Headers: authorization,content-type`, e registrar se a resposta traz `Access-Control-Allow-Origin` igual à origem, os métodos e os cabeçalhos pedidos.
- `AC-003.11` `[manual]` — QUANDO a verificação prévia foi registrada ENTÃO a validação DEVE ser repetida num navegador real, a partir do endereço publicado do playground, com uma chamada de login e uma de JWKS, registrando o resultado (passou ou bloqueou).
- `AC-003.12` `[manual]` — QUANDO o bloqueio se confirma (sem `Access-Control-Allow-Origin` ou com origem diferente) ENTÃO o pedido de CORS DEVE ser aberto à infraestrutura para o gateway da AWS, com a origem, os métodos e os cabeçalhos exigidos, e o serviço NÃO DEVE ser alterado.
- `AC-003.13` `[manual]` — QUANDO o bloqueio não se confirma ENTÃO o resultado DEVE ser registrado e nenhum pedido DEVE ser aberto.

### REQ-004 (P0): Fluxo feliz guiado com estado visível
**User story:** Como desenvolvedor parceiro, quero seguir o fluxo feliz passo a passo vendo o meu estado, para entender o que cada chamada produziu.

- `AC-004.1` `[manual]` — QUANDO a página abre ENTÃO ela DEVE oferecer o fluxo guiado com as etapas na ordem: JWKS, login pré-contexto, (primeiro acesso, se necessário), login com contexto, `me`, troca de contexto, refresh e logout.
- `AC-004.2` `[manual]` — QUANDO uma etapa conclui ENTÃO a página DEVE marcá-la como concluída e habilitar a próxima, e QUANDO falha DEVE marcá-la como falha com a resposta do serviço.
- `AC-004.3` `[unit]` — QUANDO o estado da sessão muda ENTÃO o painel de estado DEVE exibir o tipo do token atual (pré-contexto ou com contexto), a validade, a empresa e o escopo ativos.
- `AC-004.4` `[unit]` — QUANDO o token de acesso é exibido ENTÃO o sistema DEVE mostrá-lo decodificado (cabeçalho e conteúdo) e DEVE indicar se a assinatura confere com o JWKS do ambiente.
- `AC-004.5` `[manual]` — QUANDO cada etapa é executada ENTÃO a página DEVE mostrar a requisição e a resposta, com o `correlation_id` e uma linha pronta para copiar (curl), com o token mascarado.
- `AC-004.6` `[manual]` — QUANDO o login pré-contexto devolve vínculos ENTÃO a página DEVE listar as empresas e os escopos para escolha na etapa de contexto.
- `AC-004.7` `[unit]` — QUANDO a troca de contexto ou o refresh retorna ENTÃO o painel de estado DEVE refletir o novo token e o novo contexto, e o refresh anterior DEVE aparecer como consumido.
- `AC-004.8` `[manual]` — QUANDO o logout conclui ENTÃO a página DEVE limpar o estado exibido e mostrar que o token anterior deixou de valer.

### REQ-005 (P0): Primeiro acesso com senha temporária
**User story:** Como usuário novo, quero ser levado a trocar a senha temporária quando entro pela primeira vez, para concluir o acesso.

- `AC-005.1` `[unit]` — QUANDO o login responde `403` com `ERR-AUTH-011` ENTÃO o sistema DEVE reconhecer a troca obrigatória e abrir o formulário de troca de senha.
- `AC-005.2` `[manual]` — QUANDO o formulário de troca é exibido ENTÃO ele DEVE pedir a senha atual (temporária) e a nova senha, mostrar as regras da política de senha e NÃO DEVE guardar nenhuma das duas.
- `AC-005.3` `[unit]` — QUANDO a troca é enviada ENTÃO o sistema DEVE chamar a rota de troca de senha com e-mail, senha atual e senha nova, sem enviar `Authorization`.
- `AC-005.4` `[unit]` — QUANDO a troca responde `204` ENTÃO o sistema DEVE refazer o login com a senha nova automaticamente e prosseguir no fluxo.
- `AC-005.5` `[unit]` — QUANDO a troca responde erro ENTÃO a página DEVE exibir o código e a mensagem do serviço e manter o formulário aberto.
- `AC-005.6` `[unit]` — QUANDO a senha temporária está vencida e o login responde `401` ENTÃO a página DEVE orientar a pedir uma nova reemissão ao administrador.

### REQ-006 (P1): Opções de teste do administrador da plataforma
**User story:** Como administrador ou QA, quero montar dados de teste pela página, para preparar cenários sem escrever chamadas.

- `AC-006.1` `[manual]` — QUANDO o administrador da plataforma está autenticado ENTÃO a página DEVE oferecer ações para criar grupo econômico (EP-19), criar membro da equipe da plataforma (EP-20) e reemitir a senha dele (EP-21).
- `AC-006.2` `[manual]` — QUANDO o usuário está autenticado com o escopo adequado ENTÃO a página DEVE oferecer ações para criar empresa (EP-06), criar usuário (EP-15), vincular usuário (EP-07) e reemitir senha temporária (EP-17).
- `AC-006.3` `[manual]` — QUANDO o usuário está autenticado com o escopo adequado ENTÃO a página DEVE oferecer ações para suspender e reativar empresa (EP-08) e usuário (EP-10).
- `AC-006.4` `[unit]` — QUANDO uma ação devolve identificadores (grupo, empresa, usuário) ENTÃO o sistema DEVE guardá-los para preencher as ações seguintes, sem exigir cópia manual.
- `AC-006.5` `[unit]` — QUANDO uma ação devolve uma senha temporária ENTÃO a página DEVE exibi-la uma única vez, NÃO DEVE guardá-la e DEVE avisar que ela vale por tempo limitado.
- `AC-006.6` `[manual]` — QUANDO uma ação exige escopo que o token atual não tem ENTÃO a página DEVE indicar qual escopo falta antes de enviar.
- `AC-006.7` `[unit]` — QUANDO os dados de uma ação de criação são gerados ENTÃO o sistema DEVE usar valores gerados (CNPJ de teste válido, e-mail de teste), nunca dados reais.

### REQ-007 (P1): Erros esperados sob demanda
**User story:** Como QA, quero provocar os erros esperados, para conferir que o serviço responde como o contrato diz.

- `AC-007.1` `[manual]` — QUANDO a opção "senha errada" é executada ENTÃO a página DEVE enviar o login com senha incorreta e mostrar `401 ERR-AUTH-001` como resultado esperado.
- `AC-007.2` `[manual]` — QUANDO a opção "sem token" é executada ENTÃO a página DEVE chamar uma rota protegida sem `Authorization` e mostrar `401 ERR-AUTH-002`.
- `AC-007.3` `[manual]` — QUANDO a opção "escopo errado" é executada ENTÃO a página DEVE chamar uma rota com um token sem o escopo exigido e mostrar o `403` esperado.
- `AC-007.4` `[manual]` — QUANDO a opção "token revogado" é executada ENTÃO a página DEVE encerrar a sessão, repetir o uso do token anterior e mostrar o `401` esperado.
- `AC-007.5` `[unit]` — QUANDO uma opção de erro é executada ENTÃO o resultado DEVE ser marcado como "esperado" quando o status e o código batem com o contrato, e como "inesperado" quando não batem.
- `AC-007.6` `[manual]` — QUANDO a opção de força bruta (bloqueio de conta) é oferecida ENTÃO ela DEVE exigir uma confirmação explícita e avisar que bloqueia a conta usada.

### REQ-008 (P1): Recuperação de senha atrás de interruptor
**User story:** Como desenvolvedor parceiro, quero testar a recuperação de senha quando ela for publicada, sem que a página falhe antes disso.

- `AC-008.1` `[unit]` — QUANDO o interruptor de recuperação de senha do playground está desligado (padrão) ENTÃO a página NÃO DEVE exibir as ações de recuperação.
- `AC-008.2` `[manual]` — QUANDO o interruptor está ligado ENTÃO a página DEVE oferecer o pedido do código (EP-24) e a redefinição com e-mail, código e senha nova (EP-25).
- `AC-008.3` `[unit]` — QUANDO o pedido do código responde `202` ENTÃO a página DEVE exibir que a resposta é a mesma para qualquer e-mail e orientar a olhar a caixa de entrada.
- `AC-008.4` `[unit]` — QUANDO a redefinição responde `204` ENTÃO a página DEVE oferecer refazer o login com a senha nova.
- `AC-008.5` `[unit]` — QUANDO o ambiente responde `404` ou `405` na rota de recuperação ENTÃO a página DEVE informar que a recuperação ainda não está publicada naquele ambiente.
- `AC-008.6` `[unit]` — QUANDO o código é digitado ENTÃO a página DEVE aceitá-lo nos formatos `XXXX-XXXX` e sem hífen.

### REQ-009 (P0): Credenciais nunca no código nem no repositório
**User story:** Como responsável pelo Identity, quero que nenhuma senha fique escrita no código da página, para que o repositório não exponha acesso.

- `AC-009.1` `[manual]` — QUANDO o repositório é revisado ENTÃO `pages/` NÃO DEVE conter e-mail nem senha reais ou de seed escritos no código, nos catálogos, nas jornadas nem na documentação.
- `AC-009.2` `[manual]` — QUANDO a página abre ENTÃO a página DEVE exibir os campos de e-mail e senha vazios, preenchidos só pela pessoa.
- `AC-009.3` `[unit]` — QUANDO a pessoa marca "lembrar nesta aba" ENTÃO o sistema DEVE guardar o e-mail e a senha apenas no armazenamento de sessão do navegador (apagado ao fechar a aba) e NÃO DEVE usar armazenamento persistente.
- `AC-009.4` `[unit]` — QUANDO a opção "lembrar" está desmarcada ENTÃO o sistema NÃO DEVE guardar e-mail nem senha.
- `AC-009.5` `[unit]` — QUANDO a sessão é encerrada ou a pessoa limpa os dados ENTÃO o sistema DEVE apagar as credenciais guardadas.
- `AC-009.6` `[unit]` — QUANDO o relatório da suíte ou a linha de curl é gerado ENTÃO o sistema DEVE mascarar senhas e tokens.
- `AC-009.7` `[manual]` — QUANDO as jornadas e a suíte automatizada precisam de credenciais ENTÃO o sistema DEVE ler os campos preenchidos pela pessoa e NÃO DEVE usar valores fixos.
- `AC-009.8` `[manual]` — QUANDO o escaneamento de segredos do repositório roda ENTÃO ele NÃO DEVE apontar credencial em `pages/`.

### REQ-010 (P1): Hospedagem e acesso da equipe externa
**User story:** Como desenvolvedor parceiro, quero abrir a página por um endereço estável, para usá-la sem instalar nada.

- `AC-010.1` `[manual]` — QUANDO a hospedagem é decidida (D-1) ENTÃO a página DEVE estar acessível à equipe externa por um endereço HTTPS estável, sem exigir cópia dos arquivos.
- `AC-010.2` `[manual]` — QUANDO a página é aberta no endereço publicado ENTÃO a origem dela (`pages-identity.matheus-alves.dev`, D-1) DEVE ser a usada nos testes do REQ-003 e no pedido ao gateway, se ele for necessário.
- `AC-010.3` `[manual]` — QUANDO a página é aberta como arquivo local ENTÃO ela DEVE avisar que o navegador envia origem nula e que o CORS pode bloquear, e orientar a usar o endereço publicado.
- `AC-010.4` `[manual]` — QUANDO a publicação é feita ENTÃO ela NÃO DEVE incluir credenciais nem arquivos fora de `pages/`.
- `AC-010.5` `[manual]` — QUANDO a página é publicada ENTÃO a documentação DEVE trazer o endereço e um guia curto "como testar na AWS" para a equipe externa, com os passos do certificado.
- `AC-010.6` `[manual]` — QUANDO o endereço da página é divulgado ENTÃO o ambiente da VPS (produção legada) DEVE aparecer com um aviso de que as ações de escrita atuam em dados reais.

### REQ-011 (P1): Documentação do playground atualizada
**User story:** Como mantenedor, quero a especificação do playground igual ao que existe, para não induzir a equipe ao erro.

- `AC-011.1` `[manual]` — QUANDO a feature é entregue ENTÃO `Docs/Pipeline-Acoes-Test-Page.md` DEVE listar as ações A01 a A23, os cinco ambientes e as jornadas atuais.
- `AC-011.2` `[manual]` — QUANDO a feature é entregue ENTÃO a documentação DEVE descrever o fluxo guiado, o tratamento do certificado e do CORS, o armazenamento das credenciais e a hospedagem.
- `AC-011.3` `[manual]` — QUANDO a documentação cita contas de seed ENTÃO ela NÃO DEVE trazer senha.

### Mapa REQ → AC

| REQ | ACs | Status |
|-----|-----|--------|
| REQ-001 | AC-001.1 a AC-001.8 | Entregue, exceto os rótulos da Q-5 (AC-001.4): C-078 em andamento (o código publicado ainda mostra "AWS (integração)" e "VPS (dados reais)") |
| REQ-002 | AC-002.1 a AC-002.6 | Entregue (C-071) |
| REQ-003 | AC-003.1, AC-003.2 e AC-003.10 a AC-003.13 (os de número 3 a 9 foram deprecados) | Entregue (C-072 validou o bloqueio; C-074 resolveu por repasse, sem CORS) |
| REQ-004 | AC-004.1 a AC-004.8 | Entregue (C-071, C-076) |
| REQ-005 | AC-005.1 a AC-005.6 | Entregue (C-071) |
| REQ-006 | AC-006.1 a AC-006.7 | Entregue (C-071, C-076) |
| REQ-007 | AC-007.1 a AC-007.6 | Entregue (C-071) |
| REQ-008 | AC-008.1 a AC-008.6 | Entregue (C-071) |
| REQ-009 | AC-009.1 a AC-009.8 | Código do front (`pages/`) entregue (C-071); troca da senha nos ambientes expostos pendente (D-3, C-078). A senha de seed ainda existe fora do front (`seed-demo.sql`, `Docs/*`, `openapi.json`, testes de C#): limpeza fora do escopo deste PRD, a decidir |
| REQ-010 | AC-010.1 a AC-010.6 | Entregue (C-073, C-074) |
| REQ-011 | AC-011.1 a AC-011.3 | Parcial (C-074 atualizou `Docs/Playground-Testes-AWS.md`; `Docs/Pipeline-Acoes-Test-Page.md` a conferir) |

A conferência visual em navegador (os ACs `[manual]`) é feita pela pessoa.

## 5. Métricas de sucesso

- **Equipes parceiras que concluem o fluxo feliz na AWS sem novo chamado de acesso:** pelo menos 2 equipes (Fornecimento e Produtos e mais uma) em 30 dias `[PREMISSA: limiar estimado, sem baseline]`
  - Evento: tracking qualitativo `[PREMISSA: ferramenta interna sem telemetria]`: o fluxo guiado mostra "concluído" e a equipe confirma no chamado; não há evento de produção.
  - Baseline: 0 equipes conseguiram testar (relato do pedido).
  - Ligada à hipótese: a equipe externa testa sem ajuda.
- **Diagnóstico acertado:** em 100% dos testes manuais do checklist (certificado não aceito, CORS bloqueado, ambiente fora do ar), a mensagem exibida corresponde à causa real.
  - Evento: checklist de revisão `[manual]` (AC-002.2, AC-002.4, AC-003.2).
  - Baseline: não existe.
  - Ligada à hipótese: a página explica o bloqueio.
- **Credenciais no repositório:** 0 ocorrências em `pages/` pelo escaneamento de segredos (AC-009.8).
  - Evento: resultado do escaneamento de segredos do repositório.
  - Baseline: existem ocorrências de seed hoje em `pages/`.
  - Ligada à hipótese: não se aplica (requisito de segurança).

## 6. Fora de escopo

- **NÃO** faremos front de produto: este é um playground de testes e homologação.
- **NÃO** mudaremos regras de negócio do Identity; **o serviço não ganha CORS nem outra mudança** (D-2); se o CORS for necessário, ele é pedido à infra para o gateway.
- **NÃO** criaremos um playground novo do zero: estende-se o de `pages/`.
- **NÃO** resolveremos o certificado do balanceador da AWS por código do playground; o certificado e o domínio são da infraestrutura (Q-2).
- **NÃO** contornaremos o certificado ou o CORS por intermediários externos (proxies públicos) nem por extensão de navegador, porque expõem o token.
- **NÃO** guardaremos credenciais em armazenamento persistente do navegador nem no repositório.
- **NÃO** cobriremos a recuperação de senha além de expor as chamadas EP-24 e EP-25 atrás de interruptor; a regra dela é da feature 005.
- **NÃO** automatizaremos testes de carga nem de caos na AWS.

## 7. Decisões da pessoa, perguntas e riscos

### 7.1 Decisões que cabem à pessoa

| ID | Decisão | Proposta do PO |
|----|---------|----------------|
| D-1 | **Hospedagem:** (a) o domínio `pages-identity.matheus-alves.dev` já descrito na documentação (VPS, certificado público); (b) GitHub Pages; (c) arquivo local distribuído à equipe. Conferir se a (a) já está no ar: o repositório não tem rotina de publicação de `pages/`. | (a), por ter origem fixa e certificado público, desde que a pessoa confirme que a publicação existe ou crie. A (c) tem origem nula e piora o CORS. A (b) só serve se o repositório (ou uma cópia só de `pages/`) puder ser público, sem credenciais. **Decidida em 2026-12-08: (a); publicada pela C-073.** |
| D-2 | **CORS no serviço?** | **Decidida pela pessoa em 2026-12-08: NÃO.** Se o bloqueio se confirmar (REQ-003), o pedido de CORS vai à infra, para o gateway. |
| D-3 | **Senha de demonstração na VPS:** trocar a senha de seed, hoje escrita no código e pública no repositório. | **Decidida pela pessoa em 2026-12-09:** trocar a senha de demonstração exposta e tirar as credenciais do código (REQ-009). A remoção do código está entregue (C-071); a **troca da senha nos ambientes expostos é uma operação fora do repositório, pendente**. |
| D-4 | **Ambiente padrão do front.** | **Decidida pela pessoa em 2026-12-08:** o padrão e preferido é a AWS de integração (que a pessoa chama de "PRD"). A VPS segue selecionável, com aviso de dados reais (AC-010.6). Reafirmada em 2026-12-09 por Q-4 e Q-5. |

### 7.2 Perguntas em aberto

| ID | Pergunta | Dono |
|----|----------|------|
| Q-1 | O gateway da AWS e os da VPS já devolvem CORS (cabeçalhos e resposta ao `OPTIONS`) para o domínio do playground? Como o playground funciona hoje em produção, a partir de outra origem? | **Respondida (2026-12-08, C-072):** não; o gateway da AWS respondeu `405` ao `OPTIONS`, sem cabeçalhos de CORS. Solução adotada (C-074, C-076): repasse `/aws-api` no Caddy da VPS, que torna a chamada da mesma origem e dispensa o CORS; o serviço segue sem CORS. O pedido à infra ficou como alternativa, sem bloquear. |
| Q-2 | O endereço do balanceador de integração é o oficial? Haverá um nome com certificado público (o que eliminaria o aviso do REQ-002)? | **Resolvida na prática (C-074):** pelo repasse `/aws-api`, o navegador fala só com `pages-identity.matheus-alves.dev` (certificado público) e o Caddy, que ignora o certificado autoassinado do balanceador, chama a AWS. O aviso de certificado só vale para o uso direto do balanceador. O endereço do balanceador segue em um único ponto de configuração (AC-001.3). Um nome público definitivo continua desejável, sem bloquear. |
| Q-3 | A equipe externa pode usar contas de teste próprias, ou o PO/administrador cria as contas e envia as senhas temporárias por canal seguro? | **Decidida (2026-12-09):** o administrador cria as contas de teste dos parceiros e envia a senha temporária por canal seguro; nunca em issue, chat público nem repositório. |
| Q-4 | O ambiente da VPS deve permanecer no seletor do playground compartilhado com parceiros? | **Decidida (2026-12-09):** sim, a VPS fica no seletor, como legado, com o aviso de dados reais (AC-010.6). |
| Q-5 | **Rótulos:** hoje o ambiente `PRD` do código é a VPS; a pessoa chama a AWS de "PRD". Proposta: AWS = "PRD (AWS, integração)" e VPS = "VPS (legado)", para o parceiro não escrever em dados reais por engano. Confirma? | **Decidida (2026-12-09):** confirmado. AWS = "PRD (AWS, integração)", padrão; VPS = "VPS (legado)" (AC-001.4, AC-001.7). |

### 7.3 Pontos técnicos (para o Arquiteto, não decididos aqui)

Como diagnosticar certificado versus CORS no navegador; como executar a validação do bloqueio (preflight e navegador) e o texto do pedido ao gateway; como testar o JS (executor mínimo); organização do fluxo guiado sobre o `runner.js`; remoção das credenciais de `personas.js` e `runner.js` sem quebrar as jornadas; publicação de `pages/`.

### 7.4 Riscos

| Item | Tipo | Dono | Marcador |
|------|------|------|----------|
| O gateway não devolve CORS e o serviço também não: a página não funciona de nenhum domínio | Risco | Infraestrutura | Mitigado: repasse `/aws-api` no Caddy (Q-1 respondida) |
| Certificado autoassinado muda de endereço quando o balanceador é recriado | Risco | Infraestrutura | `[PREMISSA]` mitigado por AC-001.3 |
| Senha de seed já exposta no histórico do repositório | Risco | A pessoa | D-3 decidida; troca nos ambientes expostos pendente de operação |
| Escrita acidental em produção pelo playground público | Risco | A pessoa | mitigado por AC-010.6 e D-4 |
| O pedido de CORS ao gateway demora e bloqueia o uso da página | Risco | Infraestrutura | Mitigado: o repasse `/aws-api` dispensa o CORS; AC-003.10 a AC-003.12 cumpridos (bloqueio confirmado e pedido aberto) |
| O diagnóstico de certificado versus CORS não é confiável em todos os navegadores | Risco | Arquiteto | `[PREMISSA]` mitigado por AC-002.4 |

### 7.5 Entrega registrada (cartões C-071 a C-076)

| Cartão | Entregou | REQ/AC atendidos |
|--------|----------|------------------|
| C-071 | Extensão do playground: ambiente AWS, diagnóstico de certificado e CORS, fluxo guiado, primeiro acesso, opções do administrador e de erros, recuperação de senha atrás de interruptor, credenciais só em campos | REQ-001, REQ-002, REQ-004 a REQ-009 |
| C-072 | Validação do bloqueio de CORS no gateway e pedido à infra | AC-003.1, AC-003.10 a AC-003.12 |
| C-073 | Publicação de `pages/` em `pages-identity.matheus-alves.dev` por passo de deploy | REQ-010 |
| C-074 | Repasse `/aws-api` no Caddy e base relativa no front; `Docs/Playground-Testes-AWS.md` atualizado | REQ-003 (sem CORS), AC-001.2, AC-001.3, AC-010.5 |
| C-075 | Pedidos de operação das features 004 e 005 | fora do escopo deste PRD |
| C-076 | Correção dos marcadores do catálogo e do fluxo guiado; documentação indisponível na AWS | REQ-004, AC-006.4 |

**Em andamento:** C-078 (Hertz): rótulos da Q-5 ("PRD (AWS, integração)" e "VPS (legado)", AC-001.4), ainda sem commit; hoje o código publicado (93fa674) usa "AWS (integração)" e "VPS (dados reais)", e o teste de `pages/tests/playground.test.mjs` ainda proíbe "PRD".

**Pendente fora do repositório:** troca da senha de demonstração nos ambientes expostos (D-3); criação das contas dos parceiros pelo administrador, com envio da senha temporária por canal seguro (Q-3); conferir `Docs/Pipeline-Acoes-Test-Page.md` (AC-011.1 e AC-011.2).

---

## 8. Prontidão para eval

IDs **congelados** nesta versão. Pesos: P0=3, P1=2, P2=0.

**P0**
- AC-001.1 a AC-001.8 — ambiente AWS selecionável, padrão e isolado
- AC-002.1 a AC-002.6 — certificado detectado e explicado
- AC-003.1, AC-003.2 e AC-003.10 a AC-003.13 — CORS validado primeiro e, se preciso, pedido ao gateway
- AC-004.1 a AC-004.8 — fluxo feliz guiado com estado visível
- AC-005.1 a AC-005.6 — primeiro acesso com senha temporária
- AC-009.1 a AC-009.8 — credenciais fora do código

**P1**
- AC-006.1 a AC-006.7 — opções do administrador
- AC-007.1 a AC-007.6 — erros esperados
- AC-008.1 a AC-008.6 — recuperação de senha atrás de interruptor
- AC-010.1 a AC-010.6 — hospedagem e acesso externo
- AC-011.1 a AC-011.3 — documentação atualizada

**P2** (reportados à parte, não contam na nota)
- nenhum

Total: 70 ACs (P0: 42 · P1: 28 · P2: 0). Os AC-003.3 a AC-003.9 estão deprecados e não contam.

## 9. Rastreabilidade

- **Upstream consumido:** pedido da pessoa (2026-12-08, cartão C-070); chamados Identity-Service#41 e #47 e Sistema-MicServ-SD#69; `Docs/Pipeline-Acoes-Test-Page.md`; `pages/`; feature 005 (EP-24 e EP-25); EP-06, EP-07, EP-08, EP-10, EP-15 a EP-21. Constitution: não existe no projeto.
- **Downstream emitido:** REQ-001 a REQ-011 e seus ACs (congelados), para `tdd`/`spec`/`eval`.

## 10. Constitution check

Sem constitution no projeto — nada a checar.

## 11. Próximo passo

- [ ] Decisão técnica em aberto → **`rfc`**
- [ ] Decisão já tomada, registrar → **`adr`**
- [x] Desenho técnico (o "COMO") → **`tdd`** (Arquiteto: diagnóstico certificado versus CORS, validação do bloqueio, testes do JS, remoção das credenciais)
- [ ] Especificar e implementar → **`spec`**

Todas as decisões (D-1 a D-4) e perguntas (Q-1 a Q-5) estão fechadas na v1.2.0 e a feature foi implementada, exceto os rótulos da Q-5 (C-078 em andamento) (§7.5); resta a operação listada na §7.5.

**Notas de handoff (o "COMO" fora dos requisitos):** diagnóstico por chamada opaca; cabeçalhos de CORS e resposta ao `OPTIONS` no serviço ou no gateway; organização do fluxo guiado; executor de testes do JS; publicação de `pages/`.
