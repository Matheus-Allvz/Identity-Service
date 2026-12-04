# STATE — 001-cadastro-usuario

## Linha de base (T-001)
- Commit base: d829241c59db5f0ac48becba55b5e68792cde6c2 (branch `feat/ma/cadastro-usuario`)
- Comando: `dotnet test --configuration Release` (com `ASPNETCORE_HTTP_PORTS` limpo)
- Resultado: verde. 266 unitários (`IdentityService.Tests`) + 211 aceitação (`IdentityService.Acceptance`) = **477**.
- Diferença: o Guia (§2.4) ainda diz 462 (251 + 211); a aceitação bate (211), os unitários são 15 a mais (266). O cartão (477) é o número real. A T-012 atualiza o Guia.
