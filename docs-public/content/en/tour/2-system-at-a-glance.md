---
title: The system at a glance
short: System at a glance
lead: Small services that own their data, talk through events and sit behind a single gateway for the browser.
icon: service
diagram: system-overview
sources:
  - docs/ARQUITETURA.md
  - docs/diagramas/fontes/system-overview.json
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
links:
  - Accounts | area:accounts
  - Decision: why event sourcing | decision:event-sourcing
---
Writes go to EventStoreDB and reads come from MongoDB projections, so each side can be built for its own job. Postgres holds the ledger and the state of long-running sagas, while Redis holds the hot cache and the browser sessions.

Services publish their events over Kafka. A simulated Service Bus sits behind the same contract, which keeps the code from depending on any one broker.

Dependencies point inward, and architecture tests fail the build as soon as a layer reaches in the wrong direction.
