<p align="center"><img src="assets/icon-app.svg" width="120" alt="Event Sourcing Lab"></p>

# Event Sourcing Lab

A multi-tenant, event-sourced money platform on .NET 9 that you can run, read and break on purpose. It's built to study and demonstrate **event sourcing, CQRS, sagas, the outbox, a double-entry ledger, reconciliation and agent-safe tooling**. Everything external (core bank, card network, service bus, KYC) is simulated behind ports, and this README tells you exactly where that stops being true.

Looking for Portuguese? See [README.pt-BR.md](README.pt-BR.md). English technical docs live in [docs/en/](docs/en/) and there's a PT/EN glossary in [docs/en/GLOSSARY.md](docs/en/GLOSSARY.md), though most of the deep docs in `docs/` are written in Portuguese.

## What it is, in three lines

1. Customers hold accounts, and every change to an account is stored as an **event** (event sourcing). The balance is the sum of those events, never a column someone edits.
2. Money lives in a **double-entry ledger** in Postgres: every journal sums to zero, tables reject UPDATE, DELETE and TRUNCATE, the service connects as a role that can't change those rules, and a reconciliation job compares our books with the bank.
3. Everything external (core bank, card network, service bus, KYC) is **simulated behind ports**, and the matrix below shows exactly where the simulation stops being true.

## Where to start

| You have | Read, in this order |
|---|---|
| **First** | [Requirements](docs-site/translations/en/requisitos.md) ([PT](docs/REQUISITOS.md)): functional and non-functional requirements, scope and the evolution backlog, each with its proof or marked as a target |
| **5 minutes** | The proof matrix below, then the overview diagram |
| **12 minutes** | [The 12-minute tour](https://lab.mocktstudio.com/docs/en/walkthrough/): five stops through the live demo, each claim linked to the test that proves it or to a measured number |
| **30 minutes** | [Architecture](docs/en/ARCHITECTURE.md), [Ledger](docs/en/LEDGER.md), [Saga of a transfer](docs/en/SAGA-CHECKOUT.md), [Multi-tenancy](docs/en/MULTITENANCY.md), then run `make demo-product` ([Demo](docs/en/DEMO.md)) |
| **A deep dive** | [Ten-minute demo](docs/DEMO-EN.md), then the Portuguese docs by theme in the index below, and the tests named in each doc |
| **Beginner terms** | [Glossary PT/EN](docs/en/GLOSSARY.md) and the two beginner flowcharts: [a deposit step by step](docs/imagens/diagramas/a-deposit-step-by-step.png) and [a transfer and what happens when it fails](docs/imagens/diagramas/a-transfer-and-what-happens-when-it-fails.png) |

![A deposit, step by step](docs/imagens/diagramas/a-deposit-step-by-step.png)

## What is proven, simulated and not proven

| Area | Proven by tests or a live run | Simulated | Not proven |
|---|---|---|---|
| Event sourcing and CQRS | Append with expected revision, snapshot, replay, upcasting, projections rebuilt from the stream, against real EventStoreDB and MongoDB | | |
| Sagas | Orchestrated transfer with compensation and a pivot, restart mid-saga without a double debit. Six-service choreography over Kafka | | Behaviour under sustained load: measured once locally, the saga executor completes about 30 per second while `POST /transfers` accepts about 750 per second, and there is no backpressure yet ([docs/CARGA.md](docs/CARGA.md)) |
| Messaging | Outbox, inbox, dead letter, correlation id and trace propagation, against real Postgres and Kafka. On the checkout money path, the Kafka container killed for 60 seconds under a steady stream of orders and a Payments instance frozen with SIGSTOP in the middle of a charge both end with every order charged once and every outbox drained ([docs/MENSAGERIA.md](docs/MENSAGERIA.md)) | Azure Service Bus (an in-process simulator behind the same contract suite) | The real Service Bus. A three-broker cluster with replication, a network partition, and a zombie that stays frozen past the consumer's retries. A broker outage shorter than about 2 minutes raises no alert |
| Double-entry ledger | Balanced journals, trial balance sums to zero, term deposits and card payments as state machines. Idempotency keys kept in Postgres with the journals they posted, so a retry on a new process gets the original response byte for byte, against real EventStoreDB and Postgres. In containers the service runs as a least-privilege role, and Postgres rejects it (SQLSTATE 42501) when it tries to update, delete, truncate or unprotect the book, and a daily check that recomputes every balance from its postings opens an ops item for each drifted account, which only the owner can clear: an edited line is taken back into a suspense account so the edit never becomes spendable money, and a rebuild from the postings won't run while such a line is uncorrected. Sixteen money commands (authorize, capture, settle, reverse and refund a card payment; place, capture, release and expire a fund hold; open, advance, redeem and cancel a term deposit; request and advance a payout) crashed or paused through the API at each named point of the write path while a rival request runs: the interrupted request ends with the success it was owed when its effect happened and with the rejection when it didn't, every repeat replays the same bytes, and the books and the event streams still agree. A property test runs generated sequences of card, hold, payout, retry, restart and race commands against a reference model, in memory and on Postgres, on every push and for 10 minutes per book every night, and shrinks a failure to the few steps that cause it ([Ledger](docs/en/LEDGER.md)) | | Production volumes. With ledger cells, the key and the journal aren't in one transaction, and a retry there recognizes its own effect only by the key stored on the event. Wallet funding and bank events are outside the fault point matrix, and the crash there is simulated in process. Other services still reach the ledger database as a superuser, an edit that keeps a journal balanced is not caught (hash chain is phase 2), and the role split hasn't run on the VPS yet. The property test keeps events and idempotency keys in memory and never kills a process in the middle of a command |
| Reconciliation | Bank lines against books, discrepancies become ops items, idempotent webhooks. Inside the ledger, journals against event streams: a capture crashed between its journal and its event leaves exactly one `JournalWithoutEvent`, adopted once after the grace period with a clean second run, and a hand-made event without a journal becomes an ops item, never an automatic fix, against real EventStoreDB and Postgres ([Ledger](docs/en/LEDGER.md#internal-reconciliation-between-the-book-and-the-streams)) | The core bank (FakeBank, with programmable faults) | A real BaaS provider. The internal reconciliation after a real restore, and its cost over a large history | 
| Card network | Authorization, clearing, settlement and reversal messages, orphan and duplicate clearings. PCI scope as an invariant: no contract or type of ours names a card number, security code or track data, a card number or track data in the merchant or `reference` of a card purchase, card authorization or fund hold gets 400 `card.data_rejected`, and a scan of the card flow's responses, logs, spans and events, plus the raw EventStoreDB stream, Mongo and Kafka in CI, finds none ([PCI scope](docs/en/PCI-SCOPE.md)) | The network itself | Real scheme rules and timings. Card data outside the card flow's free-text fields, the ledger's Postgres scanned after a card attempt, the demo's logs, a tokenization vault and any PCI DSS assessment |
| Multi-tenancy and access | Tenant from the token on every command, event and query. Roles. Tenant isolation tests. Deny-by-default authorization: a route without a policy requires a token, a host with no authentication configured rejects every call to a route that isn't anonymous instead of running open, and an architecture test walks the routes of the twelve hosts built on `Lab.Web` or `Lab.Auth` and fails on one that is neither protected nor a reviewed anonymous route. In containers the ledger's journals, postings, balances and ops queue have forced row level security, so Postgres itself returns only the tenant a transaction declares and rejects a write for another one with 42501 ([Ledger](docs/en/LEDGER.md)). In Accounts, Transfers, Identity and the BFF the per-caller limit and Identity's per-address login, sign-up and e-mail limits are counted once in Redis for every replica, each response carries the IETF draft `RateLimit-Policy` and `RateLimit` headers, and with Redis down each replica keeps 1/N of every rule, so three instances still admit the limit once ([Distributed rate limit](docs/en/DISTRIBUTED-RATE-LIMIT.md)) | Identity (an internal issuer) | Keycloak tests need a running realm and skip without it. The checkout reads (stock, payment, invoice, notification, antifraud) require a token but don't check who owns the order. Row level security covers only those four ledger tables, not the other services' stores, and hasn't run on the VPS yet. The shared limit hasn't run with replicas on separate machines, the N in 1/N comes from configuration rather than the replicas actually running, and the per-e-mail limit still counts per instance. |
| Agent tooling | MCP over HTTP, scoped short-lived agent tokens, read-only ledger access, hash-chained audit log, live in a container | | A third-party MCP client |
| Observability | Traces across 6 services in containers, metrics, SLO burn-rate alerts that reached Alertmanager and resolved, promtool tests. Alert routing, grouping, inhibition and resolved notices tested against a running Alertmanager, and a request found in Loki by its correlation id | The pager (a test webhook receiver) | Real paging, log retention beyond 72 hours on one local disk |
| Delivery | CI on every push, secret scan in a pre-commit hook and in CI, where it runs with the other guardrails before any image is built or published, one aggregate check per workflow (`ci-ok`, `docs-ok`) that goes red on a failed, cancelled or skipped job, local Kubernetes (k3s) with restricted pod security and network policies, the Azure Bicep compiled and linted in CI, every image built once per commit, tested by digest on pull requests and promoted on `main`, the console and a release image (compose file, Caddyfile, seed, smoke and `release.json` of the commit) built in CI and fetched there without credentials ([CI pipeline](docs/en/CI-PIPELINE.md)). Every image CI pushes, the release image included, gets an SPDX SBOM attached as an attestation and a keyless cosign signature bound to `ci.yml`, the ref and the commit, verified in the same run (run 49870240253 verified all 20 digests), and a signature for another branch or another commit fails the check ([supply chain](docs/en/CI-PIPELINE.md#supply-chain-sboms-signatures-and-dependabot)). A guard holds every workflow to actions pinned by commit SHA, checkouts that don't keep the token, a time limit on every job, and write scopes named in the job that asks for them, never granted to the whole workflow nor as `write-all`. After the end to end traffic, CI asks the running stack whether the book balances in every demo tenant, whether any outbox row is stuck and whether any message went to a dead-letter topic, and a failed stack job keeps every container's full log as an artifact. A pull request that breaks an OpenAPI contract, such as a removed field or a narrowed enum, turns the contract check red unless it carries the `api-breaking-change` label and an entry in the [API changelog](docs/en/API-CHANGELOG.md). Every error the framework returns by itself (a body that doesn't bind, a missing or rejected token, a forbidden role, an unknown route, a wrong method, a wrong media type) carries an `application/problem+json` body with a stable code in `title`, and the contracts declare it ([front contract](docs/FRONT-CONTRACT.md#erros)). Every stable error code the services answer is listed in a catalog generated from the source (`contracts/errors/catalog.json`, [error codes](docs/en/ERROR-CODES.md)) that the contracts point at and the typed client exports as a type, and CI fails when a code is answered but missing from the catalog, or listed but no longer answered. An exception no handler expected returns 500 with `server.error` instead of the framework's default title. The VPS compose file runs every container with a read-only root, no kernel capability, no-new-privileges, process and memory limits and a non-root user, with third-party images pinned by digest: a policy check fails on any gap, and CI boots that same stack, inspects every container and runs the public smoke against it. The console captures on the docs home are redrawn by `make screenshots` from the demo data the browser tests use, and the docs check fails, naming the file, when the console code of a captured screen, the shell around it included, changes after its capture ([CI pipeline](docs/en/CI-PIPELINE.md)). One command, `make lab`, takes a fresh checkout to a seeded console on every push, where each of the three demo customers really signs in, and a second run shows it writes nothing for any of them | The VPS deploy rolls back by digest when the health checks or the smoke fail, and on demand with `LAB_ROLLBACK=1` to a target that moves only after a release passes its health checks and smoke (a docs deploy holds it back one deploy). A run that fails, loses its connection or is interrupted never deletes the release it replaced until that release or a proven one is live, and `LAB_RESTORE_KEPT=1` puts it back. Every release goes to an append-only log. The deploy runs on the server from the exact promoted commit, through a hook that accepts only `deploy <sha>` and `status`, fetches the promoted release image by itself and rejects a commit off `main`, one CI never promoted or one older than the live release, and the full public smoke inside the deploy fails it and triggers the rollback. `make deploy-test` runs the real deploy scripts and the hook in CI against a fake server for 63 scenarios, with dropped ssh connections and real signals ([deploy](docs/DEPLOY.md)). On `main`, promote checked every signature, tagged the release image `promoted-<commit>` and fetched it back from the commit alone in run 49911782714. A `deploy` workflow that ships every green `main` through that hook, from a `production` environment with a pinned host key, is held by a CI guard to its gate, read-only permissions, a concurrency group that never cancels a deploy and no expression inside its script, and `make cd-test` runs its script against a fake ssh for 38 scenarios ([from commit to production](docs-public/content/en/delivery.md)) | The Azure Bicep design was never deployed (no subscription, so no `what-if`). The rule on `main` doesn't require `ci-ok` and `docs-ok` yet, so a red pull request can still be merged. The version tag retag, the fork pull request path, the VPS deploy by digest, its rollback and the deploy hook are written but haven't run yet, and neither has a server fetching a release by itself. The hook isn't installed on the server, and the automatic deploy is ready, not enabled: the `deploy` workflow stays inert until the owner's one-time setup and has never run. The hook limits what the key can ask for, not what a commit on `main` can do, since the deploy runs that commit's code as a user with Docker on the server. The contract gate's red and override paths are proven by its own tests and a replay of the contract history, not yet by a real breaking pull request. The check isn't a required status check on `main`, so a red gate doesn't block a merge by itself, and the `Deprecation` and `Sunset` headers aren't wired. A request Kestrel rejects before the application runs, such as a header with a control character, still gets an empty 400. Dependabot is configured for weekly grouped updates of NuGet, npm, base images and actions, but GitHub only reads the file once it's on `main`, so it hasn't opened a pull request yet. The VPS deploy only verifies signatures when the machine that runs its steps (the server, through the hook) has cosign, and no CVE scan or provenance attestation runs in CI. The contracts point at the error catalog but don't list which codes each operation can return, and the auxiliary hosts that don't use `AddLabWeb` (the gateway, the legacy monolith and the fakes) still answer an unexpected exception with the framework's default title. The hardened containers reach the live server with the next deploy, which runs the same container check there. How long `make lab` takes on a laptop: CI pulls the service images by digest, while your first run builds them, and no browser opens in CI. A seed that died halfway, an unconfirmed e-mail and a rerun inside the projection lag are proven against fake services, not the real stack |
| Open banking, PSP, KYC | Provider contract suite runs against the simulators | Plaid-style, Stripe-style and KYC adapters | Sandbox adapters never ran, they need your keys |
| Performance and scale | A reproducible load script and one local run: reads, deposits and transfers at stepped concurrency, with and without the limiter. Numbers, saturation points and caveats in [docs/CARGA.md](docs/CARGA.md) | | Capacity. The run is one machine, one node, Docker, 10 s steps, one execution per mode. Multi-node behaviour and production load were not measured |
| Compliance | | | The lab shows the shape of controls, not a certification |

In the reference run, [CI run 49742338893](https://github.com/hengtan/event-sourcing-lab/actions/runs/49742338893) from 16 December 2026, 4,302 test executions passed, 334 were skipped and none failed, counting every CI step that reports tests one by one; the [requirements](docs-site/translations/en/requisitos.md#the-reference-run) break that run down by step, and most skips are tests that need infrastructure and pass in an integration job of the same run. One Accounts integration test failed once in a parallel run, then passed on its own and on repeat. We don't know why yet, and it's listed here on purpose.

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
make lab
```

That one command takes a fresh clone to a running, seeded lab with the console open. It writes `.env` with fresh secrets (`make bootstrap`), checks your tools and those secrets (`make doctor`), starts the infrastructure and every service the console calls, seeds three demo banks, starts the console in the background, signs each of the three demo customers in through it and opens http://localhost:5173. Sign in as `ana@uk.demo.test`, `bruno@us.demo.test` or `carla@br.demo.test` with the password `demo-password-123`. Running it again is safe: it never replaces a secret you already have, writes nothing for a customer whose five entries are already in the ledger, finishes a seed an earlier run left halfway, and reuses a console that's already running. `make lab-stop` stops the console and `make down` stops the containers. The [CI pipeline](docs/en/CI-PIPELINE.md#onboarding-in-one-command) runs it on a fresh checkout on every push and records how long it takes.

If you'd rather go step by step, the money lifecycle demo needs a smaller stack:

```bash
make bootstrap        # .env with every required secret; an existing value is never replaced
make up-agents        # EventStoreDB, Postgres, FakeBank, Ledger, AgentTools
make demo-product     # fund, term deposit, card payment, reconcile, agent read
make web              # the console at http://localhost:5173
make test
```

Open the console through `localhost`, not `127.0.0.1`, because CORS is pinned to it. If you'd rather not run anything, the public demo is at https://lab.mocktstudio.com (see [Demo](docs/en/DEMO.md), part C).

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

*Figure: the public lab at lab.mocktstudio.com runs a reduced stack behind Caddy, with only the edge exposed. Compose, k3s and Azure are the other targets, and Azure hasn't been verified.*

## Documentation index

EN means the document exists in English. PT means the original is in Portuguese, and where there's an English version in `docs/en/` it's linked next to it.

### Architecture

| Document | What it covers |
|---|---|
| [Architecture](docs/en/ARCHITECTURE.md) ([PT](docs/ARQUITETURA.md)) | The big picture: writes, reads, projections, sagas and the outbox |
| [Concepts](docs/CONCEITOS.md) (PT) | The ideas behind event sourcing, CQRS and sagas, in plain steps |
| [Orchestration vs choreography](docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md) ([PT](docs/ORQUESTRACAO-VS-COREOGRAFIA.md)) | Two ways to run a saga, compared with evidence |
| [Hardening](docs/HARDENING.md) (PT) | Event versioning, personal-data shredding, dead letter, correlation id |
| [Event replay against approved files](docs/en/EVENT-REPLAY.md) ([PT](docs/REPLAY-DE-EVENTOS.md)) | A recorded, anonymized corpus of 88 events and 29 journals replayed through every projector, aggregate fold and upcaster in CI, compared with golden files |
| [Event versioning with money in minor units](docs/en/EVENT-VERSIONING.md) ([PT](docs/VERSIONAMENTO-DE-EVENTOS.md)) | Accounts money events as `long` plus currency, an upcaster that takes the currency from the stream's opening event and fails closed when an old amount has no exact conversion |
| [Fail closed](docs/en/FAIL-CLOSED.md) ([PT](docs/FALHA-FECHADA.md)) | Every place where a bank, provider or network response is mapped, what an uncertain response does now, and how ledger sums reject a 64-bit overflow |
| [Cache stampede](docs/en/CACHE-STAMPEDE.md) ([PT](docs/CACHE-STAMPEDE.md)) | Every cache-aside read, how concurrent misses for one key share a single load per process, and how jittered TTLs keep keys written together from expiring together |
| [Isolation levels](docs/en/ISOLATION-LEVELS.md) ([PT](docs/NIVEIS-DE-ISOLAMENTO.md)) | Lost update, write skew, non-repeatable reads and the last ticket sold twice reproduced on Postgres, the fix for each, and how the ledger and fund holds keep their guarantees under concurrent transactions |
| [Concurrency and parallelism](docs/en/CONCURRENCY-AND-PARALLELISM.md) ([PT](docs/CONCORRENCIA-E-PARALELISMO.md)) | I/O bound versus CPU bound in real code: the FX quote that waits on three providers together and the gate that caps how many Argon2id hashes Identity runs at once |
| [Code organization findings](docs/ORGANIZACAO-DO-CODIGO.md) (PT) | A read-only audit of how the repository is laid out |

### Money and ledger

| Document | What it covers |
|---|---|
| [Ledger](docs/en/LEDGER.md) ([PT](docs/LEDGER.md)) | The Postgres double-entry ledger, the source of truth for money, deposits and cards |
| [Tenant sharding](docs/en/TENANT-SHARDING.md) ([PT](docs/SHARDING-POR-TENANT.md)) | A consistent hash ring with an override directory for large tenants, and an online move between shards with a short freeze and a checksum check |
| [Razao (older derived journal)](docs/RAZAO.md) (PT) | The earlier projection of account events, kept for reference. Not the source of truth |
| [Saga of a transfer and checkout](docs/en/SAGA-CHECKOUT.md) ([PT](docs/SAGA-CHECKOUT.md)) | Compensation, the pivot and the six-service checkout |
| [Simulated bank](docs/BANCO-SIMULADO.md) (PT), [Card network](docs/CARTOES-REDE.md) (PT), [Providers](docs/en/PROVIDERS.md) ([PT](docs/PROVEDORES.md)) | The ports and what simulates them |

### Messaging

| Document | What it covers |
|---|---|
| [Dual write and outbox](docs/en/DUAL-WRITE.md) ([PT](docs/DUAL-WRITE.md)) | Why two writes are dangerous and how the outbox fixes it |
| [Leader election](docs/en/LEADER-ELECTION.md) ([PT](docs/ELEICAO-DE-LIDER.md)) | How replicas pick one projection leader through a Postgres lease, and how a fencing token keeps a paused former leader from moving a checkpoint |
| [Messaging](docs/MENSAGERIA.md) (PT), [Kafka lag](docs/LAG-KAFKA.md) (PT) | Brokers, inbox, dead letter, consumer lag |

### Security and auth

| Document | What it covers |
|---|---|
| [Auth and security summary](docs/en/AUTH-AND-SECURITY.md) | English map and summary of the four documents below |
| [Authentication](docs/AUTENTICACAO.md), [Identity security](docs/SEGURANCA-IDENTIDADE.md) (includes sign-up and e-mail confirmation), [BFF](docs/BFF.md), [Web security](docs/SEGURANCA-WEB.md) (PT) | Tokens, sessions, cookie-only browser, CSRF, refresh, what is not proven |
| [Multi-tenancy](docs/en/MULTITENANCY.md) ([PT](docs/MULTITENANCY.md)) | Tenant from the token, roles, Keycloak, the limits |
| [PCI scope](docs/en/PCI-SCOPE.md) ([PT](docs/ESCOPO-PCI.md)) | Why no card number, security code or track data gets in, and the tests that scan the card flow for it |
| [Agents](docs/AGENTES.md), [Review rules](docs/REVIEW-RULES.md), [AGENTS.md](AGENTS.md) | Agent tooling, MCP, audit, rules for AI-written code |

### Realtime and read path

| Document | What it covers |
|---|---|
| [Realtime](docs/en/REALTIME.md) ([PT](docs/TEMPO-REAL.md)) | Server-Sent Events streams, resume, fallback, limits (the long section that used to live here) |
| [Hot read cache](docs/CACHE-QUENTE.md) (PT) | Redis and in-memory cache, consistency rule |
| [Statement export](docs/en/STATEMENT-EXPORT.md) ([PT](docs/EXPORTACAO-EXTRATO.md)) | Asynchronous CSV export to MinIO, durable jobs, pre-signed URLs, retention |
| [Resumable KYC upload](docs/en/KYC-UPLOAD.md) ([PT](docs/UPLOAD-KYC.md)) | Pre-signed multipart upload straight to MinIO, resume by listing parts, per-customer quota, fail-closed scan state machine |
| [Hot accounts](docs/en/HOT-ACCOUNT.md) ([PT](docs/CONTA-QUENTE.md)) | Sub-balance shards for an account under a burst of credits, sweep, conservation checks, before and after numbers |

### Operations and delivery

| Document | What it covers |
|---|---|
| [Delivery](docs/ENTREGA.md), [Deploy of the public lab](docs/DEPLOY.md), [Operations](docs/OPERACOES.md) (PT) | Images, k3s, the public VPS, runbooks |
| [Scaling consumers on Kafka lag](docs/en/KEDA-SCALING.md) ([PT](docs/ESCALA-KEDA.md)) | KEDA on the local k3s, replica ceiling at the partition count, a live run going from 1 to 6 replicas and back, offline validation in CI |
| [SLOs](docs/SLO.md), [Observability](docs/OBSERVABILIDADE.md) (PT), [Alerting and logs](docs/en/ALERTING-AND-LOGS.md) | Burn-rate alerts, traces, metrics, Alertmanager routing, Loki logs by correlation id |
| [Load test](docs/CARGA.md), [Limits and degradation](docs/LIMITES-E-DEGRADACAO.md) (PT) | One local run with caveats, 429 and 503 contract |
| [Roadmap](docs/ROADMAP.md) (history), [Product roadmap](docs/ROADMAP-PRODUTO.md) (PT) | Phases 0 to 11 and 12 to 22 |

### Product and demo

| Document | What it covers |
|---|---|
| [Demo](docs/en/DEMO.md), [Ten-minute demo](docs/DEMO-EN.md) ([PT](docs/DEMO.md)) | Scripts, failure drills, the public lab |
| [Error codes](docs/en/ERROR-CODES.md) ([PT](docs/CODIGOS-DE-ERRO.md)) | Every stable error code the services answer, generated from the source and checked in CI |
| [Front contract](docs/FRONT-CONTRACT.md), [Front design](docs/FRONT-DESIGN.md), [Design](docs/DESIGN.md), [Design references](docs/DESIGN-REFERENCES.md) (PT) | OpenAPI, typed client, screens |
| [Visual documentation](docs/DOCUMENTACAO-VISUAL.md) (PT) | The diagrams in two languages and how to regenerate them |

### Glossary

| Document | What it covers |
|---|---|
| [Glossary PT/EN](docs/en/GLOSSARY.md) | Every term, with a plain explanation in both languages |

Sign-up with e-mail confirmation is covered in [Identity security](docs/SEGURANCA-IDENTIDADE.md#5-confirmação-de-e-mail) and [AUTH-AND-SECURITY](docs/en/AUTH-AND-SECURITY.md), and the realtime streams in [Realtime](docs/en/REALTIME.md). Their diagrams are [e-mail confirmation](docs/imagens/diagramas/email-confirmation.png), [Server-Sent Events](docs/imagens/diagramas/realtime-sse.png) and [deployment](docs/imagens/diagramas/deployment.png).

Every diagram exists in English and in Portuguese (`.pt.png`). The claims on this page were last audited against the code on 11 December 2026.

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

Architecture tests pin the dependency rules: the domain knows nothing about infrastructure, building blocks know nothing about services, and contracts depend on nothing at all.

Engineering by MocktStudio.
