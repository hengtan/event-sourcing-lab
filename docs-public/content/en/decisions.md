---
title: Decisions
lead: Thirteen trade-offs that shape the system, each with the context, the choice and what it costs.
sources:
  - docs/en/ARCHITECTURE.md
  - docs/DUAL-WRITE.md
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/BANCO-SIMULADO.md
  - docs/SLO.md
  - docs/BFF.md
  - docs/AGENTES.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/en/MONEY.md
  - docs/en/LEDGER.md
---
Each decision is short on purpose. The linked pages hold the detail and the tests that check it.

## Event sourcing for accounts {#event-sourcing}

**Context.** An account balance is money. We need to know why it changed, not only what it is now.

**Decision.** Store every change as an event in an EventStoreDB stream. The balance is a fold over the events. Reads come from separate MongoDB projections.

**Cost.** Projections lag behind the stream, so reconciliation counts a lagging account as lagging, never as a divergence. Event schemas must evolve with tolerant readers and upcasting.

## One central coordinator for transfers {#orchestration}

**Context.** A transfer touches two accounts and must be put right when the second step fails.

**Decision.** An orchestrated saga keeps its state in Postgres, with compensation for the debit. Checkout, which has more services and a payment pivot, is built by choreography so the two styles can be compared.

**Cost.** The coordinator knows the steps and the protocol of the other side. Choreography is harder to debug, because one order spans six databases and six topics.

## Outbox instead of a dual write {#outbox}

**Context.** Writing to the database and publishing to Kafka are two writes. A crash between them loses or invents an event.

**Decision.** Write the row and an outbox row in one Postgres transaction. A relay publishes at least once. The consumer deduplicates through its inbox, keyed by message id.

**Cost.** Delivery is at least once, so every consumer must be idempotent, and the relay adds a little latency.

## Idempotency at every edge {#idempotency}

**Context.** Networks time out, and clients retry money operations.

**Decision.** An `Idempotency-Key` header at the edge, a `reference` inside the aggregate, and an event id in the consumer. A repeated call returns the first result.

**Cost.** Keys must be stored and expire. The Ledger keeps its keys in memory, so a restart loses the replay marker, while the reference still protects the money.

## A port for the bank {#bank-port}

**Context.** There is no real bank to test against, and a bank can time out, answer twice or report out of order.

**Decision.** Money leaves through `IBankingProvider`. The adapter talks to FakeBank, which can fail on purpose. Our reference is the provider's idempotency key.

**Cost.** The simulator invents settlement times and file formats. The adapter is chosen per tenant by configuration, and a tenant without a route fails closed. That runs in the tests; the demo still has one bank.

## Tenant data answers 404 {#tenant-404}

**Context.** Several partner banks share one platform.

**Decision.** The tenant comes from the token and is carried to every command, event, read model row and ledger account. Another tenant's data answers 404, identical to data that does not exist.

**Cost.** Isolation is at the application and read model level. There is no stream per tenant, so it is not physical isolation.

## SLO burn alerts, not error counts {#slo}

**Context.** Paging on every failed request wakes people for noise.

**Decision.** A 99.5% availability target and 95% under 500 ms over 30 days. Alerts compare a long and a short window by burn rate, and slower alerts are suppressed when a faster one fires.

**Cost.** The thresholds come from published practice and were tested with synthetic series, not tuned on real traffic.

## A gateway so the browser holds no token {#bff}

**Context.** A token in browser storage can be read by any script on the page.

**Decision.** A BFF on the console's origin keeps tokens encrypted on the server. The browser has an opaque `HttpOnly` cookie, and unsafe requests need a custom header and an allowed origin.

**Cost.** One more hop, and a session store that must be available: if it is down the BFF fails closed. It does not stop a script that runs while the page is open.

## Read-only tools for agents {#agent-tools}

**Context.** An AI agent can help operate the platform, and it must not be able to move money.

**Decision.** An MCP server with four `get_` tools, scoped tokens of at most 60 minutes, the tenant taken from the token, and a hash-chained audit log.

**Cost.** The chain detects edits but does not prevent them. Tokens cannot be revoked before they expire, and there is no rate limit on agents.

## One money type, converted at the edges {#money}

**Context.** Accounts kept amounts as `decimal` major units and the Ledger as `long` minor units. Nothing checked the currency exponent, so a fraction of a cent got stored and a transfer moved 10 reais into a yen account as 10 yen.

**Decision.** One `Money` type in the shared kernel: minor units, an ISO 4217 currency with its exponent, checked arithmetic and a split that never loses a cent. Commands, ledger journals and the transfer debit convert to it. The stored events keep their shape, so no upcaster is needed.

**Cost.** Accounts still speaks `decimal` on the wire, in events and in projections. Moving that to minor units needs new event versions and a versioned API field.

## A tenant quota that fails open {#tenant-quota}

**Context.** A per-caller limit lives in each process, so N replicas allow N times the limit, and many callers of one tenant can still take every write slot from the others.

**Decision.** A write quota per tenant in Redis, one token bucket per tenant updated by a single Lua script, with the limit in the tenant catalog. When Redis does not answer, money writes go ahead: the quota guards fairness and capacity, while idempotency, the expected revision and the zero-sum ledger guard the money, and none of them needs Redis.

**Cost.** During a Redis outage a tenant can exceed its quota, bounded only by the per-caller limits and the write slots of each replica. A service that prefers a 503 can be set to fail closed.

## A cell for the large tenant, moved only when the money matches {#ledger-cells}

**Context.** Logical isolation leaves every tenant on the same Postgres. One large tenant that locks a table or fills the pool slows every other tenant, and a quota does not stop one slow query.

**Decision.** The ledger journals live in cells: each cell is its own Postgres database or schema, with its own pool and its own write bulkhead, and the tenant catalog says which cell each tenant is in. The domain only sees the journal store port; a router picks the cell per call. A tenant moves to another cell with a tool that freezes its writes (503 with Retry-After), copies its journals with the same ids, and flips the placement only when both cells give the same checksum and a zero trial balance. Anything else aborts and leaves the tenant where it was.

**Cost.** The tenant cannot write while it is copied, so the move needs a quiet moment. Only the journals are split: the aggregate streams, the ops queue and the placement directory stay shared. The demo runs one cell.

## One close reference decides a hold {#fund-holds}

A hold must end once: captured before its deadline, released, or expired after it. Expiry cannot hang on a timer in one process, which dies on a restart and runs twice with two replicas, and the ledger posts a journal before it appends the event, so two different closes could each post money before one loses on the stream.

So holds live in the ledger, where the wallet balance already is the available balance. The due time is a Postgres row written before any money moves, and a worker in every replica takes due rows with `FOR UPDATE SKIP LOCKED` and a lease. Capture, release and expiry post under the same close reference, so the book's unique reference picks exactly one winner and the stream's expected revision settles the event.

The price is that expiry lags by up to one polling interval, and a replica whose clock runs behind can accept a capture that late. The schedule is one more table to keep, and the worker must rebuild a hold, or record a capture, from the book after a crash in the middle.
