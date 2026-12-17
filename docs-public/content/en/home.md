---
title: A money platform you can follow, **event by event**
lead: Event sourcing, a double-entry ledger, sagas and agent-safe tooling on .NET 9. Everything outside the platform is simulated, and every page says where.
sources:
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
  - docs/ARQUITETURA.md
  - docs/imagens/console
---
## Every change is an event

An account balance is the sum of the events stored for it, never a column someone edits. That means you can replay any balance and see exactly why it changed.

## Failure is designed in

Transfers refund themselves when a step fails, and retries never repeat an effect. To prove it, a simulated bank times out, responds twice and reports out of order on purpose.

## Honest about scope

Every page tells you which parts a test or a live run proves, which parts are simulated, and which parts are not proven yet.
