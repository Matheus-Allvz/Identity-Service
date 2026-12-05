# Guia: RLS no banco com o contexto do token do Identity

Para os DBAs e as equipes dos microsserviços do Portal B2B. Decisão registrada no ADR-13 (`.aracne/spec/adrs/adr-13-rls-claims-propagadas.md`).

**RLS** (*Row-Level Security*) é o filtro de linhas do PostgreSQL: cada consulta só enxerga e só grava as linhas que uma política permite.

## 1. Como funciona, em uma frase

**O serviço valida o token; o banco só aplica o filtro por tenant.** A cada transação, o serviço grava as claims já validadas em variáveis `app.*` e troca para a role da aplicação. As políticas RLS leem essas variáveis com `current_setting('app.*', true)`.

```text
cliente --Bearer JWT--> serviço (valida RS256 + iss + aud + exp pelo JWKS)
                          └─ BEGIN; SET LOCAL ROLE <role_app>; set_config('app.*', ..., true); SQL...; COMMIT
                                                        └─> PostgreSQL aplica RLS por tenant
```

## 2. Contrato: claims do token → variáveis da transação

Todas são gravadas com `set_config(nome, valor, true)`. O `true` torna a variável **local da transação**. Os valores vão como texto; UUIDs em minúsculas, no formato padrão com hífens.

| Variável | Origem no token | Valor quando ausente | Uso típico na política |
|---|---|---|---|
| `app.user_id` | `sub` | — (sempre presente) | Dono do registro, auditoria |
| `app.tenant_id` | `tenant_id` | `''` (em `MACRO_GROUP` e `NONE`) | Gravação no tenant ativo |
| `app.allowed_tenants` | `allowed_tenants`, unido por vírgula sem espaços | `''` | **Filtro principal de leitura e escrita** |
| `app.group_id` | `group_id` | `''` | Dados do grupo econômico |
| `app.view_mode` | `view_mode` (`NONE`, `SINGLE`, `MACRO_GROUP`) | — | Regras de agregação |
| `app.active_scope` | `active_scope` (`BUYER`, `SUPPLIER`, `CARRIER`, `TENANT_ADMIN`) | `''` | Restrição por escopo, se precisar |
| `app.token_use` | `token_use` | `'user'` (a claim só existe em token de serviço) | Distinguir pessoa de serviço |
| `app.actor_user_id` *(opcional)* | `act.sub` | `''` | Só em impersonation, para auditoria |

### Casos especiais

- **`SINGLE`:** `allowed_tenants` = `[tenant_id]`. Filtre por `app.allowed_tenants` e use `app.tenant_id` para gravar.
- **`MACRO_GROUP`:** `tenant_id` é `null` e `allowed_tenants` tem de 1 a 50 tenants do grupo. **Sempre filtre por `app.allowed_tenants`**, nunca por `app.tenant_id`, que fica vazio. Se a gravação precisar de um tenant único, o serviço escolhe e valida que ele está na lista.
- **`NONE` (token antes de escolher o contexto):** sem tenant. Com as políticas abaixo, o acesso a dados de tenant é negado, e esse é o comportamento esperado.
- **Token de serviço (`token_use = service`):** não há pessoa. O `sub` é o id da conta de serviço, e `allowed_tenants` = `[tenant_id]` da conta. Grave `app.user_id = sub` e `app.token_use = 'service'`. Políticas que exigem uma pessoa (por exemplo, "só o autor edita") devem checar `current_setting('app.token_use', true) <> 'service'`.
- **Impersonation (`act` presente):** o token já carrega o contexto do usuário atendido. As políticas usam as mesmas variáveis; `app.user_id` é o usuário atendido, e o agente de suporte vai, se quiser, em `app.actor_user_id`, só para auditoria. Não dê ao agente mais acesso do que o do usuário.

## 3. Modelo de role (para os DBAs)

Use três papéis: o **dono das tabelas** (o usuário de DDL), a **role da aplicação** (`NOLOGIN`, sujeita à RLS) e o **usuário de runtime** do serviço (`LOGIN`, que só consegue `SET ROLE` para a role da aplicação). Troque `dominio` e os nomes pelos do seu schema.

```sql
-- Role da aplicação: sem login e SEM BYPASSRLS.
DO $$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dominio_app') THEN
    CREATE ROLE dominio_app NOLOGIN NOBYPASSRLS;
  END IF;
END $$;

GRANT USAGE ON SCHEMA dominio TO dominio_app;
GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA dominio TO dominio_app;   -- DELETE só se o domínio apagar linhas
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA dominio TO dominio_app;

-- O usuário de runtime do serviço pode assumir a role da aplicação.
GRANT dominio_app TO svc_dominio;
```

Regras:
- **Nenhuma** das roles usadas em runtime pode ter `BYPASSRLS` nem ser superusuária.
- O usuário de runtime **não** deve ser dono das tabelas.
- Se o schema ganhar tabelas depois, repita o `GRANT` ou use `ALTER DEFAULT PRIVILEGES FOR ROLE <dono> IN SCHEMA dominio GRANT ... TO dominio_app`.

## 4. Modelo de políticas RLS

Para cada tabela com `tenant_id`:

```sql
ALTER TABLE dominio.pedido ENABLE ROW LEVEL SECURITY;
ALTER TABLE dominio.pedido FORCE ROW LEVEL SECURITY;   -- vale até para o dono da tabela

CREATE POLICY p_pedido_tenant ON dominio.pedido
  USING (
    tenant_id = ANY (string_to_array(nullif(current_setting('app.allowed_tenants', true), ''), ',')::uuid[])
  )
  WITH CHECK (
    tenant_id = ANY (string_to_array(nullif(current_setting('app.allowed_tenants', true), ''), ',')::uuid[])
  );
```

- `current_setting(..., true)` devolve `NULL` em vez de erro quando a variável não existe. Com o `nullif(..., '')`, contexto ausente ou vazio vira `NULL`, e a condição dá **falso**: **o acesso é negado**.
- `USING` filtra leitura, `UPDATE` e `DELETE`; `WITH CHECK` filtra o que é gravado. Um `UPDATE` que tente mover a linha para outro tenant é recusado.
- Para dados do grupo inteiro, use a mesma forma com `group_id = nullif(current_setting('app.group_id', true), '')::uuid`.
- Se o `INSERT ... RETURNING` falhar com `42501` mesmo com o tenant certo, confira se o `USING` também aceita a linha nova: o `RETURNING` exige que ela passe no `USING`.

## 5. Padrão obrigatório de transação

```sql
BEGIN;
SET LOCAL ROLE dominio_app;
SELECT set_config('app.user_id',         $1, true),
       set_config('app.tenant_id',       $2, true),
       set_config('app.allowed_tenants', $3, true),
       set_config('app.group_id',        $4, true),
       set_config('app.view_mode',       $5, true),
       set_config('app.active_scope',    $6, true),
       set_config('app.token_use',       $7, true);
-- ... consultas e gravações do pedido ...
COMMIT;   -- ou ROLLBACK: nos dois casos, a role e as variáveis voltam ao estado anterior
```

**Por que por transação, e não por sessão.** As conexões ficam num pool e são reaproveitadas entre pedidos de usuários diferentes. Com `SET ROLE` e `set_config(..., false)` (sessão), o contexto do tenant A continua na conexão quando ela volta ao pool. O próximo pedido, de um usuário do tenant B, pode herdá-lo e **ver os dados de A**: basta o serviço esquecer de limpar ou cair no meio do pedido. Com `LOCAL`/`true`, o PostgreSQL desfaz tudo no fim da transação, aconteça o que acontecer. Esse padrão também funciona atrás de PgBouncer em modo *transaction*.

Cuidados:
- Fora de um `BEGIN`, um `set_config(..., true)` vale só para aquele comando. Por isso, o serviço tem de abrir a transação antes.
- Passe os valores como **parâmetros**, nunca concatenados na string SQL.
- Grave o contexto em **toda** transação, inclusive nas de leitura.

## 6. O que o banco NÃO deve fazer

- **Validar o JWT.** O PostgreSQL/RDS não verifica RS256, não acompanha a rotação do JWKS e não vê a denylist. Essa validação é do serviço (SDKs em `Docs/sdks/`).
- **Receber o token cru.** Não grave o bearer em variável, tabela ou log: ele apareceria em `pg_stat_activity` e nos logs do banco.
- **Replicar o RBAC inteiro.** `permissions`, `roles` e as regras de negócio ficam no serviço. A RLS garante o tenant (e, se precisar, o grupo e o escopo), não cada permissão.

## 7. Como conferir

**Estrutura:**

```sql
-- RLS ligada e forçada nas tabelas do schema
SELECT relname, relrowsecurity, relforcerowsecurity
  FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
 WHERE n.nspname = 'dominio' AND c.relkind = 'r';

-- Políticas existentes
SELECT tablename, policyname, cmd, qual, with_check FROM pg_policies WHERE schemaname = 'dominio';

-- Nenhuma role de runtime com BYPASSRLS; o usuário de runtime é membro da role da aplicação
SELECT rolname, rolbypassrls, rolsuper FROM pg_roles WHERE rolname IN ('dominio_app', 'svc_dominio');
SELECT pg_has_role('svc_dominio', 'dominio_app', 'MEMBER');   -- esperado: true
```

**Teste de dois tenants** (rode como `svc_dominio`; troque `<A>` e `<B>` por UUIDs de dois tenants com dados):

```sql
-- 1. Contexto do tenant A: só enxerga A
BEGIN;
SET LOCAL ROLE dominio_app;
SELECT set_config('app.allowed_tenants', '<A>', true);
SELECT count(*) FILTER (WHERE tenant_id = '<A>') AS de_a,
       count(*) FILTER (WHERE tenant_id = '<B>') AS de_b      -- esperado: de_b = 0
  FROM dominio.pedido;
-- 2. Gravar no tenant B com contexto de A: esperado ERRO 42501 (violates row-level security policy)
INSERT INTO dominio.pedido (id, tenant_id /*, ... */) VALUES (gen_random_uuid(), '<B>' /*, ... */);
ROLLBACK;

-- 3. Sem contexto: esperado 0 linhas
BEGIN;
SET LOCAL ROLE dominio_app;
SELECT count(*) FROM dominio.pedido;
ROLLBACK;

-- 4. Depois do COMMIT/ROLLBACK, a variável não sobrevive na conexão: esperado NULL ou ''
SELECT current_setting('app.allowed_tenants', true);
```

## 8. Revogação e referências

- A validação no serviço é offline. Logout, suspensão de usuário e bloqueio de tenant só passam a valer quando o token expira, em **até 15 minutos**.
- Para uma operação sensível que precise de efeito imediato, o serviço pode consultar **pontualmente** `POST /api/v1/auth/introspect`, que lê a denylist. **Nunca a cada requisição** (ADR-13; D-ECO-10).
- **JWKS:** `GET /.well-known/jwks.json` no Identity-Service (chaves públicas RS256; faça cache e respeite o `kid`).
- **SDKs de validação:** [`Docs/sdks/`](sdks/README.md) (C#, Python, TypeScript e Go).
- **Claims e escopos:** `Docs/Alinhamento-Ecossistema-B2B.md`, §3.3 (D-ECO-03), §3.4 (D-ECO-04) e §3.6 (D-ECO-06).
- **Introspect:** `Docs/Alinhamento-Ecossistema-B2B.md`, §3.10 (D-ECO-10).
