---
title: The money path
short: The money path
lead: One command becomes one append, and everything else is derived from it.
icon: outbox
diagram: account-write-path, checkout-outbox
sources:
  - docs/en/ARCHITECTURE.md
  - docs/DUAL-WRITE.md
  - docs/diagramas/fontes/account-write-path.json
  - docs/diagramas/fontes/checkout-outbox.json
  - docs/MENSAGERIA.md
links:
  - Ledger | area:ledger
  - Decision: outbox instead of a dual write | decision:outbox
---
A deposit reaches the Accounts API with an idempotency key. The aggregate decides, and EventStoreDB appends the event only if the stream is still at the revision the aggregate read. A concurrent writer gets a conflict and retries.

Projections turn the stream into read models in MongoDB and into balanced journals. They can be deleted and rebuilt by replaying the stream.

Between services, a service writes its row and its outbox row in one Postgres transaction. A relay publishes at least once, and the consumer drops duplicates through its inbox.
