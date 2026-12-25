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

# O Compose junta tudo pelo nome do projeto: o "up" daqui recriaria os contêineres de outro com o mesmo nome.
alheios="$(docker ps -a --filter "label=com.docker.compose.project=$PROJETO" \
  --format '{{.Label "com.docker.compose.project.working_dir"}}|{{.Names}}' | awk -v aqui="$PWD|" 'index($0, aqui) != 1')"
[ -z "$alheios" ] || erro "já existe um projeto compose \"$PROJETO\" de outra pasta, e nada foi mexido:
$alheios
Se é este mesmo clone, que mudou de lugar, apague só esses contêineres (docker rm -f): os dados ficam nos volumes."

(umask 077 && mkdir -p "$BASE")
travar
existe_volume() { docker volume inspect "$PROJETO-postgres" >/dev/null 2>&1; }
PRIMEIRA="$BASE/primeira-subida" # existe enquanto nenhuma versão ficou no ar
if [ -z "$VERSAO_NO_AR" ] && [ ! -e "$PRIMEIRA" ]; then
  # Seguir como se fosse a primeira vez deixaria a troca sem backup e sem volta.
  ! existe_volume || [ ! -e "$SEGREDOS" ] || erro "o banco já existe, mas $EM_USO não diz a versão no ar. O runbook mostra como refazê-lo."
fi
VERSAO="$(git rev-parse --short=12 HEAD)"

# ---- imagens: uma por commit, então a que já existe serve ----
# Medido na T-017: um publish chega a 0,8 GB de memória, contado o cache de arquivo. O resto é folga para os outros projetos
# do servidor. Do zero, as imagens (SDK, Postgres, Redis e as duas daqui) e o cache do build ocupam uns 3 GB de disco.
MEMORIA_MB=2048
DISCO_MB=5120
cabe_o_build() {
  local memoria disco
  memoria="$(awk '/^MemAvailable:/ {print int($2 / 1024)}' /proc/meminfo)"
  # O disco do Docker e o dos backups. O que não existir aqui fica de fora.
  disco="$({ df -Pm "$(docker info -f '{{.DockerRootDir}}')" "$BASE" 2>/dev/null || true; } | awk 'NR > 1 && (m == "" || $4 < m) {m = $4} END {print m}')"
  [ "$memoria" -ge "$MEMORIA_MB" ] && [ "$disco" -ge "$DISCO_MB" ] ||
    erro "o build pede $MEMORIA_MB MB de memória e $DISCO_MB MB de disco livres, e há $memoria e $disco. Nada mudou. O runbook mostra como construir em outra máquina."
}
construir() { # <nome> <Dockerfile>
  docker image inspect "identity-pessoal/$1:$VERSAO" >/dev/null 2>&1 || {
    cabe_o_build
    echo "Construindo $1 $VERSAO..."
    docker build -q -t "identity-pessoal/$1:$VERSAO" -f "$2" . >/dev/null
  }
}
construir identity Dockerfile
construir gateway src/AuthGateway/Dockerfile

# Ficam a que entrou e a que saiu do ar. Só mexe nas imagens deste projeto com nome de commit, e nunca nas que estão em uso.
limpar_imagens() {
  [ "$VERSAO" != "$VERSAO_NO_AR" ] || return 0
  docker images 'identity-pessoal/*' --format '{{.Repository}}:{{.Tag}}' | grep -E ':[0-9a-f]{12}$' |
    grep -vE ":($VERSAO|${VERSAO_NO_AR:-$VERSAO})\$" | xargs -r docker rmi >/dev/null || true
}

# ---- segredos: só na primeira vez ----
perguntar() { # <variável> <texto> <formato> [-s: sem eco]
  local valor
  IFS= read -r ${4:-} -p "$2: " valor || erro "faltou responder: $2."
  [ -z "${4:-}" ] || [ ! -t 0 ] || echo >&2
  # Alguns terminais embrulham o texto colado em códigos invisíveis, e a senha gravada seria outra.
  [[ "$valor" != *[[:cntrl:]]* ]] || erro "veio um caractere invisível, comum ao colar. Digite: $2."
  [[ "$valor" =~ $3 ]] || erro "valor inválido: $2."
  printf -v "$1" %s "$valor"
}

criar_segredos() {
  # Um banco sem os segredos dele não abre, e com uma MFA_ENCRYPTION_KEY nova ninguém passa pelo segundo fator.
  ! existe_volume ||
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
# Endereço de um monitor Push do Uptime Kuma, avisado a cada backup diário. Vazio, ninguém é avisado.
BACKUP_PUSH_URL=''
FIM
  mv -n "$novo" "$SEGREDOS"
}
[ -e "$SEGREDOS" ] || criar_segredos
chmod 600 "$SEGREDOS"

# ---- subir ----
porta="$(valor_de PESSOAL_PORTA)"
if [ -z "$(docker ps -q -f "name=^$PROJETO-gateway\$")" ] && (exec 3<>"/dev/tcp/127.0.0.1/${porta:-8100}") 2>/dev/null; then
  erro "a porta ${porta:-8100} já é de outro programa. Mude a PESSOAL_PORTA em $SEGREDOS."
fi
chmod a+rx pessoal/criar-banco.sh # o Postgres o lê com o usuário dele

# A versão nova pode migrar o banco, e voltar a imagem não desfaz a migração.
if [ -n "$VERSAO_NO_AR" ] && [ "$VERSAO_NO_AR" != "$VERSAO" ]; then
  subir_postgres # parado ou caído, ele não daria o backup
  ./backup-pessoal.sh banco deploy || erro "sem backup do banco, a versão no ar não muda."
fi

subir() { # <versão> <compose>
  compose "$1" "$2" up -d --wait --wait-timeout 180 || return 1
  # A tela e o estilo, como o Caddy os pede: prova também que o TRUSTED_PROXY é o endereço de onde o servidor chega.
  local caminho
  for caminho in /entrar /site.css; do
    curl -fsS -m 10 -o /dev/null -H 'X-Real-IP: 127.0.0.1' "http://127.0.0.1:${porta:-8100}$caminho" || return 1
  done
}

registrar() { { echo "$MARCA$VERSAO" && cat compose.pessoal.yml; } >"$EM_USO.novo" && mv "$EM_USO.novo" "$EM_USO" && rm -f "$PRIMEIRA"; }

# O código da versão está no ar. O banco pode ter ficado à frente dela: o serviço sobe, fica saudável e falha ao usar.
banco_acompanha() { # <versão>
  local a_mais dump porque="O BANCO NÃO VOLTOU. Ele tem migração que essa versão não conhece:"
  a_mais="$(banco_a_frente "$1")" || { porque="NÃO DEU PARA CONFERIR O BANCO."; a_mais="Trate como se ele tivesse migração que essa versão não conhece."; }
  [ -n "$a_mais" ] || return 0
  dump="$(dump_de "$1")"
  dump="${dump:-<não há backup feito com a $1; veja $BASE/backups>}"
  cat >&2 <<FIM
ATENÇÃO: o código é o da $1, mas $porque
$a_mais
O login e o resto podem falhar, mesmo com os quatro saudáveis. Nada foi restaurado. Escolha:
  a) publicar uma versão corrigida, que conheça a migração; ou
  b) voltar o banco também. Isso apaga o que entrou depois do backup, inclusive cortes de acesso:
     ./backup-pessoal.sh restaurar '$dump'
FIM
  return 1
}

[ -n "$VERSAO_NO_AR" ] || touch "$PRIMEIRA"
ESTADO="a troca para a $VERSAO ficou pela metade. Para concluir: ./deploy-pessoal.sh"
[ -z "$VERSAO_NO_AR" ] || [ "$VERSAO_NO_AR" = "$VERSAO" ] ||
  ESTADO+=$'\n'"Para voltar: git checkout $VERSAO_NO_AR && ./deploy-pessoal.sh"
if subir "$VERSAO" compose.pessoal.yml; then
  registrar || erro "a $VERSAO está no ar e saudável, mas não deu para gravar isso em $BASE. Libere espaço e rode de novo."
  limpar_imagens
  echo "No ar: $VERSAO"
  banco_acompanha "$VERSAO" || true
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
fi
if subir "$VERSAO_NO_AR" "$EM_USO"; then voltou="está de volta e saudável"; else voltou="voltou, mas também não ficou saudável"; fi
if banco_acompanha "$VERSAO_NO_AR"; then erro "$VERSAO falhou. A $VERSAO_NO_AR $voltou, e o banco não tinha mudado."; fi
erro "$VERSAO falhou. Só o código da $VERSAO_NO_AR $voltou: falta o banco, como dito acima."
