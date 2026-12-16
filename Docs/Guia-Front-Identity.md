# Guia do front para integrar com o Identity

Para quem constrói telas que usam o Identity (login, primeiro acesso, "esqueci minha senha"). Resume o que o front precisa; os detalhes ficam nos documentos citados, para não duplicar:

- chamadas de ponta a ponta com `curl`: [`Guia-Consumo-Testes-B2B.md`](Guia-Consumo-Testes-B2B.md);
- "esqueci minha senha" (contrato, limites, operação): [`Esqueci-Senha-Operacao.md`](Esqueci-Senha-Operacao.md);
- contrato completo das rotas: `src/IdentityService/Modules/M15Docs/openapi.json`;
- página de testes: [`Playground-Testes-AWS.md`](Playground-Testes-AWS.md).

Este guia não traz senha, segredo, IP nem e-mail real. Onde há exemplo, os valores são marcadores.

## 1. Endereços por ambiente

| Ambiente | Base | Estado |
|---|---|---|
| VPS (produção) | `https://identity.matheus-alves.dev` | No ar, com HTTPS válido. "Esqueci minha senha" funcionando. |
| AWS (integração) | DNS do balanceador, com certificado autoassinado (o endereço atual está em `pages/js/config.js`, constante `AWS_BASE_URL`) | No ar. "Esqueci minha senha" funcionando: a entrega do código por e-mail foi confirmada em teste de ponta a ponta da equipe. Endereço HTTPS oficial e CORS pendentes da infra. |

**CORS.** O serviço não implementa CORS e o gateway da AWS ainda não devolve os cabeçalhos; a pendência está com a infra. Por isso, um navegador chamando a AWS diretamente pode ser bloqueado (e o certificado autoassinado também gera aviso). A página de testes contorna assim: no domínio dela, o Caddy da VPS repassa `/aws-api/*` para a AWS, então o navegador fala com a mesma origem. Para o front, enquanto o CORS não existir: chame pelo seu próprio backend/proxy, ou combine com a infra a liberação da origem do front.

Chaves públicas (para validar o token offline, se precisar): `GET /.well-known/jwks.json` (RS256).

## 2. Login e sessão

Todas as rotas usam JSON (`Content-Type: application/json`). Os corpos são estritos: chave a mais ou faltando dá `400 ERR-VAL-001`.

| Rota | Corpo | Sucesso |
|---|---|---|
| `POST /api/v1/auth/login` | `{"email","password"}`; opcionais `target_tenant_id` + `target_scope` ou `auto_context: true` | `200` com `access_token`, `refresh_token`, `expires_in`, `refresh_expires_in`, `user`, `available_contexts` (e `context` se o contexto veio no login) |
| `POST /api/v1/auth/switch-context` (Bearer) | `{"view_mode","target_scope","target_tenant_id"}` (para `SINGLE`) | `200` com novo `access_token` contextualizado |
| `POST /api/v1/auth/refresh` | `{"refresh_token"}` | `200` com novo par de tokens (o refresh é rotativo: use sempre o último) |
| `POST /api/v1/auth/logout` (Bearer) | sem corpo | `204` |
| `GET /api/v1/auth/me` (Bearer) | sem corpo | `200` com `sub`, `view_mode`, `tenant_id`, `active_scope`, `roles`, `permissions` |

Fluxo sugerido: login → se `available_contexts` tiver mais de uma opção, a pessoa escolhe → `switch-context` (ou já mande o alvo no login) → telas. Sem contexto, o token do login é temporário (`view_mode: NONE`) e as APIs de negócio o recusam.

**Validade.** `access_token`: 900 s (15 min). `refresh_token`: 604800 s (7 dias). Ao receber `401 ERR-AUTH-002` renove com `refresh`; se o refresh falhar com `401 ERR-AUTH-005` ou `ERR-AUTH-006` (reuso detectado, sessão revogada), mande a pessoa para o login. Um novo `refresh_token` invalida o anterior.

## 3. Primeiro acesso (senha temporária)

1. `POST /auth/login` devolve `403` com `code: "ERR-AUTH-011"` e **nenhum token**. Não deixe a pessoa no login: abra a tela de troca de senha.
2. `POST /api/v1/auth/change-password`, **anônima** (sem token), corpo `{"email","current_password","new_password"}`. Sucesso: `204` sem corpo.
3. Refaça o login com a senha nova.

Política da senha nova: 12 a 128 caracteres, com maiúscula, minúscula, número e especial, e diferente da atual.

| Resposta | Significado |
|---|---|
| `422 ERR-VAL-003` | e-mail malformado, senha fora da política ou igual à atual |
| `401 ERR-AUTH-001` | senha atual errada, senha temporária vencida (72 h), conta sem troca pendente ou inexistente (mesma resposta, de propósito). Erros repetidos contam para o bloqueio por tentativas |
| `403 ERR-AUTH-004` | conta suspensa |
| `400 ERR-VAL-001` | corpo malformado |

## 4. "Esqueci minha senha" (EP-24 e EP-25)

Duas rotas anônimas:

1. `POST /api/v1/auth/password-reset/request` com `{"email"}`. **Sempre `202`**, mesmo corpo, exista a conta ou não (só e-mail malformado dá `422 ERR-VAL-003` e corpo malformado dá `400`). Não diga "e-mail enviado" nem "e-mail não encontrado": use algo como "se o e-mail estiver cadastrado, você receberá um código" e mostre o campo do código.
2. A pessoa recebe um e-mail com o código `XXXX-XXXX` (vale 30 minutos, uso único; um novo pedido substitui o anterior).
3. `POST /api/v1/auth/password-reset/confirm` com `{"email","code","new_password"}`. Sucesso: `204`; depois a pessoa entra com a senha nova (todas as sessões antigas são encerradas).

Telas sugeridas: (a) pedir e-mail; (b) código + nova senha, com link "pedir novo código"; (c) sucesso, voltando ao login.

Erros: `401 ERR-AUTH-001` na confirmação cobre, sem distinguir, código errado/vencido/usado/esgotado (5 tentativas), conta suspensa ou com troca de senha pendente, limite de uso estourado e recurso desligado: mostre uma mensagem única ("código inválido ou vencido; peça um novo"). `422 ERR-VAL-003`: senha fora da política (mesma regra da seção 3) ou igual à atual; esse erro não consome o código (se a senha for igual à atual, a tentativa conta entre as 5). `400 ERR-VAL-001`: corpo malformado. `415 ERR-REQ-004`: Content-Type errado. O pedido não tem `429` nem `Retry-After`.

**Estado real:** funciona na VPS. Na AWS o recurso ainda depende da infra (kit-infra#15): lá, o pedido responde `202` mas nada é enviado, e a confirmação responde `401`.

## 5. Formato de erro

Erros vêm em `application/problem+json` (RFC 9457), com cabeçalho `X-Correlation-Id`:

```json
{
  "type": "https://identity.b2b.local/errors/ERR-AUTH-001",
  "title": "Credenciais inválidas",
  "status": 401,
  "code": "ERR-AUTH-001",
  "detail": "Credenciais inválidas",
  "correlation_id": "<uuid>"
}
```

Decida pelo campo `code`, não pelo texto. Informe o `correlation_id` ao pedir suporte. Códigos principais:

| Código | HTTP | Quando |
|---|---|---|
| `ERR-VAL-001` | 400 | corpo malformado, chave extra ou faltando |
| `ERR-VAL-003` | 422 | e-mail ou política de senha |
| `ERR-AUTH-001` | 401 | credenciais inválidas |
| `ERR-AUTH-002` | 401 | token ausente, inválido, expirado ou revogado |
| `ERR-AUTH-004` | 403 | usuário suspenso |
| `ERR-AUTH-005` / `ERR-AUTH-006` | 401 | refresh inválido / reuso detectado |
| `ERR-AUTH-011` | 403 | troca de senha obrigatória |
| `ERR-CTX-001` a `ERR-CTX-004` | 403 | sem vínculo, tenant suspenso, escopo inativo, regra de visão macro |
| `ERR-CTX-007` | 403 | permissão insuficiente ou isolamento de contexto |
| `ERR-CTX-008` | 404 | recurso não encontrado |
| `ERR-REQ-004` | 415 | Content-Type não suportado |
| `ERR-SYS-002` | 503 | dependência indisponível (tente de novo) |

A lista completa está no openapi.

## 6. Página de testes

`https://pages-identity.matheus-alves.dev` é uma página estática que chama o Identity de verdade e serve de **referência de chamadas**: mostra cada requisição e resposta.

- Ambiente: seletor no topo (AWS integração, que é o padrão; VPS; Stage; Dev; Local). A AWS passa pelo repasse `/aws-api`, sem CORS.
- Credenciais: você digita e-mail e senha em "Credenciais" (nada fica no código; "lembrar nesta aba" usa só o `sessionStorage`).
- Fluxo guiado: login → contexto → chamadas, com token, contexto e escopo visíveis, e o tratamento do `403 ERR-AUTH-011`.
- Catálogo de ações: login, contexto, refresh, logout, `me`, troca de senha, e as ações de recuperação de senha (atrás de um interruptor, ligado só onde o recurso existe).
- Detecta e explica o aviso de certificado e o bloqueio de CORS.

Mais detalhes em [`Playground-Testes-AWS.md`](Playground-Testes-AWS.md). Para uma conta de teste, peça à equipe do Identity: ela é criada por um administrador e a senha temporária chega por canal seguro.

## 7. Gestão de usuários (publicada)

Na `main` desde o PR #70 e implantada na VPS (a AWS foi desligada). Conferida na VPS por teste de fumaça autenticado de leitura (C-157): `GET /roles` e `GET /members` respondem 200 para o admin de empresa e 403 para o fornecedor. O evento `usuario_atualizado` fica desligado por padrão (`USUARIO_EVENT_ENABLED=false`). Papéis personalizados ficaram para depois (trabalho futuro).

- **Rotas:** membros do tenant (listar, detalhar, trocar papéis, editar, suspender por tenant, remover), conta (nome, troca de e-mail por código, destravar, excluir e restaurar), sessões (listar e revogar), auditoria do usuário, convite por e-mail com aceite anônimo e dados do titular. Lista, permissões e exemplos no `/swagger`; resumo na seção 6H de [`Especificacao-Melhorias-Pos-MVP.md`](Especificacao-Melhorias-Pos-MVP.md).
- **Erros novos:** `409 ERR-CTX-009` (proteção: último administrador, dono ou `PLATFORM_ADMIN` ativo, auto-exclusão, restaurar conta anonimizada; mostre a regra, não "já existe") e `429 ERR-REQ-005` (3 pedidos de troca de e-mail por hora, sem `Retry-After`; mostre "tente mais tarde").
- **Sessões derrubadas:** trocar papéis, remover ou suspender um membro, trocar o e-mail, excluir a conta ou revogar sessões encerra as sessões do usuário. O próximo refresh responde `401 ERR-AUTH-005` e o access token passa a dar `401`: o portal deve tentar o refresh e, se ele falhar, mandar ao login. **Precisamos que o front confirme que o portal já faz isso** (pergunta aberta do TDD).
- **Troca de e-mail:** depois da confirmação, todas as sessões caem e a pessoa entra de novo com o e-mail novo; o endereço antigo recebe um aviso.
- Escritas com impersonation (`act`) respondem `403`; leituras são aceitas.
