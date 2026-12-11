# Dual write and outbox

<img src="../assets/icons/outbox.svg" width="56" align="right" alt="">

## The problem
Writing to two places (database and broker, or event store and read database) without a transaction that covers both. If the process crashes between the two writes, one side is left without the data and the system silently diverges.

```
1. grava o pedido no banco      ok
   (o processo cai aqui)
2. publica order created        nunca acontece
```

## The slide's solution: Transactional Outbox + CDC
1. The service writes the business data **and** a row in the `outbox` table, in the **same transaction** of the database.
2. A change data capture tool (CDC, Debezium) reads the database log and publishes to Kafka.
3. *At least once* delivery. The consumer must be idempotent.

An alternative to CDC: a relay that polls the `outbox` table (`PENDING` rows) and marks them as sent.

## Where dual write shows up in this lab

| # | Spot | Risk | Solution |
|---|-------|-------|---------|
| 1 | Account Service writes to the EventStore and publishes to Kafka | Event written but not published | Do not publish directly. The event store is already the outbox: a single write (append). Whoever reacts subscribes to the stream with a subscription and a checkpoint. |
| 2 | Projection writes to Mongo and stores the checkpoint | A crash in the middle duplicates or loses an event | Checkpoint in the same document or the same Mongo transaction (replica set). Plus idempotency by event position. |
| 3 | Orchestrator writes the saga state and sends the next command | State advanced and the command was lost | Classic outbox in Postgres: state and message in the same transaction, a relay or Debezium publishes. The consumer dedupes by `eventId` (inbox). |

![Outbox and inbox in the checkout choreography](imagens/diagramas/checkout-outbox.png)

*Figure: the row and the event in the same commit, at-least-once delivery, and an idempotent inbox.*

## Golden rules
- A single write per unit of work. Everything else derives from it.
- Always an idempotent consumer: at least once is the contract.
- Ordering is only guaranteed within the same key (stream, partition).

## How each spot is solved in the code

| # | Where | Pieces |
|---|------|-------|
| 1 | Accounts to Kafka | `AccountsIntegrationPublisher` runs as a projection in the `ProjectionHost`. It publishes the message and only then moves the checkpoint (`ICheckpointStore`, in Mongo). The message id is the domain `EventId`, stable across redeliveries. The public contract (`AccountIntegrationEvent`) chooses the fields, it does not leak the internal event. |
| 2 | Projection and checkpoint | `MongoReadModelStore.ApplyAsync` writes the model and the checkpoint in the same Mongo transaction. |
| 3 | State and next message | `PostgresUnitOfWork` opens the transaction, `PostgresOutboxStore` joins it. The relay (`OutboxRelayService`) or Debezium publishes. Writing to the outbox outside a transaction throws an exception, because that would be a dual write. |

On the consumer side, `InboxMessageHandler` deduplicates by message id. For Postgres there is the safe version, `PostgresInbox.ProcessOnceAsync`: the inbox row and the business effect go into the same transaction.

## Phase 3 experiments

All of them run against real Postgres and Kafka (`make up-all`). Without the infrastructure, the tests are skipped.

| Experiment | Test | Result |
|-------------|-------|-----------|
| Crash between the INSERT and the publish | `Dual_write_bug_...` | The row exists, the message was lost. |
| Publish first and the INSERT fails | `Dual_write_phantom_...` | The broker received a fact that never existed. |
| Same thing with outbox, crash before the relay | `Outbox_saves_the_row_and_the_message_...` | Row and message are both there. The relay delivers later. |
| Business failure after writing the outbox | `Outbox_rolls_the_message_back_...` | Rollback takes both. No phantom message. |
| Crash between publishing and marking as sent | `A_crash_between_publish_and_mark_...` | The message arrives twice, the effect happens once. |
| Effect fails inside the inbox | `Inbox_registration_and_effect_commit_together_...` | Nothing is recorded, the redelivery is processed. |
| Message delivered twice to the Kafka consumer | `A_message_delivered_twice_...` | Effect once. |
| Poison message | `A_poison_message_goes_to_the_dead_letter_...` | Goes to `tópico.dlq` and the next message proceeds. |
| Accounts publishes without an outbox table | `The_event_store_is_the_outbox_...` | Events in Kafka and resumption after a restart. |

## Pitfalls the lab caught
- **An inbox that records before working** drops the message if the work fails and the message is redelivered. That is why `IInbox.ForgetAsync` exists and, in Postgres, the registration is atomic with the effect.
- **A polling relay** delivers *at least once*: a crash between publishing and marking resends it. With more than one relay instance, `FOR UPDATE SKIP LOCKED` would be needed. Today it is one instance per service.
- **Debezium: `created_at` as the event timestamp fails.** The `timestamptz` arrives as a string and the EventRouter brings the task down. The connector does not map that field.
- **Debezium image.** `debezium/connect:2.7` no longer exists on Docker Hub. We use `quay.io/debezium/connect:2.7.3.Final`, which has an arm64 build.

## CDC with Debezium
Validated by hand, not by an automated test. With the `outbox-connector` connector registered (`make connector`), a row inserted into `public.outbox` shows up in `outbox.<type>` with the `message-id` and `type` headers and the plain JSON payload, the same format that `KafkaConsumerHost` consumes. A row inserted while the connector was failing was delivered when it came back. To use CDC, a service simply does not register `AddOutboxRelay`.
