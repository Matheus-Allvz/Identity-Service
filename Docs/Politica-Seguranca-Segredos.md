# Política de Segurança e Gestão de Segredos — Identity-Service

> **Classificação:** Obrigatória / Contínua  
> **Escopo:** Repositório Git, pipelines CI/CD, VPS de Produção e Ambiente AWS

---

## 1. Princípios Fundamentais

1. **Zero Segredos no Controle de Versão:**
   - É terminantemente proibido commitar chaves privadas (`*.pem`, `*.key`, `*.pfx`, `*.p12`), arquivos `.env` reais, senhas de banco de dados, tokens de acesso ou credenciais AWS no Git.
   - Arquivos de orquestração (`docker-compose*.yml`) devem referenciar exclusivamente variáveis interpoladas (`${VAR:?mensagem}`), jamais valores literais sensíveis.
   - Modelos de configuração devem ser publicados apenas em `.env.example` com placeholders explícitos (`TROQUE_AQUI` ou vazio).

2. **Uso Exclusivo da Chave Privada RSA (`JWT_RSA_PRIVATE_KEY_PEM`):**
   - A chave privada RSA-2048 pertence **exclusivamente** ao `Identity-Service` (emissor único de tokens).
   - Nenhum microsserviço consumidor (Produtos, Fornecimentos, Pedidos, Logística, etc.) ou frontend deve possuir cópia da chave privada.
   - A validação de assinatura nos consumidores ocorre de forma assimétrica e *stateless* por meio da chave pública servida em `GET /.well-known/jwks.json`.

3. **Separação de Ambientes:**
   - **VPS Produção (`identity.matheus-alves.dev`):** Segredos armazenados exclusivamente em `/home/deploy/identity-service/.env` na VPS (permissão `600`, dono `deploy`, fora da árvore Git).
   - **AWS Integração / HML / Prod:** Segredos injetados via AWS Secrets Manager (`portal-b2b/<env>/...`) e GitHub Actions Secrets (`AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`).
   - **Testes Automatizados e Desenvolvimento Local:** Chave efêmera gerada em memória quando `ASPNETCORE_ENVIRONMENT` é `Development` ou `Testing`, sem reutilizar chaves de produção.

---

## 2. Barreiras Técnicas Preventivas (Defense-in-Depth)

| Camada | Mecanismo Implementado | Localização |
|---|---|---|
| **1. Git Ignore** | Bloqueio de `.env`, `.env.*` (exceto `.env.example`) e arquivos `*.pem`, `*.key`, `*.pfx`, `*.p12`. | [`.gitignore`](../.gitignore) |
| **2. Pre-Commit Hook** | Script local que bloqueia o `git commit` caso o diff ou arquivos em stage contenham cabeçalhos PEM de chave privada, arquivos `.env` ou credenciais literais fora de testes. | [`.githooks/pre-commit`](../.githooks/pre-commit) |
| **3. Gate no CI/CD** | Workflow automático no GitHub Actions (`secret-scan.yml`) executado em todo `push` e `pull_request`, falhando o build caso detecte segredos ou chaves privadas no código versionado. | [`.github/workflows/secret-scan.yml`](../.github/workflows/secret-scan.yml) |
| **4. Validação no Compose** | Interpolação obrigatória `${VAR:?...}` no `docker-compose.yml`, impedindo subida acidental sem `.env` configurado no servidor. | [`docker-compose.yml`](../docker-compose.yml) |

Para ativar o hook local em qualquer nova estação de trabalho:
```bash
git config core.hooksPath .githooks
```

---

## 3. Protocolo de Resposta a Incidentes (Rotação de Chave RSA)

Qualquer chave privada exposta em repositório público deve ser tratada como **permanentemente comprometida**, independentemente de remoção posterior do arquivo.

**Procedimento obrigatório em caso de exposição:**
1. **Gerar imediatamente** um novo par RSA-2048 diretamente no servidor/cofre de destino (nunca em pasta versionada):
   ```bash
   openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out /tmp/new_key.pem
   ```
2. **Atualizar o `JWT_KEY_ID`** (ex.: `key-2026-01` → `key-2026-02`) para forçar invalidação de caches e identificação clara da nova chave no JWKS.
3. **Atualizar o `.env` da VPS / AWS Secrets Manager** e executar o deploy Blue/Green (`bash deploy.sh`), verificando que `GET /.well-known/jwks.json` já retorna o novo `kid` e o novo módulo `n`.
4. **Remover** o arquivo temporário da geração (`/tmp/new_key.pem`) e limpar a referência no repositório Git.
5. **Comunicar** os serviços consumidores caso utilizem cache agressivo de JWKS sem *refresh-on-unknown-kid* (expiração máxima padrão: 1 hora via `Cache-Control: public, max-age=3600`).
