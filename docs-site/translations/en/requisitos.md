# Requirements: functional, non-functional and scope

This is the document a system design opens with: what the system does, at what quality, what is left out and what comes next. Every requirement points to the file that proves it. Every number has a source in the repository or is marked as a **target** (a reasonable goal for a small fintech, not a measurement) or an **estimate** (an order of magnitude calculation, not a measurement).

> **How to read it.** "Today" is what exists and was measured or tested, with the file that proves it. "Target" is a goal, never a claim. "Evolution" is the path from one to the other, and its items are in the backlog of section 5. Where something was not measured, it says "not measured".

## 1. Context and problem

The lab is an event-sourced, multi-tenant banking core on .NET 9. It exists to study and demonstrate, with tests, the hard parts of a system that moves money: concurrent writes without losing an event, transfers between accounts without a double debit, bookkeeping that always balances, reconciliation with a bank that fails, and isolation between institutional customers.

| Piece | What it does | Where |
|---|---|---|
| Accounts | Event-sourced accounts in EventStoreDB, the balance as a sum of events, projections in MongoDB | `src/Services/Accounts` |
| Transfers | Transfers between accounts through an orchestrated saga, with compensation and state in Postgres | `src/Services/Transfers` |
| Ledger | Double-entry ledger in Postgres, wallets, term deposits, cards, payouts and reconciliation | `src/Services/Ledger`, [LEDGER.md](en/LEDGER.md) |
| FakeBank | A fake core bank with programmable faults and signed webhooks | `src/Services/FakeBank` |
| Identity | Sign-up with e-mail confirmation, login, rotating refresh, TOTP, tenant in the token | `src/Services/Identity` |
| BFF | Cookie session for the console, tokens kept server side, `/api/{service}` proxy, CSRF | `src/Services/Bff` |
| Checkout | Six services in choreography over Kafka, with outbox and inbox | `src/Services/Checkout` |
| AgentTools | Read-only MCP server over the ledger, with a hash-chained audit log | `src/Services/AgentTools` |

**Who uses it.**

| Actor | What they need | How they get in |
|---|---|---|
| Customer | See balance and statement, deposit, withdraw, transfer, follow it in real time | Web console through the BFF (cookie), or a Bearer token on the API |
| Operator | Reconciliation queue, items with an owner and a deadline, the tenant's trial balance | Console with the `operator` role, or the API |
| Integrator | Stable contracts, idempotency, errors with a code, signed webhooks | The eleven contracts in `contracts/openapi/` and the generated TypeScript client |
| Partner bank (tenant) | Its own currency, time zone, language and limits, without seeing another tenant | The `tenant` claim in the token, catalog in `Lab.Tenancy` |
| AI agent | Read balance, statement and reconciliation without being able to write | A scoped agent token, on `POST /mcp` |

## 2. Functional requirements

Each requirement comes from the contracts in `contracts/openapi/*.json`, the code of the services and the tests. Nothing here is a planned feature; planned work is in section 5.

| Id | Actor | Behaviour | Acceptance criteria | Evidence |
|---|---|---|---|---|
| RF-01 | Customer | Sign up and confirm the e-mail before signing in (`POST /customers`, `POST /customers/confirm`, `POST /customers/confirmation`) | Sign-up answers the same 202 for a new, a pending and an existing e-mail. Signing in before confirming looks like an unknown e-mail. The confirmation token is single use | `tests/Integration/Lab.Identity.IntegrationTests/EmailConfirmationHttpTests.cs` |
| RF-02 | Customer | Sign in, refresh and sign out (`POST /sessions`, `POST /sessions/refresh`, `DELETE /sessions/current`), with a TOTP second factor (`POST /me/totp`, `POST /me/totp/confirm`) | Five-minute access token. Rotating refresh: reusing a spent refresh token revokes the family. Concurrent refreshes have one winner | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs`, `tests/Unit/Lab.Identity.Tests/IdentityTests.cs` |
| RF-03 | Customer (browser) | Cookie session in the BFF (`POST`, `GET` and `DELETE /bff/session`) and the `/api/{service}` proxy | The login body never carries a token. A write without the CSRF header and an allowed origin is refused. Logout kills the old cookie | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs`, `tests/Integration/Lab.Bff.IntegrationTests/CsrfTests.cs` |
| RF-04 | Customer | Open and list accounts (`POST /accounts`, `GET /accounts`) | The currency must be the tenant's (422 `account.currency_not_allowed`). An account of another tenant answers the same 404 as a missing one | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs`, `tests/Integration/Lab.Accounts.IntegrationTests/TenantIsolationTests.cs` |
| RF-05 | Customer | Deposit, withdraw and buy by card (`POST /accounts/{id}/deposits`, `/withdrawals`, `/card-purchases`) | A withdrawal above the balance answers 422 with problem details. Repeating with the same `Idempotency-Key` does not repeat the effect. The same key with another body answers 422 | `AccountsApiTests.cs` (`Overdraft_is_422_with_a_problem_document`, `Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect`) |
| RF-06 | Customer | Read balance, statement, monthly spending, balance at a date and journal (`GET /accounts/{id}`, `/statement`, `/spending/{month}`, `/balance-at`, `/journal`, `/ledger`) | Everything is read from the events. Statement and journal carry counterparty, event type and correlation with the same stable id. On the public demo, the balance matched the sum of the statement lines and `balance-at` matched the sum up to that instant, for all eight accounts | `AccountsApiTests.cs` (`Statement_spending_and_time_travel_are_served`), `tests/Unit/Lab.Accounts.Tests/StatementTraceabilityTests.cs`, [DEPLOY.md](DEPLOY.md) |
| RF-07 | Customer | Follow balance and transfer in real time (`GET /accounts/{id}/stream`, `GET /transfers/{id}/stream`) | The current state arrives first, then each change with the revision as the id. Reconnect with `Last-Event-ID`. A cap of streams per customer with 429, and the console falls back to polling | `tests/Integration/Lab.Accounts.IntegrationTests/AccountStreamTests.cs`, `tests/Integration/Lab.Transfers.IntegrationTests/TransferStreamTests.cs` |
| RF-08 | Customer | Transfer between accounts (`POST /transfers`, `GET /transfers/{id}`) | Debit at the source and credit at the destination. Insufficient funds is refused at the first step. A missing destination compensates the debit. Restarting the service mid-saga does not debit twice | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs`, `tests/Unit/Lab.Transfers.Tests/TransferSagaTests.cs` |
| RF-09 | Bank and customer | Fund a wallet (`POST /wallets/fund`, bank only), read a wallet and its statement (`GET /wallets/{customerId}/{currency}`, `/statement`) | A customer cannot credit their own wallet or read another's. A resource of another bank answers 404 | `tests/Integration/Lab.Ledger.IntegrationTests/LedgerApiTests.cs` |
| RF-10 | Operator | Read the tenant's trial balance (`GET /ledger/trial-balance`) | Staff only. The sum of every posting is zero | `LedgerApiTests.cs` (`The_trial_balance_is_staff_only_and_balanced`), `tests/Unit/Lab.Ledger.Tests/LedgerPropertyTests.cs` |
| RF-11 | Customer | Term deposit (`POST /deposits`, `/{id}/advance`, `/{id}/redeem`, `/{id}/cancel`) | A state machine from funding to redemption, with the merchant reward paid upfront. Every transition is a balanced journal | `LedgerApiTests.cs` (`A_deposit_runs_from_fund_to_redeem_over_http`), `tests/Unit/Lab.Ledger.Tests/DepositTests.cs` |
| RF-12 | Customer, card network | Card payment (`POST /card-payments`, `/{id}/capture`, `/settle`, `/reverse`, `/refund`) | Authorizing reserves without spending. Only the bank or the network capture, settle and refund. The settled amount may differ from the authorized one and the ledger still balances | `LedgerApiTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardNetworkTests.cs` |
| RF-13 | Customer, bank | Payout out of the platform and the bank webhook (`POST /payouts`, `/{id}/advance`, `/webhooks/bank`) | With every bank fault on, no money vanishes and none is paid twice. A webhook without a valid signature is refused | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs`, `tests/Unit/Lab.Ledger.Tests/PayoutTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs` |
| RF-14 | Operator | Reconcile with the bank and work the queue (`POST /ops/reconciliations`, `GET /ops/items`, `/assign`, `/resolve`, `GET /ops/summary`) | A lost webhook becomes an item, gets an owner and closes on its own when it arrives. A bank that is down answers 503 and opens no item | `tests/Integration/Lab.Ledger.IntegrationTests/ReconciliationApiTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/OpsInfraTests.cs`, `clients/web/e2e/operations.spec.ts` |
| RF-15 | Customer | Place a checkout order (`POST /orders`, `GET /orders/{id}` and the stock, payment, invoice, notification and antifraud reads) | The happy flow reaches a completed order. Out of stock cancels without charging. A declined payment compensates the reservation. Two orders racing for the last unit: only one completes | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` |
| RF-16 | Customer | Erase personal data (`DELETE /customers/{customerId}/personal-data`) | The e-mail becomes unreadable in the topic, the tables and the API, because the customer's key is destroyed | `CheckoutChoreographyTests.cs` (`Erasing_a_customer_makes_the_email_unreadable_in_the_topic_the_tables_and_the_api`), `tests/Integration/Lab.Messaging.IntegrationTests/PersonalDataTests.cs` |
| RF-17 | AI agent, staff | Read the ledger over MCP (`POST /mcp`), issue an agent token (`POST /agent-tokens`) and read the audit log (`GET /agent-audit`) | The tools only issue GET. An agent without the scope is refused before the ledger is called. An agent of another tenant does not see this tenant's money. Every call is in the audit log | `tests/Integration/Lab.AgentTools.IntegrationTests/AgentToolsApiTests.cs`, `tests/Unit/Lab.AgentTools.Tests/AuditAndTokenTests.cs` |
| RF-18 | Staff, customer | Read the tenant settings and the list of banks (`GET /tenants/{id}/settings`, `GET /banks`) | Settings are staff only (401 without a token, 403 for a customer) | `tests/Integration/Lab.Identity.IntegrationTests/KeycloakStaffTests.cs` (skips without Keycloak), [MULTITENANCY.md](en/MULTITENANCY.md) |
| RF-19 | Platform operator | Rebuild a projection and reconcile accounts with the stream (`POST /admin/projections/{name}/rebuild`, `GET /admin/reconciliation`) | Without a configured admin key, the endpoint is off | `AccountsApiTests.cs` (`Admin_rebuild_is_disabled_without_a_configured_key`) |
| RF-20 | Customer, operator | Use the web console in pt-BR and en, with navigation by role | Account, transfer and operations flows pass end to end with axe | `clients/web/e2e/console.spec.ts`, `clients/web/e2e/operations.spec.ts` |
| RF-21 | Platform | KYC and KYB onboarding as a state machine behind a port | Approved, rejected and pending outcomes, with manual review. No HTTP endpoint: it exists as a library and tests | `tests/Unit/Lab.Providers.Tests/OnboardingTests.cs` |

Known differences between contract and code are in `docs-site/CONTRACT-FINDINGS.md` (for example, `GET /tenants/{id}/settings` does not check the operator's tenant, and the stock, payment, invoice, notification and antifraud reads require no token). They also appear as debt in section 5.

## 3. Non-functional requirements

The "Today" numbers that come from the load test were measured **once, on a local machine, one node, Docker, with the generator on the same machine** ([CARGA.md](CARGA.md)). They are for finding bottlenecks and comparing before and after, not for predicting production.

### 3.1 Volume, latency and availability

| Id | Topic | Today (measured, with source) | Target (a goal, not measured) | Evolution |
|---|---|---|---|---|
| RNF-01 | Read volume | `GET /accounts/{id}` with a cache hit: about 5,250 req/s with 128 clients (about 315 thousand per minute), with no errors. It is not known whether the bottleneck was the service or the generator ([CARGA.md](CARGA.md)) | Demand estimate: 100 thousand active customers, 20 reads per customer per day, gives about 23 req/s on average; a peak of 10 times the average, about 230 req/s (about 14 thousand per minute). Target: handle 3 times that peak, about 700 req/s, with p95 under 300 ms | Measure on several nodes with a separate generator; split reads from writes by replica; shared cache (Redis already exists) |
| RNF-02 | Write volume | Deposits saturate near 575 req/s (about 34 thousand per minute). `POST /transfers` accepts about 750 req/s (758 at the best step) | Estimate: 1 transfer and 2 account writes per customer per day, about 3.5 writes/s on average; a payroll day estimated at 50 times, about 175/s. Target: 500 writes/s sustained with p95 under 500 ms | Profile the write path (not done); stream partitioning; a cell for a large tenant (backlog) |
| RNF-03 | End-to-end saga throughput | Before: a serial runner, about 30 sagas/s (30.56) against 758 accepts/s, a backlog of minutes. After the fix (32 in parallel and an admission cap): 129.6 sagas/s at a small step, the queue drained in 2.8 s ([CARGA.md](CARGA.md)) | Target: p95 of an end-to-end transfer under 5 s at the estimated peak; saga throughput at least the sustained accept throughput | Scale the runner by saga partition and KEDA on lag (backlog); measure the large backlogs again, which were not reproduced |
| RNF-04 | Latency | Read p50 of 1.86 ms with 1 client and 22.42 ms with 128. Deposit p95 of 183 ms with 64 clients. Transfer accept p95 of 151 ms with 64. In-process read: Redis p50 of 0.28 to 0.30 ms, Mongo 0.96 to 1.13 ms ([CACHE-QUENTE.md](CACHE-QUENTE.md), `HotReadLatencyTests`) | Lab SLO: 95% of requests under 500 ms over 30 days ([SLO.md](SLO.md)). Product target: read p95 under 300 ms and write p95 under 500 ms, per route | Split the indicator by route (today it looks at the whole server); sampled traces; a recurring load test in CI |
| RNF-05 | Availability and error budget | Lab SLO of 99.5% over 30 days (0.5% budget), burn alerts in two windows (14.4, 6 and 3 times), tested by `make slo-test` with 6 scenarios and once live ([SLO.md](SLO.md)). There are no 30 days of data: Prometheus keeps 2 days. The public demo is one node, with no high availability ([DEPLOY.md](DEPLOY.md)) | Target: 99.9% per month on the money path (about 43 minutes of budget), 99.5% elsewhere. RPO zero for the ledger and the events, RTO under 1 hour | Replicas per service, databases with a synchronous replica, 13 months of metrics retention, real paging |

### 3.2 Data, consistency and retention

| Id | Topic | Today (measured, with source) | Target (a goal, not measured) | Evolution |
|---|---|---|---|---|
| RNF-06 | Consistency | ACID inside a stream (append with expected revision) and inside a ledger journal (one Postgres transaction that sums to zero). Eventual between services, with compensation in the saga, and between EventStoreDB and the Mongo projection ([ARQUITETURA.md](ARQUITETURA.md)). A balance read through the cache is at most 5 s stale; a strong read is `GET /accounts/{id}/ledger`, which reads the stream and returns `version` ([CACHE-QUENTE.md](CACHE-QUENTE.md)) | Target: read-your-writes for whoever wrote, without forcing a read of the stream | `X-Min-Revision` on reads: the response waits for the projection to reach the requested revision, or answers that it has not yet (backlog) |
| RNF-07 | Idempotency | Every write that moves money requires an `Idempotency-Key`, found through the contract marker. Repeating returns the original answer; the same key with another body is 422; a capacity refusal (503) writes nothing and can be repeated. Webhooks are deduplicated by the provider id. Accounts keys live in Mongo with no expiry (`src/BuildingBlocks/Lab.Mongo/MongoIdempotencyStore.cs` creates no TTL index) | Target: the same guarantee on every write, with a declared retention window for the key (for example 30 days) and a contract that matches the code | Fix the `POST /transfers` divergence without a key (debt in section 5); a documented TTL on the keys |
| RNF-08 | Durability and retention | Events and ledger journals only grow, forever (rule in `AGENTS.md`). Projections are disposable and rebuilt from the stream. Metrics: 2 days (`--storage.tsdb.retention.time=2d` in `infra/docker-compose.yml`). Traces: Jaeger memory, gone on restart. Logs: in the container; on the VPS, 3 files of 10 MB per service (`deploy/vps/docker-compose.yml`). Kafka: the broker's default retention, not configured in the repository. Revoked tokens: until the token expiry plus 30 s, by a TTL index ([SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)). The demo has no backup ([DEPLOY.md](DEPLOY.md)) | Target: events and ledger for at least 5 years (to be confirmed against each country's regulator rule), a daily backup with a tested restore, logs 30 days hot and 1 year cold, traces 7 days, metrics 13 months | Backup and a rehearsed restore; cold storage for logs; a retention policy per kind of data; the backup must respect erasure by key ([HARDENING.md](HARDENING.md)) |
| RNF-09 | Data stores and why | EventStoreDB for the account events (a stream per aggregate, expected revision, subscription). MongoDB for projections and read documents, identity and revocation. Postgres for what needs transactions and constraints: ledger, saga state, outbox, inbox. Kafka for events between services. Redis for the hot cache, BFF sessions and notices between instances | Target: each store with an owner, a reason and a backup plan | Review the reason for each when real load shows up; see the text under the table |
| RNF-10 | Cache and Redis | Hot balance cache with a 5 s TTL, written only when the revision is greater (a Lua script), a 250 ms timeout and a breaker of 3 failures for 5 s; Redis down falls back to Mongo with no error. BFF sessions in Redis fail closed (503) ([CACHE-QUENTE.md](CACHE-QUENTE.md), [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)) | Target: hit rate above 90% on balance reads, Redis with a replica for sessions | A replicated or managed Redis; per-tenant quota in Redis (backlog) |
| RNF-11 | Vector database | It does not exist and is not needed today: no functional requirement asks for similarity search. The agent tools read structured ledger data over GET | Target: adopt it only for a requirement that asks for it (for example semantic search in support) | If it shows up, start with `pgvector` in the Postgres that already exists before a dedicated service |

**SQL or NoSQL, and why.** The ledger is in Postgres because money needs transactions, constraints and relational queries: a journal writes several lines that sum to zero, or none. The account events are in EventStoreDB because the model is a log per aggregate with native optimistic concurrency (expected revision) and a subscription to project from. The projections are in Mongo because they are disposable read documents shaped like the screen, and can be rebuilt. Kafka carries events between services with ordering by key. None of these choices was compared under load with an alternative; they follow the data model, not a benchmark.

### 3.3 Messaging, scale and overload protection

| Id | Topic | Today (measured, with source) | Target (a goal, not measured) | Evolution |
|---|---|---|---|---|
| RNF-12 | Messaging | Outbox in the same transaction as the data, inbox for idempotent consumption, dead letter after `MaxAttempts`, at-least-once delivery. Topics with 6 partitions, replication factor 1, key equal to the aggregate id. The same contract suite runs on Kafka and on the simulated Service Bus ([MENSAGERIA.md](MENSAGERIA.md)) | Target: replication factor 3 with `min.insync.replicas` 2, consumer lag under 10 s at peak | A per-account ordering test with a forced rebalance (backlog); scale the consumers on lag |
| RNF-13 | Load balancing and horizontal scale | One replica of each service (`deploy/k8s/*.yaml` with `replicas: 1`; a one-node VPS). The saga runner runs 32 in parallel per process and checks the version across processes. SSE notifies other instances through Redis. Several nodes were not measured | Target: at least 2 replicas of each stateless service behind a load balancer, with autoscaling | KEDA on Kafka lag (backlog); a shared limiter; a load test on several nodes |
| RNF-14 | Multi-tenancy and noisy neighbor | Application and read model isolation: the tenant from the token on every command, event and query, the same 404 across tenants, isolation tests ([MULTITENANCY.md](en/MULTITENANCY.md)). Shared storage. Against the noisy neighbor today: a cap of 2,000 sagas in flight per tenant (100 on the demo) and a per-caller limit | Target: no tenant consumes more than its quota; a large tenant can move to its own cell without stopping | Per-tenant quota in Redis; a ledger per tenant with a dedicated cell and a migration proven by the ledger sum (backlog) |
| RNF-15 | Rate limiting and quotas | Per caller, sliding window: 600 per minute global and 120 per minute for writes; in Identity, per address: login 10, sign-up 5, refresh 30 per minute. The demo is tighter (login 6, writes 60). The state lives in each instance's memory, so with N replicas the limit is N times larger ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md), [DEPLOY.md](DEPLOY.md)). Measured: the budget is exact per client, 598 of 600 reads and 120 of 120 writes ([CARGA.md](CARGA.md)) | Target: quota per tenant and per plan, shared across replicas, with remaining-quota headers | A shared counter in Redis (backlog); a shared per-e-mail limit (debt) |
| RNF-16 | Overload protection and a virtual waiting room | It exists: 429 with `Retry-After`, a cap on concurrent writes (128 by default, a fast 503 within 1 s), transfer admission (503 above 5,000 sagas in flight) and read degradation ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)). There is no virtual waiting room | Target: at a predictable peak (payroll day, a campaign), absorb the queue at the edge instead of refusing, without losing the order of arrival | See the waiting room design under the table. Design only |

**Virtual waiting room (design only, not built).** It is the entry queue that ticketing sites use for big sales: instead of a 503 for everyone at the peak, the edge puts the excess in a queue and lets it in at a rate the system can take. How it would work here: (1) the BFF measures the admission rate per tenant against a target (for example the sustained saga throughput); (2) above it, the session gets a signed ticket with a position and a short validity, kept in Redis, and the console shows the position; (3) every second the BFF admits the N oldest tickets; (4) the `Idempotency-Key` still holds, so whoever leaves the queue repeats the same intent without duplicating it; (5) service calls and reads never enter the queue. What already exists and would be reused: the 503 with `Retry-After`, the per-tenant cap and the sessions in Redis.

### 3.4 Region, security, operations and cost

| Id | Topic | Today (measured, with source) | Target (a goal, not measured) | Evolution |
|---|---|---|---|---|
| RNF-17 | Geo restriction and data residency | It does not exist. One region, one node on the demo. A tenant has a currency, a time zone and a language, not a region. No "who can access from where" rule | Target: each tenant declares the region of its data and where it accepts access from; data of a UK tenant stays in the UK | A `region` field in the tenant catalog; one cell per region; a country rule at the edge from the CDN country header, with an allow list per tenant, in the style of the region rules of streaming services |
| RNF-18 | Security: authentication and authorization | JWT with a five-minute access token, rotating refresh with reuse detection, TOTP, optional Keycloak through JWKS. Customer, operator, administrator and service roles, plus the tenant. The browser never sees a token (BFF, `__Host-` cookie, `HttpOnly`, `SameSite=Strict`). CSRF by a custom header and an origin list ([SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)) | Target: mandatory MFA for staff, signing key rotation, periodic access review | Key rotation and federation in Keycloak; close the authorization differences in `CONTRACT-FINDINGS.md` |
| RNF-19 | Secrets and audit | Secrets only through environment variables; a scan for 14 patterns in the pre-commit hook and in CI (`scripts/secret-scan.sh`). The agent audit log is a hash chain that detects changed, removed and reordered entries. Operations items keep their history. No e-mail, document, token or balance in a log or a trace | Target: a secret vault with rotation, an audit trail of every staff action, defined retention | A managed vault; staff audit in the same format as the agents' |
| RNF-20 | Observability | Locally: Grafana at http://localhost:3100, Prometheus at http://localhost:9091, Jaeger at http://localhost:16687, with `make up-tracing`. Seven silent-failure alerts and five SLO alerts, versioned in `infra/observability/`. Traces across 6 services in a single trace of 18 spans. No centralized logs, no real paging, and the public demo has no observability ([OBSERVABILIDADE.md](OBSERVABILIDADE.md)) | Target: logs, metrics and traces in one place, with production retention and alerts that reach a person | An OpenTelemetry collector exporting to a managed log and APM platform (of the Datadog or Splunk class) or to Grafana with Loki and Tempo; trace sampling |
| RNF-21 | Compliance shape | Not certified. The lab shows the shape of the controls: a ledger that only grows, erasure by destroying the key (crypto-shredding), personal data kept out of logs and traces, least privilege for agents, a chained audit log ([HARDENING.md](HARDENING.md)) | Target: controls ready for an external audit, not a claimed certification | Map each control to the applicable standard when there is a real product; see the README matrix |
| RNF-22 | Cost | Memory: the demo caps add up to about 2.8 GB and the usage measured right after the deploy was about 1 GB ([DEPLOY.md](DEPLOY.md)). Cost in money: not measured. The cost of the Azure design was never calculated | Target: cost per tenant visible and cost per transaction known | A tenant tag on resources; cost per cell; measure before deciding on replicas |

## 4. Scope

**In scope.** The functional requirements of section 2: event-sourced accounts, transfers by saga, a double-entry ledger, term deposits, cards, payouts, reconciliation and the operations queue, checkout by choreography, identity with the BFF, multi-tenancy and read-only agent tools.

**Out of scope.** A real bank and real settlement, a real card network and scheme certification, real KYC, regulatory approval and strong customer authentication, high availability, several nodes, several regions, password recovery, a deployed cloud.

**Assumptions and constraints.**

- One region and one node of each thing. The public demo is a single VPS, with part of the stack ([DEPLOY.md](DEPLOY.md)).
- Everything external is simulated behind ports: FakeBank, the card network, Service Bus, KYC and the Plaid-style and Stripe-style adapters.
- The numbers come from a local machine, one run per mode ([CARGA.md](CARGA.md)).
- What is proven, simulated and not proven is the README matrix, which this document does not contradict: [README.md](../README.md).

## 5. Backlog and evolution roadmap

Effort: S (a few days), M (about a week), L (more than a week), on the same scale as [ROADMAP-PRODUTO.md](ROADMAP-PRODUTO.md). State: **built**, **partially** or **design only**.

| Order | Item | Requirement it moves | Effort | State |
|---|---|---|---|---|
| 1 | A `Money` value object in minor units, with an ISO 4217 currency and checked arithmetic ([MONEY.md](en/MONEY.md)) | RNF-06, RNF-07 | M | Partially: built and applied at the edges of Accounts, Transfers and Ledger; Accounts still uses `decimal` in the API, the events, the projections and Kafka |
| 2 | Per-tenant quota in Redis, shared across replicas | RNF-14, RNF-15 | M | Design only |
| 3 | Bank provider per tenant (pick the `IBankingProvider` adapter by tenant) ([PROVIDERS.md](en/PROVIDERS.md)) | RNF-14, RF-13 | M | Partially: built and tested (a per-tenant route that fails closed, two adapters, a client, breaker and bulkhead per provider, a webhook per provider, the port contract on both adapters); the demo and the containers still run one bank, with no per-provider metrics and no real bank |
| 4 | Ledger honoring the tenant catalog (currency, limits and rules from `TenantCatalog`) | RNF-14, RF-09 | M | Design only |
| 5 | Bicep compiled in CI (`deploy/azure/main.bicep` was never compiled) | RNF-13 | S | Design only |
| 6 | A ledger per tenant with a dedicated cell for a large tenant, and a migration proven by the ledger sum (noisy neighbor) | RNF-14 | L | Design only |
| 7 | A hot account with reconciled sub-accounts, to spread the contention of a very busy account | RNF-02, RNF-06 | L | Design only |
| 8 | Fund holds with a durable expiry | RF-12, RNF-08 | M | Design only |
| 9 | A per-tenant event feed, `/v1/events?after=cursor` | RNF-12, RNF-14 | M | Design only |
| 10 | KEDA scaling on Kafka lag | RNF-03, RNF-13 | M | Design only |
| 11 | A per-account ordering test plus a rebalance drill | RNF-12 | M | Partially (ordering by key is in the broker contract; the rebalance was never drilled) |
| 12 | Read-your-writes with `X-Min-Revision` | RNF-06 | M | Design only (`version` already comes in the response) |
| 13 | Asynchronous statement export with MinIO | RF-06, RNF-08 | M | Design only |

**Known debts.**

| Debt | Where it is documented | Effort | State |
|---|---|---|---|
| The services of the public demo are published by hand with `scripts/deploy-vps.sh`; no pipeline takes a service change to the VPS, so the demo can fall behind `main` | [DEPLOY.md](DEPLOY.md) | M | Partially |
| `POST /transfers` without an `Idempotency-Key` answers 401 (authentication runs first) instead of the header error the contract declares | `docs-site/CONTRACT-FINDINGS.md` | S | Partially |
| The cap of e-mails per address is per process and in memory; with N replicas it is N times larger | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | S | Partially |
| Pending accounts never expire; nothing cleans up the never-confirmed ones | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | S | Design only |

## What this document does not prove

- The targets and the demand estimates were not measured. They are goals to guide the evolution.
- The "Today" numbers come from one local run, one node, with no repetition. None of them is production capacity.
- No backlog item marked "design only" has code or tests.
