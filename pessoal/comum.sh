# Lido pelo deploy-pessoal.sh e pelo backup-pessoal.sh, já na raiz do repositório.
BASE="${IDENTITY_PESSOAL_DIR:-$HOME/identity-pessoal}" # segredos, backups e a versão no ar, fora do repositório
PROJETO="${IDENTITY_PESSOAL_PROJETO:-pessoal}"
SEGREDOS="$BASE/segredos.env"
EM_USO="$BASE/compose.em-uso.yml" # o compose da versão no ar, com ela na primeira linha: um arquivo só, trocado de uma vez
MARCA='# versão no ar: '
VERSAO_NO_AR='' # quem lê é o travar
MIGRACOES=src/IdentityService/Modules/M11Esquema/Persistence/Migrations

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
  if [ "${IDENTITY_PESSOAL_TRAVADO:-}" != 1 ]; then
    exec 9>"$BASE/.trava"
    flock -n 9 || erro "há outro deploy ou backup em andamento."
    export IDENTITY_PESSOAL_TRAVADO=1
  fi
  # Só depois da trava: antes, um deploy que terminasse agora deixaria aqui a versão velha.
  VERSAO_NO_AR="$(sed -n "1s/^$MARCA//p" "$EM_USO" 2>/dev/null || true)"
}

# Ctrl+C, encerramento ou SSH que caiu. Cada etapa diz antes, em ESTADO, como as coisas ficam e o que fazer.
ESTADO="nada mudou no que está no ar."
interrompido() { trap '' INT TERM HUP; echo "INTERROMPIDO: $ESTADO" >&2; exit 130; }
trap interrompido INT TERM HUP

valor_de() { sed -n "s/^$1=//p" "$SEGREDOS" | tail -n 1 | tr -d "'\""; }

sql() { local banco="$1"; shift; no_ar exec -T postgres psql -qAt -v ON_ERROR_STOP=1 -U postgres -d "$banco" "$@" </dev/null; }

subir_postgres() { no_ar up -d --wait --wait-timeout 180 postgres || erro "o Postgres não ficou saudável. Veja: docker logs $PROJETO-postgres"; }

# As migrações que o banco já tem e o código da versão não conhece. Falha se não der para saber.
banco_a_frente() { # <versão>
  local no_banco no_codigo
  no_banco="$(sql identity -c 'SELECT migration_id FROM "__EFMigrationsHistory" ORDER BY 1')" || return 1
  no_codigo="$(git ls-tree --name-only "$1" "$MIGRACOES/" | sed -n 's|.*/||; s|\.cs$||p')" && [ -n "$no_codigo" ] || return 1
  grep -vxF "$no_codigo" <<<"$no_banco" || true
}

# O dump mais novo feito com o banco como essa versão o deixa. Os feitos depois de uma migração alheia têm -migrado no nome.
dump_de() { # <versão>
  find "$BASE/backups" -name "identity-*-$1.*.dump" 2>/dev/null | sort | tail -n 1
}
