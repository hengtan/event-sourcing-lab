---
title: Checkout
lead: Orders, stock, payment, invoice, notification and anti-fraud, coordinated by events over Kafka.
sources:
  - docs/en/SAGA-CHECKOUT.md
  - docs/MENSAGERIA.md
  - docs/en/MULTITENANCY.md
  - src/Services/Checkout
  - docs/en/KEDA-SCALING.md
  - deploy/k8s/scaling/scaledobjects.yaml
---
## Fundamentals

Six services react to each other's events, so no service has to call another to finish an order. Each one keeps its own database and writes its own row and its outbox row in a single transaction.

## Implementation guide

Creating an order starts the flow. From there, each consumer processes every message once through its inbox, even when the relay delivers the same message twice.

Every message about an order carries the order id as its key, so it lands in one partition and reaches each consumer in the order it was written. That holds while instances of a consumer join, leave or crash: a messaging test with the same outbox, relay and inbox wiring kills one member in the middle of a backlog, and every effect is still applied once and in order, because the next owner replays from the last committed offset and the inbox rejects what was already applied.

@operations

## Events

Each step is classified by whether it can be undone. Creating the order and reserving stock are compensable, the payment is the pivot, and the invoice and the notification are retryable. Once the payment is approved, the flow can only move forward.

When a payment is declined, Payment publishes `payment.declined` and Inventory returns the reserved units.

## Errors and troubleshooting

A message that keeps failing goes to a dead letter queue instead of blocking the topic. To follow one order across the six services, use its trace and its correlation id.

If Kafka goes down, orders keep coming in with 202, because each one is written to Postgres together with its event, and the outbox holds the events until the broker is back. A chaos test kills the Kafka container for 60 seconds while an order arrives every 250 ms, and another freezes a second Payments instance with SIGSTOP in the middle of a charge until the group hands its partitions to the healthy one. In both, every order ends completed, reaches the payment gateway exactly once and every outbox drains, because the gateway is called inside the inbox transaction, so a second delivery of the same message waits for the first or finds it done. While the broker is down, the lag alert goes quiet and only the outbox alerts can speak, and they wait about 2 minutes before they do. So a short outage like the drilled one, where the broker responded again 76 seconds after the kill, raises no alert at all, and a test pins that down; a separate test with an outage of several minutes shows both outbox alerts firing and then resolving once the outbox drains.

## Scope and limits

Following one order across six databases and six topics is harder than reading one saga table, and that cost is exactly why Transfers uses orchestration instead. Orders and Checkout are isolated by the customer who owns them, but not yet by tenant.

On the local k3s, KEDA scales the anti-fraud and invoice consumers on their group's lag, from 1 replica up to 6, which is the partition count of the topic each one reads: a seventh consumer would get no partition. With a backlog of 150,000 orders, anti-fraud reached 6 replicas within 27 seconds, drained about twice as fast as with one, dropped back to 1 replica 85 seconds after the backlog hit zero, and wrote exactly one fraud flag per order. That run was on one node shared with other workloads, only anti-fraud got a backlog, and the demo and Compose still run one replica of each consumer.
