# "Esqueci minha senha" por e-mail: contrato, operação e pedidos (NEW-13)

Feature 005 (EP-24 e EP-25). Este documento serve a quem consome as rotas, a quem constrói o front e a quem opera o serviço (VPS e AWS). **Nenhum valor de segredo nem remetente real aparece aqui**: os valores vêm de configuração, e o que está entre `<...>` o responsável preenche.

## 1. Fluxo para consumidores e para o front

```
1) POST /api/v1/auth/password-reset/request   { "email": "pessoa@exemplo.com.br" }
   -> 202 { "message": "Se o e-mail estiver cadastrado, enviaremos um código." }   (sempre igual)
2) A pessoa recebe um e-mail com o código no formato XXXX-XXXX.
3) POST /api/v1/auth/password-reset/confirm   { "email": "...", "code": "ABCD-1234", "new_password": "<nova-senha-forte>" }
   -> 204 (sem corpo)  |  401 ERR-AUTH-001  |  422 ERR-VAL-003  |  400 ERR-VAL-001
4) A pessoa faz login normalmente com a senha nova.
```

As duas rotas são **anônimas** (o cabeçalho `Authorization` é ignorado) e usam `Content-Type: application/json`.

### 1.1 O pedido (EP-24)
- A resposta é **sempre `202` com o mesmo corpo e os mesmos cabeçalhos** para qualquer e-mail bem formado: conta existente, inexistente ou inelegível, limite estourado, recuperação desligada, e-mail não configurado, Redis fora. Não existe `Retry-After` nem `429`. O front **não deve** dizer "e-mail enviado" nem "e-mail não encontrado": diga só "se o e-mail estiver cadastrado, você receberá um código" e mostre o campo do código.
- Erros possíveis: `400 ERR-VAL-001` (corpo malformado, chave extra ou ausente; só `email` é aceito), `415 ERR-REQ-004` (Content-Type) e `422 ERR-VAL-003` (e-mail malformado). Nunca se valida se a conta existe.
- Quem recebe código: conta **ativa** ou **bloqueada por tentativas**. Não recebem: conta suspensa e conta com troca de senha temporária pendente (essa usa o `change-password`). Contas de serviço ficam fora.
- O código tem **8 caracteres** (`0-9` e `A-Z`, sem `I`, `L`, `O`, `U`), aparece no e-mail como `XXXX-XXXX`, **vale 30 minutos** (configurável de 5 a 120) e **serve uma única vez**. Um pedido novo **substitui** o código anterior e zera as tentativas.

### 1.2 A redefinição (EP-25)
- `code` aceita hífen, espaços e minúsculas (`abcd1234` e `ABCD-1234` valem o mesmo; `O` vira `0` e `I`/`L` viram `1`).
- **5 tentativas por código**: na quinta errada o código é apagado e é preciso pedir outro.
- Todas estas situações respondem **o mesmo `401 ERR-AUTH-001`**, sem dizer qual foi: código errado, vencido, já usado ou esgotado; conta inexistente ou inelegível; senha trocada por outro caminho depois do pedido; limite por IP estourado; recuperação desligada; Redis fora. O front mostra uma mensagem única, por exemplo "código inválido ou vencido; peça um novo", e oferece voltar ao passo 1.
- `422 ERR-VAL-003`: e-mail malformado, senha fora da política (12 a 128 caracteres com maiúscula, minúscula, dígito e especial) ou **igual à atual**. A política é conferida antes de qualquer consulta; a senha igual à atual só é recusada depois de o código conferir e **não consome** o código.
- No sucesso (`204`): a senha muda; as falhas de login e o bloqueio são zerados (conta bloqueada volta a ativa); todas as sessões e refresh tokens da pessoa são revogados e os tokens de acesso já emitidos deixam de valer (denylist). A pessoa recebe um e-mail de aviso "sua senha foi alterada" (a falha desse aviso não muda o `204`).

### 1.3 Limites (Redis; falham fechados)
| O quê | Limite | Variável |
|---|---|---|
| Pedidos por e-mail (só o hash é guardado) | 3 por hora | `PASSWORD_RESET_LIMIT_PER_EMAIL` |
| Pedidos por IP | 10 por hora | `PASSWORD_RESET_LIMIT_PER_IP` |
| Redefinições por IP | 20 por 15 minutos | `PASSWORD_RESET_LIMIT_CONFIRM_PER_IP` |
| Tentativas por código | 5 | `PASSWORD_RESET_MAX_ATTEMPTS` |
| Pedidos no total (protege a cota do provedor de e-mail) | 200 por hora | `PASSWORD_RESET_LIMIT_GLOBAL` |

Limite estourado no pedido continua `202` (sem enviar); na redefinição vira o `401` genérico.

## 2. Variáveis de configuração (sem valores)

| Variável | Padrão | Faixa | Observação |
|---|---|---|---|
| `PASSWORD_RESET_ENABLED` | ausente = `false` | `true`/`false`/`1`/`0` | Liga a funcionalidade. Outro valor derruba a subida citando só o nome. Desligada: pedido `202` sem enviar e redefinição `401`; nada mais muda. |
| `RESEND_API_KEY` | (nenhum) | texto | **Segredo.** Nunca em log, erro, métrica nem resposta. |
| `PASSWORD_RESET_EMAIL_FROM` | (nenhum) | `Nome <endereco@dominio>` | Remetente. Sempre por configuração, nunca fixo no código. |
| `PASSWORD_RESET_CODE_TTL_MINUTES` | 30 | 5 a 120 | Validade do código. |
| `PASSWORD_RESET_MAX_ATTEMPTS` | 5 | 1 a 10 | Tentativas por código. |
| `PASSWORD_RESET_LIMIT_PER_EMAIL` | 3 | 1 a 20 | Por hora. |
| `PASSWORD_RESET_LIMIT_PER_IP` | 10 | 1 a 1000 | Por hora. |
| `PASSWORD_RESET_LIMIT_CONFIRM_PER_IP` | 20 | 1 a 1000 | Por 15 minutos. |
| `PASSWORD_RESET_LIMIT_GLOBAL` | 200 | 1 a 100000 | Por hora. |

Valor fora da faixa derruba a subida citando só o nome da variável. Ligada, mas sem a chave ou o remetente: aviso na subida (só os nomes) e o pedido segue `202` sem enviar.

### 2.1 VPS
**Onde gravar.** As variáveis vão no `.env` **do Identity**, na pasta do `docker-compose.yml` deste serviço no servidor (**fora do Git**). **Não** no `.env` de outro serviço da mesma VPS (por exemplo, o gateway): cada serviço lê só o próprio arquivo, e uma chave gravada no arquivo de outro serviço nunca chega ao Identity. Os nomes também precisam ser exatamente estes: um nome parecido usado por outro serviço (como `RESEND_FROM`) não vale aqui.

O mínimo para enviar:

```
PASSWORD_RESET_ENABLED=true
RESEND_API_KEY=<chave-da-api-do-resend>
PASSWORD_RESET_EMAIL_FROM=<Nome exibido> <endereco@dominio-verificado>
```

- O remetente aceita o formato `Nome <endereço>` (o nome é o que aparece na caixa de entrada) ou só o endereço. Escreva **sem aspas** e com fim de linha LF. O domínio do endereço precisa estar verificado no Resend (§3.2).
- O nome exibido pode variar por ambiente: AWS `Portal B2B`, VPS `Suporte`. É só a configuração de cada ambiente; o gateway tem outro remetente e não é alterado.
- O compose usa esse `.env` só para preencher a lista `x-app-environment` do `docker-compose.yml`: variável que não está nessa lista **não chega ao contêiner**.
- Faça uma cópia do `.env` antes de editar e mantenha a permissão restrita (`600`).

**Como aplicar.** O serviço lê as variáveis **só quando o contêiner é criado**. Por isso, depois de mudar o `.env`, é preciso **recriar** o contêiner com um deploy blue/green (`deploy.sh`, ou um merge na `main`, que dispara o deploy). **Não basta `docker restart`**: o restart reaproveita o ambiente antigo do contêiner. Para desligar, `PASSWORD_RESET_ENABLED=false` e novo deploy.

**Diagnóstico sem expor segredo.** Use o contêiner do slot ativo (`identity-service-blue` ou `identity-service-green`):

```
# Quantas das 3 variáveis chegaram ao contêiner (esperado: 3). Mostra só a contagem.
docker exec identity-service-<slot> printenv | grep -c -E '^(PASSWORD_RESET_ENABLED|RESEND_API_KEY|PASSWORD_RESET_EMAIL_FROM)='

# O interruptor está ligado? (esperado: 1)
docker exec identity-service-<slot> printenv | grep -c -i -E '^PASSWORD_RESET_ENABLED=[[:space:]]*(true|1)[[:space:]]*$'

# O que aconteceu com os pedidos e envios (o log nunca traz a chave nem o código; o e-mail sai mascarado).
docker logs --since 30m identity-service-<slot> 2>&1 | grep 'Recuperação de senha'
```

No log: `aceito pelo provedor (status 200)` indica que o Resend recebeu o e-mail; `configuração ausente (...)` lista os **nomes** das variáveis que faltam; `falha no envio` traz o status ou a causa (`tempo`, `rede`). Sem nenhuma linha depois de um pedido, confira se a conta existe e é elegível (§1.1) e se o interruptor está ligado. Nunca rode `printenv` sem o `grep -c`: ele imprime a chave.

### 2.2 AWS
Os segredos entram pela **fonte permanente da infra**, **não** pelo bloco temporário do `.env.usuarios` do bootstrap (esse bloco é regravado a cada deploy). Para a `RESEND_API_KEY`: um segredo novo no Secrets Manager (por exemplo `portal-b2b/integracao/usuarios-email`) ou uma chave nova no segredo `auth-jwt`, e o `aws-sync-env.sh` passa a escrevê-la no `.env.usuarios`, com as demais variáveis desta tabela. É um pedido à infra (PR no kit de infraestrutura).

## 3. Pedidos prontos (para a pessoa aprovar e encaminhar)

### 3.1 À infraestrutura (AWS)
> Assunto: variáveis do "esqueci minha senha" no serviço de usuários (integração)
>
> Precisamos de: (1) um segredo permanente `<nome-do-segredo>` com a chave da API do provedor de e-mail (Resend), que **a pessoa responsável entrega por canal seguro**, nunca por chamado ou chat; (2) o `aws-sync-env.sh` escrevendo no `.env.usuarios` as variáveis `RESEND_API_KEY` (do segredo), `PASSWORD_RESET_EMAIL_FROM=<remetente-aprovado>` e `PASSWORD_RESET_ENABLED` (começar em `false`; ligar quando o domínio estiver verificado); (3) opcionalmente, ajustar `PASSWORD_RESET_*` da tabela acima, se quiserem outros limites. Sem mudar o bloco temporário do bootstrap.
> Pergunta (Q-4), **respondida para a AWS** (kit-infra#15, commit `849af5d`): o IP de origem dos limites vem de `X-Forwarded-For`; o nginx da borda da AWS agora reescreve esse cabeçalho com o IP real do cliente. Situação por ambiente na seção 4.

### 3.2 Domínio verificado no provedor de e-mail (SPF e DKIM)
> Para: quem administra o DNS de `<dominio-do-remetente>`
>
> Para que os e-mails de código não caiam em spam, o domínio do remetente precisa ser **verificado no Resend**: no painel do Resend, adicionar o domínio; o painel mostra os registros a criar (SPF como TXT e DKIM como CNAME/TXT, e opcionalmente DMARC). Crie esses registros no DNS do domínio e confirme "Verified" no painel. Nenhuma chave é necessária para isso. Depois da verificação, avisar quem liga o `PASSWORD_RESET_ENABLED`. (Q-3: confirmar que o domínio escolhido serve a este serviço e quem o administra.)

## 4. Notas de segurança e operação
- **IP e `X-Forwarded-For` (Q-4): corrigida na AWS, pendente na VPS.** O Identity usa o **primeiro** valor de `X-Forwarded-For` (`CorrelationAndIpMiddleware`) como IP dos limites por IP, da auditoria e dos eventos. Esse valor só é confiável se o proxy à frente sobrescrever o cabeçalho.
  - **AWS (integração): corrigida** pela infra (kit-infra#15, commit `849af5d`). O nginx da borda recupera o IP real a partir do que vem do balanceador (`set_real_ip_from` na faixa da VPC, `real_ip_recursive on`) e **reescreve** o cabeçalho com um só valor (`proxy_set_header X-Forwarded-For $remote_addr`). As rotas do Identity herdam essa regra. Com um valor só, a regra do primeiro valor pega o IP real e o cliente não consegue forjá-lo. Os limites por IP do pedido e da confirmação passam a valer de verdade.
  - **VPS: pendente.** O gateway próprio da VPS ainda usa `$proxy_add_x_forwarded_for`, que acrescenta ao valor enviado pelo cliente; o primeiro valor continua podendo ser forjado e os limites por IP podem ser contornados. Continuam valendo os limites **por conta** (5 tentativas por código e 3 códigos por hora por e-mail, 15 palpites por hora) e o **global**, que são o que protege o código. A correção é no gateway da VPS (mesma ideia da AWS).
  - **Ponto em aberto (portal):** se o portal chamar o Identity pelo servidor dele (por exemplo, pela rota `/api/auth` com cookie de sessão), o IP que chega ao Identity é o do servidor do portal, e não o do usuário, a menos que o portal repasse o IP do cliente. Nesse caso, todos os usuários dividiriam o mesmo IP nos limites por IP. A confirmar com o front se o esqueci-senha passar pelo portal.
- **Armazenamento (AC-004.8):** o código **não** vai para o banco: fica no Redis, com hash Argon2id (os mesmos parâmetros da senha) e prazo igual à validade. Perder o Redis só obriga a pedir de novo. **Nenhuma migração** de banco.
- **Nenhum evento novo (AC-010.1):** a funcionalidade **não** grava evento na Outbox nem altera o catálogo de eventos. A revogação das sessões já vale nos outros serviços pela denylist. A conclusão grava `PASSWORD_CHANGED` com `origin=reset` e o código rejeitado com conta conhecida grava `LOGIN_FAILED` com `origin=reset`, no log de auditoria existente; o pedido não grava auditoria, só um log estruturado com `user_id` (nunca o e-mail) e o resultado.
- **Provedor de e-mail:** timeout de 5 s e nenhuma retentativa automática; falha de envio não muda a resposta e é registrada com o e-mail mascarado, nunca com a chave nem o código.
- **Métricas** (etiquetas fixas): `identity.password_reset.requests{result}`, `.emails{kind,result}` e `.confirms{result}`.
- **Playground de testes:** as ações A24 e A25 do playground (`pages/`, atrás de um interruptor) seguem este contrato.
