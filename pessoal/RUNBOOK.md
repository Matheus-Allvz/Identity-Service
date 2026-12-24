# Edição pessoal no servidor

Quatro contêineres (`pessoal-gateway`, `pessoal-identity`, `pessoal-postgres`, `pessoal-redis`), só com `127.0.0.1:8100` publicada. O clone fica em `~/identity-pessoal/codigo`. Fora dele, em `~/identity-pessoal`, ficam `segredos.env`, `backups/`, a versão no ar e o compose dela.

## Subir

O servidor precisa de Docker 25 ou mais novo com o plugin compose, `git`, `openssl`, `curl`, relógio sincronizado (`timedatectl` mostra `System clock synchronized: yes`) e duas CPUs. Com uma só, uma rajada de logins atrasa quem já entrou.

```
mkdir -p -m 700 ~/identity-pessoal
git clone https://github.com/Matheus-Allvz/Identity-Service.git ~/identity-pessoal/codigo
cd ~/identity-pessoal/codigo
./deploy-pessoal.sh
```

Na primeira vez, o script pergunta o endereço do portal, o domínio em comum com os projetos, o e-mail e a senha do primeiro administrador, e gera os segredos. Em seguida, faça a cópia cifrada deles (abaixo). As próximas versões são `git pull` e `./deploy-pessoal.sh`. Se a versão não mudou, nada muda.

Depois do primeiro login, deixe vazias (`''`) as duas `PLATFORM_ADMIN_BOOTSTRAP_*` do `segredos.env` e rode o script de novo: elas só servem enquanto não há administrador.

Depois de um reboot, os quatro voltam sozinhos, em qualquer ordem, se o Docker sobe com o servidor (`systemctl is-enabled docker`). A exceção é o que alguém parou com `docker stop`: continua parado. `./deploy-pessoal.sh` o traz de volta.

O build usa cerca de 1 GB de disco e bastante memória. Se faltar, construa em outra máquina de mesma arquitetura, com o mesmo commit, e traga as imagens: o script usa as que já existirem.

```
V=$(git rev-parse --short=12 HEAD)
docker build -t identity-pessoal/identity:$V . && docker build -t identity-pessoal/gateway:$V -f src/AuthGateway/Dockerfile .
docker save identity-pessoal/identity:$V identity-pessoal/gateway:$V | gzip | ssh <servidor> 'gunzip | docker load'
```

## Voltar atrás

Se a versão nova não fica saudável, o script volta sozinho à anterior e sai com erro. Para voltar por decisão sua, a imagem antiga ainda existe:

```
git checkout <commit anterior> && ./deploy-pessoal.sh
```

Voltar a imagem não desfaz uma migração do banco. Se a versão nova migrou, restaure também o backup que o script fez antes de trocá-la.

## Backup

```
./backup-pessoal.sh banco            # dump testado em um Postgres descartável; ficam os 14 últimos
./backup-pessoal.sh testar <dump>    # só o teste, sem tocar no banco em uso
./backup-pessoal.sh config           # segredos.env cifrado com uma senha que você digita
```

Todo dia, pelo cron: `15 4 * * * cd ~/identity-pessoal/codigo && ./backup-pessoal.sh banco >> ~/identity-pessoal/backup.log 2>&1`. Leve os dumps para fora do servidor: eles têm nomes, e-mails e hashes de senha.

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

Em um servidor novo, traga antes os segredos e só então suba e restaure:

```
umask 077; mkdir -p ~/identity-pessoal
openssl enc -d -aes-256-cbc -pbkdf2 -iter 600000 -in <config>.env.cifrado -out ~/identity-pessoal/segredos.env
```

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
sed -i "s/^DB_PASSWORD=.*/DB_PASSWORD='$nova'/" ~/identity-pessoal/segredos.env
echo "ALTER ROLE identity PASSWORD '$nova'" | docker exec -i pessoal-postgres psql -U postgres
./deploy-pessoal.sh
```

## Redis apagado

Todos saem e entram de novo. Convites e códigos pendentes se perdem: reenvie. A contagem de códigos errados zera. As chaves dos formulários só voltam a ser guardadas quando o gateway reinicia: `docker restart pessoal-gateway`.

O Redis recusa gravação aos 40 MB de dados, e o portal responde "fora do ar". O contêiner tem 64 MB: com o limite de dados igual, ele era morto por memória. O alerta é aos 70%, 28 MB. No Kuma, crie um monitor do tipo Push com intervalo de 10 minutos e, no cron:

```
*/5 * * * * [ "$(docker exec pessoal-redis redis-cli info memory | tr -d '\r' | sed -n 's/^used_memory://p')" -lt 29360128 ] && curl -fsS -o /dev/null '<endereço do Push>'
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
