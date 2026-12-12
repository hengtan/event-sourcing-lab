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

Six services react to each other's events. No service calls another to finish an order. Each one keeps its own database and writes its row and its outbox row in one transaction.

## Implementation guide

An order starts the flow. The consumers process each message once through their inbox, even when the relay delivers it twice.

@operations

## Events

Steps are classified by what can be undone. Creating the order and reserving stock are compensable. The payment is the pivot: once approved, the flow only goes forward. The invoice and the notification are retryable.

A declined payment publishes `payment.declined`, and Inventory returns the reserved units.

## Errors and troubleshooting

Messages that keep failing go to a dead letter queue instead of blocking the topic. A trace and a correlation id follow one order across the six services.

## Scope and limits

Following one order across six databases and six topics is harder than reading one saga table. That cost is the reason Transfers uses orchestration. Orders and Checkout are isolated by customer owner, not yet by tenant.
