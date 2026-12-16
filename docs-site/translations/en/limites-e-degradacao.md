# Request limits and graceful degradation

This page explains how the system protects itself from too much traffic without ever risking money, and what callers see when a dependency goes down. There are three defenses, all in `Lab.Web`, wired by the same `AddLabWeb` and `UseLabWeb` and applied in this order in the pipeline:

1. The **rate limit** (`RateLimiting.cs`) sets how much each caller can request per minute. Go over and you get a **429** `rate_limited`. It applies in every service. By default its state lives in each instance's memory, but where `RateLimit:Distributed:Enabled` is on (in Compose and in the demo's Compose file, that's Accounts, Transfers, Identity and the BFF) it lives in Redis, holds once for every replica and the response carries the `RateLimit-Policy` and `RateLimit` headers.
2. The **per-tenant write quota** (`TenantQuota.cs`) sets how many writes a whole tenant can make per window, counted across every caller and every replica, with the state in Redis. Go over and you get a **429** `tenant_quota_exceeded`. It's only on where `TenantQuota:Enabled` is true (in Compose, that's Accounts and Transfers).
3. The **concurrent write cap** (`WriteCapacity.cs`) sets how many writes the service accepts at once. If no slot frees up within 1 s, you get a fast **503** instead of a request that hangs until it times out.

None of this needs a new framework. It's `Microsoft.AspNetCore.RateLimiting`, two Lua scripts in Redis and a `SemaphoreSlim`.

## Rate limit

| Rule | Applies to | Sliding window (6 segments) | Default |
|---|---|---|---|
| `RateLimit:Global` | every non-exempt route | per caller | 600 per 60 s |
| `RateLimit:Write` | operations that require `Idempotency-Key` (deposit, withdrawal, card, transfer, order, payout, etc.), on top of the global rule | per caller | 120 per 60 s |
| `RateLimit:Login`, `RateLimit:Register`, `RateLimit:Refresh`, `RateLimit:Confirm` and `RateLimit:Resend` | Identity only, per address: a fixed window in memory, or GCRA in Redis with the shared limit | per address | 10, 5, 30, 10 and 3 per 60 s |

The write rule comes straight from the contract. The marker that already generates the `Idempotency-Key` header in the OpenAPI (`RequiresIdempotencyKey`) is the same one that turns on the stricter window, so a new write operation inherits the limit without anyone having to remember to configure it.

The caller is identified by the token's `sub` when there's an authenticated customer (`customer:{sub}`). Otherwise it's the client address (`ip:{address}`), computed by the same `ClientAddress` that Identity uses, which means `X-Forwarded-For` only counts when the connection comes from a proxy configured in `Proxy:TrustedProxies` or `Proxy:TrustedNetworks`. The limiter runs after authentication, and that's why it can see the `sub`.

Three kinds of call are never limited by this rule:

- tokens with the `service` role, used for calls between services such as the transfer saga calling Accounts. Without this exception, a burst of customers would hand the saga a 429 and stall it;
- `/health`, `/metrics` and `/openapi`;
- SSE streams (`/stream` or `Accept: text/event-stream`), which have their own cap, `Streams:MaxPerCustomer`, and return a 429 with their own body.

In configuration, a `__` in the key becomes `:`, and any value below 1 keeps the service from starting.

| Compose variable | Key | Default |
|---|---|---|
| `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_GLOBAL_WINDOW_SECONDS` | `RateLimit:Global` | 600, 60 |
| `RATE_LIMIT_WRITE_PERMIT`, `RATE_LIMIT_WRITE_WINDOW_SECONDS` | `RateLimit:Write` | 120, 60 |
| `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`, `RATE_LIMIT_REFRESH_PERMIT` | Identity only | 10, 5, 30 |
| `CAPACITY_WRITE_CONCURRENCY` | `Capacity:WriteConcurrency` | 128 |
| `CAPACITY_QUEUE_WAIT_MS` | `Capacity:QueueWaitMs` | 1000 |

In Compose, Identity gets 300 per minute on the global rule, because login and registration are where abuse lands first.

### A limit shared across replicas

In memory, each replica only counts what went through it, so two replicas let the same caller make twice the calls, and the test `Without_the_shared_store_two_instances_let_the_same_caller_through_twice_the_limit` shows exactly that. With `RateLimit:Distributed:Enabled=true`, the `Global` and `Write` rules are counted in Redis by a single Lua script (the GCRA algorithm, with one key per caller and per rule), so a caller with a limit of six gets a 429 on the seventh call no matter which replica it lands on. The rules, the caller key, the exemptions and the 429 body stay the same; only the place where the count lives changes. Identity's per-address limits (login, registration, refresh, confirmation and password reset) go to the same Redis through the same script, and every response decided there says, in `RateLimit-Policy` and `RateLimit`, what the rule is, how many calls still fit and in how many seconds the whole `permit` is back.

When Redis doesn't answer within 250 ms, the route decides what happens. The default is `local`, which falls back to the replica's in-memory limiter with 1/N of each rule, where N is `RateLimit:Distributed:Replicas`, so the N replicas together still add up to the limit rather than N times it. A route can ask for `open`, which lets the call through without the per-caller limit (Identity's per-address limits never open and fall back to `local` instead), or `closed`, which answers 503 `rate_limit_unavailable` and does nothing. Today only creating a statement export fails closed, because each request becomes an expensive job and retrying later costs nothing. Deposits, withdrawals, card purchases and transfers stay on `local`, because a Redis outage must not stop payments.

| Compose variable | Key | Default |
|---|---|---|
| `RATE_LIMIT_DISTRIBUTED_ENABLED` | `RateLimit:Distributed:Enabled` | `true` for Accounts, Transfers, Identity and the BFF in Compose and in the demo's Compose file, `false` in code |
| `RATE_LIMIT_REDIS` | `RateLimit:Distributed:Redis` (else `Redis:ConnectionString`) | `redis:6379` |
| `RATE_LIMIT_WHEN_STORE_UNAVAILABLE` | `RateLimit:Distributed:WhenStoreUnavailable` | `local` |
| `RATE_LIMIT_REPLICAS` | `RateLimit:Distributed:Replicas` | 1 |
| (no variable) | `RateLimit:Distributed:StoreTimeoutMs`, `RateLimit:Distributed:BreakSeconds` | 250, 5 |

Why this algorithm, how `Retry-After` is computed, what clocks do to it, the worst-case burst and what the tests leave out are all in [DISTRIBUTED-RATE-LIMIT.md](en/DISTRIBUTED-RATE-LIMIT.md).

## Per-tenant write quota

The per-caller limit doesn't protect one tenant from another. A thousand customers of one banking partner, each staying within their 120 per minute, can still take every write slot, and with N replicas every limit is worth N times over. The per-tenant quota closes both gaps for writes.

### What counts

The quota counts the same operations as the write rule (`IsWrite`), that is, those that require `Idempotency-Key` and, in the BFF, unsafe methods. In Compose it's on in Accounts (open account, deposit, withdrawal, card) and in Transfers (`POST /transfers`). It's off in the BFF on purpose, because a write that goes through the BFF and then Accounts would be counted twice against the same bucket.

### Who the tenant is

The tenant is the token's `tenant`. Without a token there's no tenant quota, since the write either gets a 401 first or falls under the per-address limit. On a host that runs open (a test host that asked for it, or a `dotnet run` without a key in Development) the tenant is `default`. Tokens with the `service` role are left out, just as with the per-caller limit, so the saga calling Accounts doesn't spend the tenant's quota a second time after `POST /transfers` already did.

### The algorithm

Each tenant gets a token bucket (`lab:quota:write:{tenant}` in Redis) that refills completely once per window. A single Lua script reads, refills and takes a token using Redis's own clock (`TIME`), so two replicas with different clocks draw from the same budget without a race. The arithmetic is all integers: the level is kept in tokens times milliseconds, a full bucket is `quota × window_ms`, each write costs `window_ms` and each millisecond gives back `quota`. The same arithmetic exists in C# (`TokenBucket.Take`), used by the in-memory store and by the unit tests. The key expires after one window, by which point the bucket would be full again anyway.

Compared with the per-caller sliding window, the bucket lets a burst of up to the whole quota through after an idle period and then holds the average rate. That's what you want for a tenant, where many callers add up; a single caller still gets the sliding window.

### Where the limit comes from

The limit comes from the tenant catalog, at `Tenants:{id}:Settings:WriteQuota`. A tenant that sets none inherits `TenantQuota:DefaultWriteQuota`, which is 3,000 per 60 s window (50 per second, against 120 per minute for one caller), and a tenant outside the catalog uses the default too. A quota below 1 or above 1,000,000, a window outside 1 to 3,600 s, or an unknown fail mode keeps the service from starting.

| Compose variable | Key | Default |
|---|---|---|
| `TENANT_QUOTA_ENABLED` | `TenantQuota:Enabled` | `true` in Compose, `false` in code |
| `TENANT_QUOTA_REDIS` | `TenantQuota:Redis` (else `Redis:ConnectionString`) | `redis:6379` |
| `TENANT_WRITE_QUOTA` | `TenantQuota:DefaultWriteQuota` | 3000 |
| `TENANT_QUOTA_WINDOW_SECONDS` | `TenantQuota:WindowSeconds` | 60 |
| `TENANT_QUOTA_WHEN_STORE_UNAVAILABLE` | `TenantQuota:WhenStoreUnavailable` | `open` |
| (no variable) | `TenantQuota:StoreTimeoutMs`, `TenantQuota:BreakSeconds` | 250, 5 |

If the quota is on and no Redis is configured at all, it falls back to an in-memory store and holds per process, like the per-caller limit.

### Redis down: fail open, by decision

If Redis doesn't answer within 250 ms, or returns an error, the write goes ahead without the quota and a breaker skips Redis for 5 s, the same design as the hot cache. For writes that move money, here's why:

- The quota protects fairness between tenants and capacity, not the correctness of money. Correctness doesn't depend on Redis, because `Idempotency-Key`, the expected revision on the stream, journals that sum to zero and the balance check all still hold with Redis down.
- Failing closed would turn Redis, which has no replica in this lab, into a single point of failure for every deposit, withdrawal and transfer. A cache outage would become a payments outage.
- Even without the quota, a noisy tenant still hits the per-caller limit (per replica), the cap of 128 concurrent writes per replica, and the cap of 2,000 transfers in flight per tenant, which lives in Postgres.

The accepted risk is that during an outage a tenant can go over its quota by as much as the per-caller limits of every replica allow. The outage shows up in the `lab.tenant_quota.store_unavailable{mode="open"}` metric and as a log warning. If you'd rather have the opposite, set `TenantQuota:WhenStoreUnavailable=closed`: the write then gets a 503 `tenant_quota_unavailable` with `Retry-After: 1` and nothing is done, so you can resend the same `Idempotency-Key`.

Between the two sits `TenantQuota:WhenStoreUnavailable=local`. With it, each replica draws from its own in-memory bucket while Redis isn't answering, so the tenant still has a ceiling during the outage, worth at most N times the quota with N replicas, and the metric counts those decisions as `mode="local"`. The default is still `open`, in code and in Compose.

### Metrics

`lab.tenant_quota.rejections` (in Prometheus, `lab_tenant_quota_rejections_total`) counts 429s by `tenant`, and an id outside the catalog is reported as `other` to keep cardinality bounded. `lab.tenant_quota.store_unavailable` counts, by `mode`, the decisions made without Redis.

## The response contract

Every service follows the same contract.

| Status | `title` (stable code) | Header | Body |
|---|---|---|---|
| 429 | `rate_limited` | `Retry-After: n` (seconds, at least 1) | `application/problem+json` with `retryAfterSeconds` equal to the header |
| 429 | `tenant_quota_exceeded` | `Retry-After: n` (until the tenant's next token) | `application/problem+json` with `retryAfterSeconds`, `tenant`, `quota` and `windowSeconds` |
| 503 | `service_saturated` | `Retry-After: 1` | `application/problem+json` with `retryAfterSeconds` |
| 503 | `tenant_quota_unavailable` (only when failing closed) | `Retry-After: 1` | `application/problem+json` with `retryAfterSeconds` |
| 503 | `rate_limit_unavailable` (only on a route that fails closed while the limit's Redis is down, today creating a statement export) | `Retry-After: 1` | `application/problem+json` with `retryAfterSeconds` |

The `title` is what tells the two 429s apart. `rate_limited` means this caller went over its own limit, while `tenant_quota_exceeded` means the whole tenant used up its quota, even if this caller barely did anything. Either way, nothing was done. Because the quota is checked before idempotency, even a repeat of a key that was already accepted gets a 429 while the tenant is out of tokens, just as it already does with the per-caller limit.

A 503 only ever comes from a write operation, and when it does, **nothing was done**, so you can resend the same `Idempotency-Key` after the `Retry-After`. The console does exactly that: it keeps the key for the intent until the write succeeds.

In the OpenAPI, every operation (except `/health`) documents the 429 with `Retry-After`, every write also documents the 503, and on writes the 429 description names both titles. `make audit` fails if any of that is missing. `retryAfterSeconds`, `tenant`, `quota` and `windowSeconds` are part of the problem schema. The 503 description in the contract doesn't name `rate_limit_unavailable` yet, because the published contracts weren't regenerated in this change.

The 503 counts against SLO availability (`docs/SLO.md` counts every 5xx), and that's on purpose: a cap being hit is a signal the alert should surface. The 429, like any 4xx, doesn't count.

## Graceful degradation

The rule is simple. Losing a **read** dependency never turns into an error for the reader, and losing **write** capacity turns into a fast, honest refusal that's safe to retry.

| Situation | What the system does | Where it is proven |
|---|---|---|
| Redis (hot cache) down or slow | The read falls back to the read model in Mongo and the cache write is dropped, with a 250 ms timeout and a circuit breaker of 3 failures for 5 s. Details in [CACHE-QUENTE.md](CACHE-QUENTE.md) | `RedisHotPathTests.With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local`, `HotReadCacheTests` |
| SSE stream refused (cap of 5 per customer, 429) or runtime without support | The console falls back to polling and keeps showing the balance and the transfer | `useStream.test.tsx` ("falls back to polling ... when streaming is refused outright", "falls back for too many streams"), `TransferStream.test.tsx` ("keeps plain polling when streaming is refused"), `AccountStreamTests` and `TransferStreamTests` (the cap's 429) |
| All write slots taken (slow EventStoreDB or Postgres hold the slots) | The new write waits at most `QueueWaitMs` and gets a 503 with `Retry-After`, while reads and streams keep answering | `ThrottlingTests.When_every_write_slot_is_taken_the_next_write_is_a_fast_503_and_reads_still_answer` |
| Client goes over the rate limit | A 429 with the wait time, which other clients don't feel and service calls don't hit | `ThrottlingTests` (Accounts) and `RateLimitTests` (Identity) |
| The same caller alternates between two replicas | With the shared limit, both draw from one budget and either one answers 429 with the same `Retry-After` | `DistributedRateLimitTests.Two_instances_sharing_one_redis_enforce_one_global_limit_for_a_caller` (two Accounts instances and a real Redis) |
| Per-caller limit Redis down | Reads and money writes fall back to the replica's limit (`local`), and creating a statement export answers 503 `rate_limit_unavailable` without doing anything | `DistributedRateLimitTests.With_redis_unreachable_reads_and_money_writes_fall_back_to_the_local_limit_and_a_new_export_fails_closed` |
| A tenant spends its write quota | A 429 `tenant_quota_exceeded` for any caller of that tenant, on any replica, while other tenants keep writing and service calls are unaffected | `TenantQuotaTests.Two_instances_draw_from_one_tenant_budget_and_a_tenant_that_exhausts_it_leaves_another_untouched` (two Accounts instances and a real Redis), `TransferTenantQuotaTests` (`POST /transfers`, no saga created on refusal) |
| Quota Redis down | Fails open: the write goes ahead and the metric counts `mode="open"`. With `closed`, you get a 503 `tenant_quota_unavailable` and nothing is done. With `local`, each replica holds the tenant to a bucket of its own | `TenantQuotaTests.With_the_store_unreachable_and_fail_open_writes_go_through_and_the_metric_says_so`, `TenantQuotaTests.With_the_store_unreachable_and_fail_closed_a_write_is_a_503_that_did_nothing` and `TenantQuotaTests.With_the_store_unreachable_and_fail_local_each_replica_still_holds_the_tenant_to_its_quota` |
| Console receives 429 or 503 | A calm message in the usual place (no toast), in pt-BR and en, with the wait time. The next attempt reuses the `Idempotency-Key` | `lib.test.ts` (vitest) and `e2e/throttle.spec.ts` (Playwright, with axe) |
| Session Redis (BFF) down | **Fails closed**: a 503 `bff.session_store_unavailable` with `Retry-After`, without forwarding the call or falling back to memory. That's the opposite of the hot cache, on purpose, because without a session there's no way to know whose call it is | `SessionFlowTests` and `RedisSessionStoreTests`, in `Lab.Bff.IntegrationTests` |

The transfer saga treats a 5xx or 429 from Accounts as a transient failure and retries with the same key (`HttpAccountsGateway`). So a 503 from the Accounts write cap becomes another saga attempt, not a lost transfer. That comes from reading the code: no test forces a 503 in the middle of a saga.

## Transfer admission (cap on sagas in flight)

`POST /transfers` refuses with a 503, `Retry-After` and title `service_saturated` when the number of non-terminal sagas goes over `TRANSFERS_MAX_IN_FLIGHT` (global, default 5000) or `TRANSFERS_MAX_IN_FLIGHT_PER_TENANT` (per tenant, default 2000), and setting either to 0 disables that cap. Nothing is written on a refusal, and an `Idempotency-Key` that was already accepted never gets a 503. The cause, the before and after numbers, and the limits of the measurement are in [CARGA.md](CARGA.md).

With `Transfers:WaitingRoom:Enabled` on, as in Compose, the refusal becomes a place in a waiting room: a 503 `transfer_queued` with a signed token and a position, batch release that is fair across tenants, and submission with the same key. Turned off, the 503 `service_saturated` described above comes back. The details are in [WAITING-ROOM.md](en/WAITING-ROOM.md).

## What this does not do

- The BFF uses the same limiters, but there unsafe methods on `/api/*` count as writes (`WritesOnUnsafeMethods`), not only the operations that require `Idempotency-Key`. Services behind the BFF see the BFF as the caller. Identity, on the other hand, receives the real IP in `X-Forwarded-For` (and only trusts it when it comes from the BFF's network), which is why the per-IP login limit still applies per person. Details in [BFF.md](BFF.md).
- The per-caller limit is only shared across replicas where `RateLimit:Distributed:Enabled` is on, that is, Accounts, Transfers, Identity and the BFF, in Compose and in the demo's Compose file, which reaches the server with the next deploy. In the other services and in the Kubernetes manifests it still lives in each instance's memory and is worth N times over with N replicas. While the limit's Redis is down each replica keeps 1/N, and that only adds up to the limit if `RATE_LIMIT_REPLICAS` is right. Identity's per-e-mail limit (`Auth:EmailMaxPerHour`) still lives in memory. Reads have no tenant quota.
- The per-tenant quota sends no remaining-quota headers on accepted responses, and only a refusal tells you how long to wait. The `RateLimit-Policy` and `RateLimit` fields describe the per-caller and per-address limits, not the tenant's quota.
- The Compose Redis runs with `allkeys-lru` and 128 MB. Under memory pressure it can evict a bucket's key, which then comes back full; that loosens the quota but never refuses more than it should. A Redis dedicated to the quota, with `noeviction`, would avoid this.
- The two-instance test runs both instances in the same process against the same Redis. It hasn't been measured with replicas on different machines or under load.
- The public demo (`deploy/vps`) and the Kubernetes manifests don't turn the quota on, so it only applies in local Compose and in CI.
- The write cap limits concurrency, but it doesn't detect a slow dependency by response time. It protects you because slots run out when a dependency is slow; there's no new circuit breaker or timeout here.
- The default values didn't come from a capacity study. To see what the local machine showed, read [CARGA.md](CARGA.md).
- The burst that proves the 429 runs in process, with low limits, in `ThrottlingTests`. `make smoke` runs against the stack with relaxed limits (`.env`) and doesn't fire a burst.
