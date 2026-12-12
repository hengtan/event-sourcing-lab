<img src="../assets/icons/outbox.svg" width="56" align="right" alt="">

# Dual write e outbox

## O problema
Gravar em dois lugares (banco e broker, ou event store e banco de leitura) sem uma transação que cubra os dois. Se o processo cai entre as duas escritas, um lado fica sem o dado e o sistema diverge em silêncio.

```
1. grava o pedido no banco      ok
   (o processo cai aqui)
2. publica order created        nunca acontece
```

## Solução do slide: Transactional Outbox + CDC
1. O serviço grava o dado de negócio **e** uma linha na tabela `outbox`, na **mesma transação** do banco.
2. Um capturador de mudanças (CDC, Debezium) lê o log do banco e publica no Kafka.
3. Entrega *at least once*. O consumidor precisa ser idempotente.

Alternativa ao CDC: um relay que faz polling na tabela `outbox` (linhas `PENDING`) e marca como enviadas.

## Onde o dual write aparece neste laboratório

| # | Ponto | Risco | Solução |
|---|-------|-------|---------|
| 1 | Account Service grava no EventStore e publica no Kafka | Evento gravado e não publicado | Não publicar direto. O event store já é o outbox: uma única escrita (append). Quem reage assina o stream com subscription e checkpoint. |
| 2 | Projection grava no Mongo e guarda o checkpoint | Cai no meio: duplica ou perde evento | Checkpoint no mesmo documento ou na mesma transação do Mongo (replica set). Mais idempotência por posição do evento. |
| 3 | Orquestrador grava o estado da saga e envia o próximo comando | Estado avançou e o comando se perdeu | Outbox clássico em Postgres: estado e mensagem na mesma transação, relay ou Debezium publica. Consumidor faz dedupe por `eventId` (inbox). |

![Outbox e inbox na coreografia do checkout](imagens/diagramas/checkout-outbox.pt.png)

*Figura: a linha e o evento no mesmo commit, entrega ao menos uma vez e inbox idempotente.*

## Regras de ouro
- Um único write por unidade de trabalho. O resto deriva dele.
- Consumidor idempotente sempre: at least once é o contrato.
- Ordem só é garantida dentro da mesma chave (stream, partição).

## Como cada ponto está resolvido no código

| # | Onde | Peças |
|---|------|-------|
| 1 | Accounts para Kafka | `AccountsIntegrationPublisher` roda como projeção no `ProjectionHost`. Publica a mensagem e só depois move o checkpoint (`ICheckpointStore`, no Mongo). O id da mensagem é o `EventId` do domínio, estável nas reentregas. O contrato público (`AccountIntegrationEvent`) escolhe os campos, não vaza o evento interno. |
| 2 | Projection e checkpoint | `MongoReadModelStore.ApplyAsync` grava o modelo e o checkpoint na mesma transação do Mongo. |
| 3 | Estado e próxima mensagem | `PostgresUnitOfWork` abre a transação, `PostgresOutboxStore` entra nela. O relay (`OutboxRelayService`) ou o Debezium publica. Escrever o outbox fora de uma transação lança exceção, porque isso seria um dual write. |

No consumidor, `InboxMessageHandler` deduplica pelo id da mensagem. Para Postgres existe a versão segura, `PostgresInbox.ProcessOnceAsync`: a linha do inbox e o efeito de negócio entram na mesma transação.

## Experimentos da Fase 3

Todos rodam contra Postgres e Kafka reais (`make up-all`). Sem infra, os testes são pulados.

| Experimento | Teste | Resultado |
|-------------|-------|-----------|
| Cai entre o INSERT e o publish | `Dual_write_bug_...` | A linha existe, a mensagem se perdeu. |
| Publica antes e o INSERT falha | `Dual_write_phantom_...` | O broker recebeu um fato que nunca existiu. |
| Mesma coisa com outbox, cai antes do relay | `Outbox_saves_the_row_and_the_message_...` | Linha e mensagem estão lá. O relay entrega depois. |
| Falha de negócio depois de gravar o outbox | `Outbox_rolls_the_message_back_...` | Rollback leva as duas. Nada de mensagem fantasma. |
| Cai entre publicar e marcar como enviada | `A_crash_between_publish_and_mark_...` | A mensagem chega 2 vezes, o efeito acontece 1. |
| Efeito falha dentro do inbox | `Inbox_registration_and_effect_commit_together_...` | Nada fica registrado, a reentrega é processada. |
| Mensagem entregue 2 vezes ao consumidor Kafka | `A_message_delivered_twice_...` | Efeito 1 vez. |
| Mensagem envenenada | `A_poison_message_goes_to_the_dead_letter_...` | Vai para `tópico.dlq` e a próxima mensagem segue. |
| Accounts publica sem tabela de outbox | `The_event_store_is_the_outbox_...` | Eventos no Kafka e retomada após restart. |

## Armadilhas que o laboratório pegou
- **Inbox que registra antes de trabalhar** descarta a mensagem se o trabalho falhar e ela for reentregue. Por isso `IInbox.ForgetAsync` e, no Postgres, o registro atômico com o efeito.
- **Relay por polling** entrega *at least once*: a queda entre publicar e marcar reenvia. Com mais de uma instância do relay seria preciso `FOR UPDATE SKIP LOCKED`. Hoje é uma instância por serviço.
- **Debezium: `created_at` como timestamp do evento falha.** O `timestamptz` chega como string e o EventRouter derruba a task. O conector não mapeia esse campo.
- **Imagem do Debezium.** `debezium/connect:2.7` não existe mais no Docker Hub. Usa-se `quay.io/debezium/connect:2.7.3.Final`, que tem build arm64.

## CDC com Debezium
Validado à mão, não por teste automatizado. Com o conector `outbox-connector` registrado (`make connector`), uma linha inserida em `public.outbox` aparece em `outbox.<type>` com os headers `message-id` e `type` e o payload JSON puro, o mesmo formato que o `KafkaConsumerHost` consome. Uma linha inserida enquanto o conector estava falhando foi entregue quando ele voltou. Para usar CDC, um serviço simplesmente não registra `AddOutboxRelay`.
