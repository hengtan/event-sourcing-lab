# Request limits and graceful degradation

Three defenses, all in `Lab.Web`, wired by the same `AddLabWeb` and `UseLabWeb`, in this order in the pipeline:

1. **Rate limit** (`RateLimiting.cs`): how much each caller may request per minute. Going over returns **429** `rate_limited`. It applies in every service, with its state in each instance's memory.
2. **Per-tenant write quota** (`TenantQuota.cs`): how many writes the whole tenant may make per window, summed over every caller and every replica, with the state in Redis. Going over returns **429** `tenant_quota_exceeded`. It is on only where `TenantQuota:Enabled` is true (in Compose, Accounts and Transfers).
3. **Concurrent write cap** (`WriteCapacity.cs`): how many writes the service accepts at the same time. With no slot available within 1 s, it returns **503**, fast, instead of letting the request wait until it hits the timeout.

There is no new framework here. It is `Microsoft.AspNetCore.RateLimiting`, a Lua script in Redis and a `SemaphoreSlim`.

## Rate limit

| Rule | Applies to | Sliding window (6 segments) | Default |
|---|---|---|---|
| `RateLimit:Global` | every non-exempt route | per caller | 600 per 60 s |
| `RateLimit:Write` | operations that require `Idempotency-Key` (deposit, withdrawal, card, transfer, order, payout, etc.), on top of the global rule | per caller | 120 per 60 s |
| `RateLimit:Login`, `RateLimit:Register`, `RateLimit:Refresh`, `RateLimit:Confirm` and `RateLimit:Resend` | Identity only, fixed window per address | per address | 10, 5, 30, 10 and 3 per 60 s |

The write rule is discovered from the contract itself: the marker that already generates the `Idempotency-Key` header in the OpenAPI (`RequiresIdempotencyKey`) is what turns on the stricter window. A new write operation inherits the limit without anyone having to remember to configure it.

**Who the caller is.** The token's `sub` when there is an authenticated customer (`customer:{sub}`), otherwise the client address (`ip:{address}`), using the same `ClientAddress` as Identity: `X-Forwarded-For` only counts when the connection comes from a proxy configured in `Proxy:TrustedProxies` or `Proxy:TrustedNetworks`. The limiter runs after authentication, which is why it can see the `sub`.

**Never limited by this rule:**

- tokens with the `service` role (calls between services, such as the transfer saga calling Accounts). Without this, a burst of clients would make the saga receive 429 and stall;
- `/health`, `/metrics`, `/openapi`;
- SSE streams (`/stream` or `Accept: text/event-stream`). They have their own cap, `Streams:MaxPerCustomer`, which returns 429 with its own body.

**Configuration** (the `__` key becomes `:`). A value lower than 1 prevents the service from starting.

| Compose variable | Key | Default |
|---|---|---|
| `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_GLOBAL_WINDOW_SECONDS` | `RateLimit:Global` | 600, 60 |
| `RATE_LIMIT_WRITE_PERMIT`, `RATE_LIMIT_WRITE_WINDOW_SECONDS` | `RateLimit:Write` | 120, 60 |
| `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`, `RATE_LIMIT_REFRESH_PERMIT` | Identity only | 10, 5, 30 |
| `CAPACITY_WRITE_CONCURRENCY` | `Capacity:WriteConcurrency` | 128 |
| `CAPACITY_QUEUE_WAIT_MS` | `Capacity:QueueWaitMs` | 1000 |

Identity keeps 300 per minute on the global rule through Compose (login and registration are the target of abuse).

## Per-tenant write quota

The per-caller limit does not protect one tenant from another: a thousand customers of one banking partner, each within their 120 per minute, can still take every write slot, and with N replicas every limit is worth N times. The per-tenant quota closes both gaps for writes.

**What counts.** The same operations as the write rule (`IsWrite`: those that require `Idempotency-Key` and, in the BFF, unsafe methods). In Compose the quota is on in Accounts (open account, deposit, withdrawal, card) and in Transfers (`POST /transfers`). It is not on in the BFF, on purpose: a write that goes through the BFF and then Accounts would count twice in the same bucket.

**Who the tenant is.** The token's `tenant`. Without a token there is no tenant quota (the write gets a 401 first, or falls under the per-address limit). With authentication off (tests, `dotnet run` without a key) the tenant is `default`. Tokens with the `service` role are left out, as with the per-caller limit: the saga calling Accounts does not spend the tenant's quota a second time, because `POST /transfers` already did.

**The algorithm.** One token bucket per tenant (`lab:quota:write:{tenant}` in Redis) that refills completely once per window. A single Lua script reads, refills and takes a token, using Redis's own clock (`TIME`), so two replicas with different clocks draw from the same budget without a race. The arithmetic is all integers: the level is in tokens times milliseconds, a full bucket is `quota × window_ms`, each write costs `window_ms` and each millisecond gives back `quota`. The same arithmetic exists in C# (`TokenBucket.Take`), used by the in-memory store and by the unit tests. The key expires after one window, when the bucket would be full again anyway.

Compared with the sliding window of the per-caller limit, the bucket allows a burst of up to the whole quota after an idle period and then holds the average rate. For a tenant (many callers added up) that is the desired behavior; for a single caller, the sliding window stays.

**Where the limit comes from.** The tenant catalog: `Tenants:{id}:Settings:WriteQuota`. A tenant that sets none inherits `TenantQuota:DefaultWriteQuota`, 3,000 per 60 s window (50 per second, against 120 per minute for one caller). A tenant outside the catalog uses the default. A quota below 1 or above 1,000,000, a window outside 1 to 3,600 s, or an unknown fail mode prevents the service from starting.

| Compose variable | Key | Default |
|---|---|---|
| `TENANT_QUOTA_ENABLED` | `TenantQuota:Enabled` | `true` in Compose, `false` in code |
| `TENANT_QUOTA_REDIS` | `TenantQuota:Redis` (else `Redis:ConnectionString`) | `redis:6379` |
| `TENANT_WRITE_QUOTA` | `TenantQuota:DefaultWriteQuota` | 3000 |
| `TENANT_QUOTA_WINDOW_SECONDS` | `TenantQuota:WindowSeconds` | 60 |
| `TENANT_QUOTA_WHEN_STORE_UNAVAILABLE` | `TenantQuota:WhenStoreUnavailable` | `open` |
| (no variable) | `TenantQuota:StoreTimeoutMs`, `TenantQuota:BreakSeconds` | 250, 5 |

When it is on and no Redis is configured at all, the quota uses an in-memory store: it holds per process, like the per-caller limit.

**Redis down: fail open, by decision.** If Redis does not answer within 250 ms, or errors, the write goes ahead without the quota and a breaker skips Redis for 5 s (the same design as the hot cache). The reason, for writes that move money:

- The quota protects fairness between tenants and capacity, not the correctness of money. Correctness does not depend on Redis: `Idempotency-Key`, the expected revision on the stream, journals that sum to zero and the balance check all still hold with Redis down.
- Failing closed would make Redis, which has no replica in this lab, a single point of failure for every deposit, withdrawal and transfer. A cache outage would become a payments outage.
- Without the quota, a noisy tenant still hits the per-caller limit (per replica), the cap of 128 concurrent writes per replica and the cap of 2,000 transfers in flight per tenant, which lives in Postgres.

The accepted risk: during the outage, a tenant can go over its quota by up to what the per-caller limits of every replica allow. The outage shows in the metric `lab.tenant_quota.store_unavailable{mode="open"}` and in a log warning. Whoever prefers the opposite sets `TenantQuota:WhenStoreUnavailable=closed`: the write gets a 503 `tenant_quota_unavailable` with `Retry-After: 1` and nothing is done, so the same `Idempotency-Key` can be resent.

**Metrics.** `lab.tenant_quota.rejections` (in Prometheus, `lab_tenant_quota_rejections_total`) counts the 429s by `tenant`; an id outside the catalog becomes `other`, so cardinality stays bounded. `lab.tenant_quota.store_unavailable` counts the decisions made without Redis, by `mode`.

## The response contract

The same in every service.

| Status | `title` (stable code) | Header | Body |
|---|---|---|---|
| 429 | `rate_limited` | `Retry-After: n` (seconds, at least 1) | `application/problem+json` with `retryAfterSeconds` equal to the header |
| 429 | `tenant_quota_exceeded` | `Retry-After: n` (until the tenant's next token) | `application/problem+json` with `retryAfterSeconds`, `tenant`, `quota` and `windowSeconds` |
| 503 | `service_saturated` | `Retry-After: 1` | `application/problem+json` with `retryAfterSeconds` |
| 503 | `tenant_quota_unavailable` (only when failing closed) | `Retry-After: 1` | `application/problem+json` with `retryAfterSeconds` |

The `title` tells the two 429s apart: `rate_limited` says this caller went over its own limit; `tenant_quota_exceeded` says the whole tenant spent its quota, even if this caller did little. In both, nothing was done. The quota is checked before idempotency, so even a repeat of an already accepted key gets a 429 while the tenant has no tokens, as already happens with the per-caller limit.

The 503 only comes from write operations, and when it comes out **nothing was done**: the same `Idempotency-Key` can be resent after the `Retry-After`. The console does exactly that (it keeps the intent's key until the write succeeds).

In the OpenAPI, every operation (except `/health`) documents the 429 with `Retry-After`, and every write also documents the 503. On writes, the 429 description names both titles. `make audit` fails if either is missing. `retryAfterSeconds`, `tenant`, `quota` and `windowSeconds` are in the problem schema.

The 503 counts against the SLO availability (`docs/SLO.md` counts every 5xx). This is on purpose: a cap being exceeded is a signal that the alert should surface. The 429 does not count, like any 4xx.

## Graceful degradation

The rule is: losing a **read** dependency never becomes an error for the reader; losing **write** capacity becomes a fast, honest refusal that is safe to repeat.

| Situation | What the system does | Where it is proven |
|---|---|---|
| Redis (hot cache) down or slow | The read falls back to the read model in Mongo. The cache write is dropped. 250 ms timeout and a circuit breaker of 3 failures for 5 s. Details in [CACHE-QUENTE.md](CACHE-QUENTE.md) | `RedisHotPathTests.With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local`, `HotReadCacheTests` |
| SSE stream refused (cap of 5 per customer, 429) or runtime without support | The console falls back to polling and keeps showing the balance and the transfer | `useStream.test.tsx` ("falls back to polling ... when streaming is refused outright", "falls back for too many streams"), `TransferStream.test.tsx` ("keeps plain polling when streaming is refused"), `AccountStreamTests` and `TransferStreamTests` (the cap's 429) |
| All write slots taken (slow EventStoreDB or Postgres hold the slots) | The new write waits at most `QueueWaitMs` and gets a 503 with `Retry-After`. Reads and streams keep answering | `ThrottlingTests.When_every_write_slot_is_taken_the_next_write_is_a_fast_503_and_reads_still_answer` |
| Client goes over the rate limit | 429 with the wait time; other clients do not feel it; service calls are not affected | `ThrottlingTests` (Accounts) and `RateLimitTests` (Identity) |
| A tenant spends its write quota | 429 `tenant_quota_exceeded` for any caller of that tenant, on any replica; another tenant keeps writing; service calls are not affected | `TenantQuotaTests.Two_instances_draw_from_one_tenant_budget_and_a_tenant_that_exhausts_it_leaves_another_untouched` (two Accounts instances and a real Redis), `TransferTenantQuotaTests` (`POST /transfers`, no saga created on refusal) |
| Quota Redis down | Fails open: the write goes ahead and the metric counts `mode="open"`. With `closed`, 503 `tenant_quota_unavailable` and nothing is done | `TenantQuotaTests.With_the_store_unreachable_and_fail_open_writes_go_through_and_the_metric_says_so` and `TenantQuotaTests.With_the_store_unreachable_and_fail_closed_a_write_is_a_503_that_did_nothing` |
| Console receives 429 or 503 | A calm message, in the usual place (no toast), in pt-BR and en, with the wait time. The next attempt reuses the `Idempotency-Key` | `lib.test.ts` (vitest) and `e2e/throttle.spec.ts` (Playwright, with axe) |
| Session Redis (BFF) down | **Fails closed**: 503 `bff.session_store_unavailable` with `Retry-After`, without forwarding the call and without falling back to memory. This is the opposite of the hot cache, on purpose: without a session there is no way to know whose call it is | `SessionFlowTests` and `RedisSessionStoreTests`, in `Lab.Bff.IntegrationTests` |

The transfer saga treats 5xx and 429 from Accounts as a transient failure and retries with the same key (`HttpAccountsGateway`), so a 503 from the Accounts write cap becomes a new saga attempt, not a lost transfer. This was read from the code; there is no test that forces a 503 in the middle of a saga.

## Transfer admission (cap on sagas in flight)

`POST /transfers` refuses with 503, `Retry-After` and title `service_saturated` when the number of non-terminal sagas exceeds `TRANSFERS_MAX_IN_FLIGHT` (global, default 5000) or `TRANSFERS_MAX_IN_FLIGHT_PER_TENANT` (per tenant, default 2000); 0 disables the cap. Nothing is written on refusal, and an `Idempotency-Key` that was already accepted never gets a 503. Cause, before and after numbers, and the limits of the measurement: [CARGA.md](CARGA.md).

## What this does not do

- The BFF uses the same limiters, and unsafe methods on `/api/*` count as writes (`WritesOnUnsafeMethods`), not only those that require `Idempotency-Key`. The services behind the BFF see the BFF as the caller; Identity receives the real IP in `X-Forwarded-For` (it only trusts it when it comes from the BFF's network), and that is why the per-IP login limit still applies per person. Details in [BFF.md](BFF.md).
- The per-caller limit still lives in each instance's memory: with N replicas it is worth N times. What is shared between replicas is the per-tenant quota, and only for writes. Reads have no tenant quota.
- The quota sends no remaining-quota headers on accepted responses; only the refusal says how long to wait.
- The Compose Redis runs with `allkeys-lru` and 128 MB. Under memory pressure it can evict a bucket's key, which comes back full. That loosens the quota, it never refuses more. A Redis just for the quota, with `noeviction`, would avoid it.
- The two-instance test runs both in the same process, pointing at the same Redis. It was not measured with replicas on different machines or under load.
- The public demo (`deploy/vps`) and the Kubernetes manifests do not turn the quota on; it applies in local Compose and in CI.
- The write cap limits concurrency; it does not detect a slow dependency by response time. It protects because the slots run out when the dependency is slow; there is no new circuit breaker or timeout here.
- The default values did not come from a capacity study. See [CARGA.md](CARGA.md) for what the local machine showed.
- The burst that proves the 429 runs inside the process, with low limits, in `ThrottlingTests`. `make smoke` runs against the stack with relaxed limits (`.env`) and does not fire a burst.
