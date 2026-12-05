"""
Validação offline (RS256 + JWKS) dos access tokens do Identity-Service para FastAPI.
Copie este arquivo para o seu serviço. Dependências: fastapi, PyJWT, cryptography.

    from b2b_auth_fastapi import install, current_user, require_permission, require_scope, AuthContext
    app = FastAPI(); install(app)                      # registra o handler RFC 9457
    @app.get("/ofertas")
    def listar(ctx: AuthContext = Depends(require_permission("fornecimento:publicar"))): ...

Contexto no banco (RLS por tenant, ver Docs/Guia-RLS-Contexto-Banco.md): `db_context(ctx, role="dominio_app")` devolve os
comandos `SET LOCAL ROLE` e `set_config(..., true)` parametrizados; veja o exemplo na própria função.
"""
import os
import re
import uuid
from dataclasses import dataclass
from typing import Optional

import jwt
from fastapi import Depends, FastAPI, Request
from fastapi.responses import JSONResponse

BASE_URL = os.getenv("IDENTITY_BASE_URL", "https://identity.matheus-alves.dev").rstrip("/")
ISSUER, AUDIENCE, LEEWAY_S = "identity-service", "b2b-platform", 60
ERROR_TYPE_BASE = "https://identity.b2b.local/errors/"  # mesmo prefixo de `type` usado pelo Identity-Service
TITLES = {
    "ERR-AUTH-002": "Token de acesso ausente, inválido, expirado ou revogado",
    "ERR-CTX-007": "Violação de isolamento de contexto ou permissão insuficiente",
}

# Cache em memória de 1h (igual ao max-age do JWKS). Para um `kid` desconhecido o
# PyJWKClient refaz o download uma vez antes de falhar — cobre a rotação de chaves.
_jwks = jwt.PyJWKClient(f"{BASE_URL}/.well-known/jwks.json", cache_keys=True, cache_jwk_set=True, lifespan=3600)


class B2bAuthError(Exception):
    """401 -> ERR-AUTH-002 (token ausente/inválido/expirado); 403 -> ERR-CTX-007 (permissão/escopo/contexto)."""

    def __init__(self, status: int, detail: str):
        self.status, self.detail = status, detail
        self.code = "ERR-AUTH-002" if status == 401 else "ERR-CTX-007"


@dataclass(frozen=True)
class AuthContext:
    user_id: str                 # sub
    jti: str
    platform_role: str           # NONE | SUPPORT_AGENT | PLATFORM_ADMIN
    view_mode: str               # NONE | SINGLE | MACRO_GROUP
    group_id: Optional[str]
    tenant_id: Optional[str]     # None em NONE e MACRO_GROUP
    allowed_tenants: list[str]
    active_scope: Optional[str]  # BUYER | SUPPLIER | CARRIER | TENANT_ADMIN | None
    roles: list[str]
    permissions: list[str]
    family_id: Optional[str]     # fid — ausente em tokens de impersonation
    actor: Optional[dict]        # act = {"sub", "ticket_id"} — só em impersonation (RFC 8693)
    token_use: str = "user"      # "service" em token de serviço (Client Credentials); ausente no token = "user"


def verify_token(token: str, allow_pre_context: bool = False) -> AuthContext:
    """Valida assinatura, iss, aud, exp e devolve o contexto tipado. Lança B2bAuthError."""
    try:
        if jwt.get_unverified_header(token).get("typ") != "JWT":
            raise jwt.InvalidTokenError("typ")
        key = _jwks.get_signing_key_from_jwt(token).key
        c = jwt.decode(token, key, algorithms=["RS256"], issuer=ISSUER, audience=AUDIENCE, leeway=LEEWAY_S,
                       options={"require": ["exp", "iat", "iss", "aud", "sub", "jti", "view_mode"]})
    except jwt.PyJWTError as e:
        # ponytail: JWKS fora do ar também cai aqui como 401; separar em 503 se isso incomodar.
        raise B2bAuthError(401, "Token ausente, inválido ou expirado") from e
    # Token pré-contexto (logo após o login, antes do switch-context): não serve para negócio.
    if c["view_mode"] == "NONE" and not allow_pre_context:
        raise B2bAuthError(403, "Token sem contexto ativo: chame /api/v1/auth/switch-context")
    return AuthContext(
        user_id=c["sub"], jti=c["jti"], platform_role=c.get("platform_role", "NONE"), view_mode=c["view_mode"],
        group_id=c.get("group_id"), tenant_id=c.get("tenant_id"), allowed_tenants=c.get("allowed_tenants") or [],
        active_scope=c.get("active_scope"), roles=c.get("roles") or [], permissions=c.get("permissions") or [],
        family_id=c.get("fid"), actor=c.get("act"), token_use=c.get("token_use") or "user")


def current_user(allow_pre_context: bool = False):
    """Dependency: lê `Authorization: Bearer <token>` e devolve o AuthContext."""
    def dep(request: Request) -> AuthContext:
        scheme, _, token = request.headers.get("authorization", "").partition(" ")
        if scheme.lower() != "bearer" or not token.strip():
            raise B2bAuthError(401, "Cabeçalho Authorization: Bearer ausente")
        return verify_token(token.strip(), allow_pre_context)
    return dep


def require_permission(*permissions: str):
    """Exige TODAS as permissões informadas (formato `<recurso>:<acao>`)."""
    def dep(ctx: AuthContext = Depends(current_user())) -> AuthContext:
        missing = [p for p in permissions if p not in ctx.permissions]
        if missing:
            raise B2bAuthError(403, f"Permissão ausente: {', '.join(missing)}")
        return ctx
    return dep


def require_scope(*scopes: str):
    """Exige que o escopo ativo seja um dos informados (ex.: require_scope("SUPPLIER", "CARRIER"))."""
    def dep(ctx: AuthContext = Depends(current_user())) -> AuthContext:
        if ctx.active_scope not in scopes:
            raise B2bAuthError(403, f"Escopo ativo '{ctx.active_scope}' não autorizado")
        return ctx
    return dep


# --- Contexto do usuário no banco (RLS por tenant) -------------------------------------------------------------
# Contrato: Docs/Guia-RLS-Contexto-Banco.md. Só recebe o contexto JÁ VALIDADO por verify_token (nunca o token cru).
_UUID_RE = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")
_ROLE_RE = re.compile(r"^[A-Za-z_][A-Za-z0-9_]{0,62}$")
_DB_SETTINGS = ("app.user_id", "app.tenant_id", "app.allowed_tenants", "app.group_id", "app.view_mode",
                "app.active_scope", "app.token_use", "app.actor_user_id")
MAX_ALLOWED_TENANTS = 50  # teto de allowed_tenants em MACRO_GROUP


@dataclass(frozen=True)
class DbContext:
    """Comandos para abrir a transação com o contexto do usuário. Valores só em `params`, nunca dentro do SQL."""
    set_role_sql: str       # SET LOCAL ROLE "<role>" (nome validado: identificador não aceita parâmetro)
    params: tuple[str, ...]  # 8 valores, na ordem de _DB_SETTINGS (texto; '' quando ausente)

    def set_config_sql(self, style: str = "dollar") -> str:
        """`dollar` ($1..$8: asyncpg) ou `format` (%s: psycopg). Os nomes das variáveis são constantes fixas."""
        ph = [f"${i + 1}" if style == "dollar" else "%s" for i in range(len(_DB_SETTINGS))]
        return "SELECT " + ", ".join(f"set_config('{n}', {p}, true)" for n, p in zip(_DB_SETTINGS, ph))


def _uuid(value: Optional[str], name: str) -> str:
    if value is None:
        return ""
    v = str(value).lower()
    if not _UUID_RE.match(v):
        raise ValueError(f"{name} não é um UUID válido")  # valor do token nunca vai para o SQL sem validar
    return v


def db_context(ctx: AuthContext, role: str) -> DbContext:
    """
    Monta o que a transação precisa: `SET LOCAL ROLE` + `set_config(..., true)` (local à transação) para
    app.user_id, app.tenant_id, app.allowed_tenants (UUIDs minúsculos unidos por vírgula, sem espaços),
    app.group_id, app.view_mode, app.active_scope, app.token_use ('user' ou 'service') e app.actor_user_id
    (act.sub em impersonation, só para auditoria). Em MACRO_GROUP o tenant_id fica '' e o filtro é allowed_tenants.

        # asyncpg                                        # psycopg 3 (async)
        d = db_context(ctx, "dominio_app")               d = db_context(ctx, "dominio_app")
        async with conn.transaction():                   async with conn.transaction():
            await conn.execute(d.set_role_sql)               await conn.execute(d.set_role_sql)
            await conn.execute(d.set_config_sql(), *d.params)  await conn.execute(d.set_config_sql("format"), d.params)
            rows = await conn.fetch("SELECT ...")             rows = await (await conn.execute("SELECT ...")).fetchall()
        # ao sair do `transaction()` a role e as variáveis voltam ao estado anterior (COMMIT ou ROLLBACK)
    """
    if not _ROLE_RE.match(role):
        raise ValueError("nome de role inválido")
    allowed = [_uuid(t, "allowed_tenants") for t in ctx.allowed_tenants]
    if len(allowed) > MAX_ALLOWED_TENANTS:
        raise ValueError(f"allowed_tenants excede {MAX_ALLOWED_TENANTS}")
    params = (_uuid(ctx.user_id, "sub"), _uuid(ctx.tenant_id, "tenant_id"), ",".join(allowed),
              _uuid(ctx.group_id, "group_id"), ctx.view_mode, ctx.active_scope or "",
              "service" if ctx.token_use == "service" else "user",
              _uuid((ctx.actor or {}).get("sub"), "act.sub"))
    return DbContext(f'SET LOCAL ROLE "{role}"', params)


def _correlation_id(request: Request) -> str:
    """Propaga X-Correlation-Id se for um UUID válido; senão gera um novo."""
    try:
        return str(uuid.UUID(request.headers.get("x-correlation-id", "")))
    except ValueError:
        return str(uuid.uuid4())


def install(app: FastAPI) -> None:
    """Registra o handler que converte B2bAuthError em application/problem+json (RFC 9457)."""
    @app.exception_handler(B2bAuthError)
    async def _handler(request: Request, exc: B2bAuthError) -> JSONResponse:
        cid = _correlation_id(request)
        headers = {"X-Correlation-Id": cid}
        if exc.status == 401:
            headers["WWW-Authenticate"] = 'Bearer error="invalid_token"'
        return JSONResponse(status_code=exc.status, media_type="application/problem+json", headers=headers, content={
            "type": ERROR_TYPE_BASE + exc.code, "title": TITLES[exc.code], "status": exc.status,
            "code": exc.code, "detail": exc.detail, "correlation_id": cid})


if __name__ == "__main__":  # autoteste: `python b2b_auth_fastapi.py` (sem rede; chave RSA gerada na hora)
    import time
    from types import SimpleNamespace
    from cryptography.hazmat.primitives.asymmetric import rsa

    priv = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    _jwks.get_signing_key_from_jwt = lambda _t: SimpleNamespace(key=priv.public_key())  # type: ignore[method-assign]

    def mint(**over):
        now = int(time.time())
        claims = {"jti": "j1", "sub": "u1", "iat": now, "exp": now + 900, "iss": ISSUER, "aud": AUDIENCE,
                  "platform_role": "NONE", "view_mode": "SINGLE", "group_id": "g1", "tenant_id": "t1",
                  "allowed_tenants": ["t1"], "active_scope": "BUYER", "roles": [], "permissions": ["a:b:c"],
                  "fid": "f1"} | over
        return jwt.encode(claims, priv, algorithm="RS256", headers={"kid": "key-2026-01"})

    def status_of(token, **kw):
        try:
            verify_token(token, **kw)
            return 200
        except B2bAuthError as e:
            return e.status

    assert verify_token(mint()).permissions == ["a:b:c"]
    assert status_of(mint(exp=int(time.time()) - 30)) == 200      # dentro da tolerância de 60s
    assert status_of(mint(exp=int(time.time()) - 120)) == 401     # expirado
    assert status_of(mint(aud="outro")) == 401 and status_of(mint(iss="outro")) == 401
    assert status_of(jwt.encode({"sub": "u1"}, "x" * 32, algorithm="HS256")) == 401  # HS256 nunca é aceito
    assert status_of(mint(view_mode="NONE")) == 403 and status_of(mint(view_mode="NONE"), allow_pre_context=True) == 200

    # --- db_context ---
    U, T1, T2, G = ("00000000-0000-7000-8000-00000000000%d" % i for i in (1, 2, 3, 4))
    single = verify_token(mint(sub=U, tenant_id=T1, allowed_tenants=[T1.upper()], group_id=G))
    d = db_context(single, "dominio_app")
    assert d.set_role_sql == 'SET LOCAL ROLE "dominio_app"'
    assert d.params == (U, T1, T1, G, "SINGLE", "BUYER", "user", "")        # UUID em minúsculas
    assert d.set_config_sql().count("$") == 8 and d.set_config_sql("format").count("%s") == 8
    assert "set_config('app.allowed_tenants', $3, true)" in d.set_config_sql() and T1 not in d.set_config_sql()
    macro = db_context(verify_token(mint(sub=U, view_mode="MACRO_GROUP", tenant_id=None, allowed_tenants=[T1, T2],
                                         group_id=G, active_scope="BUYER")), "dominio_app")
    assert macro.params[1] == "" and macro.params[2] == f"{T1},{T2}" and macro.params[4] == "MACRO_GROUP"
    svc = db_context(verify_token(mint(sub=U, token_use="service", tenant_id=T1, allowed_tenants=[T1], group_id=G)), "r")
    assert svc.params[6] == "service" and svc.params[7] == ""
    imp = db_context(verify_token(mint(sub=U, tenant_id=T1, allowed_tenants=[T1], group_id=G, act={"sub": T2, "ticket_id": "SUP-1"})), "r")
    assert imp.params[0] == U and imp.params[7] == T2                         # usuário atendido + agente (auditoria)
    pre = db_context(verify_token(mint(sub=U, view_mode="NONE", tenant_id=None, allowed_tenants=[], group_id=None,
                                       active_scope=None), allow_pre_context=True), "r")
    assert pre.params[1:4] == ("", "", "") and pre.params[4] == "NONE"        # sem tenant: as políticas negam
    for bad_role in ('x"; DROP TABLE t; --', "a b", "", "1abc", "x" * 64):
        try:
            db_context(single, bad_role)
            raise AssertionError("role inválida aceita")
        except ValueError:
            pass
    for bad in (dict(allowed_tenants=["t1"]), dict(allowed_tenants=[T1 + "'; --"]), dict(tenant_id="1' OR '1'='1"),
                dict(allowed_tenants=[T1] * 51)):
        try:
            db_context(verify_token(mint(sub=U, group_id=G, **{"tenant_id": T1, "allowed_tenants": [T1]} | bad)), "r")
            raise AssertionError("valor inválido aceito")
        except ValueError:
            pass
    print("ok")
