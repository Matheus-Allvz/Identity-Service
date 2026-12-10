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

# STATE — 004-empresa-evento-cdc

## T-011 — confirmação da pessoa e andamento da operação
- **Confirmação (2026-12-09), repassada pelo Maestro:** a pessoa autorizou de forma explícita, no chat, os 6 passos da T-011, sem pedir confirmação a cada um ("faça tudo isso, não me questione de mais nada, apenas siga e resolve todos os pontos que você me levantou, produto precisa estar pronto, 100% até 00:00"; um desses pontos era publicar a NEW-12). Este registro é o "sim" dos passos 1 a 6. As restrições continuam: nenhum SQL direto em produção, só o ambiente "integracao" e nenhum valor sensível.
- Pré-requisito: push de `feat/ma/empresa-evento-cdc` (1219ef7), sem force, e PR #55 para a `main`. O **merge espera** a BDSD#30 confirmar o DDL.
- Passo 1 (DDL): o pedido já existia em zzMaverick/BDSD#30 (C-075). Em 2026-12-09 ela estava aberta e sem resposta. Comentei pedindo prioridade e apontando o PR #55. Aguardando os DBAs.
- Passo 3 (tópico compactado): o pedido já existia em Printf-PedroCardoso/portal-b2b-kit-infra#15. Em 2026-12-09 ela estava aberta e sem resposta. Aguardando a infraestrutura.
- Passos 2, 4, 5 e 6: dependem dos passos 1 e 3.

# STATE — 005-esqueci-senha-email

## T-014 — confirmação da pessoa e andamento da operação
- **Confirmação (2026-12-09), repassada pelo Maestro em resposta ao passo 1:** a pessoa autorizou de forma explícita, no chat, todos os 7 passos da T-014, sem pedir confirmação a cada um ("faça tudo isso, não me questione de mais nada, apenas siga e resolve todos os pontos que você me levantou, produto precisa estar pronto, 100% até 00:00"; um desses pontos era publicar, ligar e testar a NEW-13). Este registro é o "sim" dos passos 1 a 7. Ficam de fora a chave do Resend (o agente não a lê, não a pede e não a escreve) e qualquer mudança em produção fora do tasks.md. Nenhum valor sensível neste registro.
- Passo 1 (D-4 e D-2): confirmados. Os textos de `Docs/Textos-Email-Esqueci-Senha.md` ficam sem mudanças, com o remetente da D-2.
- Passo 2 (domínio): em 2026-12-09, os registros públicos do Resend (DKIM em `resend._domainkey`, SPF e MX em `send`) foram encontrados no DNS. O status "Verified" no painel do Resend está pendente; a pessoa confere (pedido enviado por precisa_de_voce).
- Passo 3 (VPS): pendente. A pessoa coloca a chave e o remetente no `.env` do servidor (precisa_de_voce).
- Passo 4 (AWS): o pedido já existia na kit-infra#15 (parte 2). Em 2026-12-09 cobrei por comentário, sem valores, apontando o PR #58. Aguardando a infraestrutura; a chave vai por canal privado da pessoa.
- Passo 5 (publicação, interruptor desligado): sem migração no tronco. Fiz merge da `origin/main` no tronco (conflitos só de documentação, resolvidos preservando os dois lados) e rodei build Release `--warnaserror` (0 avisos) e a suíte (560 + 211 = 771), todos verdes. Push sem force; PR #58; Secret Scan verde; `merge --merge --admin` (padrão C-030), commit `25eb8e4`. Os deploys da VPS e da AWS do `25eb8e4` terminaram com sucesso. `/health/ready` deu 200 nos dois ambientes, o EP-24 deu `202` com o corpo fixo e o EP-25 deu `401 ERR-AUTH-001`, com endereço fictício.
- Passos 6 e 7: dependem dos passos 2 a 4. A pessoa liga `PASSWORD_RESET_ENABLED=true` num ambiente por vez, testa com um e-mail dela e confere as métricas; se algo falhar, volta para `false`.
- 2026-12-10: a pessoa cobrou a BDSD#30 e a kit-infra#15. Na conferência seguinte, as duas continuavam abertas e sem resposta dos DBAs nem da infraestrutura. O PR #55 tinha ficado em conflito com a `main` (§9 da Especificação, depois do PR #54). Fiz o merge da `main` no tronco (d20f896): a linha NEW-12 é a do tronco, já com o PR #55, e as linhas NEW-11 e NEW-13 vêm da `main`. Build sem avisos e suíte com 707 testes (496 + 211) verdes. Fiz o push e o PR #55 ficou `MERGEABLE`, com o check verde. O merge continua à espera da confirmação do DDL.
- **Fecho da T-011 (2026-12-10), a pedido da pessoa:** o cartão foi dividido. Ficaram feitos o passo 0 (PR #55) e os pedidos externos (BDSD#30 e kit-infra#15). O que falta passou para: **C-083**, o merge do PR #55 no padrão C-030 e o deploy com `EMPRESA_EVENT_ENABLED` desligado, só depois de a BDSD#30 confirmar o DDL; **C-084**, o tópico confirmado na kit-infra#15, depois `EMPRESA_EVENT_ENABLED=true` na fonte permanente da infraestrutura, a carga com `EMPRESA_EVENT_INITIAL_LOAD=true`, a conferência pelo log `Carga inicial do EV-06 terminada: N publicados, M ignorados, F com erro` e a remoção da variável; **C-085**, o aviso na BDSD#27 e na Identity#40 e o `tasks.md` atualizado. A ordem, a conferência e o rascunho do aviso estão na nota `T-011-runbook-NEW-12`. A autorização acima vale para os C-083 a C-085.
