# Proof matrix: what is proven, simulated and not proven

Read this page to see, area by area, which claims a test or a live run backs, what a simulator stands in for and what has never been checked. Nothing here is a claim about a production system, and the [README](../../README.md) carries only a three-line summary of the table below.

Portuguese version: [../MATRIZ-DE-PROVA.md](../MATRIZ-DE-PROVA.md).

## How to read it

Each row is one area of the platform, and its three cells answer three different questions. "Proven" lists what a test in this repository or a live run checks, against the real dependency whenever the cell names one. "Simulated" names what stands in for an external system behind a port. "Not proven" is what nobody has checked yet, and an empty cell there means nothing is listed for that area, not that the area is certified.

## The matrix

| Area | Proven by tests or a live run | Simulated | Not proven |
|---|---|---|---|
| Event sourcing and CQRS | Append with expected revision, snapshot, replay, upcasting, projections rebuilt from the stream, against real EventStoreDB and MongoDB | | |
| Sagas | Orchestrated transfer with compensation and a pivot, restart mid-saga without a double debit. Six-service choreography over Kafka | | Behaviour under sustained load: measured once locally, the saga executor completes about 30 per second while `POST /transfers` accepts about 750 per second, and there is no backpressure yet ([CARGA.md](../CARGA.md)) |
| Messaging | Outbox, inbox, dead letter, correlation id and trace propagation, against real Postgres and Kafka | Azure Service Bus (an in-process simulator behind the same contract suite) | The real Service Bus |
| Double-entry ledger | Balanced journals, trial balance sums to zero, term deposits and card payments as state machines. Idempotency keys kept in Postgres with the journals they posted, so a retry on a new process gets the original response byte for byte, against real EventStoreDB and Postgres. A property test runs generated sequences of card, hold, payout, retry, restart and race commands against a reference model, in memory and on Postgres, on every push and for 10 minutes per book every night, and shrinks a failure to the few steps that cause it ([Ledger](LEDGER.md)) | | Production volumes. With ledger cells, the key and the journal are not in one transaction. The property test keeps events and idempotency keys in memory and never kills a process in the middle of a command |
| Reconciliation | Bank lines against books, divergences become ops items, idempotent webhooks | The core bank (FakeBank, with programmable faults) | A real BaaS provider |
| Card network | Authorization, clearing, settlement and reversal messages, orphan and duplicate clearings | The network itself | Real scheme rules and timings |
| Multi-tenancy and access | Tenant from the token on every command, event and query. Roles. Tenant isolation tests | Identity (an internal issuer) | Keycloak tests need a running realm and skip without it |
| Agent tooling | MCP over HTTP, scoped short-lived agent tokens, read-only ledger access, hash-chained audit log, live in a container | | A third-party MCP client |
| Observability | Traces across 6 services in containers, metrics, SLO burn-rate alerts that reached Alertmanager and resolved, promtool tests. Alert routing, grouping, inhibition and resolved notices tested against a running Alertmanager, and a request found in Loki by its correlation id | The pager (a test webhook receiver) | Real paging, log retention beyond 72 hours on one local disk |
| Delivery | CI on every push, secret scan in a pre-commit hook and in CI, local Kubernetes (k3s) with restricted pod security and network policies, the Azure Bicep compiled and linted in CI, every image built once per commit and tested by digest on pull requests ([CI pipeline](CI-PIPELINE.md)) | | The Azure Bicep design was never deployed (no subscription, so no `what-if`). Promotion on `main`, the version tag retag, the fork pull request path and the VPS deploy by digest are written but have not run yet |
| Open banking, PSP, KYC | Provider contract suite runs against the simulators | Plaid-style, Stripe-style and KYC adapters | Sandbox adapters never ran, they need your keys |
| Performance and scale | A reproducible load script and one local run: reads, deposits and transfers at stepped concurrency, with and without the limiter. Numbers, saturation points and caveats in [CARGA.md](../CARGA.md) | | Capacity. The run is one machine, one node, Docker, 10 s steps, one execution per mode. Multi-node behaviour and production load were not measured |
| Compliance | | | The lab shows the shape of controls, not a certification |

## The last full run

In the last full run, about 600 tests passed and 17 were skipped (Keycloak not running, provider sandboxes without keys, broker-specific cases). One Accounts integration test failed once in a parallel run, then passed on its own and on repeat. We don't know why yet, and it's listed here on purpose.

The matrix as a whole was last audited against the code on 11 December 2026. A change that moves a row updates this page and its Portuguese twin in the same pull request, along with [the requirements](../../docs-site/translations/en/requisitos.md) when a requirement changes with it.
