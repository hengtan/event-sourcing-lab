# Dual write and outbox

Portuguese originals: [DUAL-WRITE.md](../DUAL-WRITE.md) and, for the "Messaging in one page" section, [MENSAGERIA.md](../MENSAGERIA.md).

> **In plain words**
> - A dual write saves the same fact in two places (say a database and Kafka) with no single transaction around them. If the process dies in between, the two places disagree and nobody notices.
> - The fix is the outbox: you save the business row and a "message to send" row in one database transaction, and a separate relay publishes it later.
> - Delivery becomes at least once, so every consumer has to be idempotent, which means it can see the same message twice while the effect happens once. The inbox takes care of that.
> - In this lab the event store itself is the outbox for Accounts, so there's only one write.
> - The experiments crash the process on purpose and show that nothing is lost. The Debezium CDC path is covered by an automated test that runs a real connector in containers.

## The problem

A dual write means writing to two places (a database and a broker, or an event store and a read database) without one transaction that covers both. If the process dies between the two writes, one side is missing the data and the system drifts apart silently.

```
1. save the order in the database      ok
   (the process dies here)
2. publish order created               never happens
```

## The slide's solution: Transactional Outbox + CDC

1. The service writes the business data **and** a row in the `outbox` table, in the **same** database transaction.
2. A change data capture tool (CDC, Debezium) reads the database log and publishes to Kafka.
3. Delivery is *at least once*, so the consumer has to be idempotent.

Instead of CDC, you can use a relay that polls the `outbox` table (rows `PENDING`) and marks them as sent.

## Where dual write shows up in this lab

| # | Point | Risk | Solution |
|---|-------|------|----------|
| 1 | The Account Service writes to the EventStore and publishes to Kafka | Event stored but not published | Don't publish directly. The event store is already the outbox, so there's a single write (the append), and whoever reacts subscribes to the stream with a subscription and a checkpoint. |
| 2 | A projection writes to Mongo and stores its checkpoint | A crash in the middle duplicates or loses an event | Checkpoint in the same document or the same Mongo transaction (replica set), plus idempotency by event position. |
| 3 | The orchestrator writes the saga state and sends the next command | The state advanced and the command was lost | Classic outbox in Postgres: state and message in the same transaction, and a relay or Debezium publishes. The consumer dedupes by `eventId` (inbox). |

Diagram: [outbox and inbox in the checkout choreography](../imagens/diagramas/checkout-outbox.png) (the row and the event in the same commit, at-least-once delivery, idempotent inbox).

## Golden rules

- One write per unit of work; everything else derives from it.
- The consumer is always idempotent, because at least once is the contract.
- Order is only guaranteed within the same key (stream, partition).

## How each point is solved in the code

| # | Where | Pieces |
|---|-------|--------|
| 1 | Accounts to Kafka | `AccountsIntegrationPublisher` runs as a projection in the `ProjectionHost`. It publishes the message and only then moves the checkpoint (`ICheckpointStore`, in Mongo). The message id is the domain `EventId`, which stays stable across redeliveries, and the public contract (`AccountIntegrationEvent`) picks its own fields instead of leaking the internal event. |
| 2 | Projection and checkpoint | `MongoReadModelStore.ApplyAsync` writes the model and the checkpoint in the same Mongo transaction. |
| 3 | State and next message | `PostgresUnitOfWork` opens the transaction and `PostgresOutboxStore` joins it, then the relay (`OutboxRelayService`) or Debezium publishes. Writing the outbox outside a transaction throws an exception, because that would be exactly a dual write. |

On the consumer side, `InboxMessageHandler` deduplicates by message id. For Postgres there's a safe version, `PostgresInbox.ProcessOnceAsync`, where the inbox row and the business effect enter the same transaction.

## Phase 3 experiments

All of them run against real Postgres and Kafka (`make up-all`). Without the infrastructure up, the tests are skipped.

| Experiment | Test | Result |
|-------------|-------|-----------|
| Crash between the INSERT and the publish | `Dual_write_bug_...` | The row exists, but the message was lost. |
| Publish first and the INSERT fails | `Dual_write_phantom_...` | The broker received a fact that never existed. |
| Same with outbox, crashing before the relay | `Outbox_saves_the_row_and_the_message_...` | Row and message are both there, and the relay delivers later. |
| Business failure after writing the outbox | `Outbox_rolls_the_message_back_...` | The rollback undoes both, so there's no phantom message. |
| Crash between publishing and marking as sent | `A_crash_between_publish_and_mark_...` | The message arrives twice, but the effect happens once. |
| The effect fails inside the inbox | `Inbox_registration_and_effect_commit_together_...` | Nothing stays registered, and the redelivery gets processed. |
| Message delivered twice to the Kafka consumer | `A_message_delivered_twice_...` | The effect happens once. |
| Poison message | `A_poison_message_goes_to_the_dead_letter_...` | It goes to `topic.dlq` and the next message continues. |
| Accounts publishes with no outbox table | `The_event_store_is_the_outbox_...` | Events reach Kafka and publishing resumes after a restart. |

## Traps the lab caught

- An inbox that registers a message before doing the work drops it when the work fails and the message is redelivered. That's why `IInbox.ForgetAsync` exists and why, on Postgres, the registration is atomic with the effect.
- A polling relay delivers *at least once*, which means a crash between publishing and marking resends the message. With more than one relay instance you'd need `FOR UPDATE SKIP LOCKED`, but today there's one instance per service.
- In Debezium, using `created_at` as the event timestamp fails: the `timestamptz` arrives as a string and the EventRouter kills the task. That's why the connector doesn't map that field.
- The `debezium/connect:2.7` image no longer exists on Docker Hub. The lab uses `quay.io/debezium/connect:2.7.3.Final`, which has an arm64 build.

## CDC with Debezium

This path now has an automated test. `DebeziumOutboxTests`, in `tests/Integration/Lab.Messaging.IntegrationTests`, uses Testcontainers to start Postgres with `wal_level=logical`, a single node Kafka and Kafka Connect with the Debezium Postgres connector (`quay.io/debezium/connect:2.7.3.Final`), all on a private Docker network, and it registers the connector read straight from `infra/debezium/outbox-connector.json`. So the test checks the file the lab ships, not a copy of it. Rows go in through the production path, which means `PostgresUnitOfWork` with `PostgresOutboxStore`, and no relay runs.

The three tests prove the following. A committed row lands on `outbox.<type>` with the key from the `key` column, the plain JSON payload and the `message-id`, `type`, `correlation-id` and `traceparent` headers, the same format `KafkaConsumerHost` consumes, and the row keeps a null `published_at`, because CDC reads the log and never marks anything. Five rows with the same key in one transaction arrive once each, in commit order and on the same partition, even though the topic has three partitions, which shows that the key decides where each message goes. Finally, a row written while Kafka Connect is stopped is delivered when it comes back, since the replication slot held on to the WAL and the offset was stored in Kafka.

To run only these tests, use `make test-cdc`. When Docker does not answer or one of the three images is missing on the machine, the tests show up as skipped with the reason and a suggested `docker pull`, never as passed. Delivery is still at least once: after a crash Debezium may resend what it had already published, and the consumer's inbox absorbs the repeat. The restart test only requires both messages to arrive in order, and it does not forbid a duplicate. To use CDC, a service just doesn't register `AddOutboxRelay`.

## Messaging in one page

(From [MENSAGERIA.md](../MENSAGERIA.md).)

Services don't know which broker they talk to. They go through `IMessageBroker` (in `Lab.Messaging`), and the implementation behind it is a configuration choice.

```
Broker:Provider = Kafka                 (default)
Broker:Provider = ServiceBusSimulated   Broker:ServiceBus:BaseUrl = http://fakeservicebus:8080
```

| Piece | What it does |
|---|---|
| `Lab.Messaging/Broker.cs` | The interface: `EnsureAsync`, `PublishAsync`, `PublishAtAsync`, `CreateConsumer`, plus the capabilities the broker declares |
| `Lab.Kafka/KafkaBroker.cs` | The Kafka adapter. It keeps the idempotent producer, the group per consumer and the `.dlq` topic |
| `Lab.ServiceBus.Simulated` | The engine (`ServiceBusEngine`), the adapter and the transports (in process and HTTP) |
| `Lab.FakeServiceBus.Api` | The simulator as a service, on port 5091, running in a container |
| `Lab.Broker` | The selector: it reads the configuration and returns the adapter, and it's the only project that knows both |
| `Lab.Choreography` | The six checkout services go only through `Lab.Broker`, and an architecture test breaks the build if someone imports Kafka directly |

The simulator implements the following behavior:

- Peek-lock: a received message is locked, completing it removes it, and `Abandon` releases it.
- Delivery count: at `MaxDeliveryCount` the broker, not the consumer, sends the message to the dead letter queue.
- Lock expiry: if the consumer vanishes, the lock expires and the message comes back with a higher count, and an expired token is refused.
- A dead letter queue `<topic>.dlq` that keeps the reason.
- Deduplication: the same `MessageId` inside a 10-minute window is dropped.
- Scheduled messages, which stay invisible until their time.
- Fan-out: each subscription gets its own copy, and a subscription only sees what was published after it exists.

Kafka and the simulated Service Bus behave differently in a few places, and the tests assume those differences:

| | Kafka | Simulated Service Bus |
|---|---|---|
| Scheduled message | none, `PublishAtAsync` throws `NotSupportedException` | yes |
| Broker-side deduplication | none, the consumer inbox guarantees it | yes, by `MessageId` |
| Lock expiry | does not exist | exists |
| Late joiners | read the history from the start | only see new messages |
| Dead letter without a subscription | the message stays on the `.dlq` topic | the message is dropped, as on the real Service Bus |

The late-joiner row matters, because the Antifraud service that "joins late and reprocesses history" only works on Kafka. On Service Bus, a late joiner has to be fed from the source of truth, for example by re-emitting through the outbox. That's why there are two tests, each assuming the semantics of its own broker.

The proof comes in four parts:

1. A `BrokerContract` runs the same specification against three adapters (Kafka, the in-process simulator and the simulator over HTTP), with 8 checks: delivery with id, type, key, payload and correlation; retry until success; a poison message in the dead letter queue after `MaxAttempts`; fan-out by group; order by key; trace continuity; scheduling; deduplication. Where brokers differ, the contract checks the answer each adapter declares in `Capabilities` instead of hiding the difference.
2. The engine has 15 unit tests with a manual clock.
3. The 11 checkout tests run twice, with `LAB_BROKER=servicebus` and without, and not a single line of test changes.
4. Architecture tests make sure the choreography service reaches a broker only through the selector, the Kafka adapter doesn't know the simulator, and the simulator doesn't know Kafka.

Kafka in short: every topic is created with `KAFKA_TOPIC_PARTITIONS` partitions (default 6, replication factor 1). `EnsureAsync` is idempotent and only raises partitions, never lowers them. **The key is the aggregate id** (account id for Accounts, order id for the checkout services, the original key for dead letters, the outbox `key` column for Debezium), so the messages of one aggregate land on one partition and keep their order, while order across different aggregates is not guaranteed. There's one consumer group per responsibility (`orders`, `inventory`, `payments`, `invoices`, `antifraud`, `notifications`, `ledger-ops-watcher`): instances of one service share partitions, and different services each get a copy. The offset is committed **only after success** (auto commit is off), and a commit that loses a race with a rebalance only produces a warning, because the message comes back and the inbox absorbs it.

Per-account order is also proven end to end, under membership changes, in `KafkaOrderingAndRebalanceTests.cs`. Events are staged in the Postgres outbox with `outbox.EmitAsync`, one to three events of the same account per transaction, and the `OutboxRelayService` publishes them through the `BrokerPublisher` to a 6-partition topic. They are consumed through `KafkaBroker.CreateConsumer` with the `TransactionalMessageHandler` and the `PostgresInbox`, which is the same wiring `AddChoreographyService` uses. Every delivery and every effect is written to a table with a sequence, so the order the tests check is the order effects were committed, not the order of an in-memory list.

- The ordering test stages 64 accounts with 25 revisions each (1,600 events) for two consumers that already split the partitions. Every account has to be delivered and applied in revision order with no repeated delivery, and a read of the whole topic checks that each account sits in exactly one partition.
- The rebalance test builds a backlog of 3,000 events (60 accounts with 50 revisions) before any consumer starts, and each effect takes 20 ms so that the group changes land mid-stream. A, B and K share the partitions, where K is a child process (`tests/Support/Lab.KafkaConsumerProcess`) running the same `KafkaConsumerHost`. Then C joins, B leaves cleanly, and K is armed to die right after an effect commits and before its offset commit, and gets killed with SIGKILL. For the next 10 s none of K's partitions may have an owner, which proves K did not leave cleanly (B's clean exit is absorbed within a few seconds), and A and C take over K's partitions only when its session expires (librdkafka's default, 45 s). The test then requires exactly 3,000 effects, 3,000 distinct ids and 3,000 inbox rows, the message K died on applied once and delivered again to another member, and the 50 revisions of every account in commit order.

Order survives a change of owner because each member works through a partition in sequence, so the effect of a message only starts after the previous one was committed or refused as a duplicate. A new owner resumes from the last committed offset and replays whatever the previous owner applied without committing, which the inbox then refuses because it writes the marker and the effect in one transaction. That guarantee belongs to `PostgresInbox.ProcessOnceAsync`. The generic `InboxMessageHandler` registers the marker and runs the effect as separate steps, so it does not give the same guarantee when two members deliver the same message at once, and that path was not tested here.

Writing the test exposed two client traps rather than a product bug. Calling `Dispose` on a Confluent.Kafka consumer is not a crash, because it leaves the group cleanly, which is why the crash uses a separate process and SIGKILL. The proof that the crash was not clean is the 10 s window in which K's partitions have no owner, so it does not depend on the admin client, whose `DescribeConsumerGroups` call was not reliable enough under this test. An offset commit can also fail in the middle of a rebalance, and the `KafkaConsumerHost` already logs a warning and moves on, so the message is simply delivered again and the inbox refuses it. No assertion was loosened and no code under `src/` changed.

Both tests passed in 22 of 22 local runs, 10 of them with all 8 cores busy with CPU loops. Every run used all 6 partitions in the ordering test. In the rebalance test every run applied 3,000 effects once and in order with 1 or 2 redeliveries, all refused by the inbox, and A and C took over K's partitions between 44.8 s and 47.8 s after the SIGKILL.

What is not proven (from the Portuguese document):

- Nothing talked to a real Azure Service Bus; the semantics were written from the documentation.
- The simulator speaks HTTP, not AMQP, and there's no adapter on `Azure.Messaging.ServiceBus`.
- There's no profile for Microsoft's official emulator, which needs a SQL Server and doesn't fit in 8 GB with the rest of the stack.
- Sessions, subscription rules, ordered queues, cross-entity transactions, quota and billing don't exist in the simulator.
- The Ledger dead letter watcher (`AddDeadLetterWatcher`) still reads only from Kafka.
- The six checkout services in containers still start with `BROKER_PROVIDER=Kafka`. Switching the variable is possible but was not exercised.
- With one broker and replication factor 1, losing the broker stops everything and may lose data, so the 6 partitions prove work division and order by key, not fault tolerance.
- Throughput and latency were not measured, and the takeover time after a kill was only observed, not held to a target.
- The rebalance test kills one member at a time, once per run, on a single broker. A broker failure, a long GC pause that turns a member into a zombie that is still processing, cooperative rebalancing and more than one relay per service were not exercised.
