# Edição pessoal no servidor

Quatro contêineres (`pessoal-gateway`, `pessoal-identity`, `pessoal-postgres`, `pessoal-redis`), só com `127.0.0.1:8100` publicada. O clone fica em `~/identity-pessoal/codigo`, e os comandos daqui rodam nele. Fora do clone, em `~/identity-pessoal`, ficam `segredos.env`, `backups/` e `compose.em-uso.yml`, que é o compose da versão no ar, com ela na primeira linha.

Por SSH, rode o deploy e a restauração dentro do `tmux`: se a conexão cair, eles continuam, e `tmux attach` volta a eles. Interrompidos no meio, dizem como as coisas ficaram e o comando seguinte.

## O portal caiu: comece aqui

```
docker ps -a --filter name=pessoal- --format 'table {{.Names}}\t{{.Status}}\t{{.Image}}'
docker logs --tail 50 pessoal-gateway; docker logs --tail 50 pessoal-identity
curl -sS -o /dev/null -w '%{http_code}\n' -H 'X-Real-IP: 127.0.0.1' http://127.0.0.1:8100/entrar
free -m; df -h; timedatectl | grep synchronized
```

Se a `PESSOAL_PORTA` do `segredos.env` não é 8100, troque o número no `curl`.

| O que aparece | O que fazer |
|---|---|
| Algum `Exited` | `./deploy-pessoal.sh` com o clone na versão que estava no ar, ou `docker start <nome>`. O que alguém parou com `docker stop` não volta sozinho, nem com reboot |
| `Restarting`, ou reinícios em `docker inspect -f '{{.RestartCount}} {{.State.OOMKilled}}' <nome>` | O motivo está em `docker logs <nome>`. `true` é falta de memória do contêiner. `PANIC` no Postgres, com espaço em disco: "Volume do Postgres corrompido", abaixo |
| `pessoal-identity` como `unhealthy` | O log diz `Prontidão: database` ou `redis`: veja o log do que faltou |
| `200` no `curl`, e o portal não abre de fora | O problema está no Caddy, no certificado ou no DNS: `sudo journalctl -u caddy -n 50`. Erro 520, 525 ou 526 da Cloudflare é a conexão dela com o Caddy |
| `400` do portal | O pedido chegou sem `CF-Connecting-IP`: não veio pela Cloudflare, ou o bloco do Caddy mudou |
| "Fora do ar" com os quatro saudáveis | Redis cheio (abaixo) ou muitos logins ao mesmo tempo, que passam em segundos |
| Código do aplicativo recusado para todos | Relógio do servidor (abaixo) |
| Começou depois de uma publicação | "Voltar atrás", abaixo |
| Disco cheio | Os backups estão em `~/identity-pessoal/backups`. `docker system df` mostra o resto. Não use `docker system prune`: ele atinge os outros projetos |

Enquanto isso, os outros sistemas abrem por túnel SSH (abaixo).

## Primeira publicação

1. **No servidor, só olhar:**

   ```
   docker version -f '{{.Server.Version}}'   # 25 ou mais
   docker compose ls -a                      # nenhum projeto "pessoal"
   systemctl is-enabled docker; nproc; free -m; df -h
   timedatectl                               # System clock synchronized: yes
   ip route | grep 10.213.47                 # nada: é a rede daqui. Se houver, exporte PESSOAL_REDE='10.x.y' antes do passo 4
   ss -ltn | grep 8100                       # nada. Se houver, exporte PESSOAL_PORTA
   caddy version                             # 2.11.9 ou mais
   grep -rn trusted_proxies /etc/caddy       # nada (ADR-27 §2.8)
   ```

   O usuário tem de estar no grupo `docker`. Não use `sudo` nos scripts.
2. **Na Cloudflare:** registro DNS `portal`, com proxy ligado. Não crie regra de limite para `/entrar`: o gateway já limita cada origem.
3. **Certificado de cliente**, como em "Caddy e o certificado da Cloudflare".
4. **Clonar e publicar.** O script pergunta o endereço do portal, o domínio em comum com os projetos, o e-mail e a senha do primeiro administrador, e gera os segredos.

   ```
   mkdir -p -m 700 ~/identity-pessoal
   git clone https://github.com/Matheus-Allvz/Identity-Service.git ~/identity-pessoal/codigo
   cd ~/identity-pessoal/codigo && ./deploy-pessoal.sh
   ```

5. **Guardar os segredos:** `./backup-pessoal.sh config`, e leve o arquivo para fora do servidor.
6. **Caddy:** o bloco do portal, abaixo. Nenhum projeto muda ainda.
7. **Conferir de fora:** o portal abre o login; `/site.css` responde `200` e `/verificar`, `404`; `curl -k --resolve portal.<domínio>:443:<IP do servidor> https://portal.<domínio>/` falha no TLS. Erre um login no navegador e confira que o IP gravado é o seu, e não um da Cloudflare:

   ```
   docker exec pessoal-postgres psql -U postgres identity -c 'SELECT event_type, ip_address FROM auth_audit_log ORDER BY created_at DESC LIMIT 5'
   ```

8. **Entrar,** cadastrar o aparelho e guardar os 10 códigos. Depois, deixe vazias (`''`) as duas `PLATFORM_ADMIN_BOOTSTRAP_*` do `segredos.env`, rode o deploy e repita o passo 5: elas só servem enquanto não há administrador.
9. **Backup diário e avisos,** como em "Backup" e "Redis apagado ou cheio".
10. **Depois de 1 hora,** `docker stats --no-stream`: os quatro somam até 450 MB. Quando puder, reinicie o servidor e confira que os quatro voltam.

Se a primeira subida falhar, os contêineres param, e rodar de novo continua de onde parou. Se o Postgres foi interrompido enquanto criava o banco, toda tentativa falha com `role "identity" does not exist`. **Só enquanto existir o arquivo `~/identity-pessoal/primeira-subida`**, que some quando a primeira versão entra no ar, o banco não tem nada a perder e pode ser refeito:

```
ls ~/identity-pessoal/primeira-subida && docker rm -f pessoal-gateway pessoal-identity pessoal-postgres && docker volume rm pessoal-postgres
./deploy-pessoal.sh
```

## Publicar uma versão

```
git checkout main && git pull && ./deploy-pessoal.sh
```

O `git checkout main` importa: depois de uma volta, o clone fica fora do branch, e o `git pull` falha. O script faz um backup testado, sobe a versão nova e só a aceita com os quatro saudáveis e a tela de login respondendo. Se a versão não mudou, nada muda. Ficam guardadas as imagens da versão que entrou e da que saiu; as mais velhas são apagadas.

O build pede 2 GB de memória e 5 GB de disco livres, e o script para antes de começar se não houver. Nesse caso, construa em outra máquina de mesma arquitetura, com o mesmo commit, e traga as imagens: o script usa as que já existirem.

```
V=$(git rev-parse --short=12 HEAD)
docker build -t identity-pessoal/identity:$V . && docker build -t identity-pessoal/gateway:$V -f src/AuthGateway/Dockerfile .
docker save identity-pessoal/identity:$V identity-pessoal/gateway:$V | gzip | ssh <servidor> 'gunzip | docker load'
```

O cache de build é de todos os projetos do servidor, e o Docker o recicla sozinho. `docker system df` mostra quanto ocupa.

## Voltar atrás

Se a versão nova não fica saudável, o script volta sozinho à anterior e sai com erro. Para voltar por decisão sua:

```
git checkout <commit anterior> && ./deploy-pessoal.sh
```

**O código volta, o banco não.** Se a versão nova migrou o banco, a anterior pode subir saudável e falhar no login. Nos dois casos, o script compara as migrações, avisa `O BANCO NÃO VOLTOU` e mostra o backup certo e o comando. Ele não restaura sozinho, porque isso apaga o que entrou depois.

O nome do backup diz com que versão ele serve: `identity-<data>-<versão>.deploy.dump` ou `.diario.dump`. Use o da versão para a qual você voltou. Os que têm `-migrado` foram feitos com o banco já à frente dela: **não** servem para isso.

## Backup

```
./backup-pessoal.sh banco            # dump testado em um Postgres descartável
./backup-pessoal.sh testar <dump>    # só o teste, sem tocar no banco em uso
./backup-pessoal.sh config           # segredos.env cifrado com uma senha que você digita
```

Ficam os 14 últimos diários e, contados à parte, os 14 últimos feitos pelo deploy. Todo dia, pelo cron:

```
15 4 * * * cd ~/identity-pessoal/codigo && ./backup-pessoal.sh banco >> ~/identity-pessoal/backup.log 2>&1
```

Para ser avisado quando ele falha ou não roda, crie no Kuma um monitor do tipo Push com intervalo de 25 horas e ponha o endereço dele em `BACKUP_PUSH_URL`, no `segredos.env`.

**Nada leva as cópias para fora do servidor sozinho.** Da sua máquina, em dois comandos e para duas pastas que não fiquem juntas:

```
scp '<servidor>:identity-pessoal/backups/identity-*.dump' <pasta dos dumps>
scp '<servidor>:identity-pessoal/backups/config-*.cifrado' <outra pasta, em outro lugar>
```

Os dumps têm nomes, e-mails e hashes de senha.

A `MFA_ENCRYPTION_KEY` e a chave de assinatura só estão no backup de configuração. Repita-o a cada troca de segredo e guarde-o **longe** do dump: quem tem os dois lê o segundo fator de todos. Sem ele, um servidor novo restaura as contas, mas ninguém passa pelo segundo fator.

## Restaurar

```
./backup-pessoal.sh restaurar ~/identity-pessoal/backups/<dump>
```

O dump é testado e entra em um banco novo, que troca de nome com o atual. Se o Identity não subir, a troca é desfeita. Depois de conferir, apague o de antes, com o nome que o script mostrou:

```
docker exec pessoal-postgres psql -U postgres -c 'DROP DATABASE identity_antes_<data>'
```

Mudanças feitas depois do backup se perdem, inclusive cortes: confira pessoas suspensas e acessos removidos.

### Volume do Postgres corrompido

É raro: o Postgres se recupera sozinho de uma queda de energia, e disco cheio se resolve liberando espaço. Só siga daqui se ele não sobe, com `PANIC` no `docker logs pessoal-postgres`, e há um dump bom.

**A cópia do volume vem antes de tudo.** O que mudou depois do dump só existe nele, e o `docker volume rm` não tem volta. Rode um comando por vez, e só passe do segundo se ele terminar sem erro:

```
docker stop pessoal-gateway pessoal-identity pessoal-postgres
docker run --rm -v pessoal-postgres:/de:ro -v pessoal-postgres-corrompido:/para postgres:17.11 sh -c 'cp -a /de/. /para/ && diff -r /de /para && echo COPIA IGUAL'
```

Só com `COPIA IGUAL` na tela:

```
docker rm pessoal-postgres && docker volume rm pessoal-postgres
./backup-pessoal.sh restaurar ~/identity-pessoal/backups/<dump>
docker start pessoal-gateway
```

A restauração cria o volume de novo. Guarde o `pessoal-postgres-corrompido` até ter certeza de que nada faz falta.

## Servidor novo, do começo ao fim

**Se o servidor velho ainda responde,** a ordem é outra: faça antes os passos 1 a 3 aqui, com o portal no ar no velho. A versão do passo 2 é a da primeira linha do `compose.em-uso.yml` dele. Só então, no velho:

```
cd ~/identity-pessoal/codigo
docker stop pessoal-gateway pessoal-identity
./backup-pessoal.sh banco
```

Leve esse dump, e não o da madrugada: o que mudasse depois dele se perderia, inclusive suspensões e acessos removidos. **Do `docker stop` até o DNS virar, no passo 6, o portal e os projetos que passam por ele ficam fora do ar.** Não rode o deploy no velho nesse intervalo: ele religaria os dois.

Para desistir, pare o gateway e o Identity do servidor novo, aponte o DNS de volta, se já mudou, e rode no velho `docker start pessoal-identity pessoal-gateway`. O que tiver mudado no novo não volta com ele.

Leve: o último dump, o último `config-*.env.cifrado` e a senha dele, e a cópia do Caddy (`Caddyfile` e `origem-ca.crt`).

1. Faça o passo 1 da primeira publicação e instale o que faltar.
2. Clone e volte o código para a versão que está no nome do dump:

   ```
   mkdir -p -m 700 ~/identity-pessoal
   git clone https://github.com/Matheus-Allvz/Identity-Service.git ~/identity-pessoal/codigo
   cd ~/identity-pessoal/codigo && git checkout <versão do dump>
   ```

3. Traga os segredos. Com eles no lugar, o deploy não pergunta nada:

   ```
   (umask 077; openssl enc -d -aes-256-cbc -pbkdf2 -iter 600000 -in <config>.env.cifrado -out ~/identity-pessoal/segredos.env)
   ```

   Se o passo 1 mostrou a rede ou a porta ocupada, mude `PESSOAL_REDE` ou `PESSOAL_PORTA` nesse arquivo. Exportar a variável não tem efeito aqui: vale o que está nele.
4. Suba e restaure: `./deploy-pessoal.sh` e `./backup-pessoal.sh restaurar <dump>`.
5. Ponha o `Caddyfile` e o `origem-ca.crt` em `/etc/caddy`, valide e recarregue, como abaixo.
6. Na Cloudflare, aponte o registro `portal` e os dos projetos para o IP novo. O certificado de cliente é da zona e não muda.

   O Caddy também precisa do certificado dele, e o pediu no passo 5, com o DNS ainda no velho. As tentativas que falham ficam cada vez mais espaçadas, e até a próxima a Cloudflare mostra 525 ou 526. Virado o DNS, `sudo systemctl restart caddy` recomeça as tentativas, e `sudo journalctl -u caddy -f` mostra o resultado. O `restart` derruba por instantes todos os sites do servidor.
7. Entre com o aparelho de sempre. Refaça as linhas do cron e desligue o servidor velho, para não haver dois bancos.

## Caddy e o certificado da Cloudflare

O Caddy só aceita, nesses endereços, quem apresenta um certificado de cliente assinado por uma CA nossa. A Cloudflare apresenta; quem descobrir o IP do servidor, não. Sem isso, qualquer um escreveria o próprio `CF-Connecting-IP`.

**Criar, na sua máquina** (Git Bash ou Linux). As duas chaves não vão para o servidor:

```
export MSYS_NO_PATHCONV=1; unset OPENSSL_CONF   # Git Bash: sem trocar /CN, e sem a configuração de outro OpenSSL instalado
openssl req -x509 -newkey rsa:2048 -nodes -days 7300 -subj /CN=origem-ca -keyout origem-ca.key -out origem-ca.crt
openssl req -newkey rsa:2048 -nodes -subj /CN=cloudflare -keyout cliente.key -out cliente.csr
echo basicConstraints=CA:FALSE > cliente.ext
openssl x509 -req -in cliente.csr -CA origem-ca.crt -CAkey origem-ca.key -CAcreateserial -days 1825 -extfile cliente.ext -out cliente.crt
```

**Ligar, nesta ordem:**

1. Na Cloudflare, SSL/TLS em Full ou acima. Em Origin Server > Authenticated Origin Pulls > Zone-level, envie `cliente.crt` e `cliente.key` (a CA é recusada) e ligue. Os sites que não pedem certificado não mudam.
2. Copie `origem-ca.crt` para `/etc/caddy/`, legível para o usuário do Caddy.
3. No `Caddyfile`, depois de guardar uma cópia dele, acrescente o que segue. Se a `PESSOAL_PORTA` não é 8100, troque o número: com ele errado, os logins iriam para o programa que usa a 8100.

   ```
   (cloudflare) {
   	tls {
   		client_auth {
   			mode require_and_verify
   			trust_pool file /etc/caddy/origem-ca.crt
   		}
   	}
   }

   portal.<domínio> {
   	import cloudflare
   	reverse_proxy 127.0.0.1:8100 {
   		header_up X-Real-IP {header.CF-Connecting-IP}
   		header_up -CF-Connecting-IP
   		header_up -X-Forwarded-For
   	}
   }
   ```

   O `(login)`, para cada projeto que passar a exigir o portal, está na [ADR-27 §2.8](../.tekumi/spec/007-identity-pessoal/adr-027.md). Vale a mesma troca de porta, e o `(cloudflare)` é o daqui, com a nossa CA.
4. `sudo caddy validate --config /etc/caddy/Caddyfile && sudo systemctl reload caddy`. Se der errado, a cópia guardada e outro `reload` desfazem.

**Validade:** 5 anos o certificado de cliente, 20 anos a CA. Com qualquer um dos dois vencido, ninguém entra. Anote as **duas** datas e crie na Cloudflare o aviso de vencimento, que só cobre o de cliente:

```
openssl x509 -enddate -noout -in cliente.crt
openssl x509 -enddate -noout -in origem-ca.crt
```

**Renovar o de cliente,** na pasta onde estão `origem-ca.key` e `origem-ca.crt`: repita os comandos de "Criar", **menos** o `openssl req -x509`, que faria outra CA. Confira com `openssl verify -CAfile origem-ca.crt cliente.crt` e envie o novo à Cloudflare. O servidor não muda enquanto a CA vale. Faça-o com ela ainda longe do fim: o certificado não vale mais que a CA que o assinou. Trocar a CA mexe no servidor, e é refazer esta seção inteira.

**Cópia:** guarde fora do servidor o `Caddyfile` e `origem-ca.crt`, a cada mudança. `origem-ca.key` e `cliente.key` ficam com o backup de configuração: sem a primeira, renovar vira trocar a CA.

## Recuperar uma conta

Para quem perdeu o aparelho e os códigos, sem outro administrador que ajude. Com `--nova-senha`, imprime uma senha temporária, a trocar em `/trocar-senha`.

```
docker exec pessoal-identity dotnet IdentityService.dll recuperar-conta <email> [--nova-senha]
```

## Abrir os sistemas com o login fora do ar

Da sua máquina, por túnel SSH, sem passar pelo Caddy nem pelo portal: `ssh -N -L 9000:127.0.0.1:<porta interna> <servidor>` e abra `http://localhost:9000`. A porta interna de cada sistema (Grafana, Kuma) está no `reverse_proxy` dele no Caddy. O sistema que confia no cabeçalho do portal não recebe identidade nenhuma por aqui: use o login próprio dele.

## Trocar segredos

Edite `~/identity-pessoal/segredos.env`, rode `./deploy-pessoal.sh` e refaça o backup de configuração.

| Segredo | Antes ou depois da troca |
|---|---|
| `DB_PASSWORD` | Mude também no banco, como abaixo: só o arquivo derruba o Identity |
| `POSTGRES_PASSWORD` | O mesmo, com o papel `postgres` |
| `JWT_RSA_PRIVATE_KEY_PEM` | O `.env.example` tem o comando que gera. Todos saem em até 1 minuto e entram de novo |
| `MFA_ENCRYPTION_KEY` | Só se vazar: ninguém mais passa pelo segundo fator. Rode `recuperar-conta` para cada conta que o tem; o administrador cadastra o aparelho de novo ao entrar |
| `RESEND_API_KEY` | Nada além do deploy |

```
nova=$(openssl rand -hex 24)
sed -i '/^DB_PASSWORD=/d' ~/identity-pessoal/segredos.env
echo "DB_PASSWORD='$nova'" >> ~/identity-pessoal/segredos.env
echo "ALTER ROLE identity PASSWORD '$nova'" | docker exec -i pessoal-postgres psql -U postgres
./deploy-pessoal.sh
```

## Redis apagado ou cheio

Todos saem e entram de novo. Convites e códigos pendentes se perdem: reenvie. A contagem de códigos errados zera. As chaves dos formulários só voltam a ser guardadas quando o gateway reinicia: `docker restart pessoal-gateway`.

O Redis recusa gravação aos 40 MB de dados, e o portal responde "fora do ar". O contêiner tem 64 MB: com o limite de dados igual, ele era morto por memória. O alerta é aos 70%, 28 MB. No Kuma, crie um monitor do tipo Push com intervalo de 10 minutos e, no cron:

```
*/5 * * * * [ "$(docker exec pessoal-redis redis-cli info memory | tr -d '\r' | sed -n 's/^used_memory://p')" -lt 29360128 ] && curl -fsS -o /dev/null '<endereço do Push>'
```

## O script não sabe a versão no ar

`o banco já existe, mas compose.em-uso.yml não diz a versão no ar`: o arquivo se perdeu ou ficou cortado. Refaça-o com a versão do contêiner:

```
V=$(docker inspect -f '{{.Config.Image}}' pessoal-identity | cut -d: -f2)
{ echo "# versão no ar: $V"; git show "$V:compose.pessoal.yml"; } > ~/identity-pessoal/compose.em-uso.yml
```

## Relógio adiantado

Os códigos do aplicativo falham; os de recuperação, não. Corrija com `sudo timedatectl set-ntp true`. Depois disso, a pessoa pode ser recusada até a hora alcançar o último código aceito e o corte de sessões, gravados no futuro.

## `CREATEROLE`

A primeira migração cria o papel `identity_app`, o que pede `CREATEROLE` ao dono do banco. Aqui não é preciso: o `pessoal/criar-banco.sh` já cria o papel, e o serviço entra como `identity`, sem privilégio de superusuário. Em um Postgres preparado de outro jeito, dê um dos dois ao dono, como superusuário:

```
ALTER ROLE <dono> CREATEROLE;
-- ou, sem CREATEROLE:
CREATE ROLE identity_app NOLOGIN; GRANT identity_app TO <dono> WITH ADMIN OPTION;
```
