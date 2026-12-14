---
title: The money path
short: The money path
lead: One command becomes one append, and everything else is derived from that append.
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
A deposit reaches the Accounts API with an idempotency key. The aggregate makes the decision, and EventStoreDB appends the event only if the stream is still at the revision the aggregate read. If another writer got there first, it receives a conflict and retries.

Projections then turn the stream into read models in MongoDB and into balanced journals. Because they are derived, you can delete them and rebuild them by replaying the stream.

Between services, a service writes its own row and its outbox row in a single Postgres transaction. A relay publishes the message at least once, and the consumer drops any duplicate through its inbox. Messages of one aggregate share a key, so they keep their order across Kafka partitions, even while consumers join, leave or are killed mid-stream.
