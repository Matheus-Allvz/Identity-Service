# ADR-13 — RLS no banco com claims do token validadas pelo serviço e propagadas por transação

> **ADR** (*Architecture Decision Record*): registro de uma decisão já tomada. Não se edita; se mudar, um ADR novo a substitui.

| Campo | Valor |
|---|---|
| Data | 2026-12-05 |
| Status | **Accepted** |
| Origem | — (decisão direta, sem RFC). Conversa com a pessoa em 2026-12-05 sobre a proposta dos DBAs de autorizar no banco |
| Requisitos | ADR-05 (isolamento em 4 camadas) e RG-06 a RG-08 (validação do token e denylist, `10-nucleo`/`40-contratos`), estendidos às equipes consumidoras. Não há REQ-ID próprio: `[PRECISA CLAREZA]` se o ecossistema quiser um requisito formal |
| Numeração | Série local: ADR-01 a ADR-11 (congelados), ADR-12 (NEW-08), este é o ADR-13 |

**Resumo (Y-statement).** Os DBAs querem que o banco recuse ações não autorizadas. Mas o token é RS256, as chaves rodam pelo JWKS (o conjunto público de chaves) e a revogação vive no Redis. Diante disso, decidimos: **o serviço valida o JWT e repassa as claims ao banco por transação** (`SET LOCAL` / `set_config(..., true)`), e **o banco aplica RLS por tenant**. Descartamos a alternativa de o banco validar o token sozinho. Ganhamos isolamento por tenant garantido pelo banco sem duplicar criptografia nem regras. Em troca, aceitamos que a revogação continue offline (até 15 min) e que as permissões finas fiquem no serviço. **RLS** (*Row-Level Security*) é o filtro de linhas do PostgreSQL.

## Contexto e forças

- Os DBAs propuseram que o serviço enviasse ao banco a requisição do usuário junto com o bearer emitido pelo Identity, e que o banco decidisse se a ação pode acontecer.
- O token é um JWT RS256 assinado pelo Identity, com chave publicada em `/.well-known/jwks.json` e trocada por rotação. A revogação (logout, suspensão, bloqueio de tenant) fica na denylist do Redis, que só o Identity consulta (RG-06 a RG-08).
- O PostgreSQL e o RDS não trazem verificação de assinatura RS256 nem cliente HTTP para buscar o JWKS. Extensões para isso não fazem parte do conjunto suportado do RDS `[PREMISSA: confirmar com os DBAs se houver dúvida]`.
- O Identity já resolve o mesmo problema dentro de casa: o middleware valida o token, e o `RlsConnectionInterceptor` repassa ao banco `app.allowed_tenants`, `app.write_tenants` e `app.auth_flow` com `SET ROLE identity_app`, com políticas `FORCE ROW LEVEL SECURITY` (ADR-05, camada 4).
- Os serviços usam pool de conexões. Variável de **sessão** que não for limpa passa de um pedido para o outro.

## Decisão

**Variante B.**
1. Cada serviço valida o JWT localmente: assinatura RS256 com o JWKS em cache, `iss`, `aud` e `exp` (os SDKs de `Docs/sdks/` já fazem isso).
2. Para cada transação, o serviço abre `BEGIN`, troca para a role da aplicação com `SET LOCAL ROLE` e grava as claims em variáveis da transação com `set_config('app.*', valor, true)`. O contrato de nomes está no guia `Docs/Guia-RLS-Contexto-Banco.md`.
3. O banco aplica RLS por `tenant_id`/`allowed_tenants`, com `ENABLE` e `FORCE ROW LEVEL SECURITY`, numa role **sem `BYPASSRLS`**, usando `current_setting('app.*', true)`. Contexto ausente nega o acesso.
4. O banco **não** recebe o token cru, **não** valida JWT e **não** replica o RBAC (controle de acesso por papéis). Permissões finas (`permissions`, `roles`, `active_scope`) continuam no serviço.

O padrão é **por transação** (`LOCAL`), não por sessão, para outras equipes. O Identity grava por sessão a cada abertura de conexão e conta com a limpeza padrão do pool do Npgsql; isso continua valendo só para ele e fica registrado aqui como diferença conhecida.

## Alternativa descartada e por quê

- **Variante A: o banco valida o JWT sozinho.**
  - O PostgreSQL/RDS não verifica RS256 nativamente.
  - O banco não tem como acompanhar a rotação do JWKS.
  - Não enxerga a denylist do Redis: aceitaria tokens revogados do mesmo jeito que a validação offline, então não ganha nada em revogação.
  - Exigiria extensões fora do suportado ou funções caseiras de criptografia.
  - O token cru passaria a aparecer em logs e em `pg_stat_activity`.
- **Só autorização no serviço, sem RLS:** é o estado de hoje nas outras equipes. Um bug de filtro (esquecer o `WHERE tenant_id`) vaza dados de outro tenant sem nenhuma barreira no banco. É justamente o que os DBAs querem evitar.
- **Variáveis por sessão (`set_config(..., false)`) sem garantia de limpeza:** se a conexão voltar ao pool com o contexto de um tenant, o próximo pedido herda esse contexto e vê dados alheios.

## Consequências

**Melhora**
- O isolamento por tenant passa a ser garantido também pelo banco, como os DBAs pediram.
- É o mesmo modelo já testado no Identity (matriz de isolamento I01 a I32).
- Não há criptografia nem chaves no banco.
- O contrato de variáveis é único para todas as equipes.

**Piora ou custa**
- **A revogação continua offline.** Logout, suspensão e bloqueio de tenant só valem nos outros serviços quando o token expira, em até 15 min (`exp = iat + 900`).
- Quem precisa de efeito imediato numa operação sensível consulta `POST /api/v1/auth/introspect`, que lê a denylist. Isso deve ser feito **pontualmente, nunca a cada requisição**, o que estende a diretriz "só diagnóstico" da D-ECO-10 apenas para esse uso.
- As permissões finas continuam no serviço: a RLS só garante o tenant.
- Cada serviço precisa envolver os acessos em transação e gravar o contexto em toda transação. Esquecer isso nega o acesso (falha fechada) em vez de vazar.
- Os DBAs passam a manter uma role da aplicação, as políticas e `FORCE` em cada tabela com `tenant_id`.

---

## Rastreabilidade

- **Consome:** ADR-05; RG-06 a RG-08; D-ECO-03 (validação RS256 e JWKS), D-ECO-04 (claims), D-ECO-06 (role e RLS), D-ECO-10 (introspect).
- **Emite:** ADR-13 e o contrato de variáveis `app.*` do guia `Docs/Guia-RLS-Contexto-Banco.md`.
- **Supersede:** nenhum.

## Constitution check

O projeto não tem `constitution.md`. A decisão segue o ADR-05 e não altera nenhum dos 23 arquivos do `spec.sha256`. A única tensão é o uso pontual do introspect, declarado acima em relação à D-ECO-10.

## Próximo passo

Não precisa de TDD no Identity: nada muda no código dele. Cada equipe aplica o guia no próprio serviço, e os DBAs aplicam o modelo de role e de políticas no schema de cada domínio.
