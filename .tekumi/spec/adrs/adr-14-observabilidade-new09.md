# ADR-14 — Observabilidade da NEW-09: prometheus-net atrás de interruptor, X-Ray junto do OTLP e traceparent gravado na Outbox

> **ADR** (*Architecture Decision Record*): registro de uma decisão já tomada. Não se edita; se mudar, um ADR novo a substitui.

| Campo | Valor |
|---|---|
| Data | 2026-12-06 |
| Status | **Accepted** |
| Origem | — (decisão direta, sem RFC). Biblioteca escolhida pelo PO em 2026-12-06, por `pedir_decisao` ("prometheus-net") |
| Requisitos | RN-NEW09.1 a .9 e CA-NEW09.1 a .17 (`Docs/Especificacao-Melhorias-Pos-MVP.md` §6B); D-30 (`90` §3); RN-NEW07.1 e .3 |
| Numeração | Série local: ADR-12 (NEW-08), ADR-13 (RLS), ADR-14 |

**Resumo (Y-statement).** A infraestrutura raspa `GET /metrics` e liga traces pelo X-Ray, e a NEW-07 exige que nada mude sem configuração. Diante disso, decidimos:
- **prometheus-net** em `/metrics`, atrás de `METRICS_ENABLED`, com um middleware próprio para as duas métricas do guia;
- **IDs X-Ray e `traceparent`** só quando a exportação OTLP estiver ativa, com o `traceparent` capturado no momento de gravar na Outbox;
- **logs JSON** por um formatador próprio, atrás de `LOG_FORMAT`.

Descartamos o exportador Prometheus do OpenTelemetry e o formatador JSON nativo do .NET. Ganhamos os nomes exatos do guia, independência entre os recursos e a RN-NEW07.3 intacta. Em troca, aceitamos uma dependência nova e dois componentes pequenos mantidos por nós.

## Contexto e forças

- O guia da infraestrutura pede `http_requests_total{service,method,path,status_code}` e `http_request_duration_seconds{service,method,path}`, com `path` como template da rota. Pede também IDs no formato do X-Ray (`AwsXRayIdGenerator`), `traceparent` W3C nos eventos Kafka e logs JSON com `correlationId`.
- A NEW-07 cria o SDK do OpenTelemetry **só** com `OTEL_EXPORTER_OTLP_ENDPOINT` (RN-NEW07.3), e a NEW-09 exige que cada recurso tenha o seu interruptor e funcione sozinho (RN-NEW09.1 e .2).
- As métricas de ASP.NET Core do OpenTelemetry saem com outros nomes (`http_server_request_duration_seconds`, etiquetas `http_route` etc.) e não atendem ao guia.
- A Outbox publica de forma assíncrona num worker. Quando a mensagem sai, o trace do pedido que a gerou já terminou.
- O teste de deriva `CA_QW04_2` compara todas as rotas mapeadas com o `openapi.json`.
- O pipeline de imagem da infraestrutura reprova vulnerabilidades CRITICAL no Trivy.

## Decisão

1. **Biblioteca de `/metrics`: `prometheus-net` + `prometheus-net.AspNetCore`** (estáveis, código gerenciado, sem binário nativo), escolhida pelo PO.
   - `METRICS_ENABLED`: ausente, vazio ou `false` → nada é registrado e a rota não existe (404); `true` → rota mapeada; outro valor → a aplicação não sobe. **Continua desligado por padrão** (RN-NEW09.2). Na AWS, a infraestrutura define `METRICS_ENABLED=true` no bloco do `usuarios-service`, a ser pedido a ela.
   - **Porta e scrape (guia):** mesma porta do app, `8101` na AWS via `PORT`, depois da correção de `ASPNETCORE_HTTP_PORTS` (C-023). O sidecar ADOT Collector raspa `GET /metrics` na rede do compose a cada 60 s. A rota fica fora do ALB e do gateway; a infraestrutura só confirma (Q-182).
   - Não depende do SDK do OpenTelemetry. A RN-NEW07.3 fica como está.
   - O adaptador de `System.Diagnostics.Metrics` do prometheus-net fica **restrito ao meter `IdentityService`**, para que as métricas `identity.*` da NEW-07 apareçam como `identity_*`. Os coletores padrão de processo e de event counters ficam desligados, para manter a cardinalidade e o volume previsíveis.
2. **Nomes do guia por middleware próprio do M-00 (Telemetria)**, registrado **antes** do tratador global de erros, para ver o status final.
   - Mede com cronômetro monotônico e, depois de `next()`, lê o template de `RouteEndpoint.RoutePattern.RawText`. Pedido sem rota casada: `path="unmatched"`.
   - `method` em maiúsculas; `status_code` é o status final em texto; `service` = `usuarios-service`, o nome do serviço no ecossistema, como no exemplo do guia. Vem de `OTEL_SERVICE_NAME` (a infraestrutura injeta `usuarios-service`), com `usuarios-service` como padrão.
   - Não conta `/metrics` nem `/health/*` (RN-NEW09.9).
   - Usa os baldes padrão do histograma do prometheus-net.
   - `Content-Type` do formato de texto do Prometheus e `Cache-Control: no-store`.
   - `/metrics` entra na lista de rotas anônimas do middleware de autenticação, para que um `Authorization` estranho não a quebre.
3. **IDs X-Ray:** pacote `OpenTelemetry.Extensions.AWS` (gerador de IDs X-Ray), aplicado **só dentro do bloco que já existe com OTLP**. Propagador: **só W3C Trace Context**. O guia da infraestrutura pede apenas o `AwsXRayIdGenerator` e o `TraceContextTextMapPropagator`, sem o propagador X-Ray (`X-Amzn-Trace-Id`) (Q-181).
   - **`service.name` do OTel** passa a respeitar `OTEL_SERVICE_NAME` quando definido, com padrão `identity-service` (decisão do Maestro de 2026-12-06, seguindo o guia, que inicializa o SDK com `OTEL_SERVICE_NAME`). Isso altera o Recurso da NEW-07 (§6.1 da adenda, antes fixo) e o CA-NEW09.9. Na AWS, o mapa do X-Ray mostra `usuarios-service`, igual à etiqueta de métrica.
4. **`traceparent` gravado na Outbox, publicado pelo worker.**
   - No `EventOutbox`, ao montar os headers de cada evento (mesma transação do fato gerador), entra `traceparent` = `Activity.Current.Id` **somente** se a exportação OTLP estiver ativa (flag registrada pelo `AddIdentityTelemetry`), houver `Activity.Current` e o formato do ID for W3C. Caso contrário, o header fica **ausente**, nunca vazio.
   - O header vai em `outbox_message.headers`, como os demais. O worker já copia todos os headers para a mensagem Kafka e não muda.
   - Não se cria span de publicação nesta UT.
   - O guia aceita o header só com trace ativo: o exemplo dele injeta o contexto, que só existe com trace. Na AWS, o OTLP está sempre configurado, então o header sai.
5. **Logs JSON por formatador próprio de console (`ConsoleFormatter`), sem biblioteca nova**, ativado por `LOG_FORMAT=json` (`text` ou ausente → atual; outro valor → não sobe).
   - Cada linha é um objeto plano com os campos do guia: `timestamp` (ISO 8601 com fuso, como `2026-11-30T14:00:00.000000+00:00`), `level` em **maiúsculas** (`TRACE`, `DEBUG`, `INFO`, `WARN`, `ERROR`, `CRITICAL`), `service`, `correlationId` (do escopo `correlation_id` já aberto pelo `CorrelationAndIpMiddleware`; omitido fora de pedido) e `message`. Mais `category` e, quando houver, `exception` (tipo e mensagem).
   - **Não** despeja os demais valores do escopo (`user_id`, `tenant_id` etc.), nem corpo de pedido ou resposta (RN-NEW09.4).
6. **Teste de deriva:** o `CA_QW04_2` passa a excluir `GET /metrics`, como já exclui `GET /openapi.json` e `GET /swagger` (RN-NEW09.7). `/metrics` não entra no `openapi.json`.
7. **Falha de telemetria não muda o pedido** (RN-NEW09.5): o middleware de métricas e a captura do `traceparent` não podem lançar para o pedido; erro interno é registrado e ignorado.

## Alternativas descartadas e por quê

- **Exportador Prometheus do OpenTelemetry:** pacote ainda pré-lançamento (beta). Para ligar `/metrics` sem OTLP, seria preciso mudar a RN-NEW07.3 ("sem endpoint, não há SDK"). Os nomes do guia exigiriam instrumentos próprios do mesmo jeito.
- **Usar as métricas de ASP.NET Core do OpenTelemetry com renomeação:** os nomes e as etiquetas diferem do guia, e o exportador não renomeia etiquetas de forma limpa.
- **Formatador JSON nativo do .NET (`AddJsonConsole`):** gera `Timestamp`, `LogLevel`, `State` e `Scopes` aninhados e não renomeia campos. O guia pede um objeto plano com `correlationId`.
- **`traceparent` lido no worker:** no momento da publicação, o trace do pedido já acabou. O header sairia com outro trace ou vazio.
- **`traceparent` sempre, mesmo sem OTLP:** quebraria a RN-NEW09.1. Se a infraestrutura pedir, é decisão de produto (§6B.4).
- **Documentar `/metrics` no OpenAPI:** anunciaria aos consumidores uma rota de infraestrutura (RN-NEW09.7).

## Consequências

**Melhora**
- Os nomes e as etiquetas são exatamente os do guia, e o `path` é limitado ao conjunto de rotas mapeadas mais `unmatched`.
- Cada recurso tem o seu interruptor; sem configuração, nada muda (CA-NEW09.1 e .15).
- O `traceparent` liga o pedido HTTP ao evento Kafka no X-Ray.

**Piora ou custa**
- **Dependência nova** (`prometheus-net`, `prometheus-net.AspNetCore`) e mais um pacote do OpenTelemetry (`OpenTelemetry.Extensions.AWS`). É preciso conferir o Trivy da imagem com eles.
- Dois pipelines de métricas convivem: o `/metrics` (pull) e o OTLP (push) da NEW-07. Com os dois ligados, as métricas `identity.*` saem pelos dois caminhos, o que é aceito.
- Um middleware e um formatador próprios para manter, com testes.
- O `traceparent` só existe com OTLP ativo, e as mensagens `PENDING` anteriores ao deploy saem sem ele.
- Sem `OTEL_SERVICE_NAME` (por exemplo, na VPS ou em teste), o `service.name` do OTel continua `identity-service` e a etiqueta de métrica é `usuarios-service`. Na AWS, os dois coincidem. Isso fica documentado em `Docs/Observabilidade.md`.
- Uma regra da NEW-07 muda (o Recurso deixa de ser fixo). Consumidores de traces que filtravam por `identity-service` passam a ver o nome injetado onde houver `OTEL_SERVICE_NAME`.
- **Pendência de ambiente, achada nesta análise:** a imagem `aspnet` oficial define `ASPNETCORE_HTTP_PORTS=8080`, e com isso o código ignora `PORT`. Na AWS, o serviço escutaria na 8080, e não na 8101 que a infraestrutura raspa e testa. É a resposta técnica à Q-180, e a correção é da UT de prontidão para a AWS (C-023).

---

## Rastreabilidade

- **Consome:** RN-NEW09.1 a .9, CA-NEW09.1 a .17, D-30; RN-NEW07.1 e .3 e o Recurso da NEW-07; Q-180 a Q-182 (Q-180 e Q-181 respondidas pelo guia da infraestrutura; Q-182 fica como confirmação); QW-04 (`CA_QW04_2`). Ajustado em 2026-12-06 (C-028), antes da publicação, com as respostas do guia e as decisões do Maestro.
- **Emite:** ADR-14, que fixa a biblioteca (prometheus-net), o middleware de métricas, os interruptores `METRICS_ENABLED` e `LOG_FORMAT`, a etiqueta `service`, o gerador de IDs X-Ray sem o propagador X-Ray, a captura do `traceparent` no enqueue, o formatador JSON e a exclusão de `/metrics` no teste de deriva.
- **Supersede:** nenhum.

## Constitution check

O projeto não tem `constitution.md`. Princípios aplicados:
- ADR-10: tudo fica no M-00 (Telemetria) e no M-14 (Outbox).
- Spec congelada: intacta. O único desvio de contrato é o `traceparent` de `40` §6, já aceito na D-30.
- Catálogo de erros: nenhum código novo.

## Próximo passo

Implementação (C-026), seguindo a §6B da adenda e este ADR. Carrega adiante os CA-NEW09.1 a .17 e a pendência da porta (C-023).
