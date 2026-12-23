#!/usr/bin/env bash
# Backup e restauração da edição pessoal. Ver pessoal/RUNBOOK.md.
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
. pessoal/comum.sh
umask 077
PASTA="$BASE/backups"
GUARDAR=14

uso() {
  cat >&2 <<'FIM'
uso: backup-pessoal.sh banco               grava o dump, testa a restauração e guarda os 14 últimos
     backup-pessoal.sh testar <dump>       restaura em um Postgres descartável; não toca no banco em uso
     backup-pessoal.sh restaurar <dump>    troca o banco em uso pelo do dump; o atual fica guardado com outro nome
     backup-pessoal.sh config              grava os segredos cifrados com uma senha
FIM
  exit 1
}

sql() { no_ar exec -T postgres psql -qAt -v ON_ERROR_STOP=1 -U postgres -d postgres "$@"; }

testar() (
  nome="$PROJETO-teste-restauracao"
  imagem="$(no_ar config --images postgres | grep '^postgres:')"
  trap 'docker rm -fv "$nome" >/dev/null 2>&1' EXIT
  # As senhas não abrem nada: o contêiner não tem rede e some no fim.
  docker run -d --name "$nome" --network none --user 999:999 --memory 256m --cap-drop ALL \
    -e POSTGRES_PASSWORD=descartavel -e DB_PASSWORD=descartavel \
    -v "$PWD/pessoal/criar-banco.sh:/docker-entrypoint-initdb.d/criar-banco.sh:ro" "$imagem" >/dev/null
  for ((i = 0; ; i++)); do
    docker exec "$nome" pg_isready -q -h 127.0.0.1 -U identity -d identity && break
    [ "$i" -lt 60 ] || erro "o Postgres do teste não subiu."
    sleep 1
  done
  docker exec -i "$nome" pg_restore -U postgres -d identity --exit-on-error --single-transaction <"$1" ||
    erro "o dump não restaura: $1"
  # Como o serviço lê: entra como identity e assume o identity_app.
  contas="$(docker exec "$nome" psql -qAt -v ON_ERROR_STOP=1 -U identity -d identity \
    -c 'SET ROLE identity_app' -c 'SELECT count(*) FROM user_account')" || erro "o dump restaurou, mas o serviço não o leria."
  [ "$contas" -gt 0 ] || erro "o dump não tem conta nenhuma."
  echo "Restauração testada: $contas conta(s)."
)

banco() {
  mkdir -p "$PASTA"
  local arquivo
  arquivo="$PASTA/identity-$(date -u +%Y%m%dT%H%M%SZ).dump"
  # O nome definitivo só aparece depois do teste: um dump pela metade não passa por backup.
  no_ar exec -T postgres pg_dump -U postgres -Fc identity >"$arquivo.parcial" || erro "o pg_dump falhou."
  testar "$arquivo.parcial"
  mv "$arquivo.parcial" "$arquivo"
  find "$PASTA" -name 'identity-*.dump' | sort -r | tail -n +$((GUARDAR + 1)) | xargs -r rm --
  echo "Backup do banco: $arquivo"
}

restaurar() {
  testar "$1"
  local antes
  antes="identity_antes_$(date -u +%Y%m%d%H%M%S)"
  echo "O banco em uso vira $antes, e quem entrou no portal depois do backup sai. Digite restaurar para seguir:"
  read -r resposta
  [ "$resposta" = restaurar ] || erro "nada mudou."

  sql -c 'DROP DATABASE IF EXISTS identity_novo' -c 'CREATE DATABASE identity_novo OWNER identity'
  no_ar exec -T postgres pg_restore -U postgres -d identity_novo --exit-on-error --single-transaction <"$1"
  no_ar stop identity
  sql --single-transaction -c "ALTER DATABASE identity RENAME TO $antes" -c 'ALTER DATABASE identity_novo RENAME TO identity' ||
    { no_ar start identity; erro "a troca falhou, e o banco de antes segue em uso."; }
  if no_ar up -d --wait --wait-timeout 180 identity; then
    echo "Restaurado. Conferido tudo, apague o banco de antes: o runbook tem o comando para $antes."
    return
  fi
  no_ar stop identity
  sql --single-transaction -c 'ALTER DATABASE identity RENAME TO identity_novo' -c "ALTER DATABASE $antes RENAME TO identity"
  no_ar up -d --wait --wait-timeout 180 identity || true
  erro "o Identity não subiu com o banco restaurado. O de antes voltou."
}

config() {
  mkdir -p "$PASTA"
  local arquivo senha repetida
  arquivo="$PASTA/config-$(date -u +%Y%m%dT%H%M%SZ).env.cifrado"
  read -r -s -p "Senha do backup, guardada fora deste servidor: " senha
  echo >&2
  read -r -s -p "De novo: " repetida
  echo >&2
  [ "${#senha}" -ge 12 ] && [ "$senha" = "$repetida" ] || erro "a senha precisa de 12 caracteres ou mais, iguais nas duas vezes."
  openssl enc -aes-256-cbc -pbkdf2 -iter 600000 -salt -in "$SEGREDOS" -out "$arquivo.parcial" -pass fd:3 3<<<"$senha"
  openssl enc -d -aes-256-cbc -pbkdf2 -iter 600000 -in "$arquivo.parcial" -pass fd:3 3<<<"$senha" | cmp -s - "$SEGREDOS" ||
    erro "a cópia cifrada não abre igual ao original."
  mv "$arquivo.parcial" "$arquivo"
  echo "Backup da configuração: $arquivo. Leve-o para fora do servidor, longe do backup do banco."
}

[ -e "$SEGREDOS" ] || erro "não achei $SEGREDOS."
case "${1:-}" in
  config) config; exit ;;
  banco | testar | restaurar) ;;
  *) uso ;;
esac
[ -n "$VERSAO_NO_AR" ] || erro "ainda não há versão no ar."
[ "$1" = banco ] || [ -r "${2:-}" ] || uso
travar
"$1" "${2:-}"
