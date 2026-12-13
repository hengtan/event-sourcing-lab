---
title: Checkout
lead: Orders, stock, payment, invoice, notification and anti-fraud, coordinated by events over Kafka.
sources:
  - docs/en/SAGA-CHECKOUT.md
  - docs/MENSAGERIA.md
  - docs/en/MULTITENANCY.md
  - src/Services/Checkout
---
## Fundamentals

Six services react to each other's events, so no service has to call another to finish an order. Each one keeps its own database and writes its own row and its outbox row in a single transaction.

## Implementation guide

Creating an order starts the flow. From there, each consumer processes every message once through its inbox, even when the relay delivers the same message twice.

@operations

## Events

Each step is classified by whether it can be undone. Creating the order and reserving stock are compensable, the payment is the pivot, and the invoice and the notification are retryable. Once the payment is approved, the flow can only move forward.

When a payment is declined, Payment publishes `payment.declined` and Inventory returns the reserved units.

## Errors and troubleshooting

A message that keeps failing goes to a dead letter queue instead of blocking the topic. To follow one order across the six services, use its trace and its correlation id.

## Scope and limits

Following one order across six databases and six topics is harder than reading one saga table, and that cost is exactly why Transfers uses orchestration instead. Orders and Checkout are isolated by the customer who owns them, but not yet by tenant.
