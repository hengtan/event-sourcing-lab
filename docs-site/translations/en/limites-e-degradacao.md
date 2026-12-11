# Request limits and graceful degradation

Two defenses, both in `Lab.Web`, wired into every service by the same `AddLabWeb` and `UseLabWeb`:

1. **Rate limit** (`RateLimiting.cs`): how much each caller may request per minute. Going over returns **429**.
2. **Concurrent write cap** (`WriteCapacity.cs`): how many writes the service accepts at the same time. With no slot available within 1 s, it returns **503**, fast, instead of letting the request wait until it hits the timeout.

There is no new framework here. It is `Microsoft.AspNetCore.RateLimiting` and a `SemaphoreSlim`.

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

## The response contract

The same in every service.

| Status | `title` (stable code) | Header | Body |
|---|---|---|---|
| 429 | `rate_limited` | `Retry-After: n` (seconds, at least 1) | `application/problem+json` with `retryAfterSeconds` equal to the header |
| 503 | `service_saturated` | `Retry-After: 1` | `application/problem+json` with `retryAfterSeconds` |

The 503 only comes from write operations, and when it comes out **nothing was done**: the same `Idempotency-Key` can be resent after the `Retry-After`. The console does exactly that (it keeps the intent's key until the write succeeds).

In the OpenAPI, every operation (except `/health`) documents the 429 with `Retry-After`, and every write also documents the 503. `make audit` fails if either is missing. `retryAfterSeconds` is in the problem schema.

The 503 counts against the SLO availability (`docs/SLO.md` counts every 5xx). This is on purpose: a cap being exceeded is a signal that the alert should surface. The 429 does not count, like any 4xx.

## Graceful degradation

The rule is: losing a **read** dependency never becomes an error for the reader; losing **write** capacity becomes a fast, honest refusal that is safe to repeat.

| Situation | What the system does | Where it is proven |
|---|---|---|
| Redis (hot cache) down or slow | The read falls back to the read model in Mongo. The cache write is dropped. 250 ms timeout and a circuit breaker of 3 failures for 5 s. Details in [CACHE-QUENTE.md](CACHE-QUENTE.md) | `RedisHotPathTests.With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local`, `HotReadCacheTests` |
| SSE stream refused (cap of 5 per customer, 429) or runtime without support | The console falls back to polling and keeps showing the balance and the transfer | `useStream.test.tsx` ("falls back to polling ... when streaming is refused outright", "falls back for too many streams"), `TransferStream.test.tsx` ("keeps plain polling when streaming is refused"), `AccountStreamTests` and `TransferStreamTests` (the cap's 429) |
| All write slots taken (slow EventStoreDB or Postgres hold the slots) | The new write waits at most `QueueWaitMs` and gets a 503 with `Retry-After`. Reads and streams keep answering | `ThrottlingTests.When_every_write_slot_is_taken_the_next_write_is_a_fast_503_and_reads_still_answer` |
| Client goes over the rate limit | 429 with the wait time; other clients do not feel it; service calls are not affected | `ThrottlingTests` (Accounts) and `RateLimitTests` (Identity) |
| Console receives 429 or 503 | A calm message, in the usual place (no toast), in pt-BR and en, with the wait time. The next attempt reuses the `Idempotency-Key` | `lib.test.ts` (vitest) and `e2e/throttle.spec.ts` (Playwright, with axe) |
| Session Redis (BFF) down | **Fails closed**: 503 `bff.session_store_unavailable` with `Retry-After`, without forwarding the call and without falling back to memory. This is the opposite of the hot cache, on purpose: without a session there is no way to know whose call it is | `SessionFlowTests` and `RedisSessionStoreTests`, in `Lab.Bff.IntegrationTests` |

The transfer saga treats 5xx and 429 from Accounts as a transient failure and retries with the same key (`HttpAccountsGateway`), so a 503 from the Accounts write cap becomes a new saga attempt, not a lost transfer. This was read from the code; there is no test that forces a 503 in the middle of a saga.

## Transfer admission (cap on sagas in flight)

`POST /transfers` refuses with 503, `Retry-After` and title `service_saturated` when the number of non-terminal sagas exceeds `TRANSFERS_MAX_IN_FLIGHT` (global, default 5000) or `TRANSFERS_MAX_IN_FLIGHT_PER_TENANT` (per tenant, default 2000); 0 disables the cap. Nothing is written on refusal, and an `Idempotency-Key` that was already accepted never gets a 503. Cause, before and after numbers, and the limits of the measurement: [CARGA.md](CARGA.md).

## What this does not do

- The BFF uses the same limiters, and unsafe methods on `/api/*` count as writes (`WritesOnUnsafeMethods`), not only those that require `Idempotency-Key`. The services behind the BFF see the BFF as the caller; Identity receives the real IP in `X-Forwarded-For` (it only trusts it when it comes from the BFF's network), and that is why the per-IP login limit still applies per person. Details in [BFF.md](BFF.md).
- The limiters' state lives in each instance's memory. With N replicas the effective limit is N times larger. A global limit would need a shared counter (Redis), which was not built.
- The write cap limits concurrency; it does not detect a slow dependency by response time. It protects because the slots run out when the dependency is slow; there is no new circuit breaker or timeout here.
- The default values did not come from a capacity study. See [CARGA.md](CARGA.md) for what the local machine showed.
- The burst that proves the 429 runs inside the process, with low limits, in `ThrottlingTests`. `make smoke` runs against the stack with relaxed limits (`.env`) and does not fire a burst.
