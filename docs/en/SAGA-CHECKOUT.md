<img src="../../assets/icons/choreography.svg" width="56" align="right" alt="">

# Checkout saga (choreography)

Portuguese original: [../SAGA-CHECKOUT.md](../SAGA-CHECKOUT.md)

> **In plain words**
>
> - Placing an order touches six small services (orders, stock, payment, invoice, notifications, fraud). There's no boss service: each one listens for events, does its own part and announces the next event.
> - Because nobody holds the whole flow, this document is where the flow gets written down, including what happens when something fails and who undoes what.
> - It also records two real bugs found in this design (events arriving out of order, and services starting before Kafka was ready), how they were fixed, and what the fixes don't prove.

This page walks you through checkout end to end: who emits each event, what happens when a step fails and who undoes what. There are six services and no orchestrator. Each one listens for events, does its part in its own transaction and emits the next event, so the flow isn't written anywhere in the code. This document is where it's written.

## Who talks to whom

```mermaid
flowchart LR
    API([POST /orders]) --> O[Orders]
    O -- order.created --> I[Inventory]
    O -- order.created --> A[Antifraud]
    I -- stock.reserved --> P[Payments]
    I -- stock.rejected --> O
    P -- payment.approved --> V[Invoices]
    P -- payment.approved --> O
    P -- payment.declined --> O
    P -- payment.declined --> I
    V -- invoice.issued --> O
    O -- order.completed --> N[Notifications]
    O -- order.cancelled --> N
    A -. fraud.suspected .-> X((nobody reacts))
```

None of these arrows is an HTTP call. They're all events on Kafka topics, published through the outbox of the service that emits them.

## Happy path

```mermaid
sequenceDiagram
    participant C as Customer
    participant O as Orders
    participant I as Inventory
    participant P as Payments
    participant V as Invoices
    participant N as Notifications
    C->>O: POST /orders (Idempotency-Key = order id)
    O-->>C: 202 Accepted, status Pending
    O->>I: order.created
    I->>P: stock.reserved
    P->>V: payment.approved
    P->>O: payment.approved (Pending becomes Paid)
    V->>O: invoice.issued (Paid becomes Completed)
    O->>N: order.completed
```

## Failure flows

| Failure | Who detects it | What happens | Compensation |
|-------|--------------|----------------|-------------|
| Out of stock | Inventory | emits `stock.rejected` | Orders cancels. Nothing was charged, so there's nothing to undo. |
| Payment declined | Payments | emits `payment.declined` | Orders cancels **and** Inventory returns the reservation (`stock.released`). |
| Invoice issuer down | Invoices | the transaction rolls back, the consumer retries (3 times, with a wait) | None, because a paid order is never cancelled over the invoice. When the attempts run out, the message goes to `payments.events.dlq` (the topic it came from, plus `.dlq`) and a person resolves it. |
| Message delivered twice | the inbox of each service | ignored | None needed. |

## Classification of the steps

| Step | Service | Type | Why |
|-------|---------|------|---------|
| Create the order | Orders | compensable | It can be cancelled. |
| Reserve stock | Inventory | compensable | `payment.declined` returns the units. |
| Charge | Payments | **pivot** | Once approved, the flow only goes forward. |
| Issue invoice | Invoices | retryable | Retries until it succeeds and never undoes the payment. |
| Notify | Notifications | retryable | Nobody depends on it. |
| Score fraud | Antifraud | observer | Doesn't block the flow. |

## What each service guarantees on its own

- Each service has **its own database**: `orders`, `inventory`, `payments`, `invoices`, `notifications` and `antifraud`. They share one Postgres for convenience, but none of them queries another's database.
- Each message is handled in **a single transaction**: the inbox row, the effect in the database and the outgoing events go into the same commit. If the service dies halfway, it's as if nothing happened, and the message comes back.
- **Events are fat**. `stock.reserved` carries the total and the customer, so Payments never has to ask Orders anything.
- **Idempotency starts at the edge**. The `Idempotency-Key` of `POST /orders` is the order id, which means repeating the request returns the same order and doesn't reserve stock again.
- **The last item** never goes out twice. When two orders race for the last unit, the `SELECT ... FOR UPDATE` in Inventory serializes them: one completes and the other cancels.

## The cost of choreography, without makeup

| Gain | Price |
|-------|-------|
| No single point of failure and no god service | The flow is implicit: to find out where an order stopped, you have to look at the state in several services. This diagram and the tests are the only source of truth. |
| Low coupling: Antifraud joined without touching anyone | You're coupled through the event contract instead, and changing an event breaks every consumer. That's why the `Lab.Checkout.Contracts` project is versioned (`.v1`) and is the only thing shared. |
| Each service scales on its own | Debugging gets expensive, which is why Phase 6 adds a `correlation-id` that crosses HTTP, outbox and Kafka. |

## How to prove it

```bash
make up-checkout     # Mongo (revocation list), Postgres, Kafka and the 6 services (ports 5081 to 5086)
make test            # includes 7 scenarios that start the 6 services in process
```

The scenarios live in `tests/Integration/Lab.Checkout.IntegrationTests`. One of them starts the checkout **without** Antifraud, completes an order and only then turns Antifraud on, which reprocesses the topic history and flags the old order. That's how you can see a new service join without changing any other.

## Events from different topics arrive out of order

The test `Two_orders_racing_for_the_last_unit_complete_exactly_one` failed 2 out of 2 times in CI (`The read model did not converge in time`, 45 s) and 1 out of 9 times locally. We reproduced it locally (1 of 24 runs, with 4 tests in parallel and 4 CPU loops) and captured the state at the moment of failure: one order `Cancelled` (`out_of_stock:sku-f`, which is correct) and the other stuck in `Paid`, with payment `Approved` **and the invoice already issued**. In other words, `invoice.issued` reached Orders before `payment.approved`.

The cause is ordering across topics. Orders subscribes to `payments.events` and `invoices.events`, but ordering by key only holds inside one partition of one topic. Between topics (and, with 6 partitions, between partitions) there's no ordering at all: Invoices emits `invoice.issued` after consuming `payment.approved`, yet Orders may read the invoices topic before the payments topic.

`CompleteOrderOnInvoiceIssued` only accepted moving from `Paid` to `Completed`. With the order still `Pending`, the transition failed, and the event was marked as processed in the inbox and discarded. Later `payment.approved` moved the order to `Paid`, and nothing would ever take it out of there. No redelivery happened either, because for the broker and for the inbox the message had been handled successfully.

The fix starts from a simple fact: `invoice.issued` only exists if the payment was approved, so it proves the payment by itself. The handler now completes the order from `Paid` **or** `Pending`. A late `payment.approved` after that does nothing (`Pending` to `Paid` fails, because the order is already `Completed`), and `order.completed` is emitted exactly once. A `Cancelled` order is never completed. The ordering by key inside each topic, described in `docs/MENSAGERIA.md` (Portuguese), wasn't touched. The unit test is `OrderSagaOrderingTests`, and its first scenario fails without the fix.

This leads to a rule for new consumers: a handler that reacts to events from more than one topic can't assume the order between them. If a later event implies the earlier one, the handler accepts the state before the expected one instead of discarding the event.

## Starting before Kafka

On a fresh stack (empty volumes), Kafka takes tens of seconds to format its storage and accept connections, and the six services start together with it.

Before the fix, each service created the topics inside the `StartAsync` of a hosted service, with 6 attempts (about 20 s of waiting in total, plus the time of each attempt). When the attempts ran out, the exception escaped unhandled, the process died in the middle of startup and no consumer ever came to exist, so the saga never completed until someone restarted the container (`docker restart`). With Kafka stopped, the defect reproduced: the service got stuck on startup without opening the HTTP port, and in the end died with `KafkaException: Failed while waiting for controller: Local: Timed out`. The topic initializer of the direct consumers (`KafkaTopicInitializer`) had the same design, because it tried once and only logged a warning.

The fix has three parts:

- `Lab.Messaging/BrokerEnsure.UntilAsync` repeats the topic creation with growing waits (1 s, 2 s, 4 s, at most 5 s) until it works or the host stops. It never gives up and never takes the process down.
- The choreographed service creates the database and the schema in Postgres on startup (this is still mandatory) and does the broker part **in the background**, so the HTTP port and `/health` open even without Kafka. The Kafka consumer (librdkafka) reconnects by itself and, with `AllowAutoCreateTopics`, the broker creates any missing topic when it comes back.
- In Compose, Kafka has a healthcheck (`kafka-broker-api-versions.sh`), and the checkout services and Connect now wait for `service_healthy` instead of `service_started`. This narrows the race, but it isn't what guarantees recovery: the loop above does, and it also works outside Compose.

A clean `compose up` turned up a second cause. Even with the topic creation repeated, a consumer that subscribes to a topic that **doesn't exist yet** (Orders subscribes to `invoices.events`, which Invoices only creates when it starts) gets "Subscribed topic not available", and librdkafka only looks again after `topic.metadata.refresh.interval.ms` (5 min). Meanwhile the group had no partitions of that topic and the order never reached Completed. We fixed it at the root, in `KafkaConsumerHost`: before subscribing, the consumer ensures **all** the topics it subscribes to (not just its own service's) with the same `BrokerEnsure`, and the metadata refresh interval dropped to 10 s as a safety net.

To prove it, `scripts/proof-late-kafka.sh` stops Kafka, recreates the six services **without** Kafka, waits 60 s (longer than the old window), confirms the six are still running, brings Kafka up and runs `make smoke`, without restarting any service. In the recorded result, the six kept running without Kafka, Kafka became healthy and the smoke test passed on the second attempt, 45 s after Kafka became healthy. The first attempt used up the 30 s order wait, because the consumer group has to join and the offset coordinator of a fresh Kafka is slow. The unit test is `BrokerEnsureTests`.

The clean `compose up` is proven too: after `down -v --remove-orphans` followed by `up -d --build` with all profiles, restarting nothing, `make smoke` passed 59 of 59 on the first attempt, twice in a row.

This doesn't prove how the system behaves when Kafka stays down much longer with messages in the outbox (the outbox relay already retries), nor the data loss of a Kafka without a volume (the Compose container doesn't persist the topics).
