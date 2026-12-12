# Dual write and outbox

Portuguese originals: [DUAL-WRITE.md](../DUAL-WRITE.md) and, for the "Messaging in one page" section, [MENSAGERIA.md](../MENSAGERIA.md).

> **In plain words**
> - A dual write is saving the same fact in two places (say a database and Kafka) with no single transaction. If the process dies in between, the two places disagree and nobody notices.
> - The fix is the outbox: save the business row and a "message to send" row in one database transaction, and let a separate relay publish it later.
> - Delivery becomes at least once, so every consumer must be idempotent (it can see the same message twice and the effect happens once). The inbox does that.
> - In this lab the event store itself is the outbox for Accounts, so there is only one write.
> - Experiments crash the process on purpose and show nothing is lost. Debezium CDC was checked by hand, not by an automated test.

## The problem

Writing to two places (a database and a broker, or an event store and a read database) without one transaction that covers both. If the process dies between the two writes, one side lacks the data and the system diverges silently.

```
1. save the order in the database      ok
   (the process dies here)
2. publish order created               never happens
```

## The slide's solution: Transactional Outbox + CDC

1. The service writes the business data **and** a row in the `outbox` table, in the **same** database transaction.
2. A change data capture tool (CDC, Debezium) reads the database log and publishes to Kafka.
3. Delivery is *at least once*. The consumer must be idempotent.

Alternative to CDC: a relay that polls the `outbox` table (rows `PENDING`) and marks them as sent.

## Where dual write shows up in this lab

| # | Point | Risk | Solution |
|---|-------|------|----------|
| 1 | The Account Service writes to the EventStore and publishes to Kafka | Event stored but not published | Do not publish directly. The event store is already the outbox: a single write (append). Whoever reacts subscribes to the stream with a subscription and a checkpoint. |
| 2 | A projection writes to Mongo and stores its checkpoint | Crash in the middle: duplicate or lost event | Checkpoint in the same document or the same Mongo transaction (replica set). Plus idempotency by event position. |
| 3 | The orchestrator writes the saga state and sends the next command | State advanced and the command was lost | Classic outbox in Postgres: state and message in the same transaction, a relay or Debezium publishes. The consumer dedupes by `eventId` (inbox). |

Diagram: [outbox and inbox in the checkout choreography](../imagens/diagramas/checkout-outbox.png) (the row and the event in the same commit, at-least-once delivery, idempotent inbox).

## Golden rules

- One single write per unit of work. The rest derives from it.
- Always an idempotent consumer: at least once is the contract.
- Order is only guaranteed within the same key (stream, partition).

## How each point is solved in the code

| # | Where | Pieces |
|---|-------|--------|
| 1 | Accounts to Kafka | `AccountsIntegrationPublisher` runs as a projection in the `ProjectionHost`. It publishes the message and only then moves the checkpoint (`ICheckpointStore`, in Mongo). The message id is the domain `EventId`, stable across redeliveries. The public contract (`AccountIntegrationEvent`) chooses the fields and does not leak the internal event. |
| 2 | Projection and checkpoint | `MongoReadModelStore.ApplyAsync` writes the model and the checkpoint in the same Mongo transaction. |
| 3 | State and next message | `PostgresUnitOfWork` opens the transaction and `PostgresOutboxStore` joins it. The relay (`OutboxRelayService`) or Debezium publishes. Writing the outbox outside a transaction throws an exception, because that would be a dual write. |

On the consumer side, `InboxMessageHandler` deduplicates by message id. For Postgres there is the safe version, `PostgresInbox.ProcessOnceAsync`: the inbox row and the business effect enter the same transaction.

## Phase 3 experiments

All of them run against real Postgres and Kafka (`make up-all`). Without infrastructure the tests are skipped.

| Experiment | Test | Result |
|-------------|-------|-----------|
| Crash between the INSERT and the publish | `Dual_write_bug_...` | The row exists, the message was lost. |
| Publish first and the INSERT fails | `Dual_write_phantom_...` | The broker received a fact that never existed. |
| Same with outbox, crash before the relay | `Outbox_saves_the_row_and_the_message_...` | Row and message are both there. The relay delivers later. |
| Business failure after writing the outbox | `Outbox_rolls_the_message_back_...` | Rollback takes both. No phantom message. |
| Crash between publishing and marking as sent | `A_crash_between_publish_and_mark_...` | The message arrives twice, the effect happens once. |
| The effect fails inside the inbox | `Inbox_registration_and_effect_commit_together_...` | Nothing stays registered, the redelivery is processed. |
| Message delivered twice to the Kafka consumer | `A_message_delivered_twice_...` | Effect once. |
| Poison message | `A_poison_message_goes_to_the_dead_letter_...` | Goes to `topic.dlq` and the next message continues. |
| Accounts publishes with no outbox table | `The_event_store_is_the_outbox_...` | Events in Kafka and resume after restart. |

## Traps the lab caught

- **An inbox that registers before working** drops the message if the work fails and the message is redelivered. That is why `IInbox.ForgetAsync` exists and, on Postgres, the registration is atomic with the effect.
- **A polling relay** delivers *at least once*: a crash between publishing and marking resends. With more than one relay instance, `FOR UPDATE SKIP LOCKED` would be needed. Today it is one instance per service.
- **Debezium: `created_at` as the event timestamp fails.** The `timestamptz` arrives as a string and the EventRouter kills the task. The connector does not map that field.
- **Debezium image.** `debezium/connect:2.7` no longer exists on Docker Hub. The lab uses `quay.io/debezium/connect:2.7.3.Final`, which has an arm64 build.

## CDC with Debezium

Validated by hand, not by an automated test. With the `outbox-connector` connector registered (`make connector`), a row inserted into `public.outbox` shows up in `outbox.<type>` with the headers `message-id` and `type` and the plain JSON payload, the same format `KafkaConsumerHost` consumes. A row inserted while the connector was failing was delivered when it came back. To use CDC, a service simply does not register `AddOutboxRelay`.

## Messaging in one page

(From [MENSAGERIA.md](../MENSAGERIA.md).)

Services do not know the broker. They talk to `IMessageBroker` (in `Lab.Messaging`), and which implementation is used is a configuration decision.

```
Broker:Provider = Kafka                 (default)
Broker:Provider = ServiceBusSimulated   Broker:ServiceBus:BaseUrl = http://fakeservicebus:8080
```

| Piece | What it does |
|---|---|
| `Lab.Messaging/Broker.cs` | The interface: `EnsureAsync`, `PublishAsync`, `PublishAtAsync`, `CreateConsumer`, plus the capabilities the broker declares |
| `Lab.Kafka/KafkaBroker.cs` | The Kafka adapter. Keeps the idempotent producer, the group per consumer and the `.dlq` topic |
| `Lab.ServiceBus.Simulated` | The engine (`ServiceBusEngine`), the adapter and the transports (in process and HTTP) |
| `Lab.FakeServiceBus.Api` | The simulator as a service, port 5091. Runs in a container |
| `Lab.Broker` | The selector: reads the configuration and returns the adapter. The only project that knows both |
| `Lab.Choreography` | The six checkout services go only through `Lab.Broker`. An architecture test breaks the build if someone imports Kafka directly |

What the simulator implements: peek-lock (a received message is locked; completing removes it, `Abandon` releases it); delivery count (at `MaxDeliveryCount` the broker, not the consumer, sends it to the dead letter queue); lock expiry (if the consumer vanishes the lock expires and the message returns with a higher count; an expired token is refused); a dead letter queue `<topic>.dlq` with the reason preserved; deduplication (the same `MessageId` inside a 10-minute window is dropped); scheduled messages (invisible until their time); fan-out (each subscription gets its own copy, and a subscription only sees what was published after it exists).

What Kafka and the simulated Service Bus do differently (and the tests assume):

| | Kafka | Simulated Service Bus |
|---|---|---|
| Scheduled message | none, `PublishAtAsync` throws `NotSupportedException` | yes |
| Broker-side deduplication | none, the consumer inbox guarantees it | yes, by `MessageId` |
| Lock expiry | does not exist | exists |
| Late joiners | read the history from the start | only see new messages |
| Dead letter without a subscription | the message stays on the `.dlq` topic | the message is dropped, as on the real Service Bus |

The late-joiner row matters: the Antifraud service that "joins late and reprocesses history" only works on Kafka. On Service Bus, a late joiner must be fed from the source of truth (for example by re-emitting through the outbox). That is why there are two tests, each assuming the semantics of its own broker.

How it is proven: (1) a `BrokerContract` runs the same specification on three adapters (Kafka, in-process simulator, simulator over HTTP), 8 checks: delivery with id, type, key, payload and correlation; retry until success; a poison message in the dead letter queue after `MaxAttempts`; fan-out by group; order by key; trace continuity; scheduling; deduplication. Where brokers differ, the contract checks the answer each adapter declares in `Capabilities` instead of hiding the difference. (2) The engine has 15 unit tests with a manual clock. (3) The 11 checkout tests run twice, with `LAB_BROKER=servicebus` and without, without changing a line of test. (4) Architecture: the choreography service reaches a broker only through the selector, the Kafka adapter does not know the simulator and the simulator does not know Kafka.

Kafka in short: every topic is created with `KAFKA_TOPIC_PARTITIONS` partitions (default 6, replication factor 1). `EnsureAsync` is idempotent and only raises partitions, never lowers them. **The key is the aggregate id** (account id for Accounts, order id for the checkout services, the original key for dead letters, the outbox `key` column for Debezium), so messages of one aggregate go to one partition and keep their order. Order across different aggregates is not guaranteed. One consumer group per responsibility (`orders`, `inventory`, `payments`, `invoices`, `antifraud`, `notifications`, `ledger-ops-watcher`); instances of one service share partitions, different services each get a copy. The offset is committed **only after success** (auto commit is off); a commit that loses a race with a rebalance only produces a warning, because the message returns and the inbox absorbs it.

What is not proven (from the Portuguese document): nothing talked to a real Azure Service Bus (semantics were written from the documentation); the simulator speaks HTTP, not AMQP, and an adapter on `Azure.Messaging.ServiceBus` does not exist; there is no profile for Microsoft's official emulator (it needs a SQL Server and does not fit in 8 GB with the rest of the stack); sessions, subscription rules, ordered queues, cross-entity transactions, quota and billing do not exist in the simulator; the Ledger dead letter watcher (`AddDeadLetterWatcher`) still reads only from Kafka; the six checkout services in containers still start with `BROKER_PROVIDER=Kafka` (switching the variable is possible but was not exercised); with one broker and replication factor 1, losing the broker stops everything and may lose data, so the 6 partitions prove work division and order by key, not fault tolerance; throughput, latency and rebalance time were not measured.
