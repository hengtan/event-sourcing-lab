---
title: Updates
lead: Notable changes by date and module, and the known gaps that have not been started.
sources:
  - docs/ROADMAP-PRODUTO.md
  - docs/ROADMAP.md
  - README.md
---
## 2026-12-13 | ledger | Fund holds that expire on their own

A hold sets wallet money aside until a deadline and can be captured in full or in part before it, or released. After the deadline a worker returns the money from a schedule kept in Postgres, so the expiry survives a restart and is shared by replicas. Capture and expiry racing on the same hold have exactly one winner. This runs in the tests against real EventStoreDB and Postgres; it is not deployed on the demo.

Read the [Ledger module](area:ledger).

## 2026-12-13 | ledger | A cell of its own for a large tenant

The ledger journals can be split into cells, each its own Postgres database or schema with its own pool and write bulkhead. With one cell locked, tenants of the other cells keep writing. A tenant moves between cells only after both sides give the same checksum and a zero trial balance; a mismatch aborts and leaves it where it was. This runs in the tests against a real Postgres; the demo keeps one cell.

Read the [Ledger module](area:ledger).

## 2026-12-13 | platform | The Azure design compiles in CI

Every push compiles the Bicep file and runs its linter, with every rule as an error except the age of an API version. The first compile found an error that would have stopped any deployment. The design is still not deployed: without an Azure subscription there is no what-if.

Read the [scope and limits](step:9).

## 2026-12-13 | fakebank | A bank provider per tenant

Each tenant can be routed to its own bank, with its own client, timeout, retry, circuit breaker and bulkhead. A tenant without a route is refused before any money is held. A second wire protocol and its adapter prove that a new bank is configuration plus one adapter. This runs in the tests; the demo keeps one bank.

Read the [FakeBank module](area:fakebank).

## 2026-12-11 | platform | Live demo and documentation online

The console, the services and this documentation run on one server. The demo holds synthetic data and resets periodically.

:::note Demo data
Accounts and movements on the demo are generated. Nothing on it is real money or a real customer.
:::

Read the [scope and limits](step:9).

## 2026-12-11 | bff | Console sessions move to the BFF

The browser no longer holds a token. Tokens stay encrypted on the server and the browser has an opaque cookie, with a CSRF header and an origin check on unsafe requests.

Read the [BFF module](area:bff).

## 2026-12-11 | identity | E-mail confirmation

Sign-up now needs a confirmation. Confirm and resend endpoints, queued delivery and console screens were added. The token travels in the URL fragment.

Read the [Identity module](area:identity).

## 2026-12-10 | platform | Delivery and operations

SLO burn-rate alerts reach Alertmanager, and the stack runs on a local Kubernetes (k3s) with restricted pod security and network policies.

:::note Not deployed
An Azure design was written, but it was never compiled or deployed.
:::

Read the [reliability step](step:6).

## 2026-12-10 | agent-tools | Rules and read-only tools for AI agents

`AGENTS.md`, review rules and a secret scan were added, with a read-only MCP server that has scoped tokens and a hash-chained audit log.

Read the [AgentTools module](area:agent-tools).

## 2026-12-10 | ledger | Card network simulation

Authorization, clearing, settlement and reversal, with over-capture and parked clearings, checked against the ledger.

Read the [Ledger module](area:ledger).

## 2026-12-10 | fakebank | FakeBank with seeded chaos

A simulated bank with fixed-seed faults, signed webhooks, payouts, retry with backoff and a circuit breaker.

Read the [FakeBank module](area:fakebank).

## 2026-12-10 | ledger | Double-entry ledger in Postgres

Balanced journals, term deposits, card payments as state machines, and reconciliation against bank statements.

Read the [money path](step:3).

## 2026-12-10 | identity | Multi-tenancy end to end

The tenant now travels from the token to the ledger account. Keycloak is accepted next to the lab's own issuer.

Read the [tenants and bank port step](step:5).

## 2026-12-09 | accounts | The first phases

Accounts as event streams, orchestrated transfers, checkout by choreography, and the outbox and inbox between services.

Read the [system at a glance](step:2).

## planned | platform | Provider adapters against their sandboxes

The open banking and payment adapters were built against documented contracts. Running them against sandboxes needs keys that have not been set up.

## planned | agent-tools | Revocation and rate limits for agents

Agent tokens last at most 60 minutes and cannot be revoked earlier. There is no rate limit for agents. Neither is started.

## planned | platform | Load on more than one node

The one local load run used one node of each service. Capacity on several nodes is not measured.
