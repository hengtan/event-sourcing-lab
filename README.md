<p align="center"><img src="assets/icon-app.svg" width="120" alt="Event Sourcing Lab"></p>

# Event Sourcing Lab

A multi-tenant, event-sourced money platform built to study and demonstrate **event sourcing, CQRS, sagas, the outbox, a double-entry ledger, reconciliation and agent-safe tooling** on .NET 9. Everything external (core bank, card network, service bus, KYC) is simulated behind ports, and this README says exactly where that stops being true.

Portuguese version: [README.pt-BR.md](README.pt-BR.md). The deeper docs are written in Portuguese, and the interview material is in English.

## What is proven, simulated and not proven

| Area | Proven by tests or a live run | Simulated | Not proven |
|---|---|---|---|
| Event sourcing and CQRS | Append with expected revision, snapshot, replay, upcasting, projections rebuilt from the stream, against real EventStoreDB and MongoDB | | |
| Sagas | Orchestrated transfer with compensation and a pivot, restart mid-saga without a double debit. Six-service choreography over Kafka | | Behaviour under sustained load: measured once locally, the saga executor completes about 30 per second while `POST /transfers` accepts about 750 per second, and there is no backpressure yet ([docs/CARGA.md](docs/CARGA.md)) |
| Messaging | Outbox, inbox, dead letter, correlation id and trace propagation, against real Postgres and Kafka | Azure Service Bus (an in-process simulator behind the same contract suite) | The real Service Bus |
| Double-entry ledger | Balanced journals, trial balance sums to zero, term deposits and card payments as state machines | | Production volumes |
| Reconciliation | Bank lines against books, divergences become ops items, idempotent webhooks | The core bank (FakeBank, with programmable faults) | A real BaaS provider |
| Card network | Authorization, clearing, settlement and reversal messages, orphan and duplicate clearings | The network itself | Real scheme rules and timings |
| Multi-tenancy and access | Tenant from the token on every command, event and query. Roles. Tenant isolation tests | Identity (an internal issuer) | Keycloak tests need a running realm and skip without it |
| Agent tooling | MCP over HTTP, scoped short-lived agent tokens, read-only ledger access, hash-chained audit log, live in a container | | A third-party MCP client |
| Observability | Traces across 6 services in containers, metrics, SLO burn-rate alerts that reached Alertmanager and resolved, promtool tests | | Real paging, log aggregation |
| Delivery | CI on every push, secret scan in a pre-commit hook and in CI, local Kubernetes (k3s) with restricted pod security and network policies | | The Azure Bicep design was never compiled or deployed. Images publish only on a version tag |
| Open banking, PSP, KYC | Provider contract suite runs against the simulators | Plaid-style, Stripe-style and KYC adapters | Sandbox adapters never ran, they need your keys |
| Performance and scale | A reproducible load script and one local run: reads, deposits and transfers at stepped concurrency, with and without the limiter. Numbers, saturation points and caveats in [docs/CARGA.md](docs/CARGA.md) | | Capacity. The run is one machine, one node, Docker, 10 s steps, one execution per mode. Multi-node behaviour and production load were not measured |
| Compliance | | | The lab shows the shape of controls, not a certification |

Test run at the last full execution: about 600 tests passed, 17 were skipped (Keycloak not running, provider sandboxes without keys, broker-specific cases), and one Accounts integration test failed once in a parallel run and passed on its own and on repeat. The cause is unknown and it is listed here on purpose.

## At a glance

```mermaid
flowchart LR
    FE[React console] --> ACC[Accounts]
    FE --> LED[Ledger]
    FE --> TRF[Transfers saga]
    FE --> ORD[Orders]

    ACC --> ES[(EventStoreDB)]
    ES -->|subscription| MG[(MongoDB read model)]
    TRF --> ACC
    LED --> PG[(Postgres journals)]
    LED <-->|payouts, webhooks, statements| FB[FakeBank]
    LED -->|events| BUS{{Kafka or simulated Service Bus}}

    ORD --> BUS
    BUS --> INV[Inventory]
    BUS --> PAY[Payments]
    BUS --> INF[Invoices]
    BUS --> NOT[Notifications]
    BUS --> ANT[Antifraud]

    AG[AI agent] -->|MCP, scoped token| AGT[AgentTools]
    AGT -->|GET only| LED
    AGT --> AUD[(Hash-chained audit log)]
```

![System overview: clients, BFF, services, data stores and simulated systems](docs/imagens/diagramas/system-overview.png)

*Figure: who talks to whom. Source: docs/diagramas/fontes/system-overview.json.*

## Quick start

```bash
cp .env.example .env
make key              # paste the value into PRIVACY_MASTER_KEY
openssl rand -base64 48   # paste into AUTH_SIGNING_KEY
make up-agents        # EventStoreDB, Postgres, FakeBank, Ledger, AgentTools
make demo-product     # fund, term deposit, card payment, reconcile, agent read
make web              # the console at http://localhost:5173
make test
```

Open the console through `localhost`, never `127.0.0.1`, because CORS is pinned to it.

## Services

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

*Figure: the public lab at lab.mocktstudio.com runs a reduced stack behind Caddy, with only the edge exposed. Compose, k3s and Azure are other targets, and Azure is unverified.*

## Sign-up and e-mail confirmation

`POST /customers` creates a pending account and mails a confirmation link; the answer is the same 202 for a new, a pending and an existing address, and the owner of an existing address gets an "you already have an account" notice instead. The token is 256 bits, only its SHA-256 is stored, it is single use and expires after `AUTH_EMAIL_CONFIRMATION_HOURS` (24 by default). Login refuses a pending account with the same answer as an unknown e-mail, so sign-up no longer tells anyone which addresses exist. Locally the mail goes to Mailpit (`make up-bff`, then open http://localhost:8025); `make seed`, `make smoke`, the demo and the browser tests read the token from it. Providers are `smtp` (configured by environment, no secret in code or logs) and an in-memory `fake` that refuses to start in production. Guarantees and what is not proved are in [Identity security](docs/SEGURANCA-IDENTIDADE.md#5-confirmação-de-e-mail).

![E-mail confirmation sequence](docs/imagens/diagramas/email-confirmation.png)

*Figure: sign-up, single-use token and confirm call.*

## Realtime

The console gets pushes over Server-Sent Events: `GET /accounts/{id}/stream` (balance and revision on every read model change) and `GET /transfers/{id}/stream` (saga transitions until a terminal state). Same bearer auth, tenant check and revocation list as the plain reads, 5 open streams per customer, a heartbeat every 15 s, `Last-Event-ID` resume, and the stream closes when the token expires. The browser opens them with `fetch` through the BFF, with the session cookie, because `EventSource` cannot send an `Authorization` header and the page holds no token, and falls back to the old polling when a stream fails. The notifier is in-process by default and has a Redis Pub/Sub adapter for several instances (proved at notifier level, not with two real API replicas). Details and limits in [Realtime](docs/TEMPO-REAL.md).

![Server-Sent Events sequence with Last-Event-ID](docs/imagens/diagramas/realtime-sse.png)

*Figure: stream, heartbeat and resume.*

## Documentation

| Document | Language | What it covers |
|---|---|---|
| [Interview guide](docs/INTERVIEW-EN.md) | EN | The job spec mapped to evidence, and what not to claim |
| [Ten-minute demo](docs/DEMO-EN.md) | EN | Script, failure drills and recovery |
| [Role fit](docs/VAGA-FINTECH.md) | PT | Requirement by requirement, with what is missing |
| [Product roadmap](docs/ROADMAP-PRODUTO.md) | PT | Phases 12 to 22 |
| [Ledger](docs/LEDGER.md), [Razao](docs/RAZAO.md) | PT | Journals, accounts, state machines |
| [Simulated bank](docs/BANCO-SIMULADO.md), [Card network](docs/CARTOES-REDE.md), [Providers](docs/PROVEDORES.md) | PT | The ports and what simulates them |
| [Multi-tenancy](docs/MULTITENANCY.md), [Authentication](docs/AUTENTICACAO.md) | PT | Tenant isolation, roles, Keycloak |
| [Messaging](docs/MENSAGERIA.md), [Dual write](docs/DUAL-WRITE.md) | PT | Outbox, inbox, brokers |
| [Agents](docs/AGENTES.md), [Review rules](docs/REVIEW-RULES.md) | PT | AGENTS.md, secret scan, MCP, audit |
| [Delivery](docs/ENTREGA.md), [SLOs](docs/SLO.md), [Observability](docs/OBSERVABILIDADE.md) | PT | Images, k3s, Alertmanager, burn rates, traces |
| [Concepts](docs/CONCEITOS.md), [Architecture](docs/ARQUITETURA.md) | PT | The ideas from the two source videos |
| [Visual documentation](docs/DOCUMENTACAO-VISUAL.md) | PT | The diagrams, the icon set and how to regenerate them |
| [Front contract](docs/FRONT-CONTRACT.md), [Front design](docs/FRONT-DESIGN.md) | PT | OpenAPI, typed client, screens |
| [BFF](docs/BFF.md), [Web security](docs/SEGURANCA-WEB.md) | PT | Cookie session with no token in the browser, CSRF, silent refresh, what is proven and what is not |
| [Realtime](docs/TEMPO-REAL.md) | PT | SSE streams, auth, fallback, and what is not proven |
| [Hot read cache and Redis](docs/CACHE-QUENTE.md) | PT | Port with in-memory and Redis adapters, consistency rule, fail-open, measured latency |
| [Rate limits and graceful degradation](docs/LIMITES-E-DEGRADACAO.md) | PT | One limiter for every service, 429 and 503 contract, write capacity cap, what degrades and how |
| [Load test](docs/CARGA.md) | PT | Reproducible script, local single-node numbers with their caveats, where it saturated |
| [Kafka consumer lag](docs/LAG-KAFKA.md) | PT | Lag gauge, alert rule, dashboard panel, limits |

## Layout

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

Dependency rules are pinned by architecture tests: the domain knows no infrastructure, building blocks know no service, and contracts depend on nothing.

Engineering by MocktStudio.
