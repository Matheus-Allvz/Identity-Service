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
                                           (o deploy usa "banco deploy", com nome e conta de 14 próprios)
     backup-pessoal.sh testar <dump>       restaura em um Postgres descartável; não toca no banco em uso
     backup-pessoal.sh restaurar <dump>    troca o banco em uso pelo do dump; o atual fica guardado com outro nome
     backup-pessoal.sh config              grava os segredos cifrados com uma senha
FIM
  exit 1
}

PARCIAL="$PASTA/em-andamento.parcial" # some na saída; de um backup morto sem chance de limpar, o próximo grava por cima
AVISAR=''
ao_sair() {
  local saida=$? url
  [ -z "${TRAVADO_AQUI:-}" ] || rm -f -- "$PARCIAL"
  [ -n "$AVISAR" ] || return 0
  url="$(valor_de BACKUP_PUSH_URL)"
  [ -n "$url" ] || return 0
  # Pela entrada padrão: o endereço tem a chave do monitor, e um argumento apareceria no ps.
  printf 'url = "%s?status=%s&msg=backup"\n' "${url%%\?*}" "$([ "$saida" = 0 ] && echo up || echo down)" |
    curl -fsS -m 10 -o /dev/null -K - || echo "AVISO: o monitor do backup não respondeu." >&2
}
trap ao_sair EXIT

testar() (
  nome="$PROJETO-teste-restauracao"
  imagem="$(no_ar config --images postgres | grep '^postgres:')"
  docker rm -fv "$nome" >/dev/null 2>&1 || true # sobra de um teste morto por um reboot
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
  local tipo="${1:-diario}" de="$VERSAO_NO_AR" a_mais arquivo
  # O nome diz com que versão o dump serve: depois de uma volta sem restauração, o banco é de uma mais nova que a do ar.
  a_mais="$(banco_a_frente "$VERSAO_NO_AR")" || a_mais=sem-resposta
  [ -z "$a_mais" ] || de+=-migrado
  arquivo="$PASTA/identity-$(date -u +%Y%m%dT%H%M%SZ)-$de.$tipo.dump"
  # O nome definitivo só aparece depois do teste: um dump pela metade não passa por backup.
  no_ar exec -T postgres pg_dump -U postgres -Fc identity </dev/null >"$PARCIAL" || erro "o pg_dump falhou."
  testar "$PARCIAL"
  mv "$PARCIAL" "$arquivo"
  # Cada tipo conta os seus: um dia de muitos deploys não apaga as duas semanas. O da versão no ar fica sempre.
  find "$PASTA" -name "identity-*.$tipo.dump" | grep -vxF "$(dump_de "$VERSAO_NO_AR")" | sort -r |
    tail -n +$((GUARDAR + 1)) | xargs -r -d '\n' rm -- || true
  echo "Backup do banco: $arquivo"
}

restaurar() {
  testar "$1"
  subir_postgres
  local antes
  antes="identity_antes_$(date -u +%Y%m%d%H%M%S)"
  echo "O banco em uso vira $antes, e quem entrou no portal depois do backup sai. Digite restaurar para seguir:"
  read -r resposta
  [ "$resposta" = restaurar ] || erro "nada mudou."

  sql postgres -c 'DROP DATABASE IF EXISTS identity_novo' -c 'CREATE DATABASE identity_novo OWNER identity'
  no_ar exec -T postgres pg_restore -U postgres -d identity_novo --exit-on-error --single-transaction <"$1"
  ESTADO="o Identity pode ter ficado parado, com um banco inteiro: o do backup, se já existir o $antes, ou o de sempre."
  ESTADO+=$'\n'"Para religar: docker start $PROJETO-identity"
  no_ar stop identity || erro "não deu para parar o Identity. Nenhum banco trocou de nome, e o de sempre segue em uso."
  sql postgres --single-transaction -c "ALTER DATABASE identity RENAME TO $antes" -c 'ALTER DATABASE identity_novo RENAME TO identity' ||
    { no_ar start identity || true; erro "a troca falhou, e o banco de antes segue em uso. Se o Identity não voltou: docker start $PROJETO-identity"; }
  if no_ar up -d --wait --wait-timeout 180 identity; then
    echo "Restaurado. Conferido tudo, apague o banco de antes: o runbook tem o comando para $antes."
    return
  fi
  # Religar aqui voltaria com o banco que acabou de não servir. O comando repete a volta inteira, e não muda nada se ela já ocorreu.
  ESTADO="o Identity não subiu com o banco restaurado, e a volta ao de antes não terminou. Os dois bancos estão inteiros.
Com o Postgres no ar e nenhum psql aberto no banco identity:
  docker stop $PROJETO-identity; docker exec $PROJETO-postgres psql -v ON_ERROR_STOP=1 -1 -U postgres \\
    -c 'ALTER DATABASE identity RENAME TO identity_novo' -c 'ALTER DATABASE $antes RENAME TO identity'
  docker start $PROJETO-identity"
  no_ar stop identity || true # se seguir no ar, a troca falha e a mensagem é a mesma
  sql postgres --single-transaction -c 'ALTER DATABASE identity RENAME TO identity_novo' -c "ALTER DATABASE $antes RENAME TO identity" ||
    erro "$ESTADO"
  no_ar up -d --wait --wait-timeout 180 identity || true
  erro "o Identity não subiu com o banco restaurado. O de antes voltou."
}

config() {
  local arquivo senha repetida
  arquivo="$PASTA/config-$(date -u +%Y%m%dT%H%M%SZ).env.cifrado"
  IFS= read -r -s -p "Senha do backup, guardada fora deste servidor: " senha
  echo >&2
  IFS= read -r -s -p "De novo: " repetida
  echo >&2
  [ "${#senha}" -ge 12 ] && [ "$senha" = "$repetida" ] || erro "a senha precisa de 12 caracteres ou mais, iguais nas duas vezes."
  openssl enc -aes-256-cbc -pbkdf2 -iter 600000 -salt -in "$SEGREDOS" -out "$PARCIAL" -pass fd:3 3<<<"$senha"
  openssl enc -d -aes-256-cbc -pbkdf2 -iter 600000 -in "$PARCIAL" -pass fd:3 3<<<"$senha" | cmp -s - "$SEGREDOS" ||
    erro "a cópia cifrada não abre igual ao original."
  mv "$PARCIAL" "$arquivo"
  echo "Backup da configuração: $arquivo. Leve-o para fora do servidor, longe do backup do banco."
}

[ -e "$SEGREDOS" ] || erro "não achei $SEGREDOS."
case "${1:-} ${2:-}" in
  'banco ') AVISAR=sim ;;
  'banco deploy' | 'config ') ;;
  'testar '?* | 'restaurar '?*) [ -r "$2" ] || erro "não consigo ler $2." ;;
  *) uso ;;
esac
travar
TRAVADO_AQUI=sim # sem a trava, o parcial é de outro
[ "$1" = config ] || [ -n "$VERSAO_NO_AR" ] || erro "não há versão no ar."
mkdir -p "$PASTA"
"$1" "${2:-}"
