---
title: A money platform you can follow, **event by event**.
lead: Event sourcing, a double-entry ledger, sagas and agent-safe tooling on .NET 9. Everything outside the platform is simulated, and every page says where.
sources:
  - README.md
  - docs/ARQUITETURA.md
---
## Every change is an event

An account balance is a sum of stored events, never an edited column. You can replay it, and you can see why it changed.

## Failure is designed in

Transfers refund themselves, retries are idempotent, and a simulated bank times out, answers twice and reports out of order on purpose.

## Honest about scope

Each page separates what a test or a live run proves from what is simulated and what is not proven.
