# Identity-Service

Login único dos projetos pessoais de uma VPS: a pessoa entra uma vez e abre só os projetos liberados para ela.

## Estado atual

A v2 está em obras e ainda não está no ar. Hoje existe o serviço de identidade em `src/IdentityService` (.NET 10, PostgreSQL e Redis): contas, login, sessões, segundo fator (TOTP), redefinição de senha por e-mail, projetos, acessos e auditoria. O gateway, em `src/AuthGateway`, tem o login com segundo fator, o cadastro do aparelho, a troca de senha temporária, a redefinição de senha, o convite, o portal, a tela da própria conta, a saída e o `/verificar`, que o Caddy chama antes de cada acesso. O painel e a implantação ainda vão ser feitos.

A configuração está em [`.env.example`](.env.example). `MFA_ENCRYPTION_KEY`, a chave que cifra o segundo fator, é obrigatória: 32 bytes em base64, por exemplo de `openssl rand -base64 32`. Com o envio de e-mails ligado (`PASSWORD_RESET_ENABLED=true`), `PORTAL_URL` também é obrigatória: o endereço do portal que vai no convite, em `https` e sem caminho, como `https://portal.example.com`. Com o serviço no ar, o contrato da API fica em `/swagger` e `/openapi.json`.

## Rodar o gateway localmente

O gateway guarda a sessão do navegador no Redis e fala com o Identity, que precisa estar no ar. Todas as variáveis são obrigatórias, e o serviço não sobe se faltar alguma:

| Variável | Valor |
|---|---|
| `IDENTITY_URL` | Endereço interno do Identity |
| `REDIS_CONNECTION_STRING` | No formato do StackExchange.Redis; pode ser o mesmo Redis do Identity |
| `PUBLIC_URL` | Endereço do portal no navegador, em `https` |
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

## Recuperar uma conta pelo servidor

Para quem perdeu o aparelho e os códigos de recuperação, e não tem outro administrador que os zere, ou está sem o e-mail de redefinição de senha:

```
dotnet IdentityService.dll recuperar-conta <email> [--nova-senha]
```

O comando zera o segundo fator, destrava a conta e revoga as sessões dela. Com `--nova-senha`, também imprime, uma única vez, uma senha temporária: troque-a em `/trocar-senha`, no gateway, ou em `POST /api/v1/auth/change-password`, e só então entre. Ele lê as variáveis de banco e Redis do serviço e dispensa a `MFA_ENCRYPTION_KEY`. Não reativa conta suspensa ou excluída. Sai com 0 se fez, 1 se o uso está errado ou a conta não existe, e 2 se falhou: a mensagem diz se o banco chegou a mudar, e basta rodar de novo.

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
