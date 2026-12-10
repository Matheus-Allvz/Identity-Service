# Textos dos e-mails do "Esqueci minha senha" (NEW-13) — proposta para aprovação (D-4)

> **Situação:** APROVADO pela pessoa em 2026-12-08 (D-4), sem mudanças. Origem: ADR-18 §2.10 e PRD v1.2 (REQ-007 e REQ-011). Tarefa: T-009 da feature `005-esqueci-senha-email`.
> **Onde está no código:** `src/IdentityService/Modules/M01Login/PasswordReset/Mail/Templates/` (um arquivo por assunto, corpo HTML e corpo texto), montados por `PasswordResetEmailTemplates`. Qualquer mudança aprovada aqui é feita nesses arquivos, com a mesma redação.
> **Regras que valem para os dois:** português do Brasil; sem link nem imagem; sem o nome do usuário (D-8); sem senha; sem o e-mail da conta no corpo; versão HTML e texto simples com a mesma redação.

## Remetente

`Portal B2B <nao-responda@matheus-alves.dev>` (D-2, confirmado pela pessoa em 2026-12-08). Vem só da variável `PASSWORD_RESET_EMAIL_FROM`; não está escrito no código.

O **nome exibido varia por ambiente**, pois cada um tem a sua variável: na AWS é `Portal B2B`; na VPS é `Suporte` (decisão da pessoa em 2026-12-10). O endereço de envio é o mesmo domínio verificado no Resend.

## 1. E-mail com o código

**Assunto:** Seu código para redefinir a senha do Portal B2B

**Corpo (texto simples; o HTML tem a mesma redação, com o código em destaque, fonte grande e monoespaçada):**

```
Olá,

Recebemos um pedido para redefinir a senha da sua conta no Portal B2B.

Seu código é:

    {{CODIGO}}

Ele vale por {{VALIDADE_MINUTOS}} minutos e só pode ser usado uma vez.

Se você não pediu, ignore este e-mail: sua senha continua a mesma.

Nunca compartilhe este código com ninguém.

Esta é uma mensagem automática; não responda a este e-mail.

Portal B2B
```

- `{{CODIGO}}`: o código no formato `XXXX-XXXX` (exemplo ilustrativo: `7KQ2-M9XD`).
- `{{VALIDADE_MINUTOS}}`: vem de `PASSWORD_RESET_CODE_TTL_MINUTES` (padrão 30).

## 2. Aviso de senha alterada (Q-2)

**Assunto:** Sua senha do Portal B2B foi alterada

**Corpo (texto simples; o HTML tem a mesma redação, com a data em negrito):**

```
Olá,

A senha da sua conta no Portal B2B foi redefinida em {{DATA_HORA}}.

Se foi você, não precisa fazer nada.

Se não foi você, procure o administrador do portal o quanto antes.

Esta é uma mensagem automática; não responda a este e-mail.

Portal B2B
```

- `{{DATA_HORA}}`: no horário de Brasília, por exemplo `08/12/2026 às 14:30 (horário de Brasília)`.

## O que a pessoa decide

1. **Assuntos:** os dois acima, ou outra redação.
2. **Tom:** "Olá," sem nome (D-8 já confirmada), tratamento por "você".
3. **Assinatura:** "Portal B2B" no fim, ou outro nome (por exemplo, o da empresa).
4. **Remetente:** já confirmado (D-2); a exibição `Portal B2B` antes do endereço também é configurável.
5. **Frases opcionais:** manter ou tirar "Esta é uma mensagem automática; não responda a este e-mail." e, no aviso, "Se foi você, não precisa fazer nada.".

## Registro da aprovação

| Data | Decisão | Quem |
|---|---|---|
| 2026-12-08 | aprovados os dois textos como estão (código e aviso de senha alterada), sem mudanças; remetente mantido (D-2) | a pessoa |
