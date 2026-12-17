# Atraso de consumidor Kafka (consumer lag)

Este documento mostra como o lab mede quantas mensagens um grupo de consumidores ainda não confirmou, que era o sinal que faltava no fluxo assíncrono. O outbox já mostra o que não saiu e o dead letter mostra o que falhou, enquanto o atraso mostra o que está parado na fila do consumidor sem erro nenhum.

## O que é medido

`lab.kafka.consumer_lag` (no Prometheus, `lab_kafka_consumer_lag`) é um gauge do meter `Lab`, exportado pelo mesmo caminho OpenTelemetry de `lab_outbox_pending` e companhia.

- As tags são `group` e `topic`, e o Prometheus acrescenta `job`.
- O valor é a soma, nas partições do tópico, de `marca d'água alta - próximo offset a ler`.
- O número é agregado por grupo e tópico, não por partição, para que a cardinalidade não cresça com `KAFKA_TOPIC_PARTITIONS`. O `PartitionLag` guarda o número por partição e o `KafkaLagReader` o devolve, mas só a soma é exportada.

A conta fica em `ConsumerLag.For(committed, low, high)`:

- Com um offset confirmado válido, o atraso é `max(0, high - max(committed, low))`. Se a retenção apagou mensagens e o confirmado ficou abaixo da marca d'água baixa, a conta começa pela baixa.
- Sem offset confirmado (grupo novo, `Offset.Unset`), o atraso é `high - low`, porque o consumidor do laboratório usa `AutoOffsetReset=Earliest`. Quem usar `Latest` veria um número maior que o real até o primeiro commit.

## De onde vem

O `KafkaConsumerHost` inicia um `KafkaLagMonitor` ao lado do laço de consumo. Assim, todo serviço que consome Kafka por esse host exporta o gauge sem mudar código, inclusive os consumidores criados por `KafkaBroker.CreateConsumer`. No Prometheus, eu só confirmei o `Lab.Inventory.Host`: os outros serviços de consumo usam o mesmo host, mas não os recriei um a um.

O monitor abre uma conexão própria com o `group.id` do consumidor, sem assinar tópico, então não entra no grupo nem provoca rebalance. A cada intervalo, ele pergunta ao broker os offsets confirmados (`Committed`), as marcas d'água (`QueryWatermarkOffsets`) e as partições (metadados). Como não usa a conexão que consome, um handler lento não atrasa a medição.

| Variável | Padrão | Efeito |
|---|---|---|
| `KAFKA_LAG_INTERVAL_SECONDS` | 15 | Intervalo da amostragem. `0` ou negativo desliga. |

Por isso o valor exportado tem até 15 s de idade, mais até 10 s do intervalo de exportação OTLP.

Se o broker não responde, o monitor registra um aviso, retira o gauge do grupo (a série some, em vez de congelar no último valor) e tenta de novo no intervalo seguinte. Quando o host para, o gauge do grupo também sai.

## Alerta e painel

O alerta fica em `infra/observability/alerts.yml`, no grupo `lab-async-flow`:

```
KafkaConsumerLagHigh: sum by (job, group, topic) (lab_kafka_consumer_lag) > 1000, por 5 minutos, severity warning
```

Mil mensagens por cinco minutos é um ponto de partida, não um número calibrado, já que o laboratório não tem tráfego real para calibrar. Ajuste ao ritmo do tópico. Repare também que o alerta não dispara para um pico que passa em menos de cinco minutos.

No `lab-overview.json`, o painel "Atraso dos consumidores Kafka (mensagens)" fica na linha "Fluxo assíncrono" e usa `sum by (group, topic) (lab_kafka_consumer_lag)`. Os painéis abaixo dele desceram uma faixa.

## Como foi provado

| O quê | Teste |
|---|---|
| Conta do atraso: confirmado, sem confirmado, abaixo da marca baixa, acima da alta, offset especial | `ConsumerLagTests` (unidade, 9 casos da `Theory`) |
| Soma por tópico; o gauge segue a última amostra; um grupo que sai não deixa série velha; o intervalo vem do ambiente e `0` desliga | `ConsumerLagTests` |
| Grupo que nunca consumiu: o atraso é igual ao publicado, em mais de uma partição | `KafkaConsumerLagTests` (Kafka real) |
| Consumidor pausado (host parado) e 12 mensagens publicadas: atraso 12 e gauge 12; ao retomar, as 12 chegam e o atraso volta a 0 | `KafkaConsumerLagTests` |
| O host em execução exporta o gauge sozinho: com o handler travado e 5 mensagens publicadas, o gauge chega a 5; com o handler liberado, volta a 0; com o host parado, a série deixa de ser emitida | `KafkaConsumerLagTests` |
| Regra do alerta: não dispara com consumidor em dia nem com pico menor que 5 min; dispara só para o grupo e o tópico atrasados, com os rótulos e as anotações; resolve ao zerar | `infra/observability/tests/alerts_test.yml`, via `make slo-test` (`promtool test rules`) |
| Com uma instância de Payments congelada por SIGSTOP segurando partições, o atraso do grupo `payments` sobe acima de 40 mensagens, o equivalente a 10 s de pedidos (95 na execução da CI), e volta a 0 depois que a instância saudável assume | `BrokerChaosTests` (perna de caos da CI, [MENSAGERIA.md](MENSAGERIA.md)) |
| O gauge chega ao Prometheus com `group`, `topic` e `job` | consulta a `lab_kafka_consumer_lag` no Prometheus local depois de recriar o `inventory` com `OTEL_METRICS_ENDPOINT` |

## Limites

- O atraso é medido em mensagens, não em tempo. Mil mensagens pequenas e dez mensagens que levam um minuto cada pedem leituras diferentes, e quem completa essa leitura são o painel de duração do handler e a defasagem da projeção.
- Mensagens transacionais ou compactadas deixam buracos de offset, e `high - committed` conta esses buracos como mensagens. Os tópicos do laboratório não usam transações nem compactação.
- Há uma amostra a cada 15 s e uma conexão extra por grupo no broker. Com muitos grupos, o custo de metadados e de `OffsetFetch` cresce linearmente, e eu não medi esse custo.
- Consumidores fora do `KafkaConsumerHost` (como os de teste que usam `ConsumerBuilder` direto) não são medidos.
- Com o broker fora do ar, o monitor não consegue ler o atraso e retira a série, então este alerta fica mudo durante a queda. Quem cobre esse intervalo são o `OutboxStuck` e o `OutboxBacklogGrowing`, mas só numa queda maior que uns 2 minutos: o teste de `promtool` de uma queda de vários minutos prova o disparo e a resolução, e o de uma queda como a do ensaio de caos (90 s) prova que nenhum dos dois dispara ([MENSAGERIA.md](MENSAGERIA.md)).
- O gauge vem dos serviços que consomem, então um grupo cujo serviço morreu deixa de ter série, e o alerta de lag não dispara por isso. Quem cobre o serviço que parou de reportar métricas é o alerta `ServiceSilent`.
- Só o tópico principal de cada consumidor é medido, porque os tópicos `.dlq` não têm consumidor no laboratório.
