<img src="../assets/icons/timetravel.svg" width="56" align="right" alt="">

# Observabilidade: traces entre serviços

O correlation id responde "quais logs e linhas pertencem a este pedido". O trace responde "em que ordem, quanto demorou cada passo e quem chamou quem". Os dois convivem: o id continua no header `X-Correlation-Id`, e cada span leva a tag `correlation_id` para você pular de um para o outro.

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

Um passo da saga que falha vira span com status de erro. Uma mensagem que esgota as tentativas e vai para a dead letter marca o span `process` com erro, e cada tentativa que falhou deixa um evento `handler.failed` nele.

## A parte difícil: atravessar o outbox

Em HTTP o `traceparent` vai no header e pronto. Com outbox, quem publica no Kafka é o relay, ou o Debezium, bem depois e em outra thread. Se o trace dependesse do contexto ativo na hora de publicar, ele quebraria ali.

Por isso o `traceparent` é gravado **na linha do outbox**, na mesma transação do dado (`outbox.trace_parent`), do mesmo jeito que o `correlation_id`. O relay copia esse valor para o header Kafka, e o consumidor abre o span `process` como filho dele. Com Debezium, o mapeamento `trace_parent:header:traceparent` em `infra/debezium/outbox-connector.json` faz o mesmo papel.

## Como ver

```bash
make up-tracing                      # Jaeger em http://localhost:16687
echo "OTEL_ENDPOINT=http://jaeger:4317" >> .env
make up-transfers up-checkout        # recria os servicos ja exportando
make demo
```

Sem `OTEL_ENDPOINT` nada sai do processo: a configuração fica registrada, mas não há exportador. Os testes e um `dotnet run` simples não pagam custo de exportação.

## O que está provado

- **Testes unitários (7):** o outbox guarda o span ativo, um `traceparent` válido vira o pai, um malformado vira trace novo sem falhar, o executor e cada passo da saga abrem span.
- **Postgres real:** a coluna `trace_parent` sobrevive da escrita até a leitura do relay.
- **Kafka real:** o consumidor roda dentro do mesmo trace de quem publicou.
- **Checkout inteiro:** um pedido que passa por Orders, Inventory, Payments e Invoices tem um único `TraceId` e pelo menos três tópicos consumidos nele. Quebrei a propagação de propósito no consumidor e o teste reprovou.
- **Containers com Jaeger:** a transferência da demo gera um trace com spans de Transfers e de Accounts na mesma árvore. Um pedido do checkout gera um único trace de 18 spans em 6 serviços, de `POST /orders` até `publish invoices.events`, atravessando o Kafka (relay por polling).

## O que não está provado

- **Debezium com o novo header:** o mapeamento foi escrito, mas os traces acima passaram pelo relay por polling, não pelo CDC. Não repeti a validação manual do Debezium depois de acrescentar `traceparent`.
- **Só traces.** Métricas e logs estruturados por OpenTelemetry ficam de fora. Amostragem é a padrão (tudo), o que é certo para um lab e errado para produção.
- **Jaeger guarda em memória.** Reiniciar o container apaga os traces.
- **A saga roda fora da requisição.** O trace da transferência começa no passo da saga, não no `POST /transfers` que a iniciou.
