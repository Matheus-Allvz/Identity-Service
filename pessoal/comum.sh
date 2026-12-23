# Lido pelo deploy-pessoal.sh e pelo backup-pessoal.sh, já na raiz do repositório.
BASE="${IDENTITY_PESSOAL_DIR:-$HOME/identity-pessoal}" # segredos, backups e a versão no ar, fora do repositório
PROJETO="${IDENTITY_PESSOAL_PROJETO:-pessoal}"
SEGREDOS="$BASE/segredos.env"
EM_USO="$BASE/compose.em-uso.yml" # o compose da versão no ar
VERSAO_NO_AR="$(cat "$BASE/versao" 2>/dev/null || true)"

erro() { echo "ERRO: $*" >&2; exit 1; }

# compose <versão> <arquivo> <argumentos>. Sem as variáveis de mesmo nome do shell, que valeriam mais que o arquivo.
compose() {
  local versao="$1" arquivo="$2" nomes; shift 2
  mapfile -t nomes < <(sed -n 's/^\([A-Z_]*\)=.*/-u\n\1/p' "$SEGREDOS")
  env "${nomes[@]}" VERSAO="$versao" docker compose -p "$PROJETO" --project-directory . --env-file "$SEGREDOS" -f "$arquivo" "$@"
}

no_ar() { compose "$VERSAO_NO_AR" "$EM_USO" "$@"; }

# Um deploy, um backup ou uma restauração por vez. O deploy chama o backup já com a trava.
travar() {
  [ "${IDENTITY_PESSOAL_TRAVADO:-}" = 1 ] && return
  exec 9>"$BASE/.trava"
  flock -n 9 || erro "há outro deploy ou backup em andamento."
  export IDENTITY_PESSOAL_TRAVADO=1
}
