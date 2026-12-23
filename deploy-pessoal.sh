#!/usr/bin/env bash
# Publica a versão do commit atual neste servidor. Rodar de novo sem mudança não faz nada. Ver pessoal/RUNBOOK.md.
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
. pessoal/comum.sh

# ---- pré-requisitos ----
for programa in docker git openssl flock curl; do command -v "$programa" >/dev/null || erro "falta o $programa."; done
motor="$(docker version -f '{{.Server.Version}}' 2>/dev/null)" || erro "o Docker não responde a este usuário."
[ "${motor%%.*}" -ge 25 ] || erro "o Docker precisa ser o 25 ou mais novo (é o $motor)."
docker compose version >/dev/null 2>&1 || erro "falta o plugin compose do Docker."
[ -z "$(git status --porcelain)" ] || erro "há arquivo mudado ou solto no clone: a versão publicada tem de ser a de um commit."
[ "$(timedatectl show -p NTPSynchronized --value 2>/dev/null)" = yes ] ||
  echo "AVISO: não deu para confirmar o relógio sincronizado por NTP. Adiantado, ele recusa os códigos do aplicativo." >&2

(umask 077 && mkdir -p "$BASE")
travar
VERSAO="$(git rev-parse --short=12 HEAD)"

# ---- imagens: uma por commit, então a que já existe serve ----
construir() { # <nome> <Dockerfile>
  docker image inspect "identity-pessoal/$1:$VERSAO" >/dev/null 2>&1 || {
    echo "Construindo $1 $VERSAO..."
    docker build -q -t "identity-pessoal/$1:$VERSAO" -f "$2" . >/dev/null
  }
}
construir identity Dockerfile
construir gateway src/AuthGateway/Dockerfile

# ---- segredos: só na primeira vez ----
perguntar() { # <variável> <texto> <formato> [-s: sem eco]
  local valor
  read -r ${4:-} -p "$2: " valor || erro "faltou responder: $2."
  [ -z "${4:-}" ] || [ ! -t 0 ] || echo >&2
  [[ "$valor" =~ $3 ]] || erro "valor inválido: $2."
  printf -v "$1" %s "$valor"
}

criar_segredos() {
  # Um banco sem os segredos dele não abre, e com uma MFA_ENCRYPTION_KEY nova ninguém passa pelo segundo fator.
  ! docker volume inspect "$PROJETO-postgres" >/dev/null 2>&1 ||
    erro "o volume $PROJETO-postgres existe, mas $SEGREDOS não. Traga o arquivo do backup de configuração."

  local portal dominio email senha repetida hash chave
  echo "Primeira vez neste servidor: os segredos nascem agora, em $SEGREDOS."
  perguntar portal "Endereço do portal (https://portal.exemplo.com)" '^https://[a-z0-9.-]+$'
  perguntar dominio "Domínio em comum com os projetos (exemplo.com)" '^[a-z0-9-]+(\.[a-z0-9-]+)+$'
  [[ ".${portal#https://}" == *".$dominio" ]] || erro "o portal não está nesse domínio."
  perguntar email "E-mail do primeiro administrador" "^[^@[:space:]']+@[^@[:space:]']+\$"
  perguntar senha "Senha dele (12 a 128, com maiúscula, minúscula, dígito e especial)" . -s
  perguntar repetida "De novo" . -s
  [ "$senha" = "$repetida" ] || erro "as senhas não são iguais."
  hash="$(printf '%s\n' "$senha" | docker run --rm -i --network none "identity-pessoal/identity:$VERSAO" hash-password)" ||
    erro "a senha não serve. Nada foi gravado."
  chave="$(openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 2>/dev/null | awk '{printf "%s\\n", $0}')"

  local novo="$SEGREDOS.novo"
  # Entre aspas simples, o compose não troca o $ do hash nem o \n da chave.
  (umask 077 && cat >"$novo") <<FIM
# Segredos da edição pessoal. Fora do Git e fora do backup do banco: ./backup-pessoal.sh config guarda uma cópia cifrada.
# Depois de mudar um valor, rode o deploy-pessoal.sh. O runbook diz o que cada troca causa.
PORTAL_URL='$portal'
COOKIE_DOMAIN='$dominio'
PESSOAL_PORTA='${PESSOAL_PORTA:-8100}'
PESSOAL_REDE='${PESSOAL_REDE:-10.213.47}'
POSTGRES_PASSWORD='$(openssl rand -hex 24)'
DB_PASSWORD='$(openssl rand -hex 24)'
JWT_RSA_PRIVATE_KEY_PEM='$chave'
MFA_ENCRYPTION_KEY='$(openssl rand -base64 32)'
# Só valem enquanto não houver administrador nenhum.
PLATFORM_ADMIN_BOOTSTRAP_EMAIL='$email'
PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH='$hash'
# Envio de e-mails: com true, preencha as outras duas.
PASSWORD_RESET_ENABLED='false'
RESEND_API_KEY=''
PASSWORD_RESET_EMAIL_FROM=''
FIM
  mv -n "$novo" "$SEGREDOS"
}
[ -e "$SEGREDOS" ] || criar_segredos
chmod 600 "$SEGREDOS"

# ---- subir ----
porta="$(sed -n "s/^PESSOAL_PORTA='\{0,1\}\([0-9]*\).*/\1/p" "$SEGREDOS")"
if [ -z "$(docker ps -q -f "name=^$PROJETO-gateway\$")" ] && (exec 3<>"/dev/tcp/127.0.0.1/${porta:-8100}") 2>/dev/null; then
  erro "a porta ${porta:-8100} já é de outro programa. Mude a PESSOAL_PORTA em $SEGREDOS."
fi
chmod a+rx pessoal/criar-banco.sh # o Postgres o lê com o usuário dele

# A versão nova pode migrar o banco, e voltar a imagem não desfaz a migração.
if [ -n "$VERSAO_NO_AR" ] && [ "$VERSAO_NO_AR" != "$VERSAO" ]; then
  ./backup-pessoal.sh banco || erro "sem backup do banco, a versão no ar não muda."
fi

subir() { # <versão> <compose>
  compose "$1" "$2" up -d --remove-orphans --wait --wait-timeout 180 || return 1
  # A tela e o estilo, como o Caddy os pede: prova também que o TRUSTED_PROXY é o endereço de onde o servidor chega.
  local caminho
  for caminho in /entrar /site.css; do
    curl -fsS -m 10 -o /dev/null -H 'X-Real-IP: 127.0.0.1' "http://127.0.0.1:${porta:-8100}$caminho" || return 1
  done
}

if subir "$VERSAO" compose.pessoal.yml; then
  cp compose.pessoal.yml "$EM_USO"
  echo "$VERSAO" >"$BASE/versao"
  echo "No ar: $VERSAO"
  exit 0
fi

echo "A versão $VERSAO não ficou saudável. Fim do log de cada serviço:" >&2
compose "$VERSAO" compose.pessoal.yml logs --no-color --tail 15 >&2 || true
if [ -z "$VERSAO_NO_AR" ]; then
  # Prazo longo: interrompido ao criar o banco, o Postgres deixaria um volume pela metade.
  compose "$VERSAO" compose.pessoal.yml stop -t 60
  erro "não há versão anterior para voltar. Os contêineres pararam; os dados e os segredos ficaram."
elif [ "$VERSAO_NO_AR" = "$VERSAO" ]; then
  erro "esta já era a versão no ar: confira o que mudou em $SEGREDOS ou no servidor."
elif subir "$VERSAO_NO_AR" "$EM_USO"; then
  erro "$VERSAO falhou, e a $VERSAO_NO_AR voltou ao ar."
fi
erro "$VERSAO falhou, e a $VERSAO_NO_AR também não ficou saudável. Se a nova migrou o banco, restaure o backup feito agora há pouco."
