# PRD 007 — Identity pessoal: um login para todos os projetos da VPS

- **Feature:** `007-identity-pessoal`
- **Versão:** 1.1.0 · **Data:** 2026-12-22 · **Status:** Aprovado pela pessoa em 2026-12-22
- **Branch:** `ma/feat/identity-pessoal` (edição pessoal; entra na `main` por PR ao fim de cada fatia. A entrega da faculdade está na tag `faculdade-v1` e na branch `faculdade`)
- **Desenho técnico:** `adr-027.md`, nesta pasta
- **Repositório público:** este documento não traz IP, segredo, e-mail real nem falha de segurança em aberto.

## 1. O que estamos construindo

Uma porta de entrada única para os projetos pessoais publicados na VPS. A pessoa entra uma vez, vê os sistemas a que tem acesso e abre qualquer um deles sem novo login. O administrador da plataforma cadastra projetos, cria contas e decide quem entra em cada um.

```
Login:   navegador → Caddy → gateway → Identity → "seus sistemas"
Acesso:  navegador → Caddy → gateway confere "pode entrar neste projeto?" → sistema
```

Neste documento, **projeto** é o antigo tenant: cada sistema publicado é um projeto.

**Reuso e novidade:**
- Reuso do Identity: login com bloqueio por tentativas, Argon2id, sessões com rotação de refresh token, denylist no Redis, convite, senha temporária, redefinição de senha por e-mail e auditoria.
- Novo: serviço de gateway escrito do zero, modelo de projeto e acesso, segundo fator e painel de administração.
- Sai: Kafka e tudo o que só existe para o cenário B2B (lista em `adr-027.md` §2.2).

## 2. Problema e evidência

- Hoje há dois serviços de autenticação na mesma VPS: o Identity, completo e sem uso, e um gateway simples, em uso por quatro sistemas.
- O gateway atual só sabe se a pessoa está logada. Quem entra em um sistema entra em todos.
- `[MEDIDO 2026-12-22]` O conjunto do Identity usava cerca de 1,3 GB, dos quais 1 GB era do Kafka, sem nenhum consumidor. Aplicação, Postgres e Redis somavam cerca de 290 MB.

**Job-to-be-done:** quando publico um projeto novo, quero colocá-lo atrás de um login e escolher quem entra, sem escrever autenticação de novo.

## 3. Usuários

`[PREMISSA]` O administrador é uma pessoa só, com poucos convidados. Não há cadastro aberto nem clientes externos. Se isso mudar, convites, papéis e limites precisam ser revistos antes.

- **Administrador da plataforma:** cadastra projetos e contas, libera e corta acessos. Entra em todos os projetos ativos sem precisar de liberação.
- **Convidado:** recebe um convite, define a senha e vê só os projetos liberados.
- **Pessoa mal-intencionada:** tenta adivinhar senhas, descobrir contas, usar o login para levar alguém a outro site ou abrir um projeto sem permissão.

## 4. Requisitos e critérios de aceite

Tags: `[e2e]` = teste automatizado com serviço, Postgres e Redis reais em contêiner; `[unit]` = sem infraestrutura; `[manual]` = conferência na VPS.

### REQ-001 (P0): Identity sem Kafka e enxuto
- `AC-001.1` `[e2e]` — QUANDO o Identity sobe sem nenhuma variável `KAFKA_*` ENTÃO ele DEVE ficar pronto e atender o login.
- `AC-001.2` `[unit]` — O projeto NÃO DEVE referenciar `Confluent.Kafka` nem ter tabela de outbox.
- `AC-001.3` `[manual]` — QUANDO os quatro containers (Identity, gateway, Postgres e Redis) estão há 1 hora no ar ENTÃO a soma de memória DEVE ficar em até 450 MB.
- `AC-001.4` `[manual]` — O Identity NÃO DEVE ter porta publicada no host nem rota no Caddy (conferido na F6).

### REQ-002 (P0): Entrar uma vez
- `AC-002.1` `[e2e]` — QUANDO e-mail e senha estão certos ENTÃO o gateway DEVE criar a sessão e mostrar o portal.
- `AC-002.2` `[e2e]` — QUANDO o login começou a partir de um projeto ENTÃO a pessoa DEVE voltar ao endereço que tentou abrir.
- `AC-002.3` `[e2e]` — QUANDO o endereço de volta não é `https` ou não pertence a um projeto que a pessoa pode abrir ENTÃO o gateway NÃO DEVE redirecionar, e sim mostrar o portal com um aviso genérico.
- `AC-002.4` `[e2e]` — QUANDO a senha está errada, a conta não existe, está travada ou suspensa ENTÃO a tela DEVE mostrar a mesma mensagem.
- `AC-002.5` `[e2e]` — QUANDO a conta tem senha temporária válida ENTÃO o gateway DEVE exigir a troca antes de criar a sessão.
- `AC-002.6` `[e2e]` — QUANDO a pessoa sai ENTÃO a sessão DEVE deixar de valer em todos os projetos.
- `AC-002.7` `[e2e]` — A pessoa DEVE conseguir aceitar convite e redefinir a senha pelas telas do gateway.
- `AC-002.8` `[e2e]` — QUANDO alguém erra a senha de uma conta 5 vezes em 15 minutos, da mesma origem, ENTÃO só aquela origem DEVE ficar sem entrar nessa conta por 15 minutos, e o dono continua entrando de outra; QUANDO as falhas de todas as origens somam 50 em 15 minutos ENTÃO a conta DEVE travar para novos logins por 15 minutos. Nos dois casos as sessões já abertas NÃO DEVEM cair.
- `AC-002.9` `[manual]` — QUANDO o projeto aceita identidade por cabeçalho ou permite desligar o login próprio ENTÃO a pessoa NÃO DEVE ver um segundo login.

### REQ-003 (P0): Ver e abrir só o que foi liberado
- `AC-003.1` `[e2e]` — O portal DEVE listar só os projetos ativos liberados para a pessoa, com nome, ícone e endereço.
- `AC-003.2` `[e2e]` — QUANDO alguém logado abre um projeto não liberado ENTÃO DEVE receber `403` e a tela "sem acesso", com o caminho de volta ao portal.
- `AC-003.3` `[e2e]` — QUANDO alguém sem sessão abre um projeto ENTÃO o navegador DEVE ir para o login, e uma chamada que não aceita HTML DEVE receber `401`.
- `AC-003.4` `[e2e]` — Abrir dois projetos ao mesmo tempo, em abas diferentes, NÃO DEVE derrubar nenhuma das sessões.
- `AC-003.5` `[e2e]` — QUANDO várias requisições chegam juntas no momento da renovação ENTÃO nenhuma DEVE causar logout.
- `AC-003.6` `[e2e]` — O sistema DEVE receber o e-mail, o nome, o identificador e o papel da pessoa em cabeçalhos que o cliente não consegue forjar.

### REQ-004 (P0): Cortar acesso
- `AC-004.1` `[e2e]` — QUANDO o administrador remove um acesso, suspende a conta, suspende o projeto ou revoga a sessão ENTÃO a próxima requisição feita depois de 60 segundos DEVE ser recusada.
- `AC-004.2` `[e2e]` — QUANDO o administrador revoga uma sessão ENTÃO só ela DEVE cair, e as outras da mesma pessoa continuam.
- `AC-004.3` `[manual]` — Conexões contínuas já abertas (WebSocket) DEVEM ser encerradas em até 1 hora. O corte de 60 segundos vale para requisições novas.

### REQ-005 (P0): Administrar
- `AC-005.1` `[e2e]` — O administrador DEVE conseguir criar, editar, suspender e reativar projetos pelo painel.
- `AC-005.2` `[e2e]` — O administrador DEVE conseguir convidar, reenviar convite, gerar senha temporária (para quando o e-mail não funcionar), suspender e reativar contas, revogar sessões e zerar o segundo fator de alguém.
- `AC-005.3` `[e2e]` — O administrador DEVE ver, por projeto, quem tem acesso, e liberar ou remover cada pessoa com papel `USER` ou `ADMIN`.
- `AC-005.4` `[e2e]` — QUANDO quem chama não é administrador ENTÃO o **Identity** DEVE recusar, mesmo que a chamada não passe pela tela.
- `AC-005.5` `[e2e]` — O último administrador ativo NÃO DEVE poder ser suspenso nem excluído.
- `AC-005.6` `[e2e]` — Toda mudança de projeto, conta ou acesso DEVE ficar na auditoria com quem fez, quando e sobre quem.

### REQ-006 (P0): Segundo fator
- `AC-006.1` `[e2e]` — QUANDO um administrador entra sem segundo fator configurado ENTÃO DEVE configurá-lo antes de receber a sessão.
- `AC-006.2` `[e2e]` — QUANDO a conta tem segundo fator ENTÃO a senha certa sozinha NÃO DEVE criar sessão.
- `AC-006.3` `[e2e]` — Um código já usado NÃO DEVE funcionar de novo, e 5 códigos errados DEVEM encerrar a tentativa.
- `AC-006.4` `[e2e]` — Um código de recuperação DEVE funcionar uma única vez.
- `AC-006.5` `[e2e]` — Para convidados, o segundo fator é opcional, e eles DEVEM poder ligá-lo e desligá-lo.
- `AC-006.6` `[e2e]` — Qualquer pessoa com segundo fator DEVE poder trocar de aparelho e gerar novos códigos de recuperação, confirmando senha e código atual.

### REQ-007 (P1): Continuar funcionando
- `AC-007.1` `[e2e]` — QUANDO o Identity está fora ENTÃO quem já está logado DEVE continuar entrando nos projetos liberados por até 1 hora.
- `AC-007.2` `[e2e]` — QUANDO o Redis está fora, ou o Identity passa de 1 hora fora, ENTÃO o gateway DEVE recusar com `503`, nunca liberar.
- `AC-007.3` `[manual]` — O runbook DEVE dizer como abrir Grafana e Kuma por túnel SSH quando o login estiver fora.

### REQ-008 (P0): Trocar sem parar os sistemas
- `AC-008.1` `[manual]` — Cada projeto DEVE migrar sozinho e voltar ao gateway antigo com a troca de uma linha no Caddy.
- `AC-008.2` `[manual]` — As rotas hoje públicas dos projetos DEVEM continuar públicas depois da migração.
- `AC-008.3` `[manual]` — O gateway antigo só é desligado depois de 7 dias com todos os projetos no novo.

## 5. Quais projetos entram

| Projeto | Entra? | Observação |
|---|---|---|
| Planner | Sim, primeiro | Já lê `X-Auth-Email` e só aceita o dono |
| Grafana, Uptime Kuma | Sim | As rotas públicas da página de status continuam abertas |
| Forca | Só `/ops` e `/api/admin` | O jogo continua público |
| DataClean, Planilhas | Não | São públicos: abrem sem login e ficam fora do portal (Q-1) |
| Migrador | Depois, só telas de pessoas | O exportador mantém o token próprio |
| Cofre empresarial | Não | Precisa continuar protegido se o login central cair ou for invadido |
| Dela | Não | Produto com usuários próprios |
| ntfy, webhooks, portfólio | Não | Máquinas ou páginas públicas |

## 6. Fora do escopo

Cadastro aberto, login com Google ou GitHub, OIDC para sistemas de terceiros, permissões detalhadas por projeto, passkeys, aplicativo móvel, uso na AWS e migração dos dados da faculdade.

**O que tornaria isto um fracasso mesmo funcionando:** o login central virar o motivo de os projetos caírem, ou dar mais trabalho cadastrar um projeto aqui do que escrever uma linha no Caddy.

## 7. Como saber que deu certo

- Colocar um projeto novo atrás do login leva um cadastro no painel e três linhas no Caddy.
- Planner, Grafana, Kuma e Forca passam 7 dias no gateway novo sem voltar atrás.
- O conjunto usa até 450 MB, contra cerca de 1,3 GB antes.

## 8. Decisões

**Confirmadas pela pessoa em 2026-12-22:** o Kafka sai; gateway separado e escrito do zero; portal com os projetos de cada usuário; administrador controla projetos, contas e acessos; cada projeto é um tenant; a edição pessoal assume a `main`, com a versão da faculdade guardada em tag e branch; começar pelo Planner; banco novo e vazio.

**Tomadas no desenho, a conferir na aprovação:**
- D-41: o administrador entra em todos os projetos ativos sem liberação.
- D-42: tolerância de 1 hora com o Identity fora.
- D-43: endereço do novo gateway é `portal.matheus-alves.dev`; o `auth.` passa a redirecionar para ele no fim.
- D-44: os dois usuários do gateway antigo recebem convite; as senhas não são migradas.
- D-45: personificação de usuário (entrar como outra pessoa) sai do produto.
- D-46: errar a senha trava só novos logins, sem derrubar sessões abertas, e a trava vale por origem: 5 falhas em 15 minutos bloqueiam a origem, e só 50 somadas travam a conta. Do jeito atual, qualquer pessoa que soubesse o e-mail do administrador o tiraria de todos os projetos.
- D-47: no Grafana, a conta é criada no primeiro acesso como leitor, e o dono é promovido a administrador uma vez, à mão.
- D-48: no Uptime Kuma, o login próprio é desligado depois da migração, porque ele não aceita identidade externa. Quem tiver acesso ao projeto Kuma administra o Kuma.

**Respondida:**
- Q-1: DataClean e Planilhas são só para o dono ou têm público? Têm público (resposta da pessoa, 2026-12-23). Continuam abertos, sem login, e não entram no portal.
