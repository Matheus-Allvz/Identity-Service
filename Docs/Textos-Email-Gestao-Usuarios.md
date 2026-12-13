# Textos dos e-mails da gestão de usuários (convite e troca de e-mail) — proposta para confirmação (Q-4)

> **Situação:** APROVADO pela pessoa em 2026-12-13 (Q-4), sem mudanças. Origem: ADR-22 e TDD §4.6.6 (C6), PRD 007 (AC-007.3, AC-007.9, AC-014.2). Tarefa: T-030 da feature `006-gestao-usuarios`.
> **Onde está no código:** `src/IdentityService/Modules/M01Login/PasswordReset/Mail/Templates/` (`InviteCode.*`, `EmailChangeCode.*`, `EmailChangedNotice.*`: um arquivo de assunto, o corpo HTML e o corpo texto), montados por `PasswordResetEmailTemplates`. Qualquer mudança aprovada aqui é feita nesses arquivos, com a mesma redação.
> **Regras que valem para os três (as mesmas do esqueci-senha, `Textos-Email-Esqueci-Senha.md`):** português do Brasil; tom e estrutura do e-mail de redefinição de senha; sem link nem imagem; o código só como texto para digitar, nunca num link; sem o nome do usuário; sem senha; sem nenhum endereço de e-mail no corpo; versão HTML e texto simples com a mesma redação.

## Remetente

O mesmo do esqueci-senha: vem só da variável `PASSWORD_RESET_EMAIL_FROM` (na AWS `Portal B2B`, na VPS `Suporte`). Nenhuma variável nova.

## 1. Convite (código para criar a senha)

**Para:** o e-mail do convidado. **Quando:** ao criar o usuário com convite e ao reenviar o convite.

**Assunto:** Seu convite para o Portal B2B

**Corpo (texto simples; o HTML tem a mesma redação, com o código em destaque, fonte grande e monoespaçada):**

```
Olá,

Você recebeu um convite para acessar o Portal B2B. Para ativar a sua conta, digite o código abaixo na tela de primeiro acesso do portal e crie a sua senha.

Seu código é:

    {{CODIGO}}

Ele vale por {{VALIDADE}} e só pode ser usado uma vez.

Se você não esperava este convite, ignore este e-mail.

Nunca compartilhe este código com ninguém.

Esta é uma mensagem automática; não responda a este e-mail.

Portal B2B
```

- `{{CODIGO}}`: o código no formato `XXXX-XXXX`.
- `{{VALIDADE}}`: vem de `INVITE_CODE_TTL_HOURS` (padrão 72), escrita por extenso: `72 horas`.

## 2. Código para confirmar o novo e-mail

**Para:** o endereço **novo** (AC-007.3). **Quando:** o titular pede a troca de e-mail.

**Assunto:** Seu código para confirmar o novo e-mail no Portal B2B

**Corpo (texto simples; o HTML tem a mesma redação, com o código em destaque):**

```
Olá,

Recebemos um pedido para trocar o e-mail da sua conta no Portal B2B para este endereço. Para confirmar, digite o código abaixo no portal.

Seu código é:

    {{CODIGO}}

Ele vale por {{VALIDADE}} e só pode ser usado uma vez.

Se você não pediu, ignore este e-mail: nada muda na conta.

Nunca compartilhe este código com ninguém.

Esta é uma mensagem automática; não responda a este e-mail.

Portal B2B
```

- `{{CODIGO}}`: o código no formato `XXXX-XXXX`.
- `{{VALIDADE}}`: vem de `EMAIL_CHANGE_CODE_TTL_MINUTES` (padrão 30), escrita por extenso: `30 minutos`.

## 3. Aviso de e-mail trocado

**Para:** o endereço **antigo** (AC-007.9). **Quando:** depois da confirmação da troca. Melhor esforço: se a fila estiver cheia, a troca não é desfeita.

**Assunto:** O e-mail da sua conta no Portal B2B foi alterado

**Corpo (texto simples; o HTML tem a mesma redação, com a data em negrito):**

```
Olá,

O e-mail da sua conta no Portal B2B foi trocado em {{DATA_HORA}}. Este endereço não recebe mais as mensagens da conta.

Se foi você, não precisa fazer nada.

Se não foi você, procure o administrador do portal o quanto antes.

Esta é uma mensagem automática; não responda a este e-mail.

Portal B2B
```

- `{{DATA_HORA}}`: no horário de Brasília, por exemplo `13/12/2026 às 12:00 (horário de Brasília)`.
- O aviso não mostra o endereço novo, de propósito: se a troca foi feita por outra pessoa, o e-mail não entrega para onde a conta foi.

## O que a pessoa decide

1. **Assuntos:** os três acima, ou outra redação.
2. **Convite:** o nome da tela onde o código é digitado ("tela de primeiro acesso do portal") deve bater com o que o front vai mostrar.
3. **Tom e assinatura:** os mesmos do esqueci-senha já aprovados ("Olá," sem nome, "você", assinatura "Portal B2B").
4. **Aviso de e-mail trocado:** manter ou tirar a frase "Este endereço não recebe mais as mensagens da conta.".

## Registro da aprovação

| Data | Decisão | Quem |
|---|---|---|
| 2026-12-13 | aprovados os três como estão | a pessoa |
