# Consistency per operation

Use this page to see what every read and write actually promises: whether the answer is strong or eventual, which store it comes from, how much lag the system accepts and which side of CAP and PACELC it lands on. Each row points at the code behind it, so you can check it instead of taking the text on trust.

Portuguese original: [../CONSISTENCIA-POR-OPERACAO.md](../CONSISTENCIA-POR-OPERACAO.md)

## How to read the table

CAP only covers what happens during a network partition: the system either refuses (C) or answers with what it has (A). PACELC adds the everyday case, where the trade is between latency (L) and consistency (C). That's why each row gives both, for example PC/EC for a write that would rather fail than diverge, and EL for a read that would rather answer fast with slightly old data.

One caveat comes first. The lab runs a single node of every store (`EVENTSTORE_CLUSTER_SIZE: "1"`, one Postgres, a one-member Mongo replica set and Kafka with replication factor 1, in `infra/docker-compose.yml`). No network partition has been tested, so the CAP/PACELC column describes a design choice, meaning what each path does when its store doesn't answer, not behavior measured on a cluster.

## The table

| Operation | Endpoint | Model | Source read | Accepted lag | CAP / PACELC |
|---|---|---|---|---|---|
| Debit or credit an account (withdrawal, deposit, card purchase) | `POST /accounts/{id}/withdrawals`, `/deposits`, `/card-purchases`, `/transfers-out` | Strong per stream: load the aggregate, decide and append at the expected revision; the loser of a race gets 409 `aggregate.concurrency` | EventStoreDB, through `AggregateExecutor`; the response is read back from the stream (`IAccountLedger`) | None | PC/EC: without EventStoreDB the write fails |
| Transfer between accounts | `POST /transfers`, `GET /transfers/{id}` | Each step is strong on its own stream, but the transfer as a whole is eventual: between the debit and the credit the money is in flight, and a failed credit turns into a refund | Saga state in Postgres (the `sagas` table, optimistic version), steps against Accounts | However long the saga takes; there is no fixed deadline, and a stuck saga parks in `NeedsAttention` | PC/EC per step; the whole trades atomicity for availability across services |
| Post to the ledger | `POST /wallets/fund`, `/card-payments`, `/fund-holds`, `/payouts` (Ledger) | ACID: one Postgres transaction that sums to zero or is refused, with a unique reference per tenant | Postgres (`ledger_journals`, `ledger_postings`); the aggregate event goes to EventStoreDB after the posting, under the same reference | None | PC/EC |
| Show the balance | `GET /accounts/{id}` | Eventual, read from the read model through the hot cache | Redis or memory (`IHotReadCache`), and Mongo on a miss, with one read per account per process when several miss together ([CACHE-STAMPEDE.md](CACHE-STAMPEDE.md)) | Milliseconds in the common case; up to `Cache:HotRead:TtlSeconds` plus ±20% jitter (6 s at most with the defaults) if the cache missed a write; unbounded if the projection stops | PA/EL |
| Show the balance right after a write | `GET /accounts/{id}` with `X-Min-Revision` | Read-your-writes: waits for the projection to reach the requested revision | Mongo, skipping the cache | Up to `ReadYourWrites:MaxWaitMilliseconds` (1 s), then 409 `projection.behind` with `Retry-After` | PC/EC: refuses rather than show the old balance |
| Strong balance | `GET /accounts/{id}/ledger`, `GET /accounts/{id}/balance-at` | Strong: folds the stream's events (`balance-at` only up to the given instant) | EventStoreDB | None | PC/EC |
| Wallet balance and ledger statement | `GET /wallets/{customer}/{currency}`, `/statement`, `GET /ledger/trial-balance` | Strong: read from the tables that the posting transaction itself updates | Postgres | None | PC/EC |
| Account statement | `GET /accounts/{id}/statement` | Eventual; accepts `X-Min-Revision` just like the balance | Mongo (`AccountReadModel`), no cache | Projection lag; with the header, up to 1 s and then 409 | PA/EL without the header, PC/EC with it |
| Account journal | `GET /accounts/{id}/journal` | Eventual | Mongo (`JournalProjection`) | Projection lag | PA/EL |
| Statement search | `GET /accounts/{id}/statement/search?q=` | Eventual: a dedicated projection indexes every statement line with Postgres full text search, in the tenant's language; it does not accept `X-Min-Revision` ([STATEMENT-SEARCH.md](STATEMENT-SEARCH.md)) | Postgres (`statement_search_lines`, `StatementSearchProjection`), with the owner and the tenant checked against the stream | Projection lag | PA/EL |
| Dashboard and analytics | `GET /accounts/{id}/spending/{month}`, the console's money in and out chart, `GET /tenant-admin/analytics`, `GET /ops/summary` | Monthly spending is eventual and doesn't accept `X-Min-Revision`; the chart is computed in the browser from the statement and inherits its lag; tenant analytics are eventual, read from a dedicated weekly projection that sums minor units per currency and reports in `lastMovementAt` the newest movement it has counted ([TENANT-ANALYTICS.md](TENANT-ANALYTICS.md)); the ledger's operations summary is strong | Mongo (`MonthlySpendingProjection`), the statement, Postgres or memory (`analytics_weekly`, `AccountAnalyticsProjection` and `ShardAnalyticsProjection`), and Postgres (`ledger_ops_items`) | Projection lag; none for the operations summary | PA/EL for what comes from a projection, PC/EC for the summary |
| Tenant event feed | `GET /v1/events?after=cursor` | Eventual, at least once, in stream position order; an old cursor replays the same ids | Mongo, in its own projection indexed by tenant and position | Projection lag | PA/EL |
| Statement export | `POST /accounts/{id}/statement-exports`, `GET /statement-exports/{id}` | A snapshot at a revision: the request reads the account's revision from the stream and fixes the end of the range, and the worker only builds the file once the projection reaches that revision | EventStoreDB revision, Mongo rows, the file in MinIO | The projection gets up to 5 minutes (`ProjectionWait`) to catch up, after which the job fails with `projection.behind` | Picks C: the file never has fewer lines than the requested revision, at the cost of waiting |
| Checkout order status | `GET /orders/{id}` | Eventual: the order changes state as the other services' events arrive over Kafka | The orders service's Postgres | Consumer lag | PA/EL across services |

## Why the balance is cached, and why that doesn't put money at risk

A common rule in financial systems is "never cache a balance". The lab caches the displayed balance on purpose, because the rule matters for the decision, not for the screen. What the customer sees comes from the read model through `IHotReadCache`, written with `SetIfNewer` so the revision never goes backwards, and with a TTL that only an accepted write renews. The decision to debit never reads the cache or Mongo, though: `AggregateExecutor` loads the aggregate from EventStoreDB, checks the balance and appends at the expected revision, so a stale number on screen can't let a withdrawal through.

The code states the contract itself. `IAccountQueries` says its reads are eventual and must never be used to validate a rule, while `IAccountLedger` reads the stream and is the source of truth. The full cache rule and its measurements are in [CACHE-QUENTE.md](../CACHE-QUENTE.md).

There are two deliberate exceptions. A hot account is never cached, because its balance adds the main projection to the shard projection, and that sum is built so a lagging read comes out low, never high ([HOT-ACCOUNT.md](HOT-ACCOUNT.md)). And a client that needs to see its own write uses `X-Min-Revision` or `/ledger`, both of which skip the cache.

## What this page doesn't prove

- No row was measured under a network partition or with replicas on different machines. The `X-Min-Revision` wait was proven in a single process.
- Projection lag has no target and no alert. The cache metric (`lab_cache_reads_total`) exists without a dashboard, and nothing counts the 409 `projection.behind` responses.
- Statement search has not been measured for latency or volume, and it is not wired into Compose or the public demo; only the integration tests exercise it against a real Postgres.
- Tenant analytics haven't been measured for latency, volume or lag either. In Compose the projection runs in memory, because `Analytics:ConnectionString` isn't set there, and only the integration tests exercise it against a real Postgres.
