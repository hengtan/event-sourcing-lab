<p align="center"><img src="assets/icon-app.svg" width="96" alt=""></p>

<h1 align="center">Event Sourcing Lab</h1>

<p align="center">A multi-tenant, event-sourced money platform on .NET 9 that you can run, read and break on purpose.</p>

<p align="center"><a href="https://github.com/hengtan/event-sourcing-lab/actions/workflows/ci.yml"><img src="https://github.com/hengtan/event-sourcing-lab/actions/workflows/ci.yml/badge.svg?branch=main" alt="ci"></a> <a href="https://github.com/hengtan/event-sourcing-lab/actions/workflows/docs.yml"><img src="https://github.com/hengtan/event-sourcing-lab/actions/workflows/docs.yml/badge.svg?branch=main" alt="docs"></a></p>

<p align="center"><a href="https://lab.mocktstudio.com/docs/">Docs</a> &nbsp;·&nbsp; <a href="https://lab.mocktstudio.com">Live demo</a> &nbsp;·&nbsp; <a href="#quick-start">Quick start</a> &nbsp;·&nbsp; <a href="docs/en/ARCHITECTURE.md">Architecture</a> &nbsp;·&nbsp; <a href="docs/en/PROOF-MATRIX.md">Proof matrix</a> &nbsp;·&nbsp; <a href="README.pt-BR.md">Português</a></p>

<br>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/imagens/live-console-dark.png">
    <img src="docs/imagens/live-console-light.png" alt="The accounts page of the web console: a total balance, two current accounts with their trend, and the Transfer and Deposit actions" width="820">
  </picture>
</p>

<p align="center"><sub>The accounts page of the web console, as it runs on the live demo with demo data. <a href="https://lab.mocktstudio.com">Open the demo</a> or <a href="https://lab.mocktstudio.com/docs/">read the docs</a>.</sub></p>

<br>

Event Sourcing Lab is one running system for studying and demonstrating event sourcing, CQRS, sagas, the outbox, a double-entry ledger, reconciliation and agent-safe tooling. Customers hold accounts, money moves through a ledger, and everything external (core bank, card network, service bus, KYC) is simulated behind ports, so you can exercise every path on your machine, including the ones where the bank misbehaves. The [proof matrix](docs/en/PROOF-MATRIX.md) says exactly where the simulation stops being true.

## What it guarantees

- Every change to an account is stored as an event, so the balance is the sum of those events, never a column someone edits, and any state can be rebuilt from the stream.
- Money lives in a double-entry ledger in Postgres: every journal sums to zero, the tables reject `UPDATE`, `DELETE` and `TRUNCATE`, the service connects as a role that can't change those rules, and reconciliation compares the books with the bank's statement.
- A retried request doesn't move money twice, because the ledger keeps each `Idempotency-Key` in Postgres with the journals it posted and answers the retry, even on a new process, with the original response byte for byte. The [matrix](docs/en/PROOF-MATRIX.md) names the one setup where that isn't proven yet, ledger cells.
- A transfer that fails halfway refunds itself: the saga compensates what it already did, and a restart in the middle never debits twice.
- Tenants stay apart, since the tenant comes from the token on every command, event and query, and isolation tests keep it that way.
- Events reach the broker through an outbox and are applied through an inbox, with a dead letter queue for the ones that keep failing, all tested against real Postgres and Kafka.
- An AI agent only gets read-only tools: MCP over HTTP, scoped short-lived tokens and a hash-chained audit log.

## Quick start

You'll need Docker with Compose, `make`, `openssl`, `curl` and `python3`. The .NET 9 SDK is only required to run the tests, and Node.js to run the console.

```bash
make lab
```

That one command takes a fresh clone to a running, seeded lab and opens the console at http://localhost:5173. It writes `.env` with fresh secrets (`make bootstrap`), checks them (`make doctor`), starts the services and seeds three demo banks. Sign in as `ana@uk.demo.test`, `bruno@us.demo.test` or `carla@br.demo.test` with the password `demo-password-123`. Rerunning it never replaces a secret you have; `make lab-stop` stops the console and `make down` the containers. The [CI pipeline](docs/en/CI-PIPELINE.md#onboarding-in-one-command) runs it on a fresh checkout on every push.

To see the console in your browser, `make up-transfers` starts the same services the live demo runs (Identity, Accounts, Transfers and the BFF) and `make web` serves it at `http://localhost:5173` once you have run `npm ci` in `clients/typescript` and in `clients/web`. Open it through `localhost`, not `127.0.0.1`, because CORS is pinned to it. `make test` runs the suite, and the [demo guide](docs/en/DEMO.md) walks through two ten-minute scripts and the failure drills. If you'd rather not run anything, the same console is live at https://lab.mocktstudio.com.

## At a glance

![System overview: clients, BFF, services, data stores and simulated systems](docs/imagens/diagramas/system-overview.png)

*Figure: who talks to whom. Source: docs/diagramas/fontes/system-overview.json, rendered in English (`.png`) and in Portuguese (`.pt.png`).*

## Read next

| Read | For |
|---|---|
| [Requirements](docs-site/translations/en/requisitos.md) | Functional and non-functional requirements, scope and the evolution backlog, each with its proof or marked as a target |
| [Architecture](docs/en/ARCHITECTURE.md) | The big picture: writes, reads, projections, sagas and the outbox |
| [Ledger](docs/en/LEDGER.md) and [Saga of a transfer](docs/en/SAGA-CHECKOUT.md) | The source of truth for money, and what happens when a transfer fails halfway |
| [Proof matrix](docs/en/PROOF-MATRIX.md) | Area by area, what a test or a live run proves, what is simulated and what was never checked |
| [Documentation index](docs/en/README.md) | Every document by theme, in English and Portuguese, with the glossary and the beginner flowcharts |
| [Docs site](https://lab.mocktstudio.com/docs/) | A nine-step tour, the decisions, a page set per module and an API reference you can call from the page |

<details>
<summary>Services and ports</summary>

| Service | Port | Role |
|---|---|---|
| Accounts | 5080 | Event-sourced accounts, read model in MongoDB |
| Orders, Inventory, Payments, Invoices, Notifications, Antifraud | 5081 to 5086 | Checkout choreography |
| Transfers | 5087 | Orchestrated transfer saga |
| Identity | 5088 | Customers, e-mail confirmation, sessions, tokens |
| Mailpit | 8025 | Local inbox that catches the confirmation e-mails (SMTP 1025 inside the compose network) |
| BFF | 5094 | Same-origin gateway for the console: HttpOnly cookie session, tokens kept server side, `/api/{service}` reverse proxy, CSRF guard |
| Ledger | 5089 | Double-entry ledger, deposits, card payments, payouts, reconciliation, ops items |
| FakeBank | 5090 | Simulated core bank with programmable faults |
| FakeServiceBus | 5091 | Simulated Service Bus |
| AgentTools | 5092 | MCP server and agent audit log |
| AlertSink | 5093 | Receives Alertmanager routes for the demo |

![Deployment topology: the live public lab, local compose, k3s and Azure](docs/imagens/diagramas/deployment.png)

*Figure: the public lab at lab.mocktstudio.com runs a reduced stack behind Caddy, with only the edge exposed. Compose, k3s and Azure are the other targets, and Azure hasn't been verified.*

</details>

<details>
<summary>Repository layout</summary>

```
src/BuildingBlocks/    reusable pieces: event store, idempotency, outbox, sagas, brokers, auth, tenancy, agent tools
src/Services/          Accounts, Transfers, Checkout (6 services), Identity, Bff, Ledger, FakeBank, FakeServiceBus, AgentTools, AlertSink
tests/                 Unit, Architecture, Integration, Support
contracts/openapi/     one OpenAPI document per service
clients/typescript/    typed client generated from the contracts
clients/web/           React console (Vite, TypeScript)
infra/                 docker-compose, Debezium connector, observability rules
deploy/                Kubernetes manifests and the Azure Bicep design
scripts/               demo, secret scan, contract audit, k3s helpers
docs/  assets/         documentation, icons, image prompts
```

Architecture tests pin the dependency rules: the domain knows nothing about infrastructure, building blocks know nothing about services, and contracts depend on nothing at all.

</details>

## What is proven

| Status | What |
|---|---|
| Proven by a test or a live run | Event sourcing and CQRS against real EventStoreDB and MongoDB, the transfer saga and the six-service choreography over Kafka, the outbox, inbox and dead letter against real Postgres and Kafka, the double-entry ledger with reconciliation and card messages, tenant isolation, agent tooling over MCP, traces, metrics and SLO alerts, and a CI that builds every image once per commit |
| Simulated | The core bank (FakeBank, with programmable faults), the card network, Azure Service Bus, the open banking, payment and KYC adapters, the identity issuer (the lab's own) and the pager |
| Not proven | A real bank, card scheme or Service Bus, production volumes and capacity beyond one local load run on one node, the Azure design (never deployed), the parts of the delivery pipeline that are written but have not run yet, and any compliance certification |

In the reference run, [CI run 49742338893](https://github.com/hengtan/event-sourcing-lab/actions/runs/49742338893) from 16 December 2026, 4,302 test executions passed, 334 were skipped and none failed. The [full matrix](docs/en/PROOF-MATRIX.md) goes area by area, with every caveat and the one test failure we could not explain yet.

Engineering by [MocktStudio](https://mocktstudio.com).
