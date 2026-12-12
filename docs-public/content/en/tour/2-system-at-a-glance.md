---
title: The system at a glance
short: System at a glance
lead: Small services that own their data and talk through events, behind one gateway for the browser.
icon: service
diagram: system-overview
sources:
  - docs/ARQUITETURA.md
  - docs/diagramas/fontes/system-overview.json
  - README.md
links:
  - Accounts | area:accounts
  - Decision: why event sourcing | decision:event-sourcing
---
Writes go to EventStoreDB and reads come from MongoDB projections, so each side is built for its own job. Postgres holds the ledger and the state of long-running sagas. Redis holds the hot cache and the browser sessions.

Services publish events over Kafka. A simulated Service Bus sits behind the same contract, so the code does not depend on one broker.

Dependencies point inward, and architecture tests fail the build if a layer reaches the wrong way.
