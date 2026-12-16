# Manual de implementação: Identity-Service (Autenticação)

Este manual mostra como reproduzir o serviço de autenticação do Portal B2B **na sua própria máquina**, só com o conteúdo deste repositório (ou do pacote zip). Ele não depende da VPS, da AWS nem de nenhum segredo da equipe: a chave de assinatura, as senhas e os hashes você gera na hora.

Ao final você terá: PostgreSQL, Redis e Kafka em contêineres; o Identity-Service rodando com as migrações aplicadas; um administrador da plataforma criado na subida; uma empresa e um usuário criados pela API; o roteiro de login, troca de contexto, refresh, logout, troca de senha e "esqueci minha senha" conferido com `curl`; e a gestão de usuários (convite, listagem paginada, papéis, suspensão, remoção e a proteção contra empresa sem admin) exercitada da mesma forma.

> **Como este manual foi testado.** Cada comando abaixo foi executado em 16/12/2026, numa cópia limpa exportada da `main` com a gestão de usuários (commit `f77b0a7`) (`git archive`, sem `.env`), em Windows 11 com Git Bash, Docker 29.7.2 e Docker Compose v5.5.1. Os tempos citados são dessa execução. Os itens que não puderam ser executados estão marcados como **pendente**, com o motivo.

## Sumário

1. [Pré-requisitos](#1-pré-requisitos)
2. [Configuração](#2-configuração)
3. [Subida local](#3-subida-local)
4. [Roteiro de verificação](#4-roteiro-de-verificação)
5. [Validação do token por outro serviço, métricas e logs](#5-validação-do-token-por-outro-serviço-métricas-e-logs)
6. [Testes automatizados](#6-testes-automatizados)
7. [Deploy de referência (VPS e AWS)](#7-deploy-de-referência-vps-e-aws)
8. [Problemas comuns](#8-problemas-comuns)
9. [Limpeza](#9-limpeza)

---

## 1. Pré-requisitos

| Ferramenta | Versão testada | Para quê |
|---|---|---|
| Docker Engine / Docker Desktop | 29.7.2 | Rodar PostgreSQL, Redis, Kafka e o serviço. |
| Docker Compose (plugin `docker compose`) | v5.5.1 | Subir os contêineres. Qualquer v2 recente serve. |
| Shell POSIX: bash (Linux/macOS), Git Bash ou WSL (Windows) | Git Bash 2.x | Os comandos do manual são de bash. |
| `curl` e `openssl` | curl 8.x, OpenSSL 3.5.7 | Chamar a API e gerar a chave RSA. O Git Bash já traz os dois. |
| SDK do .NET | 10.0.405 | **Só para rodar os testes** (seção 6). A subida não precisa: a imagem compila o código dentro do Docker. |
| Node.js (opcional) | 24.18.1 | Só para o exemplo de validação do token com o SDK TypeScript (seção 5.1). |

**SDK do .NET.** O `global.json` pede `10.0.402` com `rollForward: latestPatch`, ou seja, aceita qualquer `10.0.4xx` igual ou maior que `10.0.402` (o teste usou `10.0.405`). Confira com `dotnet --version` dentro da pasta do projeto. Se aparecer erro de SDK não encontrado, instale um SDK `10.0.4xx` (seção 8).

**Portas usadas no computador:** só `127.0.0.1:8081` (o serviço). PostgreSQL, Redis e Kafka ficam na rede interna do Docker, sem porta publicada; por isso não há conflito com um PostgreSQL ou Redis que você já tenha instalado.

**Imagens baixadas na primeira vez** (cerca de 1,5 GB no total): `postgres:17.6`, `redis:7.4.6`, `apache/kafka:3.9.1`, `mcr.microsoft.com/dotnet/sdk:10.0.402` e `mcr.microsoft.com/dotnet/aspnet:10.0.13`.

**Arquitetura, em uma frase.** O Identity-Service é uma API ASP.NET Core (.NET 10) que autentica pessoas e contas de serviço, emite JWT RS256 de 15 minutos e refresh tokens rotativos, publica a chave pública em JWKS e isola os dados por empresa (tenant) com Row Level Security do PostgreSQL. O Redis guarda a lista de tokens revogados e os limites, e o Kafka recebe os eventos de domínio pela outbox. O relatório técnico (`Docs/Relatorio-Tecnico-Versao-Estavel.md`, quando presente no pacote) e a especificação em `Etapa2/spec-v2/` explicam o porquê de cada decisão.

---

## 2. Configuração

Todos os comandos rodam **na pasta raiz do projeto** (onde ficam `docker-compose.yml` e `.env.example`).

### 2.1 Redes Docker

Os arquivos compose usam duas redes externas. Crie-as uma vez (se já existirem, o Docker responde `already exists`, e está tudo certo):

```bash
docker network create identity-net
docker network create observability-net
```

### 2.2 Arquivo `.env`

```bash
cp .env.example .env
# A senha do banco local é a definida em docker-compose.infra.yml (POSTGRES_PASSWORD), só para teste local:
sed -i 's/Password=TROQUE_AQUI/Password=identity-test/' .env
```

> macOS: o `sed -i` do BSD exige um argumento vazio: `sed -i '' 's/.../.../' .env`. Vale para todos os `sed -i` deste manual.

O `.env` nunca vai para o Git (está no `.gitignore`). As variáveis obrigatórias são só duas:

| Variável | O que é |
|---|---|
| `DB_CONNECTION_STRING` | Conexão com o PostgreSQL. O `.env.example` já aponta para o contêiner `postgres`. |
| `JWT_RSA_PRIVATE_KEY_PEM` | Chave privada RSA (2048 bits ou mais) que assina os tokens. Gerada no passo 2.3. |

Todas as outras têm padrão. A lista completa, com padrão e efeito de cada uma, está no `README.md`, seção **"Configuração opcional do serviço"**, e as do "esqueci minha senha" em `Docs/Esqueci-Senha-Operacao.md` §2.

A gestão de usuários (passo 4.11) acrescenta três variáveis, já repassadas pelo `docker-compose.yml` com padrão seguro. Você não precisa mexer nelas:

| Variável | Padrão | Efeito |
|---|---|---|
| `INVITE_CODE_TTL_HOURS` | `72` (de 1 a 168) | Validade do código de convite enviado por e-mail. |
| `EMAIL_CHANGE_CODE_TTL_MINUTES` | `30` (de 5 a 120) | Validade do código de troca de e-mail. |
| `USUARIO_EVENT_ENABLED` | `false` | Liga o evento `usuario_atualizado` na outbox. **Deixe desligado:** ele só deve ser ligado quando o tópico `usuario_atualizado` existir no Kafka do ambiente (sem o tópico criado antes, o broker pode criá-lo sem compactação). Desligado, nada é gravado na outbox, e as rotas funcionam igual. |

O convite e a troca de e-mail usam o mesmo envio do "esqueci minha senha" (`PASSWORD_RESET_ENABLED`, `RESEND_API_KEY` e `PASSWORD_RESET_EMAIL_FROM`).

> **Atenção:** o `docker-compose.yml` não repassa o `.env` inteiro ao contêiner, só as variáveis listadas no bloco `x-app-environment`. Uma variável que não está nessa lista (por exemplo `METRICS_ENABLED`) precisa do arquivo de sobreposição do passo 2.5.

### 2.3 Chave RSA de assinatura

A chave vai numa linha só, com as quebras de linha escritas como `\n` (o serviço as converte de volta). O comando gera a chave e a grava direto no `.env`, sem criar arquivo `.pem`:

```bash
sed -i '/^JWT_RSA_PRIVATE_KEY_PEM=/d' .env
printf 'JWT_RSA_PRIVATE_KEY_PEM="%s"\n' \
  "$(openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 2>/dev/null | awk '{printf "%s\\n", $0}')" >> .env
```

Conferência, sem mostrar a chave (o esperado é `1`):

```bash
grep -c '^JWT_RSA_PRIVATE_KEY_PEM="-----BEGIN [A-Z ]*KEY-----\\n' .env
```

Fora dos ambientes `Development` e `Testing`, o serviço valida a chave na subida: PEM ilegível, chave que não é RSA ou menor que 2048 bits encerra o processo com uma mensagem clara (sem exibir a chave).

### 2.4 Imagem e hash do primeiro administrador

Sem um administrador da plataforma (`PLATFORM_ADMIN`) ninguém consegue criar grupos, empresas e usuários pela API. O serviço cria esse primeiro admin **na subida**, a partir de um e-mail e de um **hash** Argon2id (nunca a senha em texto).

Primeiro, construa a imagem (de 1 a 2 minutos na primeira vez):

```bash
docker compose build identity-service-blue
```

Depois, gere o hash com o subcomando `hash-password` da própria imagem. Ele lê a senha da entrada padrão e imprime só o hash, sem subir o servidor:

```bash
# Escolha a senha do admin (ela não aparece na tela). Mínimo de 12 caracteres, com maiúscula, minúscula, dígito e especial.
read -rs ADMIN_PASSWORD
HASH=$(printf '%s\n' "$ADMIN_PASSWORD" | docker run --rm -i identity-service:latest hash-password)
echo "${HASH:0:31}"     # deve mostrar: $argon2id$v=19$m=19456,t=2,p=1$
```

Grave o admin no `.env`. O hash tem `$` e por isso vai **entre aspas simples**; sem elas o compose interpreta cada `$` e o hash chega corrompido:

```bash
cat >> .env <<EOF

# Primeiro admin da plataforma (só local; remova depois de confirmar o login)
PLATFORM_ADMIN_BOOTSTRAP_EMAIL=admin@exemplo.test
PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH='$HASH'
PLATFORM_ADMIN_BOOTSTRAP_NAME=Admin Local
METRICS_ENABLED=true
LOG_FORMAT=json
EOF
unset HASH
```

Mantenha `ADMIN_PASSWORD` no terminal: ele é usado no roteiro da seção 4. Os endereços `@exemplo.test` são fictícios (o domínio `.test` é reservado e nunca recebe e-mail).

### 2.5 Arquivo de sobreposição do compose

As variáveis do primeiro admin estão comentadas no `docker-compose.yml`, porque em produção só a AWS as recebe. Para o teste local, crie um `docker-compose.override.yml` (o compose o lê automaticamente, junto com o `docker-compose.yml`). Ele também liga as métricas e os logs JSON:

```bash
cat > docker-compose.override.yml <<'EOF'
services:
  identity-service-blue:
    environment:
      PLATFORM_ADMIN_BOOTSTRAP_EMAIL: ${PLATFORM_ADMIN_BOOTSTRAP_EMAIL}
      PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH: ${PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH}
      PLATFORM_ADMIN_BOOTSTRAP_NAME: ${PLATFORM_ADMIN_BOOTSTRAP_NAME}
      METRICS_ENABLED: ${METRICS_ENABLED:-false}
      LOG_FORMAT: ${LOG_FORMAT:-text}
EOF
```

Esse arquivo é só da sua máquina: não o envie para o repositório.

---

## 3. Subida local

### 3.1 Infraestrutura: PostgreSQL, Redis e Kafka

```bash
docker compose -f docker-compose.infra.yml up -d --wait
docker compose -f docker-compose.infra.yml ps
```

Esperado (cerca de 20 s): `identity-postgres`, `identity-redis` e `identity-kafka` com estado `healthy`. Os dados ficam nos volumes `identity_postgres_data`, `identity_redis_data` e `identity_kafka_data`.

### 3.2 O serviço

O `docker-compose.yml` tem dois slots iguais, **blue** (porta 8081) e **green** (porta 8082), usados no deploy sem parada (seção 7). Localmente basta um:

```bash
docker compose up -d --wait identity-service-blue
docker compose ps
```

Esperado (cerca de 15 s): `identity-service-blue ... (healthy)   127.0.0.1:8081->8080/tcp`.

**Migrações automáticas.** Com `AUTO_MIGRATE=true` (padrão), o serviço cria o esquema na subida, tomando um *advisory lock* no PostgreSQL para que dois slots subindo juntos não migrem ao mesmo tempo. Os quatro papéis fixos (`BUYER_OPERATOR`, `SUPPLIER_SALES`, `CARRIER_DISPATCHER` e `GROUP_MANAGER`) já vêm na migração. A quinta migração, `AddUserManagement`, é a da gestão de usuários: amplia os tipos de auditoria para 36, acrescenta as permissões novas do `GROUP_MANAGER` o estado `DELETED` da conta e a função de anonimização da auditoria. Onde o banco é dos DBAs (AWS), o mesmo DDL está em `Docs/DDL-AWS-GestaoUsuarios-Pedido1.sql`, com a volta em `...-Pedido1-Volta.sql`. Confira no log:

```bash
docker logs identity-service-blue 2>&1 | grep -E 'Aplicando|Migra|Primeiro admin|listening'
```

Esperado:

```
... "Aplicando 5 migração(ões) pendente(s): 20261103011650_InitialCreate, 20261117001520_AddServiceAccount, 20261204004614_AddUserProvisioning, 20261208101733_AddEmpresaAtualizadaTopic, 20261212212541_AddUserManagement. Já aplicadas: 0."
... "Migrações aplicadas: ..."
... "Primeiro admin da plataforma: criado (user_id <uuid>)."
... "Now listening on: http://[::]:8080"
```

Com `LOG_FORMAT=json` os acentos aparecem escapados (`\u00E7`); é o JSON padrão.

Também aparece um aviso de Kafka, `Coordinator load in progress: retrying`, nos primeiros segundos. É normal: o broker acabou de subir. Sem um OpenTelemetry Collector (`otel-collector`) na rede, a exportação de traces falha em silêncio e o serviço funciona normalmente.

### 3.3 Dados de demonstração (opcional)

Há dois caminhos. Você pode usar os dois.

**a) Pela API (recomendado e usado no roteiro da seção 4).** O próprio roteiro cria um grupo, uma empresa e um usuário a partir do primeiro admin. Para uma carga maior (matriz, filial, transportadora e quatro perfis), use a coleção do Postman `Docs/postman-carga-contas-teste.json`, que segue o passo a passo do `README.md`, seção "Carga das contas de teste pela API": crie um ambiente local do Postman, preencha `baseUrl` (`http://127.0.0.1:8081`), `adminEmail`, `adminPassword`, os CNPJs e as senhas, e rode a coleção na ordem pelo Collection Runner.

**b) Pelo script SQL `seed-demo.sql`.** Ele grava direto no banco um grupo econômico fictício ("AgroBrasil"), três empresas, cinco usuários (admin da empresa, fornecedor, comprador, transportador e um admin da plataforma) e duas contas de serviço. Rode **depois** da subida do serviço (as tabelas são criadas pelas migrações):

```bash
docker exec -i identity-postgres psql -U identity -d identity -v ON_ERROR_STOP=1 < seed-demo.sql
```

Esperado no fim: `INSERT 0 6`, `INSERT 0 2`, `UPDATE 1`. Os e-mails são `admin@`, `fornecedor@`, `comprador@`, `transportador@` e `platform-admin@agrobrasil.com.br`, e a senha de demonstração, igual para todos, está no comentário da seção 4 do próprio `seed-demo.sql`. O seed é **só para uso local**: o `deploy.sh` nunca o aplica, a menos que `APPLY_DEMO_SEED=true` seja passado explicitamente.

---

## 4. Roteiro de verificação

O roteiro usa só `curl` e um pequeno leitor de campo JSON com `sed` (não precisa de `jq`). Rode os blocos na ordem, **no mesmo terminal**, porque cada um usa variáveis do anterior. Todos os e-mails e senhas são fictícios ou gerados na hora. A coleção `Docs/postman-collection-b2b.json` tem as mesmas rotas, se você preferir o Postman.

A documentação interativa fica em `http://127.0.0.1:8081/swagger` (contrato em `/openapi.json`).

```bash
BASE=http://127.0.0.1:8081
campo() { sed -n "s/.*\"$1\":\"\([^\"]*\)\".*/\1/p"; }   # lê um campo de texto do JSON
```

### 4.1 Saúde

```bash
curl -s -o /dev/null -w 'live %{http_code}\n'  $BASE/health/live
curl -s $BASE/health/ready; echo
```

Esperado: `live 200` e `{"status":"UP","checks":{"database":"UP","redis":"UP"}}`.

### 4.2 JWKS (chave pública)

```bash
curl -s $BASE/.well-known/jwks.json; echo
```

Esperado: uma chave com `"kty":"RSA"`, `"alg":"RS256"` e `"kid":"key-2026-02"` (o `kid` vem de `JWT_KEY_ID`). É por aqui que os outros serviços validam os tokens sem chamar o Identity a cada requisição.

### 4.3 Login do admin e `/auth/me`

```bash
RESP=$(curl -s -X POST $BASE/api/v1/auth/login -H 'Content-Type: application/json' \
  -d "{\"email\":\"admin@exemplo.test\",\"password\":\"$ADMIN_PASSWORD\"}")
ADMIN_TOKEN=$(echo "$RESP" | campo access_token)
echo "${#ADMIN_TOKEN} caracteres"
curl -s $BASE/api/v1/auth/me -H "Authorization: Bearer $ADMIN_TOKEN"; echo
```

Esperado: um token com cerca de 900 caracteres, e o `/auth/me` com `"platform_role":"PLATFORM_ADMIN"` e `"view_mode":"NONE"`. O login responde `access_token` (15 min), `refresh_token` (7 dias), `user` e `available_contexts`, a lista das empresas e dos perfis em que a pessoa pode entrar (vazia para o admin, que não pertence a nenhuma empresa).

Depois de confirmar este login, **remova do `.env` as três linhas `PLATFORM_ADMIN_BOOTSTRAP_*`**: a conta já existe e, enquanto as variáveis estiverem definidas, cada subida registra o aviso `variáveis do primeiro admin ainda definidas; remova-as`.

### 4.4 Criar grupo, empresa e usuário

```bash
RESP=$(curl -s -X POST $BASE/api/v1/economic-groups -H "Authorization: Bearer $ADMIN_TOKEN" \
  -H 'Content-Type: application/json' -d '{"name":"Grupo Exemplo"}')
echo "$RESP"; GROUP_ID=$(echo "$RESP" | campo group_id)

RESP=$(curl -s -X POST $BASE/api/v1/tenants -H "Authorization: Bearer $ADMIN_TOKEN" \
  -H 'Content-Type: application/json' \
  -d "{\"group_id\":\"$GROUP_ID\",\"cnpj\":\"11444777000161\",\"legal_name\":\"Empresa Exemplo Ltda\",\"branch_type\":\"HQ\",\"geo_lat\":-15.79,\"geo_lng\":-47.88,\"scopes\":[\"BUYER\",\"TENANT_ADMIN\"]}")
echo "$RESP"; TENANT_ID=$(echo "$RESP" | campo id)

BUYER_ROLE=01900000-0000-7000-8000-000000000001   # BUYER_OPERATOR, papel fixo criado pela migração
RESP=$(curl -s -X POST $BASE/api/v1/tenants/$TENANT_ID/users -H "Authorization: Bearer $ADMIN_TOKEN" \
  -H 'Content-Type: application/json' \
  -d "{\"email\":\"comprador@exemplo.test\",\"name\":\"Comprador Exemplo\",\"credential_mode\":\"TEMPORARY_PASSWORD\",\"role_ids\":[\"$BUYER_ROLE\"],\"is_owner\":false,\"can_view_group\":false}")
TEMP_PASSWORD=$(echo "$RESP" | campo temporary_password)
echo "$RESP" | sed 's/"temporary_password":"[^"]*"/"temporary_password":"..."/'
```

Esperado: `201` nas três criações. O grupo devolve `group_id`, a empresa devolve `id` e `"scopes":["BUYER","TENANT_ADMIN"]`, e o usuário devolve `"must_change_password":true`, `"roles":["BUYER_OPERATOR"]` e uma **senha temporária** (válida por 72 h, `TEMP_PASSWORD_TTL_HOURS`), que só aparece nesta resposta e nunca é guardada em claro.

O CNPJ precisa ter dígito verificador válido e não pode se repetir. Para criar outra empresa, use outro CNPJ válido de teste. Repetir o mesmo devolve `409`.

Os IDs dos quatro papéis fixos: `...0001` `BUYER_OPERATOR`, `...0002` `SUPPLIER_SALES`, `...0003` `CARRIER_DISPATCHER` e `...0004` `GROUP_MANAGER` (prefixo `01900000-0000-7000-8000-00000000000`). O papel só pode ser dado se o escopo correspondente estiver ativo na empresa (por exemplo, `BUYER` para `BUYER_OPERATOR`).

### 4.5 Primeiro acesso: troca da senha temporária

```bash
curl -s -X POST $BASE/api/v1/auth/login -H 'Content-Type: application/json' \
  -d "{\"email\":\"comprador@exemplo.test\",\"password\":\"$TEMP_PASSWORD\"}"; echo

NOVA_SENHA="Nova-$(openssl rand -hex 6)-Ok1!"
curl -s -o /dev/null -w 'change-password %{http_code}\n' -X POST $BASE/api/v1/auth/change-password \
  -H 'Content-Type: application/json' \
  -d "{\"email\":\"comprador@exemplo.test\",\"current_password\":\"$TEMP_PASSWORD\",\"new_password\":\"$NOVA_SENHA\"}"
```

Esperado: o login com a senha temporária é recusado com `403 ERR-AUTH-011` ("Troca de palavra-passe obrigatória"), e a troca responde `change-password 204`. A senha nova precisa ter de 12 a 128 caracteres, com maiúscula, minúscula, dígito e caractere especial (senão, `422 ERR-VAL-003`).

### 4.6 Login, troca de contexto e `/auth/me`

```bash
RESP=$(curl -s -X POST $BASE/api/v1/auth/login -H 'Content-Type: application/json' \
  -d "{\"email\":\"comprador@exemplo.test\",\"password\":\"$NOVA_SENHA\"}")
TOKEN=$(echo "$RESP" | campo access_token)
REFRESH=$(echo "$RESP" | campo refresh_token)
echo "$RESP" | sed 's/"access_token":"[^"]*"/"access_token":"..."/; s/"refresh_token":"[^"]*"/"refresh_token":"..."/'; echo

RESP=$(curl -s -X POST $BASE/api/v1/auth/switch-context -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' \
  -d "{\"view_mode\":\"SINGLE\",\"target_scope\":\"BUYER\",\"target_tenant_id\":\"$TENANT_ID\"}")
CTX_TOKEN=$(echo "$RESP" | campo access_token)
curl -s $BASE/api/v1/auth/me -H "Authorization: Bearer $CTX_TOKEN"; echo
```

Esperado: o login devolve um token **pré-contexto** (`view_mode` `NONE`) e, em `available_contexts`, a empresa criada com `"available_scopes":["BUYER"]`. O `switch-context` devolve um token novo e o `/auth/me` mostra `"view_mode":"SINGLE"`, `"active_scope":"BUYER"`, o `tenant_id` e as permissões do papel (`demanda:criar`, `demanda:listar`, `leilao:participar`, `pedido:visualizar`, `produtos:criar`).

Atalhos: `"auto_context":true` no login entra direto quando a pessoa tem um único vínculo, e `target_tenant_id` com `target_scope` entra direto num contexto escolhido. `view_mode` `MACRO_GROUP` dá a visão consolidada do grupo a quem tem `can_view_group`.

### 4.7 Refresh

```bash
RESP=$(curl -s -X POST $BASE/api/v1/auth/refresh -H 'Content-Type: application/json' \
  -d "{\"refresh_token\":\"$REFRESH\"}")
echo "$RESP" | sed 's/"access_token":"[^"]*"/"access_token":"..."/; s/"refresh_token":"[^"]*"/"refresh_token":"..."/'; echo
```

Esperado: `200` com um par novo (`access_token` e `refresh_token`). O refresh token é **rotativo**: o antigo deixa de valer. O teste do reuso fica no passo 4.9.

### 4.8 Logout

```bash
curl -s -o /dev/null -w 'logout %{http_code}\n' -X POST $BASE/api/v1/auth/logout -H "Authorization: Bearer $CTX_TOKEN"
curl -s -w ' -> %{http_code}\n' $BASE/api/v1/auth/me -H "Authorization: Bearer $CTX_TOKEN"
```

Esperado: `logout 204`, e o mesmo token passa a dar `401 ERR-AUTH-002`, porque o `jti` vai para a *denylist* no Redis até expirar.

### 4.9 Detecção de reuso do refresh token

O `REFRESH` do passo 4.6 pertence à sessão encerrada no logout: reapresentá-lo agora dá só `401 ERR-AUTH-005` (refresh revogado). Para ver a detecção de reuso, abra uma sessão nova, gire o refresh uma vez e reapresente o antigo:

```bash
R1=$(curl -s -X POST $BASE/api/v1/auth/login -H 'Content-Type: application/json' \
  -d "{\"email\":\"comprador@exemplo.test\",\"password\":\"$NOVA_SENHA\"}" | campo refresh_token)
curl -s -o /dev/null -w 'primeiro refresh %{http_code}\n' -X POST $BASE/api/v1/auth/refresh \
  -H 'Content-Type: application/json' -d "{\"refresh_token\":\"$R1\"}"
curl -s -w ' -> %{http_code}\n' -X POST $BASE/api/v1/auth/refresh -H 'Content-Type: application/json' \
  -d "{\"refresh_token\":\"$R1\"}"
```

Esperado: `primeiro refresh 200` e depois `401 ERR-AUTH-006` ("Reuso de refresh token detetado e sessão revogada"). Reapresentar um refresh já girado é tratado como roubo: a família de sessões é revogada. Um login feito no mesmo segundo da revogação também é recusado (`403 ERR-AUTH-004`); espere um ou dois segundos antes do próximo passo.

### 4.10 "Esqueci minha senha" sem o provedor de e-mail

Em produção, o código de recuperação é enviado por e-mail pelo provedor **Resend**, que exige uma chave de API (`RESEND_API_KEY`) e um domínio de remetente verificado, coisas que você não tem. Sem a chave, o comportamento é este:

- Com `PASSWORD_RESET_ENABLED=false` (padrão do `.env.example`), o pedido responde `202` e não faz nada, e a confirmação responde sempre `401 ERR-AUTH-001`.
- Com `PASSWORD_RESET_ENABLED=true` e **sem** chave nem remetente, a subida registra o aviso `Recuperação de senha ligada sem configuração de e-mail (RESEND_API_KEY, PASSWORD_RESET_EMAIL_FROM): nenhum código será enviado.`, o pedido continua respondendo `202` (sempre a mesma resposta, para não revelar se o e-mail existe) e **nenhum código é gerado**. A confirmação funciona normalmente se houver um código válido no Redis.

Para simular o e-mail, você mesmo grava um código no Redis, no formato que o serviço grava: `pwreset:code:<user_id>` = `<hash Argon2id do código>|<impressão da senha atual>`, em que a impressão são os 16 primeiros caracteres hexadecimais do SHA-256 do hash da senha atual. A impressão faz o código perder a validade se a senha mudar por outro caminho.

```bash
# 1) Ligar a funcionalidade e RECRIAR o contêiner (docker restart não relê o .env)
sed -i 's/^PASSWORD_RESET_ENABLED=.*/PASSWORD_RESET_ENABLED=true/' .env
docker compose up -d --wait --force-recreate identity-service-blue

# 2) O pedido, como o front faria (responde 202 e não envia nada)
curl -s -w ' -> %{http_code}\n' -X POST $BASE/api/v1/auth/password-reset/request \
  -H 'Content-Type: application/json' -d '{"email":"comprador@exemplo.test"}'

# 3) Simular o e-mail: gravar um código conhecido no Redis
EMAIL=comprador@exemplo.test
CODIGO=ABCD2345   # 8 caracteres de 0-9 e A-Z, sem I, L, O, U
USER_ID=$(docker exec identity-postgres psql -U identity -d identity -Atc \
  "select id from user_account where email = '$EMAIL'")
FP=$(docker exec identity-postgres psql -U identity -d identity -Atc \
  "select left(encode(sha256(convert_to(password_hash, 'UTF8')), 'hex'), 16) from user_account where email = '$EMAIL'")
HASH=$(printf '%s\n' "$CODIGO" | docker run --rm -i identity-service:latest hash-password)
docker exec identity-redis redis-cli SET "pwreset:code:$USER_ID" "$HASH|$FP" PX 1800000
docker exec identity-redis redis-cli DEL "pwreset:attempts:$USER_ID"

# 4) Confirmar com o código, como a pessoa digitaria (hífen e minúsculas são aceitos)
SENHA_RESET="Reset-$(openssl rand -hex 6)-Ok2!"
curl -s -w ' -> %{http_code}\n' -X POST $BASE/api/v1/auth/password-reset/confirm \
  -H 'Content-Type: application/json' \
  -d "{\"email\":\"$EMAIL\",\"code\":\"abcd-2345\",\"new_password\":\"$SENHA_RESET\"}"
curl -s -o /dev/null -w 'login com a senha nova %{http_code}\n' -X POST $BASE/api/v1/auth/login \
  -H 'Content-Type: application/json' -d "{\"email\":\"$EMAIL\",\"password\":\"$SENHA_RESET\"}"
```

Esperado: `-> 202`, `OK` e `0` (do Redis), `-> 204` e `login com a senha nova 200`. Usar o mesmo código de novo devolve `401 ERR-AUTH-001`, porque o código serve uma única vez. A troca também revoga todas as sessões da pessoa. O contrato completo (limites, tentativas, validade) está em `Docs/Esqueci-Senha-Operacao.md`.

Se você tiver uma conta própria no Resend com um domínio verificado, basta preencher `RESEND_API_KEY` e `PASSWORD_RESET_EMAIL_FROM` no `.env` e recriar o contêiner: o e-mail chega de verdade, com os textos de `Docs/Textos-Email-Esqueci-Senha.md`.

### 4.11 Gestão de usuários: convidar, listar, mudar papéis, suspender, remover

As rotas de membros ficam em `/api/v1/tenants/{tenant_id}/members`. O `PLATFORM_ADMIN` pode usá-las em qualquer empresa. O admin da empresa (papel `GROUP_MANAGER`, escopo `TENANT_ADMIN`) pode usá-las na própria empresa, conforme as permissões do papel (`membro:listar`, `membro:editar`, `membro:remover`, `usuario:suspender`). O roteiro usa o admin da plataforma. Escritas feitas em nome de outra pessoa (token de *impersonation*, com `act`) respondem `403`. O contrato completo de cada rota está no `/swagger`, e o resumo, em `Docs/Especificacao-Melhorias-Pos-MVP.md` §6H.

**a) Token novo do admin e catálogo de papéis.** O token do passo 4.3 vale 15 minutos e pode já ter expirado:

```bash
ADMIN_TOKEN=$(curl -s -X POST $BASE/api/v1/auth/login -H 'Content-Type: application/json' \
  -d "{\"email\":\"admin@exemplo.test\",\"password\":\"$ADMIN_PASSWORD\"}" | campo access_token)
AUTH="Authorization: Bearer $ADMIN_TOKEN"
MEMBROS=$BASE/api/v1/tenants/$TENANT_ID/members
curl -s $BASE/api/v1/roles -H "$AUTH" | grep -o '"name":"[^"]*"'
```

Esperado: os quatro papéis fixos. Papéis personalizados por empresa ficaram para uma versão futura.

**b) Um admin para a empresa.** A empresa do passo 4.4 só tem o comprador. Crie um gestor com o papel `GROUP_MANAGER` (o mesmo cadastro do passo 4.4, com outro papel):

```bash
GESTOR_ROLE=01900000-0000-7000-8000-000000000004   # GROUP_MANAGER
RESP=$(curl -s -X POST $BASE/api/v1/tenants/$TENANT_ID/users -H "$AUTH" -H 'Content-Type: application/json' \
  -d "{\"email\":\"gestor@exemplo.test\",\"name\":\"Gestor Exemplo\",\"credential_mode\":\"TEMPORARY_PASSWORD\",\"role_ids\":[\"$GESTOR_ROLE\"],\"is_owner\":false,\"can_view_group\":false}")
GESTOR_MEMBER=$(echo "$RESP" | campo member_id)
echo "$RESP" | sed 's/"temporary_password":"[^"]*"/"temporary_password":"..."/'
```

Esperado: `201` com `"roles":["GROUP_MANAGER"]` e o `member_id` do vínculo.

**c) Convidar um membro.** Com `"credential_mode":"INVITE"`, a conta nasce sem senha utilizável e o convidado recebe por e-mail um código para definir a senha. Sem envio de e-mail configurado, o convite é recusado com `503 ERR-SYS-002` e nada é gravado. Para testar sem o Resend, preencha uma chave **fictícia** e aponte `api.resend.com` para a própria máquina do contêiner, assim nenhuma chamada sai para a internet (o envio falha só no log, e o código é simulado no Redis, como no passo 4.10):

```bash
# 1) Envio "ligado" com chave fictícia e sem saída para o Resend; RECRIAR o contêiner
sed -i 's/^RESEND_API_KEY=.*/RESEND_API_KEY=re_local_ficticia/; s/^PASSWORD_RESET_EMAIL_FROM=.*/PASSWORD_RESET_EMAIL_FROM=nao-responda@exemplo.test/' .env
grep -q '^PASSWORD_RESET_ENABLED=true' .env || sed -i 's/^PASSWORD_RESET_ENABLED=.*/PASSWORD_RESET_ENABLED=true/' .env
cat >> docker-compose.override.yml <<'EOF'
    extra_hosts:
      - "api.resend.com:127.0.0.1"
EOF
docker compose up -d --wait --force-recreate identity-service-blue

# 2) O convite
RESP=$(curl -s -X POST $BASE/api/v1/tenants/$TENANT_ID/users -H "$AUTH" -H 'Content-Type: application/json' \
  -d "{\"email\":\"convidado@exemplo.test\",\"name\":\"Convidado Exemplo\",\"credential_mode\":\"INVITE\",\"role_ids\":[\"$BUYER_ROLE\"],\"is_owner\":false,\"can_view_group\":false}")
echo "$RESP"
CONVIDADO_ID=$(echo "$RESP" | campo user_id)
CONVIDADO_MEMBER=$(echo "$RESP" | campo member_id)

# 3) Simular o e-mail: gravar um código conhecido no Redis (chave invite:code:<user_id>, mesmo formato do 4.10)
CODIGO=WXYZ6789
FP=$(docker exec identity-postgres psql -U identity -d identity -Atc \
  "select left(encode(sha256(convert_to(password_hash, 'UTF8')), 'hex'), 16) from user_account where id = '$CONVIDADO_ID'")
HASH=$(printf '%s\n' "$CODIGO" | docker run --rm -i identity-service:latest hash-password)
docker exec identity-redis redis-cli SET "invite:code:$CONVIDADO_ID" "$HASH|$FP" PX 3600000
docker exec identity-redis redis-cli DEL "invite:attempts:$CONVIDADO_ID"

# 4) Aceitar o convite, como a pessoa faria na tela de primeiro acesso, e entrar
SENHA_CONVIDADO="Convite-$(openssl rand -hex 6)-Ok3!"
curl -s -w ' -> %{http_code}\n' -X POST $BASE/api/v1/auth/invite/accept -H 'Content-Type: application/json' \
  -d "{\"email\":\"convidado@exemplo.test\",\"code\":\"wxyz-6789\",\"new_password\":\"$SENHA_CONVIDADO\"}"
curl -s -o /dev/null -w 'login do convidado %{http_code}\n' -X POST $BASE/api/v1/auth/login \
  -H 'Content-Type: application/json' -d "{\"email\":\"convidado@exemplo.test\",\"password\":\"$SENHA_CONVIDADO\"}"
```

Esperado: o convite responde `201` com `"credential_mode":"INVITE"`, `invite_expires_at` (72 h depois, `INVITE_CODE_TTL_HOURS`) e **sem** senha temporária; `OK` do Redis (e `1` ou `0` no `DEL`: o contador de tentativas pode já existir); o aceite responde `-> 204` e o login do convidado, `200`. Qualquer recusa do aceite (código errado, vencido ou já usado) responde o mesmo `401`, para não revelar o motivo. Para reenviar o convite com código e prazo novos: `POST /api/v1/tenants/{tenant_id}/users/{user_id}/invite`. Os textos do e-mail estão em `Docs/Textos-Email-Gestao-Usuarios.md`.

Se depois você quiser usar uma conta real do Resend, apague as duas linhas de `extra_hosts` do `docker-compose.override.yml`.

**d) Listar com paginação.** A resposta traz `items`, `page`, `page_size` (padrão 20, máximo 100), `total_items` e `total_pages`. Também aceita `status=ACTIVE|SUSPENDED` e `q=` (busca por nome ou e-mail):

```bash
curl -s "$MEMBROS?page=1&page_size=2" -H "$AUTH" | grep -o '"email":"[^"]*"\|"page":[0-9]*\|"total_[a-z]*":[0-9]*'
curl -s "$MEMBROS?page=2&page_size=2" -H "$AUTH" | grep -o '"email":"[^"]*"\|"page":[0-9]*\|"total_[a-z]*":[0-9]*'
curl -s "$MEMBROS?q=convidado" -H "$AUTH"; echo
```

Esperado: três membros no total (`"total_items":3`, `"total_pages":2`), dois na primeira página e um na segunda; a busca devolve só o convidado, com `member_status`, `user_status` e os papéis (`role_id`, `name`, `scope`). Uma página depois do fim responde `200` com `items` vazio.

**e) Mudar papéis.** `PUT .../roles` **substitui** a lista inteira. O papel só entra se o escopo dele estiver ativo na empresa (senão, `422 ERR-CTX-006`):

```bash
curl -s -X PUT $MEMBROS/$CONVIDADO_MEMBER/roles -H "$AUTH" -H 'Content-Type: application/json' \
  -d "{\"role_ids\":[\"$BUYER_ROLE\",\"$GESTOR_ROLE\"]}" | grep -o '"roles":\[[^]]*\]'
```

Esperado: `200` com os dois papéis. Mudar os papéis **encerra as sessões** do membro: o próximo refresh dele dá `401 ERR-AUTH-005` e ele precisa entrar de novo para receber as permissões novas.

**f) Suspender e reativar o vínculo.** A suspensão vale só para esta empresa; a conta continua ativa nas outras:

```bash
curl -s -X PATCH $MEMBROS/$CONVIDADO_MEMBER/status -H "$AUTH" -H 'Content-Type: application/json' \
  -d '{"status":"SUSPENDED","reason":"Teste do manual"}' | grep -o '"member_status":"[^"]*"'
curl -s -X POST $BASE/api/v1/auth/login -H 'Content-Type: application/json' \
  -d "{\"email\":\"convidado@exemplo.test\",\"password\":\"$SENHA_CONVIDADO\"}" | grep -o '"available_contexts":\[[^]]*\]'
curl -s -X PATCH $MEMBROS/$CONVIDADO_MEMBER/status -H "$AUTH" -H 'Content-Type: application/json' \
  -d '{"status":"ACTIVE"}' | grep -o '"member_status":"[^"]*"'
```

Esperado: `"member_status":"SUSPENDED"`; com o vínculo suspenso, o login do convidado não oferece mais esta empresa (`"available_contexts":[]`); depois, `"member_status":"ACTIVE"`. Pedir o mesmo estado de novo responde `200` sem efeito. A suspensão também encerra as sessões do membro.

**g) Proteção: a empresa nunca fica sem admin (`409`).** Tire o papel de admin do convidado; o gestor passa a ser o único admin. Remover, suspender ou tirar o papel de admin dele é recusado:

```bash
curl -s -o /dev/null -w 'convidado volta a só comprador %{http_code}\n' -X PUT $MEMBROS/$CONVIDADO_MEMBER/roles \
  -H "$AUTH" -H 'Content-Type: application/json' -d "{\"role_ids\":[\"$BUYER_ROLE\"]}"
curl -s -w ' -> %{http_code}\n' -X DELETE $MEMBROS/$GESTOR_MEMBER -H "$AUTH"
curl -s -w ' -> %{http_code}\n' -X PATCH $MEMBROS/$GESTOR_MEMBER/status -H "$AUTH" \
  -H 'Content-Type: application/json' -d '{"status":"SUSPENDED"}'
curl -s -w ' -> %{http_code}\n' -X PUT $MEMBROS/$GESTOR_MEMBER/roles -H "$AUTH" \
  -H 'Content-Type: application/json' -d "{\"role_ids\":[\"$BUYER_ROLE\"]}"
```

Esperado: `convidado volta a só comprador 200` e as três tentativas com `409` e `"code":"ERR-CTX-009"` ("Operação recusada por regra de proteção da conta ou do tenant"). A mesma regra protege o último dono (`is_owner`), o último `PLATFORM_ADMIN` ativo e a exclusão da própria conta. A tela deve mostrar a regra ao usuário, e não "já existe".

**h) Remover o membro.**

```bash
curl -s -o /dev/null -w 'remover %{http_code}\n' -X DELETE $MEMBROS/$CONVIDADO_MEMBER -H "$AUTH"
curl -s -w ' -> %{http_code}\n' $MEMBROS/$CONVIDADO_MEMBER -H "$AUTH"
curl -s "$MEMBROS" -H "$AUTH" | grep -o '"total_items":[0-9]*'
```

Esperado: `remover 204`, a consulta do vínculo removido com `404 ERR-CTX-008`, e `"total_items":2`. A remoção tira só o vínculo com a empresa (a conta continua existindo) e encerra as sessões do membro nela. Cada passo desta seção grava uma linha de auditoria (`INVITE_SENT`, `INVITE_ACCEPTED`, `MEMBER_ROLES_CHANGED`, `MEMBER_STATUS_CHANGED`, `MEMBER_REMOVED`), que o admin consulta em `GET /api/v1/users/{user_id}/audit-events`.

---

## 5. Validação do token por outro serviço, métricas e logs

### 5.1 Como outro microsserviço valida o token

Os outros serviços do Portal B2B **não** chamam o Identity a cada requisição. Eles validam o JWT localmente com a chave pública do JWKS (`/.well-known/jwks.json`, guardada em cache por 1 h e baixada de novo quando aparece um `kid` desconhecido). A pasta `Docs/sdks/` traz um arquivo pronto para copiar em quatro linguagens (Python/FastAPI, C#/ASP.NET Core, TypeScript/Express e Go), e o `Docs/sdks/README.md` explica o uso. As regras validadas são: assinatura RS256 (nenhum outro algoritmo), `iss = identity-service`, `aud = b2b-platform`, `exp` com 60 s de tolerância, e recusa do token pré-contexto (`view_mode = NONE`) com `403`, a menos que a rota aceite explicitamente.

Exemplo testado com o SDK TypeScript, numa pasta separada fora do projeto:

```bash
mkdir valida-token && cd valida-token
cp ../Docs/sdks/auth-middleware.ts .      # ajuste o caminho até a pasta do projeto
npm init -y >/dev/null && npm install express jose && npm install -D tsx
cat > teste.mts <<'EOF'
import { verifyToken } from "./auth-middleware";
const token = process.argv[2];
try {
  const ctx = await verifyToken(token);
  console.log("válido:", ctx.userId, ctx.tenantId, ctx.activeScope, ctx.permissions);
} catch (e) { console.log("recusado:", (e as Error).message); }
try {
  await verifyToken(token.slice(0, -4) + "AAAA");
  console.log("adulterado: aceito (ERRO)");
} catch (e) { console.log("adulterado recusado:", (e as Error).message); }
EOF
# Um token com contexto: login com auto_context (o comprador tem um único vínculo)
TOKEN=$(curl -s -X POST $BASE/api/v1/auth/login -H 'Content-Type: application/json' \
  -d "{\"email\":\"comprador@exemplo.test\",\"password\":\"$SENHA_RESET\",\"auto_context\":true}" | campo access_token)
IDENTITY_BASE_URL=$BASE npx tsx teste.mts "$TOKEN"
```

Esperado: `válido: <user_id> <tenant_id> BUYER [ ...permissões ]` e `adulterado recusado: Token ausente, inválido ou expirado`.

Quem não pode validar localmente pode perguntar ao Identity: `POST /api/v1/auth/introspect` com `{"token":"..."}` responde `{"active":true, ...}` com as claims, ou `{"active":false}`.

Os SDKs também montam o contexto da Row Level Security para o banco do serviço consumidor (`SET LOCAL ROLE` e `set_config` das variáveis `app.*`), descrito em `Docs/Guia-RLS-Contexto-Banco.md`.

### 5.2 Métricas

Com `METRICS_ENABLED=true` (ligado no passo 2.5), `GET /metrics` expõe as métricas no formato Prometheus:

```bash
curl -s $BASE/metrics | grep -E '^(http_requests_total|identity_)' | cut -d'{' -f1 | sort | uniq -c
```

Esperado: linhas de `http_requests_total` e das métricas do domínio, como `identity_tokens_issued_total`, `identity_problems_total`, `identity_password_reset_*` e, depois do passo 4.11, as da gestão de usuários: `identity_member_change_total`, `identity_protection_refused_total`, `identity_user_lifecycle_total` e `identity_mail_enqueued_total`. O catálogo completo e as consultas de exemplo estão em `Docs/Observabilidade.md`. Os traces vão para um OpenTelemetry Collector quando `OTEL_EXPORTER_OTLP_ENDPOINT` aponta para um; localmente não há Collector, e isso não afeta o serviço.

### 5.3 Logs

```bash
docker logs --tail 20 identity-service-blue
docker logs -f identity-service-blue      # acompanhar ao vivo (Ctrl+C para sair)
```

Com `LOG_FORMAT=json`, cada linha é um JSON com `timestamp`, `level`, `service`, `category`, `message`, `correlationId` e `exception`. Os logs **não** trazem e-mail, senha, hash nem token. Toda resposta de erro traz um `correlation_id` (formato RFC 9457, `application/problem+json`), que você procura no log para achar a requisição.

---

## 6. Testes automatizados

Requer o SDK do .NET (seção 1) e o Docker rodando: os testes de integração sobem PostgreSQL, Redis e Kafka descartáveis com **Testcontainers** e não usam os contêineres da seção 3.

```bash
dotnet --version                                  # 10.0.4xx
dotnet test tests/IdentityService.Tests           # unidade e integração (Testcontainers)
dotnet test tests/IdentityService.Acceptance      # aceite: critérios das fases F-00 a F-03
```

| Suíte | O que cobre | Resultado no teste deste manual |
|---|---|---|
| `tests/IdentityService.Tests` | Um arquivo por módulo (M-00 a M-16): login, refresh, contexto, empresas, membros, impersonation, chaves, logout, estados, esquema, eventos, isolamento por RLS. | 1.011 aprovados, 0 falhas, 0 ignorados (13 min 51 s). Inclui os testes da gestão de usuários (convite, listagem, papéis, status, remoção e proteção). |
| `tests/IdentityService.Acceptance` | Os critérios de aceite das quatro fases do plano (`Etapa2/spec-v2/60-plano-de-fases.md`), de ponta a ponta. | 211 aprovados, 0 falhas, 0 ignorados (3 min 53 s). |

É o mesmo que o pipeline do GitHub roda antes de cada deploy (`.github/workflows/deploy-vps.yml`: `dotnet build --warnaserror` e as duas suítes). Na primeira execução o Testcontainers baixa as imagens e cria um contêiner auxiliar (`testcontainers/ryuk`) que remove os contêineres de teste ao final.

---

## 7. Deploy de referência (VPS e AWS)

> **Só descrição.** A AWS foi desligada (7.2), e o deploy de referência dela é só descrito. Os dois deploys abaixo dependem de infraestrutura e de segredos que só a equipe tem (servidor, chaves SSH, conta AWS, DNS, certificados). Eles não são reproduzíveis fora do ambiente do projeto e não fazem parte da verificação deste manual. O que é reproduzível, a subida blue/green na mesma máquina, está descrito no fim desta seção.

### 7.1 VPS: blue/green sem parada

- **Gatilho:** merge na `main`. O workflow `.github/workflows/deploy-vps.yml` compila com avisos como erro, roda as duas suítes de teste e, se tudo passar, entra na VPS por SSH e executa o `deploy.sh`.
- **`deploy.sh`:** (1) garante a rede `identity-net`; (2) garante a infraestrutura (`docker-compose.infra.yml`); (3) descobre o slot ativo testando `/health/live` em 8081 (blue) e 8082 (green); (4) constrói e sobe o slot **ocioso**; (5) espera até 60 s pelo `200` do novo slot e, se ele não ficar saudável, para o novo e **mantém o antigo**; (6) espera 3 s para o proxy Caddy, que faz *active health check* nos dois slots, passar o tráfego, e desliga o slot antigo.
- **Proxy:** o Caddy publica `https://identity.matheus-alves.dev` e alterna entre os slots. A evidência de zero downtime está em `Docs/zero_downtime_evidence.json`, e o desenho em `Docs/Arquitetura-Alta-Disponibilidade-Blue-Green.md`.
- **Segredos:** ficam só no `.env` do servidor, fora do Git, com permissão restrita.

### 7.2 AWS (ambiente "integracao")

> **A AWS foi desligada.** O ambiente "integracao" foi derrubado e não existe mais. O deploy da AWS aparece aqui só como **descrição de referência**, para quem quiser reproduzir o desenho em outra conta. O workflow `deploy.yml` continua no repositório e roda a cada push na `main`, mas falha por não ter onde publicar. O único ambiente publicado é a VPS (7.1), que já roda a gestão de usuários.

- **Gatilho:** push na `main` ou execução manual de `.github/workflows/deploy.yml`.
- **Fluxo:** constrói a imagem, envia ao Amazon ECR com tag imutável e dispara o deploy nas instâncias `app1` e `app2` pelo AWS SSM, como serviço `usuarios-service`.
- **Diferenças da VPS:** o banco é gerenciado pelos DBAs, então `AUTO_MIGRATE=false` e o DDL é aplicado por eles (scripts `Docs/DDL-AWS-*.sql`; o da gestão de usuários, `DDL-AWS-GestaoUsuarios-Pedido1.sql`, foi pedido aos DBAs, e o pedido ficou em aberto quando o ambiente foi desligado); a porta é `PORT=8101`; o schema é `usuarios` (`DB_SCHEMA`); o Kafka usa SASL/SSL (`KAFKA_SECURITY_PROTOCOL` e afins); o primeiro admin e as contas de serviço entram por um bloco temporário do `.env.usuarios`, pelo workflow manual `identity-bootstrap-env.yml` (README, seção "Escrever e remover as variáveis na AWS").

### 7.3 O que dá para simular localmente

Com o blue rodando, você pode subir o green e ver os dois slots respondendo, como o `deploy.sh` faz (sem o proxy):

```bash
docker compose up -d --wait identity-service-green
curl -s -o /dev/null -w 'blue %{http_code}\n'  http://127.0.0.1:8081/health/live
curl -s -o /dev/null -w 'green %{http_code}\n' http://127.0.0.1:8082/health/live
docker compose stop identity-service-blue     # "troca" de slot: o green segue atendendo
```

O `docker-compose.override.yml` do passo 2.5 só se aplica ao blue. O green sobe sem as variáveis do primeiro admin, o que não faz diferença, porque o admin já existe no banco.

---

## 8. Problemas comuns

| Sintoma | Causa provável | O que fazer |
|---|---|---|
| `network identity-net declared as external, but could not be found` | As redes do passo 2.1 não foram criadas. | `docker network create identity-net` e `docker network create observability-net`. |
| `required variable DB_CONNECTION_STRING is missing` (ou `JWT_RSA_PRIVATE_KEY_PEM`) | Falta o `.env`, ou ele não está na pasta de onde o `docker compose` foi chamado. | Rode os comandos na raiz do projeto e refaça o passo 2.2 ou 2.3. |
| O serviço sai logo depois de subir, com mensagem sobre a chave | Chave vazia, cortada ou gravada com quebras de linha reais. | Refaça o passo 2.3 e confira com o `grep -c` (esperado `1`). |
| Erro de formato do `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH` | O hash foi escrito sem aspas simples e o `$` foi interpretado. | Grave `PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH='$argon2id$...'`, com aspas simples. |
| O login do admin dá `401 ERR-AUTH-001` | Senha diferente da usada no hash, ou o admin não foi criado (o log não mostra `Primeiro admin da plataforma: criado`). | Confira o log. Se já existe um `PLATFORM_ADMIN` (por exemplo, o do seed), o bootstrap não cria outro. Gere outro hash e recrie o banco (seção 9) ou use o admin existente. |
| Mudei o `.env` e nada mudou | O contêiner lê o ambiente só quando é **criado**; `docker restart` reaproveita o ambiente antigo. | `docker compose up -d --force-recreate identity-service-blue`. |
| Mudei o `.env` e a variável não chega ao contêiner | Ela não está no bloco `x-app-environment` do `docker-compose.yml`. | Acrescente-a ao `docker-compose.override.yml` (passo 2.5) e recrie o contêiner. |
| No Git Bash, `curl -w '/health %{http_code}\n'` imprime `C:/Program Files/Git/health ...` | O Git Bash converte em caminho do Windows os argumentos que começam com `/`. | Não comece o texto do `-w` com `/` (como no manual), ou rode `export MSYS_NO_PATHCONV=1` antes. |
| Comandos com `\n` geram resultado diferente do esperado | O shell não é bash (por exemplo, PowerShell ou cmd). | Use bash, Git Bash ou WSL. |
| `curl: (7) Failed to connect to 127.0.0.1 port 8081` | O serviço ainda está subindo ou caiu. | `docker compose ps` e `docker logs identity-service-blue`. |
| `/health/ready` responde `503` | O PostgreSQL ou o Redis está fora. | `docker compose -f docker-compose.infra.yml ps` e suba de novo com `up -d --wait`. |
| `409` ao criar empresa | O CNPJ já existe. | Use outro CNPJ válido. |
| `422 ERR-VAL-003` na troca de senha | A senha não cumpre a política (12 a 128 caracteres, com maiúscula, minúscula, dígito e especial) ou é igual à atual. | Escolha outra senha. |
| `403 ERR-AUTH-004` logo depois do teste de reuso (4.9) | A revogação vale para tokens emitidos até aquele segundo. | Espere um ou dois segundos e faça login de novo. |
| `"esqueci minha senha"` responde `202`, mas nada chega | Esperado sem `RESEND_API_KEY`: nenhum código é gerado. | Simule como no passo 4.10. |
| O convite (`credential_mode: INVITE`) responde `503 ERR-SYS-002` | O envio de e-mail está desligado: falta `PASSWORD_RESET_ENABLED=true`, `RESEND_API_KEY` ou `PASSWORD_RESET_EMAIL_FROM`. Nada é gravado. | Faça o item 1 do passo 4.11 c) e recrie o contêiner. |
| `409 ERR-CTX-009` ao remover, suspender ou trocar papéis de um membro | A mudança deixaria a empresa sem admin ativo (ou sem dono, se o membro é o último `is_owner`). | Dê o papel `GROUP_MANAGER` a outro membro antes, como no passo 4.11 g). |
| `422 ERR-CTX-006` ao dar um papel | O escopo do papel não está ativo na empresa (por exemplo, `GROUP_MANAGER` numa empresa sem `TENANT_ADMIN`). | Ative o escopo na empresa ou escolha outro papel. |
| Erro de SDK do .NET ao rodar os testes | Nenhum SDK `10.0.4xx` (≥ 10.0.402) instalado. | Instale um SDK `10.0.4xx`. Se só tiver outra faixa (por exemplo, `10.0.1xx`), troque temporariamente o `global.json` por `{"sdk":{"version":"10.0.100","rollForward":"latestFeature"}}` e volte o original depois. |
| Testes falham com erro de Docker | O Docker não está rodando, ou o usuário não tem acesso ao socket. | Inicie o Docker Desktop ou o daemon e rode `docker ps` para conferir. |
| Porta 8081 ocupada | Outro programa usa a porta. | Libere a porta ou troque o mapeamento `127.0.0.1:8081:8080` no `docker-compose.yml` (o override soma portas, não substitui) e use a porta nova em `BASE`. |

---

## 9. Limpeza

```bash
docker compose down                                  # remove os slots blue e green
docker compose -f docker-compose.infra.yml down -v   # remove a infraestrutura E os dados (volumes)
docker image rm identity-service:latest              # opcional: remove a imagem construída
rm -f .env docker-compose.override.yml               # apaga a chave e os hashes gerados
unset ADMIN_PASSWORD NOVA_SENHA SENHA_RESET SENHA_CONVIDADO TEMP_PASSWORD TOKEN CTX_TOKEN ADMIN_TOKEN AUTH REFRESH R1
```

As redes `identity-net` e `observability-net` podem ficar (outros projetos podem usá-las) ou ser removidas com `docker network rm`.

---

## Apêndice: registro da execução de teste (16/12/2026)

Execução feita numa cópia limpa da `main` **já com a gestão de usuários** (commit `f77b0a7`, o merge do PR #70, exportada com `git archive`, sem `.env`), em Windows 11 com Git Bash. Os blocos `bash` deste manual foram extraídos do próprio texto e executados na ordem, no mesmo shell. As únicas diferenças: a senha do admin foi gerada por script, no lugar do `read -rs` interativo, e o `docker logs -f` da 5.3 não foi executado, porque não termina sozinho. Nesta rodada, a máquina tinha outros contêineres e uma suíte de testes rodando em paralelo, por isso os tempos são maiores que os de uma máquina livre.

| Passo | Resultado |
|---|---|
| 1. Pré-requisitos | Docker 29.7.2, Compose v5.5.1, .NET SDK 10.0.405 (aceito pelo `global.json`), Node 24.18.1. |
| 2.1 Redes | Já existiam na máquina de teste (`already exists`, sem efeito). |
| 2.2 e 2.3 `.env` e chave | Conferência da chave = `1`. |
| 2.4 Imagem e hash | Imagem construída (cerca de 7 min com o Docker carregado; a restauração de pacotes levou 3,4 min); hash começa com `$argon2id$v=19$m=19456,t=2,p=1$`. |
| 3.1 Infraestrutura | Os 3 contêineres `healthy` (o Kafka por último, em cerca de 1min45). |
| 3.2 Serviço | `healthy`; **5 migrações** aplicadas, incluindo `20261212212541_AddUserManagement`; "Primeiro admin da plataforma: criado". |
| 3.3a Carga por Postman | **Pendente:** o Postman e o `newman` não estão instalados na máquina de teste. A pessoa confere. As mesmas rotas foram exercitadas com `curl` no passo 4.4. |
| 3.3b `seed-demo.sql` | Terminou com `INSERT 0 6`, `INSERT 0 2`, `UPDATE 1`, sem erro. O login das 5 contas de demonstração não foi repetido nesta rodada (na rodada anterior, sobre a `26f2fe5`, deu `200`). |
| 4.1 Saúde | `live 200`; `ready` com `database` e `redis` `UP`. |
| 4.2 JWKS | `RSA`, `RS256`, `kid` `key-2026-02`. |
| 4.3 Login do admin | Token de 901 caracteres; `/auth/me` com `PLATFORM_ADMIN` e `view_mode` `NONE`. Depois de remover as variáveis e recriar, 0 avisos de "ainda definidas". |
| 4.4 Grupo, empresa e usuário | `201` nos três; senha temporária recebida; a resposta traz o `member_id`. |
| 4.5 Senha temporária | Login `403 ERR-AUTH-011`; troca `204`. |
| 4.6 Contexto | Login com `available_contexts`; `switch-context` e `/auth/me` com `SINGLE`, `BUYER` e as 5 permissões do papel. |
| 4.7 Refresh | `200` com um par novo. |
| 4.8 Logout | `204`; o mesmo token passa a dar `401 ERR-AUTH-002`. |
| 4.9 Reuso | `primeiro refresh 200`, depois `401 ERR-AUTH-006`. |
| 4.10 Esqueci a senha | Pedido `202`; código simulado no Redis (`OK`, `0`); confirmação `204`; login com a senha nova `200`. |
| 4.11 a) Papéis | `GET /roles` com os 4 papéis fixos. |
| 4.11 b) Admin da empresa | `201` com `"roles":["GROUP_MANAGER"]` e `member_id`. |
| 4.11 c) Convite | `201` com `"credential_mode":"INVITE"`, `invite_expires_at` 72 h depois e sem senha temporária; o envio falhou só no log (`status rede`, por causa do `extra_hosts`; nenhuma chamada saiu para o Resend); código simulado no Redis (`OK`, `1`); aceite `204`; login do convidado `200`. |
| 4.11 d) Listagem | `page_size=2`: página 1 com 2 membros e página 2 com 1, `"total_items":3` e `"total_pages":2`; `q=convidado` devolve só o convidado, com `member_status`, `user_status` e os papéis. |
| 4.11 e) Papéis do membro | `PUT .../roles` `200` com `BUYER_OPERATOR` e `GROUP_MANAGER`. |
| 4.11 f) Suspender e reativar | `SUSPENDED`; login do convidado com `"available_contexts":[]`; `ACTIVE`. |
| 4.11 g) Proteção | Convidado volta a só comprador `200`; remover, suspender e tirar o papel de admin do último admin: três `409 ERR-CTX-009`. |
| 4.11 h) Remover | `204`; o vínculo removido dá `404 ERR-CTX-008`; `"total_items":2`. |
| 4.11 Auditoria (conferida no banco) | `INVITE_SENT` 1, `INVITE_ACCEPTED` 1, `MEMBER_ROLES_CHANGED` 2, `MEMBER_STATUS_CHANGED` 2, `MEMBER_REMOVED` 1. |
| 5.1 SDK | SDK TypeScript: token válido aceito, com as 5 permissões; token adulterado recusado. O introspect não foi repetido nesta rodada (na anterior deu `active: true` e `active: false`). |
| 5.2 Métricas | `http_requests_total`, `identity_tokens_issued_total`, `identity_jwks_requests_total`, `identity_password_reset_emails_total`, `identity_problems_total`, `identity_member_change_total`, `identity_protection_refused_total`, `identity_user_lifecycle_total`, `identity_mail_enqueued_total` e `identity_outbox_published_total`. |
| 5.3 Logs | Linhas JSON com `timestamp`, `level`, `service`, `category`, `message` e `correlationId`; o e-mail aparece mascarado (`c***@e***.test`). |
| 6. Testes | `IdentityService.Tests`: **1.011/1.011** (13 min 51 s). `IdentityService.Acceptance`: **211/211** (3 min 53 s). Total: 1.222, 0 falhas, 0 ignorados. Uma primeira rodada, feita junto com o roteiro e com o Docker sobrecarregado, teve 17 falhas por tempo (testes de Kafka). A rodada válida foi feita depois, sem o roteiro em paralelo, e passou inteira. |
| 7.1 e 7.2 Deploy VPS e AWS | **Não executado (fora do escopo):** a VPS exige servidor e segredos da equipe, e a AWS foi desligada. |
| 7.3 Blue/green local | Blue `200`, green `200`, login no green `200`. **Pendente:** a parada do blue (`docker compose stop`) não ficou confirmada nesta rodada, porque o executor atingiu o limite de tempo nesse ponto e o blue ainda estava de pé na conferência. Na rodada anterior, sobre a `26f2fe5`, o green seguiu respondendo com o blue parado. A pessoa confere. |
| 9. Limpeza | Contêineres, volumes e imagem removidos; 0 contêineres `identity-*` e 0 volumes `identity_*` restantes; `.env` e override apagados. |

Validações dos SDKs Python, C# e Go: **pendente.** Só o SDK TypeScript foi executado; os outros três seguem as mesmas regras e estão documentados em `Docs/sdks/README.md`. A pessoa confere.

Execução em Linux ou macOS nativos: **pendente.** O teste foi feito no Git Bash do Windows; os comandos são de bash padrão, e a diferença conhecida (o `sed -i` do macOS) está indicada no passo 2.2. A pessoa confere.
