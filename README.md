<p align="center"><img src="assets/icon-app.svg" width="120" alt="Event Sourcing Lab"></p>

# Event Sourcing Lab

A multi-tenant, event-sourced money platform built to study and demonstrate **event sourcing, CQRS, sagas, the outbox, a double-entry ledger, reconciliation and agent-safe tooling** on .NET 9. Everything external (core bank, card network, service bus, KYC) is simulated behind ports, and this README says exactly where that stops being true.

Portuguese version: [README.pt-BR.md](README.pt-BR.md). English technical docs for the interview are in [docs/en/](docs/en/), and a PT/EN glossary is in [docs/en/GLOSSARY.md](docs/en/GLOSSARY.md). Most deep docs in `docs/` are written in Portuguese.

## What it is, in three lines

1. Customers hold accounts. Every change to an account is stored as an **event** (event sourcing), and the balance is a sum of events, never an edited column.
2. Money lives in a **double-entry ledger** in Postgres: every journal sums to zero, tables refuse UPDATE and DELETE, and a reconciliation job compares our books with the bank.
3. Everything external (core bank, card network, service bus, KYC) is **simulated behind ports**, and the matrix below says exactly where the simulation stops being true.

## Where to start

| You have | Read, in this order |
|---|---|
| **5 minutes** | The proof matrix below, then the overview diagram, then [Job fit audit](docs/JOB-FIT-EN.md) (what exists and what does not) |
| **30 minutes** | [Architecture](docs/en/ARCHITECTURE.md), [Ledger](docs/en/LEDGER.md), [Saga of a transfer](docs/en/SAGA-CHECKOUT.md), [Multi-tenancy](docs/en/MULTITENANCY.md), then run `make demo-product` ([Demo](docs/en/DEMO.md)) |
| **A deep dive** | [Ten-minute demo](docs/DEMO-EN.md), [Interview walkthrough](docs/en/WALKTHROUGH.md), then the Portuguese docs by theme in the index below, and the tests named in each doc |
| **Beginner terms** | [Glossary PT/EN](docs/en/GLOSSARY.md) and the three beginner flowcharts: [a deposit step by step](docs/imagens/diagramas/a-deposit-step-by-step.png), [a transfer and what happens when it fails](docs/imagens/diagramas/a-transfer-and-what-happens-when-it-fails.png), [which doc answers which question](docs/imagens/diagramas/interview-question-map.png) |

![A deposit, step by step](docs/imagens/diagramas/a-deposit-step-by-step.png)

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

Open the console through `localhost`, never `127.0.0.1`, because CORS is pinned to it. The public demo is at https://lab.mocktstudio.com (see [Demo](docs/en/DEMO.md), part C).

## Services and ports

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

## Documentation index

Language: EN means an English document exists, PT means the original is Portuguese (an English version in `docs/en/` is linked where there is one).

### Architecture

| Document | What it covers |
|---|---|
| [Architecture](docs/en/ARCHITECTURE.md) ([PT](docs/ARQUITETURA.md)) | The big picture: writes, reads, projections, sagas and the outbox |
| [Concepts](docs/CONCEITOS.md) (PT) | The ideas behind event sourcing, CQRS and sagas, in plain steps |
| [Orchestration vs choreography](docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md) ([PT](docs/ORQUESTRACAO-VS-COREOGRAFIA.md)) | Two ways to run a saga, compared with evidence |
| [Hardening](docs/HARDENING.md) (PT) | Event versioning, personal-data shredding, dead letter, correlation id |
| [Code organization findings](docs/ORGANIZACAO-DO-CODIGO.md) (PT) | A read-only audit of how the repository is laid out |

### Money and ledger

| Document | What it covers |
|---|---|
| [Ledger](docs/en/LEDGER.md) ([PT](docs/LEDGER.md)) | The Postgres double-entry ledger, the source of truth for money, deposits and cards |
| [Razao (older derived journal)](docs/RAZAO.md) (PT) | The earlier projection of account events, kept for reference. Not the source of truth |
| [Saga of a transfer and checkout](docs/en/SAGA-CHECKOUT.md) ([PT](docs/SAGA-CHECKOUT.md)) | Compensation, the pivot and the six-service checkout |
| [Simulated bank](docs/BANCO-SIMULADO.md) (PT), [Card network](docs/CARTOES-REDE.md) (PT), [Providers](docs/en/PROVIDERS.md) ([PT](docs/PROVEDORES.md)) | The ports and what simulates them |

### Messaging

| Document | What it covers |
|---|---|
| [Dual write and outbox](docs/en/DUAL-WRITE.md) ([PT](docs/DUAL-WRITE.md)) | Why two writes are dangerous and how the outbox fixes it |
| [Messaging](docs/MENSAGERIA.md) (PT), [Kafka lag](docs/LAG-KAFKA.md) (PT) | Brokers, inbox, dead letter, consumer lag |

### Security and auth

| Document | What it covers |
|---|---|
| [Auth and security summary](docs/en/AUTH-AND-SECURITY.md) | English map and summary of the four documents below |
| [Authentication](docs/AUTENTICACAO.md), [Identity security](docs/SEGURANCA-IDENTIDADE.md) (includes sign-up and e-mail confirmation), [BFF](docs/BFF.md), [Web security](docs/SEGURANCA-WEB.md) (PT) | Tokens, sessions, cookie-only browser, CSRF, refresh, what is not proven |
| [Multi-tenancy](docs/en/MULTITENANCY.md) ([PT](docs/MULTITENANCY.md)) | Tenant from the token, roles, Keycloak, the limits |
| [Agents](docs/AGENTES.md), [Review rules](docs/REVIEW-RULES.md), [AGENTS.md](AGENTS.md) | Agent tooling, MCP, audit, rules for AI-written code |

### Realtime and read path

| Document | What it covers |
|---|---|
| [Realtime](docs/en/REALTIME.md) ([PT](docs/TEMPO-REAL.md)) | Server-Sent Events streams, resume, fallback, limits (the long section that used to live here) |
| [Hot read cache](docs/CACHE-QUENTE.md) (PT) | Redis and in-memory cache, consistency rule |

### Operations and delivery

| Document | What it covers |
|---|---|
| [Delivery](docs/ENTREGA.md), [Deploy of the public lab](docs/DEPLOY.md), [Operations](docs/OPERACOES.md) (PT) | Images, k3s, the public VPS, runbooks |
| [SLOs](docs/SLO.md), [Observability](docs/OBSERVABILIDADE.md) (PT) | Burn-rate alerts, traces, metrics |
| [Load test](docs/CARGA.md), [Limits and degradation](docs/LIMITES-E-DEGRADACAO.md) (PT) | One local run with caveats, 429 and 503 contract |
| [Roadmap](docs/ROADMAP.md) (history), [Product roadmap](docs/ROADMAP-PRODUTO.md) (PT) | Phases 0 to 11 and 12 to 22 |

### Product and demo

| Document | What it covers |
|---|---|
| [Demo](docs/en/DEMO.md), [Ten-minute demo](docs/DEMO-EN.md) ([PT](docs/DEMO.md)) | Scripts, failure drills, the public lab |
| [Front contract](docs/FRONT-CONTRACT.md), [Front design](docs/FRONT-DESIGN.md), [Design](docs/DESIGN.md), [Design references](docs/DESIGN-REFERENCES.md) (PT) | OpenAPI, typed client, screens |
| [Visual documentation](docs/DOCUMENTACAO-VISUAL.md) (PT) | The 13 diagrams in two languages and how to regenerate them |

### Interview

| Document | What it covers |
|---|---|
| [Interview walkthrough](docs/en/WALKTHROUGH.md) ([PT script](docs/ENTREVISTA-ROTEIRO.md)) | A 12 to 15 minute show-and-tell, the 12 hardest questions, claims to avoid |
| [Job fit audit](docs/JOB-FIT-EN.md) ([PT](docs/VAGA-FINTECH.md)) | The role, requirement by requirement, verified against code |
| [Interview guide](docs/INTERVIEW-EN.md) ([PT Q&A](docs/ENTREVISTA.md)) | The job spec mapped to evidence, and what not to claim |
| [Glossary PT/EN](docs/en/GLOSSARY.md) | Every term, with a plain explanation in both languages |

Sign-up with e-mail confirmation is described in [Identity security](docs/SEGURANCA-IDENTIDADE.md#5-confirmação-de-e-mail) and [AUTH-AND-SECURITY](docs/en/AUTH-AND-SECURITY.md); the realtime streams in [Realtime](docs/en/REALTIME.md). Their diagrams: [e-mail confirmation](docs/imagens/diagramas/email-confirmation.png), [Server-Sent Events](docs/imagens/diagramas/realtime-sse.png), [deployment](docs/imagens/diagramas/deployment.png).

All diagrams exist in English and Portuguese (`.pt.png`). Last audit of the claims on this page: 11 December 2026 ([JOB-FIT-EN.md](docs/JOB-FIT-EN.md)).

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
