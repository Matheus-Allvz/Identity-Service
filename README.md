# Identity-Service

Login único dos projetos pessoais de uma VPS: a pessoa entra uma vez e abre só os projetos liberados para ela.

## Estado atual

A v2 está em obras e ainda não está no ar. Hoje existe o serviço de identidade em `src/IdentityService` (.NET 10, PostgreSQL e Redis): contas, login, sessões, segundo fator (TOTP), redefinição de senha por e-mail, projetos, acessos e auditoria. Gateway com as telas, painel e implantação ainda vão ser feitos.

A configuração está em [`.env.example`](.env.example). `MFA_ENCRYPTION_KEY`, a chave que cifra o segundo fator, é obrigatória: 32 bytes em base64, por exemplo de `openssl rand -base64 32`. Com o serviço no ar, o contrato da API fica em `/swagger` e `/openapi.json`.

## Recuperar uma conta pelo servidor

Para quem perdeu o aparelho e os códigos de recuperação, e não tem outro administrador que os zere, ou está sem o e-mail de redefinição de senha:

```
dotnet IdentityService.dll recuperar-conta <email> [--nova-senha]
```

O comando zera o segundo fator, destrava a conta e revoga as sessões dela. Com `--nova-senha`, também imprime, uma única vez, uma senha temporária: troque-a em `POST /api/v1/auth/change-password` e só então entre. Ele lê as variáveis de banco e Redis do serviço e dispensa a `MFA_ENCRYPTION_KEY`. Não reativa conta suspensa ou excluída. Sai com 0 se fez, 1 se o uso está errado ou a conta não existe, e 2 se falhou: a mensagem diz se o banco chegou a mudar, e basta rodar de novo.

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
