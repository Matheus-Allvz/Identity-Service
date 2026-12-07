# STATE — 001-cadastro-usuario

## Linha de base (T-001)
- Commit base: d829241c59db5f0ac48becba55b5e68792cde6c2 (branch `feat/ma/cadastro-usuario`)
- Comando: `dotnet test --configuration Release` (com `ASPNETCORE_HTTP_PORTS` limpo)
- Resultado: verde. 266 unitários (`IdentityService.Tests`) + 211 aceitação (`IdentityService.Acceptance`) = **477**.
- Diferença: o Guia (§2.4) ainda diz 462 (251 + 211); a aceitação bate (211), os unitários são 15 a mais (266). O cartão (477) é o número real. A T-012 atualiza o Guia.

# STATE — 002-bootstrap-admin-api

## Linha de base (T-001)
- Commit base: 3ca868b341a2ba99a5b1aac588022c67ac7685f2 (merge do PR #38 na `main`; branch `feat/ma/bootstrap-admin`, criada de `origin/main`)
- Comandos: `dotnet build IdentityService.slnx --warnaserror` (0 avisos, 0 erros) e `dotnet test IdentityService.slnx` (com `ASPNETCORE_HTTP_PORTS` vazio; Docker ativo)
- Resultado: verde. 393 unitários (`IdentityService.Tests`) + 211 aceitação (`IdentityService.Acceptance`) = **604**.
- A T-013 compara o total final com esta linha de base (604). Esta contagem é do commit base; a pasta de trabalho tinha só documentos alterados por outros agentes (nenhum código).
