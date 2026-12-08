# Observabilidade do Identity-Service (OpenTelemetry)

> **Estado:** Ativo (NEW-07) · **Âmbito:** métricas e traces por OTLP. Os logs continuam em stdout, em JSON, com `correlation_id`.

O serviço instrumenta-se com as APIs nativas do .NET (`System.Diagnostics.Metrics` e `Activity`) e exporta por **OTLP/gRPC** para um OpenTelemetry Collector. O Collector decide o destino (um backend compatível com Prometheus para métricas, um backend de traces como o Tempo ou o Jaeger). O serviço não conhece os backends.

## 1. Ativação

A exportação é **opt-in por variável de ambiente**. Sem `OTEL_EXPORTER_OTLP_ENDPOINT` o SDK nem é registado: não há threads de exportação, tráfego nem custo. É assim que correm os testes e o desenvolvimento local.

| Variável | Exemplo | Efeito |
|---|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | `http://otel-collector:4317` | Liga a exportação de métricas e traces |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` (omissão) ou `http/protobuf` | Protocolo OTLP |
| `OTEL_TRACES_SAMPLER` | `parentbased_traceidratio` | Estratégia de amostragem de traces |
| `OTEL_TRACES_SAMPLER_ARG` | `0.1` | Fração de traces amostrados (10 %) |
| `OTEL_METRIC_EXPORT_INTERVAL` | `60000` (omissão) | Intervalo de envio das métricas, em ms |
| `OTEL_RESOURCE_ATTRIBUTES` | `deployment.environment=homolog` | Atributos adicionais do recurso |

O recurso é identificado por `service.name = identity-service` e `service.version` (versão do assembly).

No `docker-compose.yml` do repositório as variáveis já estão definidas e os contentores da aplicação ligam-se à rede externa `observability-net`, onde se espera um Collector com o nome `otel-collector`. Se o Collector estiver em baixo, o serviço continua a responder normalmente: a falha de exportação é silenciosa.

## 2. Métricas

Meter: `IdentityService`.

| Instrumento | Tipo | Etiquetas | O que mede |
|---|---|---|---|
| `identity.tokens.issued` | contador | `kind` (`user`, `impersonation`, `service`), `view_mode` | Access tokens emitidos (login, refresh, troca de contexto, impersonation, client credentials) |
| `identity.problems` | contador | `code` (`ERR-*`), `status` | Respostas de erro RFC 9457 |
| `identity.denylist.hits` | contador | `kind` (`jti`, `user`, `tenant`) | Pedidos autenticados recusados pela denylist Redis |
| `identity.jwks.requests` | contador | — | Pedidos a `/.well-known/jwks.json` |
| `identity.outbox.published` | contador | `topic` | Eventos confirmados pelo Kafka |
| `identity.outbox.failures` | contador | `topic`, `final` | Falhas de publicação; `final=true` quando a mensagem esgotou as 5 tentativas |
| `http.server.request.duration` | histograma | rota, método, status | Latência HTTP (instrumentação do ASP.NET Core) |
| `dotnet.*` | várias | — | GC, heap, thread pool, exceções (instrumentação de runtime) |

Nenhuma etiqueta transporta identificadores de utilizador, tenant, token ou `jti`: a cardinalidade é limitada e não há dados pessoais na telemetria.

**EV-06 `empresa_atualizada` (NEW-12):** não há instrumento novo. O evento entra nas duas métricas da outbox com a etiqueta `topic="empresa_atualizada"`, ao lado dos demais tópicos. Com `EMPRESA_EVENT_ENABLED` desligado, essa etiqueta não aparece. A carga inicial (`EMPRESA_EVENT_INITIAL_LOAD=true`) registra, ao terminar, uma linha de log com as quantidades de tenants publicados, ignorados (já publicados com a mesma versão) e com erro; os erros por tenant saem em `Warning` só com o id do tenant e o SQLSTATE, sem CNPJ nem razão social. Durante a carga, `identity.outbox.published{topic="empresa_atualizada"}` sobe de uma vez, cerca de um evento por tenant.

### Consultas úteis (PromQL)

Num backend Prometheus os nomes ganham `_` no lugar de `.` e os contadores o sufixo `_total`.

```promql
# Taxa de emissão de tokens por tipo
sum by (kind) (rate(identity_tokens_issued_total[5m]))

# Taxa de 401 e 403 por código de erro
sum by (code) (rate(identity_problems_total{status=~"401|403"}[5m]))

# Proporção de erros de servidor (5xx)
sum(rate(identity_problems_total{status=~"5.."}[5m])) / sum(rate(http_server_request_duration_seconds_count[5m]))

# p95 de latência por rota
histogram_quantile(0.95, sum by (le, http_route) (rate(http_server_request_duration_seconds_bucket[5m])))

# Sessões cortadas pela denylist
sum by (kind) (rate(identity_denylist_hits_total[5m]))

# Eventos que esgotaram as tentativas (deve ser sempre 0)
sum by (topic) (increase(identity_outbox_failures_total{final="true"}[1h]))

# EV-06 publicados por hora (sobe na carga inicial; depois acompanha cadastros, suspensões e reativações)
sum(increase(identity_outbox_published_total{topic="empresa_atualizada"}[1h]))

# Consumidores sem cache de JWKS: o valor esperado é de poucos pedidos por hora por consumidor
sum(rate(identity_jwks_requests_total[5m]))
```

Na rota `GET /metrics` (NEW-09, §5) os contadores `identity.*` saem como `counter` com `_total` e sem prefixo do meter (`identity_tokens_issued_total`), e as séries HTTP do guia são `http_requests_total` (counter) e `http_request_duration_seconds` (histograma). As consultas equivalentes a partir do `/metrics`:

```promql
# Proporção de erros de servidor (5xx)
sum(rate(http_requests_total{status_code=~"5.."}[5m])) / sum(rate(http_requests_total[5m]))

# p95 de latência por rota (path = template da rota)
histogram_quantile(0.95, sum by (le, path) (rate(http_request_duration_seconds_bucket[5m])))
```

### Alertas sugeridos

| Condição | Significado provável |
|---|---|
| `identity_outbox_failures_total{final="true"}` a crescer | Eventos perdidos para o Kafka: broker indisponível ou tópico em falta |
| `identity_outbox_failures_total{topic="empresa_atualizada"}` logo depois de ligar o EV-06 | Tópico `empresa_atualizada` ainda não criado pela infraestrutura (a ordem de deploy pede o tópico compactado antes de ligar) |
| `identity_problems_total{code="ERR-SYS-002"}` a crescer | PostgreSQL, Redis ou chave de assinatura indisponíveis |
| Pico de `identity_problems_total{code="ERR-AUTH-001"}` | Tentativas de força bruta ou cliente com credenciais erradas |
| Pico de `identity_problems_total{code="ERR-AUTH-006"}` | Reuso de refresh token: sessões comprometidas |
| `identity_jwks_requests_total` muito acima do normal | Algum consumidor a buscar o JWKS a cada pedido |

## 3. Traces

- Um span de servidor por pedido HTTP, com o atributo `correlation.id` igual ao cabeçalho `X-Correlation-Id` da resposta. Serve para saltar de um erro reportado por um cliente para o trace correspondente.
- Spans de cliente para as consultas PostgreSQL (Npgsql).
- `/health/live` e `/health/ready` não geram traces.
- O contexto W3C (`traceparent`) recebido é respeitado: se o chamador já amostrou o trace, o Identity continua-o.

## 4. Limites conhecidos

- Não há spans para Redis nem para a publicação no Kafka; as métricas de denylist e de outbox cobrem esses caminhos.
- Os logs não são exportados por OTLP. Correlacione-os com os traces pelo `correlation_id`.
- A fila pendente da outbox não é exposta como gauge; acompanhe `identity.outbox.published` e `identity.outbox.failures`.

## 5. Padrão da infraestrutura (NEW-09)

Três recursos, **cada um com o seu interruptor, desligados por padrão**. Sem nenhuma das variáveis abaixo (e sem `OTEL_EXPORTER_OTLP_ENDPOINT`) o comportamento é o de antes: não existe `/metrics`, os logs ficam em texto, os eventos não ganham `traceparent` e os IDs de trace não mudam. Decisões técnicas: ADR-14. Contrato: `Docs/Especificacao-Melhorias-Pos-MVP.md` §6B.

| Variável | Valores | Efeito |
|---|---|---|
| `METRICS_ENABLED` | `true` / `false` (ausente = `false`) | Cria a rota `GET /metrics` (formato de texto do Prometheus). Outro valor impede a subida |
| `LOG_FORMAT` | `text` / `json` (ausente = `text`) | `json`: uma linha JSON por registro no stdout. Outro valor impede a subida |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | URL do coletor | Além da exportação já existente, liga os IDs de trace no formato do X-Ray e o `traceparent` nos eventos |
| `OTEL_SERVICE_NAME` | texto (padrão `identity-service`) | `service.name` do OTel. A etiqueta `service` das métricas HTTP e o campo `service` dos logs JSON usam `OTEL_SERVICE_NAME` quando definido (a infraestrutura injeta `usuarios-service`) e, sem ele, `usuarios-service` |

### 5.1 `GET /metrics` (EP-18)

- Rota **anônima e interna**: não passa pelo gateway público nem pelo ALB (a confirmação de rede é da infraestrutura, Q-182). Fica **fora do OpenAPI** e do teste de deriva.
- Resposta `200`, `Content-Type: text/plain; version=0.0.4; charset=utf-8`, `Cache-Control: no-store`. Atrás do interruptor desligado a rota não existe (`404`).
- Porta: a do serviço (`8080` no contêiner). O `PORT=8101` do guia da infraestrutura não muda a porta (Q-180); o mapeamento é do deploy.

| Série | Tipo | Etiquetas |
|---|---|---|
| `http_requests_total` | contador | `service` (`OTEL_SERVICE_NAME`, padrão `usuarios-service`), `method`, `path`, `status_code` |
| `http_request_duration_seconds` | histograma | `service`, `method`, `path` |

- `path` é o **template da rota** (`/api/v1/tenants/{tenant_id}/members`), nunca o caminho real; pedido sem rota casada vira `unmatched`. Nenhuma etiqueta leva usuário, tenant, token, e-mail ou `correlation_id`.
- `/metrics` e `/health/*` não são contados nem geram traces.
- As métricas `identity.*` da §2 aparecem na mesma rota como `identity_*` (só o meter `IdentityService`; sem métricas padrão de processo).
- Biblioteca: `prometheus-net.AspNetCore` (independe do SDK do OpenTelemetry).

### 5.2 `traceparent` nos eventos Kafka (D-30)

Com trace ativo (exportação OTLP configurada), o evento gravado na Outbox leva o header Kafka `traceparent` (W3C: `00-<32 hex>-<16 hex>-<2 hex>`), capturado na mesma transação do fato gerador; o `trace-id` é o do pedido que originou o evento. Sem trace ativo o header fica **ausente**. É o único header novo; os demais e o `context_jws` não mudam. Mensagens `PENDING` anteriores ao deploy saem sem o header.

### 5.3 Logs JSON

Com `LOG_FORMAT=json`, cada linha é um objeto com `timestamp` (ISO 8601 com fuso), `level` (maiúsculas: `INFO`, `WARN`, `ERROR`), `service` (`usuarios-service`), `category`, `message`, `correlationId` (o mesmo valor do `X-Correlation-Id` do pedido; omitido fora de pedido) e `exception` (tipo e mensagem). Não saem corpo de pedido ou resposta, senha, token nem e-mail. Campos confirmados pelo guia da infraestrutura.

### 5.4 IDs de trace no formato X-Ray

Com a exportação OTLP ativa, os IDs de trace novos começam com o carimbo de tempo em segundos (`OpenTelemetry.Extensions.AWS`). Gerador X-Ray com propagação W3C; o propagador `X-Amzn-Trace-Id` **não** é usado.

### 5.5 Logs de subida e ruído do EF

- Com `LOG_FORMAT=json`, também saem em JSON as mensagens fatais da subida (variáveis obrigatórias ausentes, falha de migração, schema inexistente) e os logs do cliente Kafka (librdkafka), que antes iam em texto para o stderr.
- As categorias `Microsoft.EntityFrameworkCore.Database.Command` e `IdentityService.Modules.M14Eventos.OutboxPublisherWorker` ficam em `Warning` por padrão: sem isso o EF registra em INFO cada comando do polling da outbox (a cada 500 ms). Erros continuam aparecendo. Para voltar ao detalhe, defina `Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Information` (a configuração prevalece sobre o padrão).
