#!/usr/bin/env bash
# ==============================================================================
# Edita o bloco das variaveis de bootstrap do Identity-Service num arquivo .env
# (na AWS: /opt/portal-b2b/.env.usuarios). Usado pelo workflow
# `.github/workflows/identity-bootstrap-env.yml`, que o envia a app1 e app2 via SSM.
#
#   identity-bootstrap-env.sh aplicar  <grupo> <arquivo>   corpo do bloco na entrada padrao
#   identity-bootstrap-env.sh remover  <grupo|todos> <arquivo>
#   identity-bootstrap-env.sh conferir <arquivo>
#
# <grupo> e uma palavra em minusculas (admin, contas). Cada grupo vive num bloco delimitado:
#
#   # BEGIN identity-bootstrap:<grupo>
#   NOME='valor'
#   # END identity-bootstrap:<grupo>
#
# Regras:
#   - So mexe dentro dos blocos; nenhuma outra linha do arquivo e alterada.
#   - Aplicar e idempotente: substitui o bloco do grupo se ja existir. Antes de mudar faz copia
#     do arquivo (<arquivo>.bak-identity-bootstrap-<data>) e mantem so a copia mais recente.
#     A copia tem o bloco e as demais linhas do arquivo (segredos de outras equipes): nao e
#     para ficar. Remover apaga TODAS as copias deste script (e nao cria nenhuma).
#   - Cada linha do corpo e NOME='valor' (aspas simples por causa do `$` do hash Argon2id;
#     uma aspa simples dentro do valor vem como '\''). So aceita nomes PLATFORM_ADMIN_BOOTSTRAP_*
#     e SERVICE_ACCOUNT_BOOTSTRAP_*.
#   - Conferir imprime so os NOMES, nunca os valores. Nada aqui imprime valor.
#   - Nao reinicia servico algum. O reinicio e o workflow_dispatch do deploy.yml.
#   - O proximo aws-sync-env.sh da infra reescreve o arquivo e apaga o bloco; os valores tambem
#     ficam no historico do SSM (aceito pela pessoa): por isso o bloco e temporario.
# ==============================================================================
set -euo pipefail

PREFIX='identity-bootstrap'
BEGIN_TAG="# BEGIN ${PREFIX}:"
END_TAG="# END ${PREFIX}:"

die() { echo "ERRO: $*" >&2; exit 1; }

# Estrutura dos blocos: BEGIN e END pareados, sem aninhar. Um bloco sem fim apagaria o resto do arquivo.
validar_blocos() {
  awk -v b="$BEGIN_TAG" -v e="$END_TAG" '
    index($0, b) == 1 { if (open != "") { bad = 1 } open = substr($0, length(b) + 1); next }
    index($0, e) == 1 { if (open == "" || substr($0, length(e) + 1) != open) { bad = 1 } open = ""; next }
    END { if (open != "" || bad) { exit 1 } }
  ' "$1" || die "blocos ${PREFIX} malformados em $1 (BEGIN/END sem par): nada foi alterado."
}

# Imprime o arquivo sem o bloco do grupo ("*" = todos os grupos).
sem_bloco() {
  awk -v b="$BEGIN_TAG" -v e="$END_TAG" -v g="$1" '
    index($0, b) == 1 { n = substr($0, length(b) + 1); if (g == "*" || n == g) { skip = 1; next } }
    skip && index($0, e) == 1 { skip = 0; next }
    !skip { print }
  ' "$2"
}

# Copia o arquivo e apaga as copias antigas deste script: sobra so a mais recente.
copia_de_seguranca() {
  local dest f
  dest="$1.bak-${PREFIX}-$(date +%Y%m%d%H%M%S)"
  cp -p "$1" "$dest"
  for f in "$1".bak-${PREFIX}-*; do
    [[ "$f" == "$dest" ]] || rm -f -- "$f"
  done
  echo "copia de seguranca (so a mais recente): $dest"
}

# Apaga todas as copias deste script ao lado do arquivo (guardam hash e o resto do arquivo).
apagar_copias() {
  local f n=0
  for f in "$1".bak-${PREFIX}-*; do
    [[ -e "$f" ]] || continue
    rm -f -- "$f"; n=$((n + 1))
  done
  echo "copias de seguranca apagadas: $n"
}

gravar() { # $1 = arquivo, $2 = conteudo temporario; preserva dono e permissao do arquivo original
  cat "$2" > "$1"
}

acao="${1:-}"
case "$acao" in
  aplicar)
    grupo="${2:-}"; arquivo="${3:-}"
    [[ "$grupo" =~ ^[a-z]+$ ]] || die "grupo invalido (use letras minusculas)."
    [[ -f "$arquivo" ]] || die "arquivo nao encontrado: $arquivo"
    validar_blocos "$arquivo"
    corpo="$(cat)"
    [[ -n "$corpo" ]] || die "corpo do bloco vazio."
    nomes=()
    while IFS= read -r linha; do
      [[ "$linha" =~ ^([A-Z][A-Z0-9_]*)=\'([^\']|\'\\\'\')*\'$ ]] || die "linha fora do formato NOME='valor' (valor nao exibido)."
      nome="${BASH_REMATCH[1]}"
      [[ "$nome" == PLATFORM_ADMIN_BOOTSTRAP_* || "$nome" == SERVICE_ACCOUNT_BOOTSTRAP_* ]] || die "nome de variavel nao permitido: $nome"
      nomes+=("$nome")
    done <<< "$corpo"
    tmp="$(mktemp)"; trap 'rm -f "$tmp"' EXIT
    copia_de_seguranca "$arquivo"
    sem_bloco "$grupo" "$arquivo" > "$tmp"
    if [[ -s "$tmp" && "$(tail -c1 "$tmp" | wc -l)" -eq 0 ]]; then echo >> "$tmp"; fi
    { echo "${BEGIN_TAG}${grupo}"; echo "$corpo"; echo "${END_TAG}${grupo}"; } >> "$tmp"
    gravar "$arquivo" "$tmp"
    echo "bloco '${grupo}' aplicado em $arquivo: ${#nomes[@]} variaveis (${nomes[*]})"
    ;;
  remover)
    grupo="${2:-}"; arquivo="${3:-}"
    [[ "$grupo" == "todos" || "$grupo" =~ ^[a-z]+$ ]] || die "grupo invalido."
    [[ -f "$arquivo" ]] || die "arquivo nao encontrado: $arquivo"
    validar_blocos "$arquivo"
    alvo="$grupo"; [[ "$grupo" == "todos" ]] && alvo='*'
    if ! grep -q "^${BEGIN_TAG}" "$arquivo" || { [[ "$alvo" != '*' ]] && ! grep -qx "${BEGIN_TAG}${alvo}" "$arquivo"; }; then
      echo "nada a remover em $arquivo (bloco '${grupo}' ausente)."
      apagar_copias "$arquivo"
      exit 0
    fi
    tmp="$(mktemp)"; trap 'rm -f "$tmp"' EXIT
    sem_bloco "$alvo" "$arquivo" > "$tmp"
    gravar "$arquivo" "$tmp"
    echo "bloco '${grupo}' removido de $arquivo."
    apagar_copias "$arquivo"
    ;;
  conferir)
    arquivo="${2:-}"
    [[ -f "$arquivo" ]] || die "arquivo nao encontrado: $arquivo"
    validar_blocos "$arquivo"
    saida="$(awk -v b="$BEGIN_TAG" -v e="$END_TAG" '
      index($0, b) == 1 { g = substr($0, length(b) + 1); lista = ""; dentro = 1; next }
      dentro && index($0, e) == 1 { print "bloco " g ": " (lista == "" ? "(vazio)" : lista); dentro = 0; next }
      dentro { n = $0; sub(/=.*/, "", n); lista = lista (lista == "" ? "" : " ") n }
    ' "$arquivo")"
    if [[ -z "$saida" ]]; then echo "nenhum bloco ${PREFIX} em $arquivo."; else echo "$saida"; fi
    ;;
  *)
    die "uso: $0 aplicar <grupo> <arquivo> | remover <grupo|todos> <arquivo> | conferir <arquivo>"
    ;;
esac
