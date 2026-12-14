# Requirements: from the problem to the roadmap

This page walks through the system design the way a good architecture conversation goes: the problem and the requirements first, then the back-of-the-envelope numbers, the high-level design, the hard parts and, last, the bottlenecks and the way forward. Every requirement links to the file that proves it, and every number either has a source in the repository or shows up as a **target**, a reasonable goal for a small fintech, or an **estimate**, an order-of-magnitude calculation. Neither one is a measurement.

When the text says "today", it means something that exists and was measured or tested, with the file that proves it. When it says "target", it means a goal, never a claim, and the path between the two lives in the backlog in step 5. Where something was not measured, the text says "not measured".

## Step 1: understand the problem and set the requirements

The lab is an event-sourced, multi-tenant banking core on .NET 9. It exists to study and demonstrate, with tests, the hard parts of a system that moves money: concurrent writes without losing an event, transfers between accounts without a double debit, bookkeeping that always balances, reconciliation with a bank that fails, and isolation between institutional customers.

### Who uses it

| Actor | What they need | How they get in |
|---|---|---|
| Customer | See balance and statement, deposit, withdraw, transfer, follow it in real time | Web console through the BFF (cookie), or a Bearer token on the API |
| Operator | Reconciliation queue, items with an owner and a deadline, the tenant's trial balance | Console with the `operator` role, or the API |
| Integrator | Stable contracts, idempotency, errors with a code, signed webhooks | The eleven contracts in `contracts/openapi/` and the generated TypeScript client |
| Partner bank (tenant) | Its own currency, time zone, language and limits, without seeing another tenant | The `tenant` claim in the token, catalog in `Lab.Tenancy` |
| AI agent | Read balance, statement and reconciliation without being able to write | A scoped agent token, on `POST /mcp` |

### Functional requirements

Everything in this box comes from the contracts in `contracts/openapi/*.json`, the code of the services and the tests, which means it already exists. Anything still planned lives in step 5.

> **FUNCTIONAL REQUIREMENTS**
>
> 1. **Sign-up with e-mail confirmation:** Customers create their login and can only sign in after they confirm their e-mail.
> 2. **Sign-in with a second factor:** Customers sign in, refresh and sign out, and can protect their access with TOTP.
> 3. **Browser session through the BFF:** The web console works with a cookie session and never receives a token.
> 4. **Accounts in the tenant's currency:** Customers open and list accounts, always in a currency their tenant allows.
> 5. **Deposits, withdrawals and card purchases:** Customers move money in and out, and repeating the same operation never repeats its effect.
> 6. **Balance, statement and time travel:** Customers read their balance, statement, monthly spending and the balance at any date, all of it read from the events.
> 7. **Real-time updates:** Customers watch the balance and a transfer change as it happens, without reloading the page.
> 8. **Transfers between accounts:** Customers send money to another account, and no failure along the way debits them twice.
> 9. **Wallets:** The bank funds a customer's wallet, and the customer reads that wallet and its statement.
> 10. **Tenant trial balance:** Operators read their tenant's trial balance, which always sums to zero.
> 11. **Term deposits:** Customers fund, follow, redeem or cancel a term deposit.
> 12. **Cards and fund holds:** The card network authorizes, captures, settles and refunds payments, a capture and a reverse racing for the same payment have exactly one winner, and a fund hold expires on its own at the deadline.
> 13. **Payouts and the bank webhook:** Money leaves for the bank and the confirmation comes back through a signed webhook, without vanishing or being paid twice.
> 14. **Reconciliation and the ops queue:** Operators reconcile with the bank and work a queue of items with an owner and a deadline.
> 15. **Checkout orders:** Customers place an order that goes through stock, payment, invoice, notification and antifraud.
> 16. **Personal data erasure:** Customers ask to erase their data, and the e-mail becomes unreadable everywhere.
> 17. **Ledger reads for AI agents:** An agent reads balances and reconciliation over MCP without being able to write, and every call is audited.
> 18. **Tenant settings:** Staff read their own tenant's settings, and customers read the list of banks.
> 19. **Admin tools:** The platform operator rebuilds a projection and checks the accounts against the stream.
> 20. **Bilingual console:** Customers and operators use the console in pt-BR and English, with navigation by role.
> 21. **KYC and KYB onboarding:** The platform runs person and business verification as a state machine behind a port.

#### How we prove the functional requirements

Each row uses the same number as the box. The middle column says what the test demands for the requirement to hold.

| # | Endpoints | What must hold | Where it is proven |
|---|---|---|---|
| 1 | `POST /customers`, `POST /customers/confirm`, `POST /customers/confirmation` | Sign-up answers the same 202 for a new, a pending and an existing e-mail. Signing in before confirming looks like an unknown e-mail. The confirmation token is single use | `tests/Integration/Lab.Identity.IntegrationTests/EmailConfirmationHttpTests.cs` |
| 2 | `POST /sessions`, `POST /sessions/refresh`, `DELETE /sessions/current`, `POST /me/totp`, `POST /me/totp/confirm` | Five-minute access token. Rotating refresh: reusing a spent refresh token revokes the family. Concurrent refreshes have one winner | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs`, `tests/Unit/Lab.Identity.Tests/IdentityTests.cs`, `tests/Unit/Lab.Identity.Tests/PasswordHashingTests.cs` |
| 3 | `POST`, `GET` and `DELETE /bff/session`, the `/api/{service}` proxy | The login body never carries a token. A write without the CSRF header and an allowed origin is refused. Logout kills the old cookie | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs`, `tests/Integration/Lab.Bff.IntegrationTests/CsrfTests.cs` |
| 4 | `POST /accounts`, `GET /accounts` | The currency must be the tenant's (422 `account.currency_not_allowed`). An account of another tenant answers the same 404 as a missing one | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs`, `tests/Integration/Lab.Accounts.IntegrationTests/TenantIsolationTests.cs` |
| 5 | `POST /accounts/{id}/deposits`, `/withdrawals`, `/card-purchases` | A withdrawal above the balance answers 422 with problem details. Repeating with the same `Idempotency-Key` does not repeat the effect. The same key with another body answers 422 | `AccountsApiTests.cs` (`Overdraft_is_422_with_a_problem_document`, `Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect`) |
| 6 | `GET /accounts/{id}`, `/statement`, `/statement/search`, `/spending/{month}`, `/balance-at`, `/journal`, `/ledger`, `POST /accounts/{id}/statement-exports`, `GET /statement-exports/{id}` | Everything is read from the events. Statement and journal carry counterparty, event type and correlation with the same stable id. On the public demo, the balance matched the sum of the statement lines and `balance-at` matched the sum up to that instant, for all eight accounts. The statement also comes out as a CSV through an asynchronous job that writes to MinIO and hands out a pre-signed URL; outside Compose there is no object store and the export answers 503 ([STATEMENT-EXPORT.md](en/STATEMENT-EXPORT.md)). Full text search over the statement runs in its own Postgres projection, in the tenant's language, with weights for merchant and reference and a composite GIN on tenant and account; without `Search:ConnectionString` it answers 503, and today it is not wired into Compose or the demo ([STATEMENT-SEARCH.md](en/STATEMENT-SEARCH.md)) | `AccountsApiTests.cs` (`Statement_spending_and_time_travel_are_served`), `tests/Unit/Lab.Accounts.Tests/StatementTraceabilityTests.cs`, `tests/Integration/Lab.Accounts.IntegrationTests/StatementExportTests.cs`, `tests/Integration/Lab.Accounts.IntegrationTests/StatementSearchTests.cs`, [DEPLOY.md](DEPLOY.md) |
| 7 | `GET /accounts/{id}/stream`, `GET /transfers/{id}/stream` | The current state arrives first, then each change with the revision as the id. Reconnect with `Last-Event-ID`. A cap of streams per customer with 429, and the console falls back to polling | `tests/Integration/Lab.Accounts.IntegrationTests/AccountStreamTests.cs`, `tests/Integration/Lab.Transfers.IntegrationTests/TransferStreamTests.cs` |
| 8 | `POST /transfers`, `GET /transfers/{id}` | Debit at the source and credit at the destination. Insufficient funds is refused at the first step. A missing destination compensates the debit. Restarting the service mid-saga does not debit twice | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs`, `tests/Unit/Lab.Transfers.Tests/TransferSagaTests.cs` |
| 9 | `POST /wallets/fund` (bank only), `GET /wallets/{customerId}/{currency}`, `/statement` | A customer cannot credit their own wallet or read another's. A resource of another bank answers 404. A tenant that is unknown or disabled in the catalog gets 403 (`tenant.unknown`, `tenant.disabled`); a currency outside the tenant's list, 422 `tenant.currency_not_allowed` | `tests/Integration/Lab.Ledger.IntegrationTests/LedgerApiTests.cs`, `LedgerTenantCatalogTests.cs` |
| 10 | `GET /ledger/trial-balance` | Staff only. The sum of every posting is zero | `LedgerApiTests.cs` (`The_trial_balance_is_staff_only_and_balanced`), `tests/Unit/Lab.Ledger.Tests/LedgerPropertyTests.cs` |
| 11 | `POST /deposits`, `/{id}/advance`, `/{id}/redeem`, `/{id}/cancel` | A state machine from funding to redemption, with the merchant reward paid upfront. Every transition is a balanced journal | `LedgerApiTests.cs` (`A_deposit_runs_from_fund_to_redeem_over_http`), `tests/Unit/Lab.Ledger.Tests/DepositTests.cs` |
| 12 | `POST /card-payments`, `/{id}/capture`, `/settle`, `/reverse`, `/refund`, `POST /fund-holds`, `/{id}/capture`, `/{id}/release` | Authorizing reserves without spending. Only the bank or the network capture, settle and refund. The settled amount may differ from the authorized one and the ledger still balances. An expired hold goes back to the wallet on its own and can no longer be captured. Capture and reverse of the same payment book under one close reference, `card:{id}:close`, so a race between them has exactly one winner and the loser gets 409 `card.already_closed`, with no money leaked across 300 unit and 300 integration races | `LedgerApiTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardNetworkTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardRaceTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/CardRaceTests.cs`, `tests/Unit/Lab.Ledger.Tests/FundHoldTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/FundHoldTests.cs` |
| 13 | `POST /payouts`, `/{id}/advance`, `/webhooks/bank` | With every bank fault on, no money vanishes and none is paid twice. A webhook without a valid signature is refused. An uncertain answer from the bank (a timeout after sending, an unreadable body, an unknown status, a transfer that isn't ours, a webhook that can't be applied) keeps the money held and opens an item in the ops queue ([FAIL-CLOSED.md](en/FAIL-CLOSED.md)) | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs`, `tests/Unit/Lab.Ledger.Tests/PayoutTests.cs`, `tests/Unit/Lab.Ledger.Tests/FailClosedTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs` |
| 14 | `POST /ops/reconciliations`, `GET /ops/items`, `/assign`, `/resolve`, `GET /ops/summary` | A lost webhook becomes an item, gets an owner and closes on its own when it arrives. A bank that is down answers 503 and opens no item | `tests/Integration/Lab.Ledger.IntegrationTests/ReconciliationApiTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/OpsInfraTests.cs`, `clients/web/e2e/operations.spec.ts` |
| 15 | `POST /orders`, `GET /orders/{id}` and the stock, payment, invoice, notification and antifraud reads | The happy flow reaches a completed order. Out of stock cancels without charging. A declined payment compensates the reservation. Two orders racing for the last unit: only one completes | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` |
| 16 | `DELETE /customers/{customerId}/personal-data` | The e-mail becomes unreadable in the topic, the tables and the API, because the customer's key is destroyed | `CheckoutChoreographyTests.cs` (`Erasing_a_customer_makes_the_email_unreadable_in_the_topic_the_tables_and_the_api`), `tests/Integration/Lab.Messaging.IntegrationTests/PersonalDataTests.cs` |
| 17 | `POST /mcp`, `POST /agent-tokens`, `GET /agent-audit` | The tools only issue GET. An agent without the scope is refused before the ledger is called. An agent of another tenant does not see this tenant's money. Every call is in the audit log | `tests/Integration/Lab.AgentTools.IntegrationTests/AgentToolsApiTests.cs`, `tests/Unit/Lab.AgentTools.Tests/AuditAndTokenTests.cs` |
| 18 | `GET /tenants/{id}/settings`, `GET /banks` | Settings are staff only (401 without a token, 403 for a customer). An operator reads only its own tenant; another tenant answers 404 `tenant.not_found` | `tests/Integration/Lab.Identity.IntegrationTests/KeycloakStaffTests.cs` (skips without Keycloak), `TenantSettingsAccessTests.cs`, [MULTITENANCY.md](en/MULTITENANCY.md) |
| 19 | `POST /admin/projections/{name}/rebuild`, `GET /admin/reconciliation` | Without a configured admin key, the endpoint is off | `AccountsApiTests.cs` (`Admin_rebuild_is_disabled_without_a_configured_key`) |
| 20 | Web console | Account, transfer and operations flows pass end to end with axe | `clients/web/e2e/console.spec.ts`, `clients/web/e2e/operations.spec.ts` |
| 21 | No HTTP endpoint: it exists as a library and tests | Approved, rejected and pending outcomes, with manual review | `tests/Unit/Lab.Providers.Tests/OnboardingTests.cs` |

Known differences between contract and code are in `docs-site/CONTRACT-FINDINGS.md`. For example, the stock, payment, invoice, notification and antifraud reads require no token, which is why they also show up as debt in step 5.

### Non-functional requirements

The "today" numbers that come from the load test were measured **once, on a local machine, one node, Docker, with the generator on the same machine** ([CARGA.md](CARGA.md)). They help you find bottlenecks and compare before and after, not predict production.

> **NON-FUNCTIONAL REQUIREMENTS**
>
> 1. The system must serve balance reads at volume: today we measured **about 5,250 reads/s** with the cache on a local machine, and the target is **about 700 req/s**, three times the estimated peak, with p95 under 300 ms.
> 2. The system must absorb writes on a peak day: today deposits saturate near **575 req/s** and `POST /transfers` accepts about 750 req/s, and the target is **500 writes/s sustained** with p95 under 500 ms.
> 3. The saga has to finish transfers as fast as they are accepted (**END-TO-END THROUGHPUT**): it ran about 30 sagas/s before the fix and **129.6 sagas/s** after it, at a small step, and the target is saga throughput at least equal to the accept rate, with an end-to-end p95 under 5 s at the estimated peak.
> 4. Responses must be fast: today a read has a p50 of **1.86 ms** with 1 client and the lab SLO asks for 95% of requests under 500 ms over 30 days, and the product target is **p95 under 300 ms for reads and 500 ms for writes**, per route.
> 5. The money path must stay up (**AVAILABILITY**): today the lab SLO is 99.5% over 30 days on a single node, and the target is **99.9% per month** on the money path, about 43 minutes of budget, 99.5% elsewhere, **zero RPO** for the ledger and the events and an RTO under 1 hour.
> 6. The system must be **ACID inside a stream and inside a journal** and eventual between services (**CONSISTENCY**), and the target is that whoever wrote can read their own write without being forced to read the stream.
> 7. No write that moves money may take effect twice (**IDEMPOTENCY**): today every such write requires an `Idempotency-Key`, and the target is the same guarantee on every write, with a **declared retention window** for the key (for example 30 days) and a contract that matches the code.
> 8. Events and journals **only grow and are never edited** (**DURABILITY**), but the demo has no backup, and the target is to keep events and the ledger for **at least 5 years** (to be confirmed against each country's regulator rule), with a daily backup and a tested restore, logs 30 days hot and 1 year cold, traces for 7 days and metrics for 13 months.
> 9. Every data store must have **an owner, a reason and a backup plan**: today they are EventStoreDB, MongoDB, Postgres, Kafka and Redis, each with the role explained in step 3.
> 10. The cache must speed things up without lying about the balance: today the TTL is **5 s** and a Redis outage falls back to Mongo with no error, and the target is a **hit rate above 90%** on balance reads, with a replicated Redis for sessions.
> 11. A vector database **does not exist and is not needed today**, because no functional requirement asks for similarity search, and the target is to adopt one only when a requirement asks for it, for example semantic search in support.
> 12. Messages between services must arrive **at least once and without a double effect**, through outbox and inbox, and the target is **replication factor 3** with `min.insync.replicas` 2 and consumer lag under 10 s at peak.
> 13. The system must scale out: today the demo runs **one replica of each service**, and in the local stack the `gateway` profile puts two Accounts replicas behind an L7 gateway. The target is **at least 2 replicas** of each stateless service behind a load balancer, with autoscaling.
> 14. One tenant must not degrade the others (**NOISY NEIGHBOR**): today there is application isolation, a **per-tenant write quota** and a per-tenant saga cap, and the target is that no tenant uses more than its quota and that a large tenant can move to **its own cell without stopping**.
> 15. Every caller and every tenant has a limit (**RATE LIMITING**): today it is **600 requests per minute** overall and 120 writes per caller, plus 3,000 writes per minute per tenant, and the target is a quota per tenant and per plan, shared across replicas, with remaining-quota headers.
> 16. Under overload, the system must refuse fast and say when to retry (**OVERLOAD**): today it answers **429 with `Retry-After`** and a fast 503, and the target is, at a predictable peak, to **absorb the queue at the edge** without losing the order of arrival.
> 17. Each tenant must declare **where its data lives and where it accepts access from** (**DATA RESIDENCY**): today that does not exist, and the target is that data of a UK tenant stays in the UK.
> 18. Only those who prove who they are get in (**AUTHENTICATION**): today there is a **five-minute** access token, a rotating refresh and TOTP, and the target is **mandatory MFA for staff**, signing key rotation and periodic access review.
> 19. No secret lives in the code and every sensitive action leaves a trail (**AUDIT**): today there is a scan for 14 patterns and a hash-chained agent audit log, and the target is a **secret vault with rotation**, an audit trail of every staff action and defined retention.
> 20. Operators need to see what is going on (**OBSERVABILITY**): today there are local metrics, traces and alerts, with no centralized logs, and the target is **logs, metrics and traces in one place**, with production retention and alerts that reach a person.
> 21. The system must show **the shape of the compliance controls** without claiming a certification: today it is not certified, and the target is controls ready for an external audit.
> 22. Cost must be visible: today the demo memory caps add up to **about 2.8 GB** and the cost in money was not measured, and the target is **cost per tenant visible and cost per transaction known**.

#### How we prove the non-functional requirements

The box carries the number that matters and the target. This table keeps the detail of what exists today, with its source, and the way forward for each item.

| # | Topic | What exists today, with source | Evolution |
|---|---|---|---|
| 1 | Read volume | `GET /accounts/{id}` with a cache hit: about 5,250 req/s with 128 clients (about 315 thousand per minute), with no errors. It is not known whether the bottleneck was the service or the generator ([CARGA.md](CARGA.md)). The target comes from the estimate in step 2 | Measure on several nodes with a separate generator; split reads from writes by replica; shared cache (Redis already exists) |
| 2 | Write volume | Deposits saturate near 575 req/s (about 34 thousand per minute). `POST /transfers` accepts about 750 req/s (758 at the best step). The target comes from the estimate in step 2 | Profile the write path (not done); stream partitioning (built only for the hot account, [CONTA-QUENTE.md](CONTA-QUENTE.md)); a cell for a large tenant (built for the ledger journals, no throughput measured per cell) |
| 3 | End-to-end saga throughput | Before: a serial runner, about 30 sagas/s (30.56) against 758 accepts/s, a backlog of minutes. After the fix (32 in parallel and an admission cap): 129.6 sagas/s at a small step, the queue drained in 2.8 s ([CARGA.md](CARGA.md)) | Scale the runner by saga partition (backlog); KEDA on lag already scales two checkout consumers on the local k3s ([ESCALA-KEDA.md](ESCALA-KEDA.md)), but not the runner; measure the large backlogs again, which were not reproduced |
| 4 | Latency | Read p50 of 1.86 ms with 1 client and 22.42 ms with 128. Deposit p95 of 183 ms with 64 clients. Transfer accept p95 of 151 ms with 64. In-process read: Redis p50 of 0.28 to 0.30 ms, Mongo 0.96 to 1.13 ms ([CACHE-QUENTE.md](CACHE-QUENTE.md), `HotReadLatencyTests`). Lab SLO: 95% of requests under 500 ms over 30 days ([SLO.md](SLO.md)) | Split the indicator by route (today it looks at the whole server); sampled traces; a recurring load test in CI |
| 5 | Availability and error budget | Lab SLO of 99.5% over 30 days (0.5% budget), burn alerts in two windows (14.4, 6 and 3 times), tested by `make slo-test` with 6 scenarios and once live ([SLO.md](SLO.md)). There are no 30 days of data: Prometheus keeps 2 days. The public demo is one node, with no high availability ([DEPLOY.md](DEPLOY.md)) | Replicas per service, databases with a synchronous replica, 13 months of metrics retention, real paging |
| 6 | Consistency | ACID inside a stream (append with expected revision) and inside a ledger journal (one Postgres transaction that sums to zero). Eventual between services, with compensation in the saga, and between EventStoreDB and the Mongo projection ([ARQUITETURA.md](ARQUITETURA.md)). A balance read through the cache is at most 6 s stale (a 5 s TTL with ±20% jitter); a strong read is `GET /accounts/{id}/ledger`, which reads the stream and returns `version` ([CACHE-QUENTE.md](CACHE-QUENTE.md)). To read your own write from the read model, send that `version` in `X-Min-Revision` on the balance or the statement, and the read waits at most 1 s for the projection or answers 409 `projection.behind` with `Retry-After`. A journal that would take a balance past 64 bits is refused whole with `ledger.amount_overflow` before anything is written, and the ledger compiles with checked arithmetic ([FAIL-CLOSED.md](en/FAIL-CLOSED.md)) | Read-your-writes across replicas and on the other projections (journal, monthly spending) |
| 7 | Idempotency | Every write that moves money requires an `Idempotency-Key`, found through the contract marker. Repeating returns the original answer; the same key with another body is 422; a capacity refusal (503) writes nothing and can be repeated. Webhooks are deduplicated by the provider id. Accounts keys live in Mongo with no expiry (`src/BuildingBlocks/Lab.Mongo/MongoIdempotencyStore.cs` creates no TTL index). A key reserved by a process that crashed before storing the result answers 409 `idempotency.in_progress` for 30 s and then runs the command again, which avoids repeating the effect only when the write carries a `reference` ([GATEWAY.md](en/GATEWAY.md)) | Fix the `POST /transfers` divergence without a key (debt in step 5); a documented TTL on the keys; store the result in the same unit as the event, or use the key as the reference in the aggregate |
| 8 | Durability and retention | Events and ledger journals only grow, forever (rule in `AGENTS.md`). Projections are disposable and rebuilt from the stream, and CI checks that rebuild: a recorded, anonymized corpus, with one account in the v1 format, goes through every projector, the aggregate folds and the upcaster, and the result has to match approved files, with no infrastructure ([EVENT-REPLAY.md](en/EVENT-REPLAY.md)). Metrics: 2 days (`--storage.tsdb.retention.time=2d` in `infra/docker-compose.yml`). Traces: Jaeger memory, gone on restart. Logs: in the container; on the VPS, 3 files of 10 MB per service (`deploy/vps/docker-compose.yml`). Kafka: the broker's default retention, not configured in the repository. Revoked tokens: until the token expiry plus 30 s, by a TTL index ([SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)). The demo has no backup ([DEPLOY.md](DEPLOY.md)) | Backup and a rehearsed restore; replay against real Mongo and Postgres too, and with streams captured from an EventStoreDB; cold storage for logs; a retention policy per kind of data; the backup must respect erasure by key ([HARDENING.md](HARDENING.md)) |
| 9 | Data stores and why | EventStoreDB for the account events (a stream per aggregate, expected revision, subscription). MongoDB for projections and read documents, identity and revocation. Postgres for what needs transactions and constraints: ledger, saga state, outbox, inbox. Kafka for events between services. Redis for the hot cache, BFF sessions and notices between instances | Review the reason for each when real load shows up; the why of each choice is in step 3 |
| 10 | Cache and Redis | Hot balance cache with a 5 s TTL spread by ±20% so keys don't expire together, written only when the revision is greater (a Lua script), a 250 ms timeout and a breaker of 3 failures for 5 s; Redis down falls back to Mongo with no error. Concurrent misses for the same account or tenant in one process make a single read (single-flight), which prevents a cache stampede inside each replica but not across replicas. BFF sessions in Redis fail closed (503) ([CACHE-QUENTE.md](CACHE-QUENTE.md), [CACHE-STAMPEDE.md](en/CACHE-STAMPEDE.md), [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)) | A replicated or managed Redis; coalescing across replicas, if load calls for it; a Redis just for the per-tenant quota, with `noeviction` |
| 11 | Vector database | It does not exist and is not needed today: no functional requirement asks for similarity search. The agent tools read structured ledger data over GET. Statement search is lexical (`tsvector` and `pg_trgm` in Postgres), not vector based | If it shows up, start with `pgvector` in the Postgres that already exists before a dedicated service |
| 12 | Messaging | Outbox in the same transaction as the data, inbox for idempotent consumption, dead letter after `MaxAttempts`, at-least-once delivery. Topics with 6 partitions, replication factor 1, key equal to the aggregate id. The same contract suite runs on Kafka and on the simulated Service Bus ([MENSAGERIA.md](MENSAGERIA.md)). Per-account order holds end to end (outbox, relay, 6 partitions, transactional inbox) and survives a member joining, leaving cleanly and being killed with SIGKILL in the middle of a backlog, with every effect applied once (`KafkaOrderingAndRebalanceTests.cs`). If you missed deliveries, you fetch your own tenant's events from `GET /v1/events`, paged by cursor ([MULTITENANCY.md](en/MULTITENANCY.md)) | A broker failure and a zombie member (not drilled); lag-based scaling for the other consumers and outside the local k3s |
| 13 | Load balancing and horizontal scale | One replica of each service on the demo and in the default Compose stack (a one-node VPS). In the local stack, the `gateway` profile (`make up-gateway`) puts two Accounts replicas behind a YARP gateway with `PowerOfTwoChoices`, an active probe on `/health/ready`, ejection after 3 consecutive transport failures, replay of reads and keyed writes on another replica, and draining on shutdown that ends SSE with `end` `draining`. Proven by 8 tests with stand-in replicas and exercised by hand with the real replicas: no read failed when a replica was killed under load, and keyed writes in flight came back, at worst, as 409 `idempotency.in_progress` ([GATEWAY.md](en/GATEWAY.md)). On the local k3s, KEDA scales the `antifraud` and `invoices` consumers from 1 to 6 replicas on group lag, capped at the topic's 6 partitions; live, `antifraud` went to 6 and back to 1 with 150,000 messages, with no effect lost or repeated ([ESCALA-KEDA.md](ESCALA-KEDA.md)). The saga runner runs 32 in parallel per process and checks the version across processes. SSE notifies other instances through Redis. Several nodes were not measured | KEDA for the other consumers and outside the local k3s; a shared per-caller limiter (the per-tenant quota already is); a load test on several nodes |
| 14 | Multi-tenancy and noisy neighbor | Application and read model isolation: the tenant from the token on every command, event and query, the same 404 across tenants, isolation tests ([MULTITENANCY.md](en/MULTITENANCY.md)). Shared storage, except the ledger journals when cells are on. Against the noisy neighbor today: a per-tenant write quota in Redis, shared across replicas (3,000 per minute by default, on in Compose for Accounts and Transfers, 429 `tenant_quota_exceeded`), a cap of 2,000 sagas in flight per tenant (100 on the demo) and a per-caller limit ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)). The ledger journals can live in cells (one Postgres per cell, with its own pool and bulkhead), and a tenant changes cell through a migration that compares both by the sum ([MULTITENANCY.md](en/MULTITENANCY.md)); not on in Compose nor on the demo | A quota for reads too; a migration that does not freeze writes for the whole copy; cells for the aggregate streams and the ops queue |
| 15 | Rate limiting and quotas | Per caller, sliding window: 600 per minute global and 120 per minute for writes; in Identity, per address: login 10, sign-up 5, refresh 30 per minute. The demo is tighter (login 6, writes 60). The state lives in each instance's memory, so with N replicas the per-caller limit is N times larger ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md), [DEPLOY.md](DEPLOY.md)). Measured: the budget is exact per client, 598 of 600 reads and 120 of 120 writes ([CARGA.md](CARGA.md)). Per tenant: a write quota in a token bucket in Redis (an atomic Lua script), with the limit in the tenant catalog and a default of 3,000 per minute; two instances draw from the same budget and a tenant out of quota does not affect another (`TenantQuotaTests`). Redis down: fails open, by decision | Remaining-quota headers; quota per plan; a shared per-caller limit; a shared per-e-mail limit (debt) |
| 16 | Overload protection and a virtual waiting room | It exists: 429 with `Retry-After`, a cap on concurrent writes (128 by default, a fast 503 within 1 s), transfer admission (503 above 5,000 sagas in flight) and read degradation ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)). There is no virtual waiting room | The waiting room design is in step 4. Design only |
| 17 | Geo restriction and data residency | It does not exist. One region, one node on the demo. A tenant has a currency, a time zone and a language, not a region. No "who can access from where" rule | A `region` field in the tenant catalog; one cell per region; a country rule at the edge from the CDN country header, with an allow list per tenant, in the style of the region rules of streaming services |
| 18 | Security: authentication and authorization | JWT with a five-minute access token, rotating refresh with reuse detection, TOTP, optional Keycloak through JWKS. Customer, operator, administrator and service roles, plus the tenant. The browser never sees a token (BFF, `__Host-` cookie, `HttpOnly`, `SameSite=Strict`). CSRF by a custom header and an origin list ([SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)). Passwords use Argon2id (64 MiB, 3 passes, 4 lanes by default) over HMAC-SHA256 with a pepper you can rotate by id, in a versioned format that rehashes at login; PBKDF2 at 600 thousand iterations, which already met OWASP, is still accepted and migrates at the next good login. The service won't start outside Development without the pepper (`PasswordHashingTests`, `PasswordHashingConfigurationTests`, section 6 of [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)) | A pepper in a vault with remote HMAC; a deadline and a reset for accounts that never migrated off PBKDF2; key rotation and federation in Keycloak; close the authorization differences in `CONTRACT-FINDINGS.md` |
| 19 | Secrets and audit | Secrets only through environment variables; a scan for 14 patterns in the pre-commit hook and in CI (`scripts/secret-scan.sh`). The agent audit log is a hash chain that detects changed, removed and reordered entries. Operations items keep their history. No e-mail, document, token or balance in a log or a trace | A managed vault; staff audit in the same format as the agents' |
| 20 | Observability | Locally: Grafana at http://localhost:3100, Prometheus at http://localhost:9091, Jaeger at http://localhost:16687, with `make up-tracing`. Seven silent-failure alerts and five SLO alerts, versioned in `infra/observability/`. Traces across 6 services in a single trace of 18 spans. No centralized logs, no real paging, and the public demo has no observability ([OBSERVABILIDADE.md](OBSERVABILIDADE.md)) | An OpenTelemetry collector exporting to a managed log and APM platform (of the Datadog or Splunk class) or to Grafana with Loki and Tempo; trace sampling |
| 21 | Compliance shape | Not certified. The lab shows the shape of the controls: a ledger that only grows, erasure by destroying the key (crypto-shredding), personal data kept out of logs and traces, least privilege for agents, a chained audit log ([HARDENING.md](HARDENING.md)) | Map each control to the applicable standard when there is a real product; see the README matrix |
| 22 | Cost | Memory: the demo caps add up to about 2.8 GB and the usage measured right after the deploy was about 1 GB ([DEPLOY.md](DEPLOY.md)). Cost in money: not measured. The cost of the Azure design was never calculated | A tenant tag on resources; cost per cell; measure before deciding on replicas |

### Scope

The scope fits in two short lists, and the assumptions right after them explain why so much is simulated.

#### In scope

- The functional requirements in the box above: event-sourced accounts, transfers by saga, a double-entry ledger, term deposits, cards, payouts, reconciliation and the operations queue.
- Checkout by choreography, identity with the BFF, multi-tenancy and read-only agent tools.

#### Out of scope

- A real bank and real settlement, a real card network and scheme certification, real KYC.
- Regulatory approval and strong customer authentication, high availability, several nodes, several regions, password recovery and a deployed cloud.

#### Assumptions and constraints

- One region and one node of each thing. The public demo is a single VPS, with part of the stack ([DEPLOY.md](DEPLOY.md)).
- Everything external is simulated behind ports: FakeBank, the card network, Service Bus, KYC and the Plaid-style and Stripe-style adapters.
- The numbers come from a local machine, one run per mode ([CARGA.md](CARGA.md)).
- What is proven, simulated and not proven is the README matrix, which this document does not contradict: [README.md](../README.md).

## Step 2: back-of-the-envelope estimates

The volume targets did not come out of thin air. They start from an order-of-magnitude calculation for a small partner bank, with the assumptions written down so anyone can swap them and redo the math. None of these assumptions was measured.

```text
Reads
  100,000 active customers x 20 reads per day   = 2,000,000 reads/day
  2,000,000 / 86,400 s                           ≈ 23 req/s on average
  peak at 10 times the average                   ≈ 230 req/s (about 14 thousand per minute)
  target: 3 times that peak                      ≈ 700 req/s, with p95 under 300 ms

Writes
  100,000 customers x (1 transfer + 2 account writes) per day = 300,000 writes/day
  300,000 / 86,400 s                             ≈ 3.5 writes/s on average
  payroll day, 50 times the average              ≈ 175 writes/s
  target: 500 writes/s sustained, with p95 under 500 ms

Availability
  30 days x 24 h x 60 min                        = 43,200 min per month
  99.9% leaves 0.1% of 43,200 min                ≈ 43 min of error budget
```

Putting the estimate next to what was measured tells you where to look first, without proving capacity. Cached reads, at about 5,250 req/s on one machine, already beat the 700 target. Transfers are one of each customer's three daily writes, which gives about 58 per second on payroll day, and after the fix the saga finished 129.6 per second at a small step, so the headroom exists on paper, but it came from a single run and needs to be measured again at a large volume.

## Step 3: high-level design

The diagram below is the system's whiteboard: who comes in, which service owns what and where each piece of data lives. Anything external, like the bank, sits behind a port and is simulated.

![The whole system on one whiteboard](imagens/diagramas/requirements-high-level.png)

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

### Where each piece of data lives, and why

The ledger is in Postgres because money needs transactions, constraints and relational queries: a journal writes several lines that sum to zero, or none at all. The account events are in EventStoreDB because the model is a log per aggregate, with native optimistic concurrency (expected revision) and a subscription to project from. The projections live in Mongo because they are disposable read documents already shaped like the screen, which you can rebuild at any time, and Kafka carries events between services with ordering by key. None of these choices was compared under load with an alternative, so they follow the data model, not a benchmark. It's also worth saying that splitting into services is the thing being studied: a small team starting this product would begin with a modular monolith with one schema per module, and the decision, with the criteria for pulling a service out, is in [MODULAR-MONOLITH.md](en/MODULAR-MONOLITH.md).

## Step 4: deep dive into the hard parts

In a system that moves money, two things decide whether the design holds up: consistency when everything happens at once, and isolation when many partner banks share one platform. A third one, the predictable peak, is still on paper.

### Consistency and concurrency

A transfer touches two accounts and can fail at any point, so the guarantee does not come from one giant transaction. It comes from three pieces that work together: the `Idempotency-Key` keeps a retry from causing a second effect, the expected revision on the stream keeps two writers from both winning, and the orchestrated saga debits, credits and, if something goes wrong, compensates with a new event. In the ledger, each journal is a Postgres transaction that sums to zero or is refused, so the trial balance always closes.

What each read promises, strong or eventual, from which store and with how much lag, is laid out as one table row per operation in [CONSISTENCY-PER-OPERATION.md](en/CONSISTENCY-PER-OPERATION.md), which also explains why the displayed balance is cached while the debit never reads the cache. The comparison between the lab's saga engine and a durable workflow engine is in [SAGA-VS-TEMPORAL.md](en/SAGA-VS-TEMPORAL.md).

![Money never moves twice, and the books always close](imagens/diagramas/requirements-consistency.png)

What still needs proof is right there in the figure: read-your-writes with `X-Min-Revision` works, but it was only proven with one process, and `POST /transfers` without a key answers 401 instead of the header error the contract declares.

### Multi-tenancy and the noisy neighbor

Each partner bank is a tenant, and the classic risk is one of them eating everyone's capacity. The defense starts at the token, which carries the tenant into every command, event and query, and continues in layers: a per-tenant write quota in Redis shared across replicas, a per-tenant cap on sagas in flight, cells for the ledger journals and a bank adapter per tenant, each with its own breaker and bulkhead.

![One loud tenant does not slow down the others](imagens/diagramas/requirements-tenancy.png)

Almost all of this is built and tested, but not turned on everywhere. The quota runs in Compose for Accounts and Transfers, not on the public demo or in Kubernetes, while cells and the per-tenant bank are not yet on in Compose or on the demo.

### Predictable peaks and a virtual waiting room

This part is design only and was not built. The idea is the entry queue that ticketing sites use for big sales: instead of answering 503 to everyone at the peak, the edge puts the excess in a queue and lets it in at a rate the system can take. Here it would work in five steps:

1. The BFF measures the admission rate per tenant against a target, for example the sustained saga throughput.
2. Above it, the session gets a signed ticket with a position and a short validity, kept in Redis, and the console shows the position.
3. Every second, the BFF admits the N oldest tickets.
4. The `Idempotency-Key` still holds, so whoever leaves the queue repeats the same intent without duplicating it.
5. Service calls and reads never enter the queue.

A good part of it already exists and would be reused: the 503 with `Retry-After`, the per-tenant cap and the sessions in Redis.

## Step 5: bottlenecks and evolution

The first real bottleneck showed up in the load test: `POST /transfers` accepted about 758 requests per second while the serial saga runner finished about 30, so the queue grew for minutes. The fix, with 32 sagas in parallel and an admission cap, brought throughput to 129.6 per second at a small step. The next suspects are the write path, which has not been profiled yet, and the fact that everything runs on a single node. The way off one node and one region, with replicas, RPO and RTO targets and a failover runbook, is designed but not deployed in [MULTI-REGION-AND-DR.md](en/MULTI-REGION-AND-DR.md).

![Where the backlog goes next](imagens/diagramas/requirements-roadmap.png)

The "now" band holds the items that already have code, in backlog order. With KEDA scaling partially built, none of the 13 items is design only anymore.

### Backlog in order

Effort: S (a few days), M (about a week), L (more than a week), on the same scale as [ROADMAP-PRODUTO.md](ROADMAP-PRODUTO.md). State: **built**, **partially** or **design only**.

| Order | Item | Requirement it moves | Effort | State |
|---|---|---|---|---|
| 1 | A `Money` value object in minor units, with an ISO 4217 currency and checked arithmetic ([MONEY.md](en/MONEY.md)) | Consistency, idempotency | M | Partially: built and applied at the edges of Accounts, Transfers and Ledger; Accounts still uses `decimal` in the API, the events, the projections and Kafka |
| 2 | Per-tenant quota in Redis, shared across replicas ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)) | Noisy neighbor, rate limiting | M | Built for writes: a token bucket in Lua, the limit in the catalog, 429 `tenant_quota_exceeded`, fail open when Redis is down, a metric per tenant. On in Compose for Accounts and Transfers, not on the public demo or in Kubernetes. Proven with two instances in one process and a real Redis, not with replicas on different machines or under load |
| 3 | Bank provider per tenant (pick the `IBankingProvider` adapter by tenant) ([PROVIDERS.md](en/PROVIDERS.md)) | Noisy neighbor, payouts and the bank webhook | M | Partially: built and tested (a per-tenant route that fails closed, two adapters, a client, breaker and bulkhead per provider, a webhook per provider, the port contract on both adapters); the demo and the containers still run one bank, with no per-provider metrics and no real bank |
| 4 | Ledger honoring the tenant catalog (currency, limits and rules from `TenantCatalog`) ([MULTITENANCY.md](en/MULTITENANCY.md), [LEDGER.md](en/LEDGER.md)) | Noisy neighbor, wallets | M | Partly: every ledger route admits the token's tenant through the catalog and fails closed (403 `tenant.unknown` and `tenant.disabled`), the four commands that open a money movement check the currency against `AllowedCurrencies` (422 `tenant.currency_not_allowed`), and a tenant cannot read another tenant's wallet, statement, deposit, card, payout or trial balance. Proven by in-memory unit and integration tests. Missing: `MaxOperation` and `KycRequired` in the ledger, and `Disabled` at login and in transfers |
| 5 | Bicep compiled in CI (`deploy/azure/main.bicep`, [ENTREGA.md](ENTREGA.md)) | Horizontal scale | S | Built: `make bicep-check` runs `bicep build` and `bicep lint` (CLI 0.49.2, binary checked by hash) on every `.bicep` file in the repository on every push; any error and any warning fail CI, except the age of an API version, which only warns. The first compile found a real error, now fixed. Not deployed and no `what-if`, which needs an Azure subscription |
| 6 | A ledger per tenant with a dedicated cell for a large tenant, and a migration proven by the ledger sum (noisy neighbor) ([MULTITENANCY.md](en/MULTITENANCY.md), [LEDGER.md](en/LEDGER.md)) | Noisy neighbor | L | Partly: a placement map in the catalog (`Cell`, default `shared`), one cell per database or schema with its own pool and write bulkhead, routing per tenant without the domain knowing, fail closed at startup, latency and error metrics per cell, and the `cells move` tool that freezes, copies, compares by checksum and trial balance and only then flips the placement, with an abort that leaves the tenant on the source and an idempotent re-run. Proven against real Postgres with databases of the same server (13 integration tests, 16 unit cases). Missing: turning it on in Compose, the demo and Kubernetes; separate servers and credentials per cell; cells for streams, the ops queue and idempotency; a migration measured with a large volume and without freezing writes for the whole copy |
| 7 | A hot account with reconciled sub-accounts, to spread the contention of a very busy account ([CONTA-QUENTE.md](CONTA-QUENTE.md)) | Write volume, consistency | L | Partially: built in Accounts and turned on per account through configuration (`HotAccounts:Accounts`, none by default). Credits go to K sub-balance streams picked by hashing the `reference` or the `Idempotency-Key`, with a queue per shard inside the process; a sweep, one append on the primary with a watermark per shard, moves the money with an exactly-once effect; a debit only spends the primary and sweeps first when it runs short. Measured against a real EventStoreDB on one local machine: with 1000 concurrent credits an ordinary account takes about 2% of them, and with 16 shards it took all of them in three of four runs (985 in the fourth, on an overloaded machine), with accepted throughput 25 to 64 times the ordinary account's in the same run; p95 did not improve, because it becomes queueing time. Conservation is proven by 13 unit cases (25 concurrent rounds, with and without the queue) and by integration tests that reconcile while the load runs. Missing: real replicas writing to the same shards, an endpoint to turn an account hot, a journal entry per credit instead of per sweep, and a deployment on the demo |
| 8 | Fund holds with a durable expiry ([LEDGER.md](en/LEDGER.md)) | Cards and fund holds, durability | M | Partially: built in the ledger (`/fund-holds`: place, capture all or part before the deadline, release, and expiry by a worker that reads a schedule in Postgres, with no in-memory timer and no Redis TTL). Capture, release and expiry post under one close reference, so a race has exactly one winner. Proven by 30 unit cases and 7 integration tests, 4 of them against real EventStoreDB and Postgres (expiry after the process is discarded, two instances in the same process, 40 races). Missing: replicas on different machines, clocks that lag, load, and deploying to the demo |
| 9 | A per-tenant event feed, `/v1/events?after=cursor` ([MULTITENANCY.md](en/MULTITENANCY.md)) | Messaging, noisy neighbor | M | Partially: built in Accounts as a projection of its own in Mongo, indexed by tenant and position, with an opaque cursor that refuses another tenant's (400), a limit from 1 to 500 and at-least-once delivery keyed by the domain event id. Each item is the same envelope that goes to Kafka. Proven by 20 unit cases and 4 integration tests against real EventStoreDB and Mongo (paging during concurrent writes with no gap or repeat, isolation between two tenants, the same cursors after a projection rebuild). Missing: retention, Transfers and Ledger in the feed, a volume test, and two replicas projecting into the same Mongo |
| 10 | KEDA scaling on Kafka lag ([ESCALA-KEDA.md](ESCALA-KEDA.md)) | Saga throughput, horizontal scale | M | Partially: a `ScaledObject` with the Kafka trigger for `antifraud` and `invoices` on the local k3s (`deploy/k8s/scaling/`, `make k8s-keda`), 1 to 6 replicas with `lagThreshold` 500 and a ceiling equal to the 6 partitions, checked in CI by kubeconform against the Kubernetes and KEDA 2.16.1 schemas (`make k8s-check`). Observed live on one node: with 150,000 messages `antifraud` went to 5 replicas 11 s after production started and to 6 at 27 s, consumed about 2,100 messages per second with 6 ready against about 950 with one, and was back to 1 replica 85 s after the backlog hit zero; `fraud_flags` and the inbox grew by exactly 150,000. Missing: a backlog on `invoices`, the saga runner, the other consumers, several nodes and a calibrated threshold |
| 11 | A per-account ordering test plus a rebalance drill | Messaging | M | Built: per-account order through the outbox, and a rebalance where a member joins, one leaves cleanly and one is killed with SIGKILL, with every effect applied once and in order, repeated locally ([MENSAGERIA.md](MENSAGERIA.md)). Missing: a broker failure, a zombie member and more than one relay per service |
| 12 | Read-your-writes with `X-Min-Revision` ([CACHE-QUENTE.md](CACHE-QUENTE.md)) | Consistency | M | Partially: built on the Accounts balance and statement. The read checks the stream, waits for the signal the projection already publishes, with no polling and for at most `ReadYourWrites:MaxWaitMilliseconds` (1 s by default), and answers 200 with the fresh data or 409 `projection.behind` with `Retry-After`. Proven by 5 unit cases and 4 integration tests against real EventStoreDB and Mongo, with injected lag and with the projection stopped. Missing: the journal and monthly spending, separate replicas for the projection and the read, and a metric for the 409s |
| 13 | Asynchronous statement export with MinIO ([STATEMENT-EXPORT.md](en/STATEMENT-EXPORT.md)) | Balance and statement, durability | M | Partly: built in Accounts. The request stores the job in Mongo and answers 202; a worker with a lease builds the CSV from the statement projection, with `Money` at the currency exponent and cells neutralised against formulas, writes it to MinIO under a key fixed by the job id and hands out a 5-minute pre-signed URL. Retention of 7 days through a bucket lifecycle rule, a cap of 10,000 lines and 5 MiB, and 404 for another tenant and another customer. Proven by 30 unit cases and 5 integration tests against real EventStoreDB, Mongo and MinIO (the whole flow, an expired URL, a restart with a half-done job, isolation, limits). Missing: watching the bucket delete a file, two replicas competing for the queue at the same time, volume, PDF, and an object store on the demo and in Kubernetes |

### Known debts

| Debt | Where it is documented | Effort | State |
|---|---|---|---|
| The services of the public demo are published by hand with `scripts/deploy-vps.sh`; no pipeline takes a service change to the VPS, so the demo can fall behind `main` | [DEPLOY.md](DEPLOY.md) | M | Partially |
| `POST /transfers` without an `Idempotency-Key` answers 401 (authentication runs first) instead of the header error the contract declares | `docs-site/CONTRACT-FINDINGS.md` | S | Partially |
| The cap of e-mails per address is per process and in memory; with N replicas it is N times larger | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | S | Partially |
| Pending accounts never expire; nothing cleans up the never-confirmed ones | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | S | Design only |
| A process that crashes between storing the event and storing the `Idempotency-Key` result leaves the key reserved; 30 s later the same key runs again, and a write without a `reference` would repeat its effect (read in the code, not reproduced) | [GATEWAY.md](en/GATEWAY.md) | M | Design only |
| Accounts projections run on one replica only, with no leader election; if it goes down, the read model and SSE stop until it comes back | [GATEWAY.md](en/GATEWAY.md) | M | Design only |

## What this document does not prove

- The targets and the demand estimates were not measured. They are goals to guide the evolution.
- The "today" numbers come from one local run, one node, with no repetition, and none of them is production capacity.
- No backlog item marked "design only" has code or tests.
