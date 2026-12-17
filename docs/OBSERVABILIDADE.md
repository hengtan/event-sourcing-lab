<img src="../assets/icons/timetravel.svg" width="56" align="right" alt="">

# Observabilidade: traces, métricas e alertas

Com esta página você segue um pedido de ponta a ponta, enxerga o que parou em silêncio e sabe quais alertas avisam. O correlation id responde "quais logs e linhas pertencem a este pedido", enquanto o trace responde "em que ordem, quanto demorou cada passo e quem chamou quem". Os dois convivem: o id continua no header `X-Correlation-Id`, e cada span leva a tag `correlation_id`, então dá para pular de um para o outro.

## O que aparece num trace

```
saga.step debit-source                    Transfers
  POST                                    Transfers  (HttpClient)
    POST /accounts/{id}/transfers-out     Accounts   (ASP.NET Core)
      Account.execute                     Accounts   (AggregateExecutor)
```

| Span | Quem abre | Tags úteis |
|------|-----------|------------|
| Requisição HTTP, entrada e saída | Instrumentação do ASP.NET Core e do HttpClient | `correlation_id` |
| `{Aggregate}.execute` | `AggregateExecutor` | `aggregate.id`, `aggregate.attempts` |
| `saga.step {nome}` e `saga.compensate {nome}` | `SagaOrchestrator` | `saga.id`, `saga.step.kind`, `saga.step.outcome` |
| `publish {topic}` | `KafkaMessagePublisher` | `messaging.destination.name`, `correlation_id` |
| `process {topic}` | `KafkaConsumerHost` | `messaging.source.name`, `messaging.message.type`, `correlation_id` |

Um passo da saga que falha vira um span com status de erro. Já uma mensagem que esgota as tentativas e vai para a dead letter marca o span `process` com erro, e cada tentativa que falhou deixa nele um evento `handler.failed`.

## A parte difícil: atravessar o outbox

Em HTTP, o `traceparent` vai no header e pronto. Com outbox é diferente, porque quem publica no Kafka é o relay, ou o Debezium, bem depois e em outra thread. Se o trace dependesse do contexto ativo na hora de publicar, ele quebraria exatamente ali.

Por isso o `traceparent` é gravado **na linha do outbox**, na mesma transação do dado (`outbox.trace_parent`), do mesmo jeito que o `correlation_id`. O relay copia esse valor para o header Kafka, e o consumidor abre o span `process` como filho dele. Com Debezium, quem faz esse papel é o mapeamento `trace_parent:header:traceparent` em `infra/debezium/outbox-connector.json`.

## Como ver

```bash
make up-tracing                      # Jaeger em http://localhost:16687
echo "OTEL_ENDPOINT=http://jaeger:4317" >> .env
make up-transfers up-checkout        # recria os servicos ja exportando
make demo
```

Sem `OTEL_ENDPOINT`, nada sai do processo: a configuração fica registrada, mas não há exportador. Assim, os testes e um `dotnet run` simples não pagam o custo de exportação.

## O que está provado

- Há 7 testes unitários: o outbox guarda o span ativo, um `traceparent` válido vira o pai, um malformado vira um trace novo sem falhar, e tanto o executor quanto cada passo da saga abrem span.
- No Postgres real, a coluna `trace_parent` sobrevive da escrita até a leitura do relay.
- No Kafka real, o consumidor roda dentro do mesmo trace de quem publicou.
- No checkout inteiro, um pedido que passa por Orders, Inventory, Payments e Invoices tem um único `TraceId`, com pelo menos três tópicos consumidos nele. Quebrei a propagação de propósito no consumidor, e o teste reprovou.
- Nos containers com Jaeger, a transferência da demo gera um trace com spans de Transfers e de Accounts na mesma árvore. Um pedido do checkout gera um único trace de 18 spans em 6 serviços, de `POST /orders` até `publish invoices.events`, atravessando o Kafka (relay por polling).

## O que não está provado

- O Debezium com o novo header não foi validado. O mapeamento está escrito, mas os traces acima passaram pelo relay por polling, não pelo CDC, e não repeti a validação manual do Debezium depois de acrescentar `traceparent`.
- Esta parte cobre só traces. Métricas e logs vêm nas seções seguintes e em [Alertas e logs](ALERTAS-E-LOGS.md), mas os logs não saem por OpenTelemetry, e a amostragem é a padrão (tudo), o que é certo para um lab e errado para produção.
- O Jaeger guarda em memória, ou seja, reiniciar o container apaga os traces.
- A saga roda fora da requisição, por isso o trace da transferência começa no passo da saga, e não no `POST /transfers` que a iniciou.

## Métricas: o que falha em silêncio

Um trace responde "o que aconteceu com este pedido", mas não avisa que algo parou. Num sistema assíncrono, a falha típica é silenciosa: o `POST` devolve 202, o evento fica esperando no outbox e ninguém percebe. É para esses casos que as métricas existem.

Todos os serviços exportam métricas por OTLP direto para o Prometheus, sem collector no meio. O medidor se chama `Lab` e fica em `src/BuildingBlocks/Lab.SharedKernel/LabMetrics.cs`, então qualquer serviço novo ganha tudo isso ao chamar `AddLabTracing`.

| Métrica | O que mostra |
|---|---|
| `lab_outbox_pending`, `lab_outbox_oldest_age_seconds` | Eventos gravados e ainda não entregues, e há quanto tempo o mais velho espera |
| `lab_messages_consumed_total`, `lab_message_duration_seconds` | Mensagens tratadas por tópico e resultado (`ok`, `dead_lettered`), e quanto cada uma demorou |
| `lab_projection_event_age_seconds` | Defasagem entre o evento acontecer e a leitura mostrá-lo |
| `lab_saga_steps_total`, `lab_saga_outcomes_total` | Passos e desfechos das sagas, incluindo as que pararam esperando uma pessoa |
| `lab_saga_parked`, `lab_saga_unsettled`, `lab_saga_unsettled_oldest_age_seconds` | Sagas paradas agora, sagas com dinheiro entre o débito e o crédito e há quanto tempo a mais velha está assim. O Transfers mede a cada varredura da fila de atenção, e o valor só cai quando alguém age. Ver [Saga contra Temporal](SAGA-VS-TEMPORAL.md) |
| `lab_aggregate_commands_total`, `lab_aggregate_concurrency_retries_total`, `lab_aggregate_outcome_unknown_retries_total` | Comandos por resultado (o resultado `outcome_unknown` conta as execuções que terminaram com o resultado desconhecido subindo como 503), corridas de concorrência perdidas e appends que o event store não confirmou e foram decididos de novo. Ver [Conta quente](CONTA-QUENTE.md) |
| `lab_idempotency_hits_total` | Respostas repetidas por `Idempotency-Key` |
| `lab_kafka_consumer_lag` | Mensagens que um grupo ainda não confirmou, por grupo e tópico. Ver [Atraso Kafka](LAG-KAFKA.md) |
| `lab_cache_reads_total` | Leituras do cache quente por resultado (`hit`, `miss`, `error`, `bypassed`). Ver [Cache quente](CACHE-QUENTE.md) |
| `lab_sse_open_streams`, `lab_sse_delivery_latency_seconds` | Streams SSE abertos agora, por serviço, stream e tenant, e o tempo do evento até o frame sair no fio. Ver [Tempo real](TEMPO-REAL.md#métricas) |
| `http_server_*`, `dotnet_*` | Latência, erro e memória, das instrumentações padrão |

Os rótulos têm baixa cardinalidade de propósito (tópico, saga, resultado). Não entra id de conta nem de pedido, porque isso explode o Prometheus.

## Como subir a pilha

```bash
OTEL_ENDPOINT=http://jaeger:4317 \
OTEL_METRICS_ENDPOINT=http://prometheus:9090/api/v1/otlp/v1/metrics \
make up-tracing
```

Depois, recrie os serviços com essas variáveis (por exemplo, `make up-checkout`). O custo é de cerca de 250 MB de memória a mais.

| O quê | Onde |
|---|---|
| Grafana, dashboard "Event Sourcing Lab" | http://localhost:3100 (usuário `admin`, senha `GRAFANA_ADMIN_PASSWORD`, padrão `admin`) |
| Prometheus | http://localhost:9091 |
| Jaeger | http://localhost:16687 |
| Alertmanager e o receptor de alertas | http://localhost:9094 e http://localhost:5093/alerts |
| Loki, consultado pelo Grafana | http://localhost:3110 |

As portas 3100 e 9091 evitam conflito com outros projetos na mesma máquina. O dashboard, o datasource e as regras de alerta ficam versionados em `infra/observability/`, e o Grafana os carrega sozinho.

## Alertas

São nove regras em `infra/observability/alerts.yml`, todas pensadas para a falha silenciosa: `OutboxBacklogGrowing`, `OutboxStuck`, `DeadLetterAppeared`, `SagaNeedsAttention`, `MoneyInTransitTooLong`, `ProjectionStale`, `KafkaConsumerLagHigh`, `HighServerErrorRate` e `ServiceSilent`. `SagaNeedsAttention` lê o medidor `lab_saga_parked` e fica aceso enquanto houver saga parada, em vez de contar paradas novas numa janela de 5 minutos e se apagar sozinho, e `MoneyInTransitTooLong` dispara quando uma transferência com o débito feito passa de 5 minutos, contados desde o início da saga, sem que o dinheiro chegue ou volte. Os dois têm teste de regra com `promtool` em `infra/observability/tests/alerts_test.yml`. O Prometheus mostra o estado delas em http://localhost:9091/alerts e entrega o que dispara ao Alertmanager, que roteia, agrupa, inibe e chama um webhook de teste. O caminho inteiro, com os testes que o provam, está em [Alertas e logs](ALERTAS-E-LOGS.md). Ainda não há e-mail, chat nem plantão de verdade.

## A prova com falha provocada

Pausei o Kafka com `docker pause` e criei 15 pedidos:

| Momento | O que se viu |
|---|---|
| Os 15 `POST /orders` | Todos 202, sem erro algum |
| +30 s | `lab_outbox_pending` em 15, mais antiga com 15 s |
| +90 s | Mais antiga com 76 s, `OutboxStuck` em `pending` |
| ~2 min 30 s | `OutboxStuck` em `firing` para `Lab.Orders.Host` |
| Kafka restaurado | Backlog zerou em segundos, nenhum evento perdido, alerta resolvido sozinho em cerca de 6 s |

Sem as métricas, o único sinal seria um pedido que nunca avança.

## Limites das métricas

- Os logs de todos os containers vão para o Loki pelo Alloy e são achados pelo correlation id, mas guardados só por 72 horas e num disco local. Ver [Alertas e logs](ALERTAS-E-LOGS.md).
- A notificação para num webhook de teste. O Alertmanager roteia e agrupa de verdade, mas ninguém recebe e-mail nem é chamado no plantão.
- As métricas são enviadas por push. Um serviço que cai para de enviar e some do gráfico; o `ServiceSilent` cobre isso, mas depende do nome da métrica de runtime.
- A dead letter está provada só no teste. O caminho de mensagem envenenada tem teste automatizado, mas eu não o provoquei na pilha em containers.
- A retenção é de 2 dias e o Jaeger guarda os dados em memória, o que serve para treinar, não para produção.


## O que cada span diz sobre o negócio

Um trace sem dados de negócio mostra só o caminho. Os atributos abaixo mostram o que aconteceu, e nenhum deles é dado pessoal:

| Span | Atributos |
|---|---|
| `Account.execute` | `command` (`deposit`, `withdraw`, `card-purchase`, `transfer-out`), `command.amount`, `command.merchant` (só no cartão), `command.destination` (só na transferência), `aggregate.version.before`, `aggregate.version.after`, `aggregate.events` (os tipos gravados), `command.rejected` (o código do erro, quando a regra recusa) |
| `saga.step ...` e `saga.compensate ...` | `transfer.id`, `transfer.from`, `transfer.to`, `transfer.amount`, `saga.step.outcome` e, quando falha, `saga.step.error` |
| `POST /orders` | `order.id`, `order.total`, `order.lines` |
| consumo que cancela | `order.cancelled.reason` (por exemplo `out_of_stock:<sku>`) |
| pagamento | `payment.status`, `payment.amount`, `payment.reason` |
| nota fiscal | `invoice.number`, `invoice.amount` |

O e-mail do cliente e qualquer outro dado pessoal ficam de fora de propósito, porque um trace é copiado e guardado fora do controle do apagamento por chave. Um teste confere que o span do agregado carrega o comando, o valor, o estabelecimento, as versões e o evento, e que uma recusa registra o motivo e nenhum evento.
