# SDKs de validação de token (drop-in)

Arquivos únicos para copiar para o seu microsserviço e validar **offline** (RS256 + JWKS) os access tokens
emitidos pelo Identity-Service. Não há pacote publicado: copie o arquivo e instale as dependências.

| Arquivo | Stack | Dependências |
|---|---|---|
| `b2b_auth_fastapi.py` | Python / FastAPI | `pip install fastapi "pyjwt[crypto]"` |
| `B2bAuthMiddleware.cs` | ASP.NET Core (.NET 8+) | `dotnet add package Microsoft.AspNetCore.Authentication.JwtBearer` |
| `auth-middleware.ts` | Node / Express | `npm install express jose` |
| `jwt_validator.go` | Go `net/http` (Go 1.21+) | `go get github.com/golang-jwt/jwt/v5` |

Configuração: variável de ambiente `IDENTITY_BASE_URL` (padrão `https://identity.matheus-alves.dev`).
As chaves vêm de `{IDENTITY_BASE_URL}/.well-known/jwks.json`, ficam em cache por 1h e são baixadas de novo
quando aparece um `kid` desconhecido (rotação de chaves).

## O que é validado

Assinatura RS256 (nenhum outro algoritmo é aceito), `typ = JWT`, `iss = identity-service`,
`aud = b2b-platform`, `exp` (tokens duram 900s; tolerância de relógio de 60s).
Token com `view_mode = NONE` (pré-contexto, emitido no login antes do `switch-context`) é recusado com **403**
por padrão; há uma flag de opt-out (`allow_pre_context` / `allowPreContext`) para as raras rotas que o aceitam.

## Uso

**Python (FastAPI)**

```python
from b2b_auth_fastapi import AuthContext, install, require_permission, require_scope
app = FastAPI(); install(app)  # handler RFC 9457
@app.post("/ofertas", dependencies=[Depends(require_scope("SUPPLIER"))])
def criar(ctx: AuthContext = Depends(require_permission("fornecimento:publicar"))):
    return {"tenant": ctx.tenant_id, "user": ctx.user_id}
```

**C# (ASP.NET Core)**

```csharp
builder.Services.AddB2bAuth();            // ou AddB2bAuth("https://...", allowPreContext: true)
app.UseAuthentication(); app.UseAuthorization();
app.MapPost("/ofertas", (ClaimsPrincipal user) => user.ToB2bContext().TenantId)
   .RequireScope("SUPPLIER").RequirePermission("fornecimento:publicar");
// Controllers: [Authorize] aplica a política padrão; cheque User.ToB2bContext().Permissions na action.
```

**TypeScript (Express)**

```ts
import { authenticate, requirePermission, requireScope } from "./auth-middleware";
app.use(authenticate());                  // ou authenticate({ allowPreContext: true })
app.post("/ofertas", requireScope("SUPPLIER"), requirePermission("fornecimento:publicar"), (req, res) => {
  res.json({ tenant: req.auth!.tenantId, user: req.auth!.userId });
});
```

**Go (net/http)**

```go
auth := b2bauth.Authenticate(false)       // true = aceita token pré-contexto
h := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
	c := b2bauth.FromContext(r.Context()) // c.UserID(), c.TenantID, c.Permissions...
})
mux.Handle("/ofertas", auth(b2bauth.RequireScope("SUPPLIER")(b2bauth.RequirePermission("fornecimento:publicar")(h))))
```

`require_permission` exige **todas** as permissões informadas; `require_scope` aceita **qualquer um** dos escopos.

## Contexto no banco (RLS por tenant)

Cada SDK traz também uma função que, a partir do contexto **já validado** (nunca do token cru), devolve o que a
transação precisa para o PostgreSQL aplicar a RLS por tenant: `SET LOCAL ROLE "<role>"` e um `SELECT set_config(...)` com
8 variáveis `app.*` (`user_id`, `tenant_id`, `allowed_tenants`, `group_id`, `view_mode`, `active_scope`, `token_use`,
`actor_user_id`), todas com escopo de **transação** (`set_config(..., true)`). O contrato, o modelo de roles e de políticas
estão no [`Guia-RLS-Contexto-Banco.md`](../Guia-RLS-Contexto-Banco.md) (ADR-13).

| Stack | Função | Exemplo no código com o driver |
|---|---|---|
| Python | `db_context(ctx, role)` → `DbContext(set_role_sql, params)` + `set_config_sql("dollar" \| "format")` | asyncpg e psycopg 3 |
| C# | `ctx.ToDbContext(role)` → `B2bDbContext(SetRoleSql, SetConfigSql, Parameters)` | Npgsql |
| TypeScript | `dbContext(ctx, role)` → `{ setRoleSql, setConfigSql, params }` | node-postgres |
| Go | `claims.DBContext(role)` → `DBContext{SetRoleSQL, SetConfigSQL, Params}` | pgx |

```python
d = db_context(ctx, "dominio_app")                      # ctx = AuthContext já validado
async with conn.transaction():                          # asyncpg: a transação vem ANTES do SET LOCAL
    await conn.execute(d.set_role_sql)
    await conn.execute(d.set_config_sql(), *d.params)   # valores como parâmetros ($1..$8), nunca no texto do SQL
    rows = await conn.fetch("SELECT ...")               # a RLS filtra por allowed_tenants
```

Regras comuns às quatro implementações:

- **Só valores validados, só parâmetros.** UUIDs (`sub`, `tenant_id`, `group_id`, `allowed_tenants`, `act.sub`) são conferidos
  e gravados em minúsculas; um valor que não seja UUID levanta erro em vez de ir para o SQL. Os nomes das variáveis são
  constantes. O nome da **role** não aceita parâmetro no PostgreSQL: é validado (`^[A-Za-z_][A-Za-z0-9_]{0,62}$`) e vai
  entre aspas duplas; o valor deve vir de configuração do seu serviço, não de entrada de usuário.
- **`allowed_tenants`** vai como texto: UUIDs unidos por vírgula, sem espaços, no máximo 50 (mais que isso levanta erro,
  nunca trunca). Em `MACRO_GROUP`, `tenant_id` fica vazio e as políticas devem filtrar por `allowed_tenants`.
- **Token pré-contexto (`NONE`)**, se você o aceitou com a flag, gera contexto sem tenant: as políticas negam o acesso.
- **Token de serviço:** `token_use = "service"` (o contexto dos SDKs agora traz `token_use`/`tokenUse`/`TokenUse`/`TokenUse`,
  `"user"` quando a claim não existe). Políticas que exigem uma pessoa devem checar `app.token_use <> 'service'`.
- **Impersonation (`act`):** `app.user_id` é o usuário atendido (`sub`), o agente vai em `app.actor_user_id`, só para auditoria.
- **Abra a transação antes**, grave o contexto em **toda** transação (inclusive nas de leitura) e use o mesmo client/conexão
  até o `COMMIT`/`ROLLBACK`. Fora de uma transação o `LOCAL` não vale. O token cru nunca vai ao banco.

## Claims

| Claim | Tipo | Significado |
|---|---|---|
| `jti` | string | Identificador único do token |
| `sub` | UUID | Usuário autenticado |
| `iat` / `exp` | epoch (s) | Emissão / expiração (`exp = iat + 900`) |
| `iss` / `aud` | string | `identity-service` / `b2b-platform` |
| `platform_role` | string | `NONE` \| `SUPPORT_AGENT` \| `PLATFORM_ADMIN` |
| `view_mode` | string | `NONE` (pré-contexto) \| `SINGLE` (1 tenant) \| `MACRO_GROUP` (visão do grupo) |
| `group_id` | UUID \| null | Grupo econômico |
| `tenant_id` | UUID \| null | Tenant ativo; `null` em `NONE` e `MACRO_GROUP` |
| `allowed_tenants` | UUID[] | Tenants que o token alcança (`[tenant_id]` em `SINGLE`; 1 a 50 em `MACRO_GROUP`) |
| `active_scope` | string \| null | `BUYER` \| `SUPPLIER` \| `CARRIER` \| `TENANT_ADMIN` |
| `roles` | string[] | Papéis de negócio no escopo ativo |
| `permissions` | string[] | Permissões no formato `<recurso>:<acao>` |
| `fid` | UUID | Família da sessão (ausente em impersonation) |
| `act` | `{sub, ticket_id}` | Só em impersonation (RFC 8693): `act.sub` é o agente de suporte |
| `token_use` | string | `service` em tokens de serviço (Client Credentials); ausente em tokens de utilizador |
| `client_id` | string | Só em tokens de serviço: identificador da conta de serviço (o `sub` é o id dela) |

Tokens de serviço não têm `fid` nem `act`. Os helpers validam-nos como qualquer outro token; para tratar serviços de forma diferente, leia a claim `token_use` no payload.

Em visão `MACRO_GROUP`, filtre os dados por `allowed_tenants`, não por `tenant_id` (que é `null`).

## Respostas de erro

RFC 9457, `Content-Type: application/problem+json`, mesmo envelope do Identity-Service:

```json
{
  "type": "https://identity.b2b.local/errors/ERR-AUTH-002",
  "title": "Token de acesso ausente, inválido, expirado ou revogado",
  "status": 401,
  "code": "ERR-AUTH-002",
  "detail": "Token ausente, inválido ou expirado",
  "correlation_id": "0194eb82-7000-7000-8000-000000000001"
}
```

- **401 `ERR-AUTH-002`**: token ausente, inválido ou expirado.
- **403 `ERR-CTX-007`**: permissão, escopo ou contexto ativo insuficiente (inclui token pré-contexto).
- `X-Correlation-Id` recebido é propagado (cabeçalho e corpo) quando é um UUID válido; caso contrário é gerado um novo.

## Limites

- **A validação offline não enxerga a denylist do Redis.** Logout, suspensão de usuário ou de tenant e troca de
  contexto só passam a valer nos seus serviços quando o token expira — no pior caso, 15 minutos.
- `POST /api/v1/auth/introspect` existe para diagnóstico. A única outra exceção é a checagem **pontual** de uma
  operação sensível que precise da revogação imediata, porque ele lê a denylist (ADR-13). Não o chame a cada requisição.
- Se o JWKS estiver inacessível e não houver chave em cache, a resposta é 401 (não 503).
- Os helpers só autenticam e checam permissão/escopo. O isolamento dos dados por tenant continua sendo
  responsabilidade do seu serviço. Para levá-lo também ao banco (RLS por tenant com as claims já validadas),
  siga o [`Guia-RLS-Contexto-Banco.md`](../Guia-RLS-Contexto-Banco.md) (ADR-13).
- Verificado neste repositório: Python (autoteste `python b2b_auth_fastapi.py`, que cobre `db_context`) e C# (compilado
  com `--warnaserror` e exercitado em .NET 10, incluindo `ToDbContext`). Os arquivos TypeScript e Go ainda não foram
  compilados — rode `tsc --noEmit` e `gofmt -l . && go vet ./...` ao copiá-los. A lógica de `dbContext` do TypeScript foi
  exercitada à parte, sem os tipos do `express`/`jose`; o `DBContext` do Go só foi revisado contra o contrato.
