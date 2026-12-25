#!/usr/bin/env bash
# Confere o senha-em-yaml.regex, que o hook e o secret-scan.yml usam, e o hook em um commit grande. Os valores são inventados.
set -euo pipefail
cd "$(dirname "$0")"
falhou=0

while IFS= read -r linha; do
  grep -qiE -f senha-em-yaml.regex <<<"$linha" || { echo "devia barrar: $linha"; falhou=1; }
done <<'BARRA'
POSTGRES_PASSWORD: valor
  "POSTGRES_PASSWORD": "valor"
  - POSTGRES_PASSWORD=valor
  environment: { POSTGRES_USER: x, POSTGRES_PASSWORD: 'valor' }
  POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:-valor}
  POSTGRES_PASSWORD: ${POSTGRES_PASSWORD-valor}
  DB_CONNECTION_STRING: Host=x;Password=valor
  JWT_RSA_PRIVATE_KEY_PEM: |
  MFA_ENCRYPTION_KEY: MTIzNDU2Nzg=
  token: ghp_ExemploExemploExemploExemploExemplo12
  GH: "github_pat_ExemploExemploExemplo_ExemploExemplo"
  apikey: valor-longo
  "api-key": "valor-longo"
  MYSQL_PWD: valor
  CONEXAO: Host=x;Pwd=valor
  autorizacao: Bearer eyJhbGciOiJub25lIn0.eyJzdWIiOiJleGVtcGxvIn0.
  RESEND_API_KEY: re_valorlongo
  PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH: $$argon2id$$v=19
  DATABASE_URL: postgres://usuario:valor@host/banco
  REDIS_URL: redis://:valor@host:6379
  AWS: AKIAABCDEFGHIJKLMNOP
BARRA

while IFS= read -r linha; do
  if grep -qiE -f senha-em-yaml.regex <<<"$linha"; then echo "não devia barrar: $linha"; falhou=1; fi
done <<'PASSA'
  POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:?rode o deploy-pessoal.sh}
  POSTGRES_PASSWORD: "${POSTGRES_PASSWORD}"
  POSTGRES_PASSWORD:
  RESEND_API_KEY: ""
  RESEND_API_KEY: ${RESEND_API_KEY:-}
  DB_CONNECTION_STRING: Host=x;Password=${DB_PASSWORD};Timeout=5
  POSTGRES_PASSWORD_FILE: /run/secrets/senha
  PASSWORD_RESET_ENABLED: "true"
  IDENTITY_URL: http://identity:8080
  id-token: write
  token: ${{ github.token }}
  primary_key: id
  cache_key: v1
  api-key: ${API_KEY}
  MYSQL_PWD: ${MYSQL_PWD:?}
  working-directory: ./src
  token: ${{ secrets.GITHUB_TOKEN }}
PASSA

# A chave vem antes de centenas de KB: o hook tem de ler tudo e barrar. Montada aqui, para este arquivo não ser barrado.
hook="$PWD/pre-commit"
repo="$(mktemp -d)"
cd "$repo"
git init -q .
seq 60000 >b.txt
git -c core.safecrlf=false add b.txt
bash "$hook" >/dev/null || { echo "o hook barrou um commit grande sem chave"; falhou=1; }
printf -- '-----BEGIN %s KEY-----\n' 'RSA PRIVATE' >a.txt
git -c core.safecrlf=false add a.txt
! bash "$hook" >/dev/null || { echo "o hook deixou passar uma chave em um commit grande"; falhou=1; }
cd / && rm -rf -- "${repo:?}"

[ "$falhou" = 0 ] && echo "senha-em-yaml.regex e hook: ok"
exit "$falhou"
