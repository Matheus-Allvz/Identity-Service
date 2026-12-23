# Identity-Service

Login único dos projetos pessoais de uma VPS: a pessoa entra uma vez e abre só os projetos liberados para ela.

## Estado atual

A v2 está em obras e ainda não está no ar. Hoje existe o serviço de identidade em `src/IdentityService` (.NET 10, PostgreSQL e Redis): contas, login, sessões, segundo fator (TOTP), redefinição de senha por e-mail, projetos, acessos e auditoria. O gateway, em `src/AuthGateway`, tem o login com segundo fator, o cadastro do aparelho, a troca de senha temporária, a redefinição de senha, o convite, o portal, a tela da própria conta, a saída e o `/verificar`, que o Caddy chama antes de cada acesso. O painel e a implantação ainda vão ser feitos.

A configuração está em [`.env.example`](.env.example). Duas chaves são obrigatórias, e cada comando já imprime o valor em uma linha:

```
# JWT_RSA_PRIVATE_KEY_PEM: assina os tokens
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 | awk '{printf "%s\\n", $0}'
# MFA_ENCRYPTION_KEY: cifra o segundo fator, 32 bytes em base64
openssl rand -base64 32
```

Com o envio de e-mails ligado (`PASSWORD_RESET_ENABLED=true`), `PORTAL_URL` também é obrigatória: o endereço do portal que vai no convite, em `https` e sem caminho, como `https://portal.example.com`. É o mesmo valor do `PUBLIC_URL` do gateway. Com o serviço no ar, o contrato da API fica em `/swagger` e `/openapi.json`.

## Rodar o gateway localmente

O gateway guarda a sessão do navegador no Redis e fala com o Identity, que precisa estar no ar. Todas as variáveis são obrigatórias, e o serviço não sobe se faltar alguma:

| Variável | Valor |
|---|---|
| `IDENTITY_URL` | Endereço interno do Identity |
| `REDIS_CONNECTION_STRING` | No formato do StackExchange.Redis; pode ser o mesmo Redis do Identity |
| `PUBLIC_URL` | Endereço do portal no navegador, em `https`; o mesmo do `PORTAL_URL` do Identity |
| `COOKIE_DOMAIN` | Domínio que o portal e os projetos têm em comum |
| `TRUSTED_PROXY` | Rede de onde o proxy conecta, como `127.0.0.1/32` |

```
IDENTITY_URL=http://127.0.0.1:8080 REDIS_CONNECTION_STRING=127.0.0.1:6379 \
PUBLIC_URL=https://portal.localhost COOKIE_DOMAIN=portal.localhost TRUSTED_PROXY=127.0.0.1/32 \
ASPNETCORE_URLS=http://127.0.0.1:8100 dotnet run --project src/AuthGateway
```

Ele só atende atrás de um proxy com TLS que informe o IP do cliente em `X-Real-IP`; aberto direto, responde `400`. Com o Caddy:

```
portal.localhost {
	tls internal
	reverse_proxy 127.0.0.1:8100 {
		header_up X-Real-IP {remote_host}
	}
}
```

`{remote_host}` serve só na máquina local. No servidor, o valor vem do `CF-Connecting-IP` (ADR-27 §2.7 e §2.8). O login à espera do segundo fator fica só na memória: reiniciar o gateway no meio leva a pessoa de volta ao login.

## Cadastrar projetos e pessoas

Os projetos têm tela: quem administra abre `Projetos`, no topo do portal, e copia de lá o trecho do Caddy. As pessoas e os acessos ainda não têm, e por enquanto o administrador usa a API interna do Identity, na própria máquina. Ele entra antes pelo portal, para cadastrar o segundo fator. O `-d @-` lê o corpo do teclado (Ctrl+D termina), para a senha não ficar no histórico do shell.

```
API=http://127.0.0.1:8080/api/v1
JSON='Content-Type: application/json'

# 1. Entrar: a senha devolve o mfa_token, e o código do aplicativo, o access_token, que vale 15 minutos.
curl -s $API/auth/login -H "$JSON" -d @-        # {"email":"admin@example.com","password":"..."}
curl -s $API/auth/mfa/verify -H "$JSON" -d @-   # {"mfa_token":"...","code":"123456"}
read -rs TOKEN                                  # cole o access_token

# 2. Projeto, pessoa e acesso. Cada resposta traz o id que o último comando pede.
curl -s $API/projects -H "Authorization: Bearer $TOKEN" -H "$JSON" \
  -d '{"slug":"planner","name":"Planner","url":"https://planner.example.com"}'
curl -s $API/users -H "Authorization: Bearer $TOKEN" -H "$JSON" \
  -d '{"email":"pessoa@example.com","name":"Pessoa Convidada","platform_role":"NONE"}'
curl -s -X PUT $API/projects/<id do projeto>/access/<id da pessoa> -H "Authorization: Bearer $TOKEN" -H "$JSON" \
  -d '{"role":"USER"}'
```

Com o envio de e-mails ligado, a pessoa recebe o convite. Sem ele, a conta nasce com `invite_sent: false`: gere uma senha temporária e entregue à pessoa, que a troca em `/trocar-senha`, no portal.

```
curl -s $API/users/<id da pessoa>/temporary-password -H "Authorization: Bearer $TOKEN" -H "$JSON" -d '{}'
```

### Com o envio de e-mails desligado

Com `PASSWORD_RESET_ENABLED=false`, o portal continua abrindo os projetos, mas param de funcionar:

- "Esqueci a senha" e a troca de uma senha comum, que usa o mesmo código por e-mail. A tela responde como sempre, e nenhum código chega. Quem administra o servidor resolve com `recuperar-conta --nova-senha`, abaixo;
- o convite, inclusive o reenvio: use a senha temporária, que só vale para quem ainda não criou a própria senha;
- a troca de e-mail da conta, que responde "fora do ar";
- os avisos de senha e de e-mail alterados.

## Recuperar uma conta pelo servidor

Para quem perdeu o aparelho e os códigos de recuperação, e não tem outro administrador que os zere, ou está sem o e-mail de redefinição de senha:

```
dotnet IdentityService.dll recuperar-conta <email> [--nova-senha]
```

O comando zera o segundo fator, destrava a conta e revoga as sessões dela. Com `--nova-senha`, também imprime, uma única vez, uma senha temporária: troque-a em `/trocar-senha`, no portal, e só então entre. Ele lê as variáveis de banco e Redis do serviço e dispensa a `MFA_ENCRYPTION_KEY`. Não reativa conta suspensa ou excluída. Sai com 0 se fez, 1 se o uso está errado ou a conta não existe, e 2 se falhou: a mensagem diz se o banco chegou a mudar, e basta rodar de novo.

## Testes

Precisam do SDK do `global.json` e do Docker ligado (os testes usam Testcontainers). Rode com `ASPNETCORE_HTTP_PORTS` vazia.

```
dotnet build IdentityService.slnx --warnaserror
dotnet test IdentityService.slnx
```

## Especificação

- Requisitos e decisões: [`.tekumi/spec/007-identity-pessoal/`](.tekumi/spec/007-identity-pessoal/)
- Tarefas: [`specs/007-identity-pessoal/tasks.md`](specs/007-identity-pessoal/tasks.md)

## Versão da faculdade

A entrega acadêmica, com sua documentação, está na tag [`faculdade-v1`](https://github.com/Matheus-Allvz/Identity-Service/tree/faculdade-v1).
