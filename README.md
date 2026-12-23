# Identity-Service

Login único dos projetos pessoais de uma VPS: a pessoa entra uma vez e abre só os projetos liberados para ela.

## Estado atual

A v2 está em obras e ainda não está no ar. Hoje existe o serviço de identidade em `src/IdentityService` (.NET 10, PostgreSQL e Redis): contas, login, sessões, segundo fator (TOTP) no login, redefinição de senha por e-mail, projetos, acessos e auditoria. Gestão do segundo fator, gateway com as telas, painel e implantação ainda vão ser feitos.

A configuração está em [`.env.example`](.env.example). `MFA_ENCRYPTION_KEY`, a chave que cifra o segundo fator, é obrigatória: 32 bytes em base64, por exemplo de `openssl rand -base64 32`. Com o serviço no ar, o contrato da API fica em `/swagger` e `/openapi.json`.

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
