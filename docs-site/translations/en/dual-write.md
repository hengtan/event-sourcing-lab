# Dual write and outbox

<img src="../assets/icons/outbox.svg" width="56" align="right" alt="">

This page shows where the lab writes the same thing to two places, why that's dangerous, and how the code handles each case, along with the experiments that prove the fix.

## The problem
A dual write means writing to two places (database and broker, or event store and read database) without a transaction that covers both. If the process crashes between the two writes, one side ends up without the data and the system drifts apart without anyone noticing.

```
1. grava o pedido no banco      ok
   (o processo cai aqui)
2. publica order created        nunca acontece
```

## The slide's solution: Transactional Outbox + CDC
1. The service writes the business data **and** a row in the `outbox` table, in the **same transaction** of the database.
2. A change data capture tool (CDC, Debezium) reads the database log and publishes to Kafka.
3. Delivery becomes *at least once*, so the consumer has to be idempotent.

Instead of CDC, you can also use a relay that polls the `outbox` table (`PENDING` rows) and marks each row as sent.

## Where dual write shows up in this lab

| # | Spot | Risk | Solution |
|---|-------|-------|---------|
| 1 | Account Service writes to the EventStore and publishes to Kafka | Event written but not published | Don't publish directly. The event store is already the outbox, so there's a single write (the append), and whoever reacts subscribes to the stream with a subscription and a checkpoint. |
| 2 | Projection writes to Mongo and stores the checkpoint | A crash in the middle duplicates or loses an event | Checkpoint in the same document or the same Mongo transaction (replica set), plus idempotency by event position. |
| 3 | Orchestrator writes the saga state and sends the next command | The state advanced and the command was lost | Classic outbox in Postgres: state and message in the same transaction, and a relay or Debezium publishes. The consumer dedupes by `eventId` (inbox). |

![Outbox and inbox in the checkout choreography](imagens/diagramas/checkout-outbox.png)

*Figure: the row and the event in the same commit, at-least-once delivery, and an idempotent inbox.*

## Golden rules
- One write per unit of work; everything else derives from it.
- The consumer is always idempotent, because at least once is the contract.
- Ordering is only guaranteed within the same key (stream, partition).

## How each spot is solved in the code

| # | Where | Pieces |
|---|------|-------|
| 1 | Accounts to Kafka | `AccountsIntegrationPublisher` runs as a projection in the `ProjectionHost`. It publishes the message and only then moves the checkpoint (`ICheckpointStore`, in Mongo). The message id is the domain `EventId`, which stays stable across redeliveries, and the public contract (`AccountIntegrationEvent`) picks its own fields instead of leaking the internal event. |
| 2 | Projection and checkpoint | `MongoReadModelStore.ApplyAsync` writes the model and the checkpoint in the same Mongo transaction. |
| 3 | State and next message | `PostgresUnitOfWork` opens the transaction and `PostgresOutboxStore` joins it, then the relay (`OutboxRelayService`) or Debezium publishes. Writing to the outbox outside a transaction throws an exception, because that would be exactly a dual write. |

On the consumer side, `InboxMessageHandler` deduplicates by message id. For Postgres there's a safe version, `PostgresInbox.ProcessOnceAsync`, where the inbox row and the business effect go into the same transaction.

## Phase 3 experiments

All of them run against real Postgres and Kafka (`make up-all`). Without the infrastructure up, the tests are skipped.

| Experiment | Test | Result |
|-------------|-------|-----------|
| Crash between the INSERT and the publish | `Dual_write_bug_...` | The row exists, but the message was lost. |
| Publish first and the INSERT fails | `Dual_write_phantom_...` | The broker received a fact that never existed. |
| Same thing with outbox, crashing before the relay | `Outbox_saves_the_row_and_the_message_...` | Row and message are both there, and the relay delivers later. |
| Business failure after writing the outbox | `Outbox_rolls_the_message_back_...` | The rollback undoes both, so there's no phantom message. |
| Crash between publishing and marking as sent | `A_crash_between_publish_and_mark_...` | The message arrives twice, but the effect happens once. |
| The effect fails inside the inbox | `Inbox_registration_and_effect_commit_together_...` | Nothing is recorded, and the redelivery gets processed. |
| Message delivered twice to the Kafka consumer | `A_message_delivered_twice_...` | The effect happens once. |
| Poison message | `A_poison_message_goes_to_the_dead_letter_...` | It goes to `tópico.dlq` and the next message proceeds. |
| Accounts publishes without an outbox table | `The_event_store_is_the_outbox_...` | Events reach Kafka and publishing resumes after a restart. |

## Pitfalls the lab caught
- An inbox that records a message before doing the work drops it when the work fails and the message is redelivered. That's why `IInbox.ForgetAsync` exists and why, in Postgres, the registration is atomic with the effect.
- A polling relay delivers *at least once*, which means a crash between publishing and marking resends the message. With more than one relay instance you'd need `FOR UPDATE SKIP LOCKED`, but today there's one instance per service.
- In Debezium, using `created_at` as the event timestamp fails: the `timestamptz` arrives as a string and the EventRouter brings the task down. That's why the connector doesn't map that field.
- The `debezium/connect:2.7` image no longer exists on Docker Hub. We use `quay.io/debezium/connect:2.7.3.Final`, which has an arm64 build.

## CDC with Debezium
This path now has an automated test. `DebeziumOutboxTests`, in `tests/Integration/Lab.Messaging.IntegrationTests`, uses Testcontainers to start Postgres with `wal_level=logical`, a single node Kafka and Kafka Connect with the Debezium Postgres connector (`quay.io/debezium/connect:2.7.3.Final`), all on a private Docker network, and it registers the connector read straight from `infra/debezium/outbox-connector.json`. So the test checks the file the lab ships, not a copy of it. Rows go in through the production path, which means `PostgresUnitOfWork` with `PostgresOutboxStore`, and no relay runs.

The three tests prove the following. A committed row lands on `outbox.<type>` with the key from the `key` column, the plain JSON payload and the `message-id`, `type`, `correlation-id` and `traceparent` headers, the same format `KafkaConsumerHost` consumes, and the row keeps a null `published_at`, because CDC reads the log and never marks anything. Five rows with the same key in one transaction arrive once each, in commit order and on the same partition, even though the topic has three partitions, which shows that the key decides where each message goes. Finally, a row written while Kafka Connect is stopped is delivered when it comes back, since the replication slot held on to the WAL and the offset was stored in Kafka.

To run only these tests, use `make test-cdc`. When Docker does not answer or one of the three images is missing on the machine, the tests show up as skipped with the reason and a suggested `docker pull`, never as passed. Delivery is still at least once: after a crash Debezium may resend what it had already published, and the consumer's inbox absorbs the repeat. The restart test only requires both messages to arrive in order, and it does not forbid a duplicate. To use CDC, a service just doesn't register `AddOutboxRelay`.
