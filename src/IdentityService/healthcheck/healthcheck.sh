#!/bin/bash
# Verificação de saúde mínima para a imagem (aspnet não traz curl, wget nem python3).
# Faz um GET http simples e sai com 0 só se a resposta for 2xx; imprime o corpo em stdout.
# Também instalado como "curl" e "wget" para a checagem de saúde da infra (ex.: curl -f http://127.0.0.1:8080/health,
# wget -q -O- http://127.0.0.1:8080/health). Só entende http://host[:porta]/caminho; as opções são ignoradas.
url=""
for arg in "$@"; do
  case "$arg" in
    http://*) url="$arg" ;;
    https://*) echo "healthcheck: só http é suportado" >&2; exit 2 ;;
  esac
done
[ -n "$url" ] || url="http://127.0.0.1:${PORT:-8080}/health"

rest="${url#http://}"
hostport="${rest%%/*}"
path="/${rest#*/}"
[ "$hostport" = "$rest" ] && path="/"
host="${hostport%%:*}"
port="80"
[ "$hostport" != "$host" ] && port="${hostport##*:}"

exec 3<>"/dev/tcp/$host/$port" || exit 1
printf 'GET %s HTTP/1.1\r\nHost: %s\r\nConnection: close\r\n\r\n' "$path" "$hostport" >&3
IFS= read -r -t 5 status <&3 || exit 1
case "$status" in
  "HTTP/1."*" 2"??" "*|"HTTP/1."*" 2"??) ;;
  *) exit 22 ;;
esac
# descarta cabeçalhos e imprime o corpo
while IFS= read -r -t 5 line <&3; do
  line="${line%$'\r'}"
  [ -z "$line" ] && break
done
cat <&3
exit 0
