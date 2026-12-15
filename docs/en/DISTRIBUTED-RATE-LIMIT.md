# A rate limit shared across replicas

Read this page to see how the per-caller limit stopped being worth N times over with N replicas, why the lab picked GCRA over a sliding window in Redis, what each route does when Redis goes down, and which tests prove each part. The overview of every traffic defense is still the limits page, [LIMITES-E-DEGRADACAO.md](../LIMITES-E-DEGRADACAO.md).

Portuguese original: [../LIMITE-DE-TAXA-DISTRIBUIDO.md](../LIMITE-DE-TAXA-DISTRIBUIDO.md)

## The problem

The per-caller limit (`RateLimit:Global`, 600 per minute, and `RateLimit:Write`, 120 per minute) started life as a sliding window from `Microsoft.AspNetCore.RateLimiting`, with its state in process memory. That's fine for one replica, but once the gateway spreads the same caller across two Accounts replicas, each one only counts the half it saw, so the caller gets twice the limit. The test `Without_the_shared_store_two_instances_let_the_same_caller_through_twice_the_limit` starts two instances without Redis, with a limit of 6, and confirms that 12 calls get through.

The per-tenant quota already lived in Redis, but it looks at the whole tenant and only at writes. So it does nothing about a single caller making too many reads, and it doesn't stop one caller from burning the whole tenant's quota faster than it should.

## Choosing the algorithm

Four designs fit here, and all of them run inside a Lua script so that reading, deciding and writing happen in one atomic step.

| Algorithm | State per caller | Accuracy | Why it was left out or picked |
|---|---|---|---|
| Fixed window (`INCR` plus `EXPIRE`) | one counter | lets twice the limit through at the window boundary | simple, but the spike at the boundary is exactly what a limit should prevent |
| Sliding window log (a `ZSET` of every call) | one entry per call, up to 600 per caller | exact | at 600 per minute, ten thousand active callers take millions of entries, and the Compose Redis has 128 MB with `allkeys-lru` |
| Sliding window counter (two weighted windows) | two counters | approximate, assumes calls were spread evenly over the previous window | cheap, but `Retry-After` becomes an estimate |
| GCRA (equivalent to a token bucket) | one number, the TAT | exact for its model | **picked**: one key of a few bytes, integer math and an exact `Retry-After` |

GCRA keeps only the theoretical arrival time of the next call, the TAT. Every accepted call pushes the TAT forward by one emission interval (`window / permit`, so 100 ms for 600 per minute), and a call is accepted as long as the new TAT stays within one full window of now. That's why the `Retry-After` on a refusal is exactly the time until the TAT is back inside that window, not an approximation.

The trade-off is in behavior, and the lab takes it on purpose. A caller idle for a window can spend the whole `permit` at once and then continues at the average rate, so under constant pressure any given window can see up to twice the `permit` (the burst plus what refilled during it). A sliding window log never goes over the `permit` in any window. The test `Under_constant_pressure_any_window_admits_at_most_twice_the_permit_and_the_long_run_rate_is_the_permit` measures that ceiling and the long-run rate. For a protective limit, where what matters is the sustained rate and Redis memory, the lab prefers that trade. The per-tenant quota keeps its own token bucket, which is the same model stored in two fields.

## How the script works

The code lives in `src/BuildingBlocks/Lab.Web/DistributedRateLimiting.cs`, and the same arithmetic exists in C# (`Gcra.Take`) for the unit tests.

- Time comes from Redis's own `TIME`, in microseconds. Replicas with different clocks therefore draw from the same budget, because none of them sends its clock to the script. Epoch microseconds fit comfortably in the 53 bits Lua represents without loss.
- A write is checked against two rules, `all` and `write`, in the same call. The script works out both and only writes if both accept, so a write refused by the write rule doesn't spend the global rule. The test `A_call_refused_by_the_write_budget_does_not_spend_the_global_budget` proves it.
- A refusal writes nothing. Hammering the limit doesn't push the wait further out, and `Retry-After` shrinks as time passes.
- The key is `lab:rl:service:{caller}:rule`, where the service is the lowercase application name (for example `lab.accounts.api`). That way the replicas of one service share a single budget, while Accounts and Transfers, which use the same Redis, each keep their own, just as they did with the in-memory limit. The test `Each_service_keeps_its_own_budget_for_the_same_caller_in_the_shared_redis` proves that separation. The caller sits inside braces, which Redis Cluster reads as a hash tag, so both keys of one call land on the same slot and the script stays valid on a cluster.
- Each key expires once its TAT is in the past again, so a caller that goes away leaves nothing behind.
- When the interval doesn't divide evenly (7 per second gives 142,857 µs), it's rounded down. The burst stays exactly the `permit`, and the long-run rate is at most one microsecond per call more generous.

## Retry-After

The script returns the wait in microseconds, and the response rounds it up to whole seconds, never below 1 (`LabRateLimiting.RetryAfterSeconds`). A client that waits the time in the header is therefore never refused again for the same reason. The `application/problem+json` body repeats the value in `retryAfterSeconds`, just like the in-memory limit. With a limit of 6 per hour, the seventh call gets `Retry-After: 600` from either replica, as the two-instance test shows.

## When Redis goes down, the route decides

The lab's Redis has no replica, so each route has to say what it prefers when Redis doesn't answer within `StoreTimeoutMs` (250 ms). After a failure, a breaker skips Redis for `BreakSeconds` (5 s) on that replica, the same design as the hot cache and the per-tenant quota.

| Mode | What happens | Where it's used |
|---|---|---|
| `local` (the service default) | the replica uses its in-memory limiter with the same rules, so the limit holds N times over during the outage | reads, deposits, withdrawals, card purchases, transfers and everything else |
| `closed` | 503 `rate_limit_unavailable` with `Retry-After: 1`, and nothing is done | `POST /accounts/{id}/statement-exports` |
| `open` | the call goes through with no limit at all | no route today; it's there for whoever needs it and covered by a unit test |

The service default comes from `RateLimit:Distributed:WhenStoreUnavailable`, and a route overrides it with `.WhenLimitStoreUnavailable(LimitStoreFailMode.Closed)`. Here's the reasoning behind each choice:

- Payments stay on `local` because money correctness doesn't depend on Redis. `Idempotency-Key`, the expected revision, journals that sum to zero and the balance check all still hold. Failing closed would turn a cache outage into a payments outage, and failing open would drop every protection against an abusive caller.
- Statement exports fail closed because every accepted request becomes a job that reads the ledger and writes a file to MinIO. During an outage, N replicas would accept N times more jobs, and the refusal is cheap, since nothing was done and the same `Idempotency-Key` can be sent again later.
- No read fails closed in the lab's configuration, because of the rule on the limits page: losing a read dependency never becomes an error for the reader. If you switch the service default to `closed`, you break that rule, since reads inherit the default.

The per-tenant quota got the same middle ground. With `TenantQuota:WhenStoreUnavailable=local`, each replica holds the tenant to an in-memory bucket of its own during the outage, instead of letting everything through (`open`, still the default) or refusing everything (`closed`).

## Configuration

| Compose variable | Key | Default |
|---|---|---|
| `RATE_LIMIT_DISTRIBUTED_ENABLED` | `RateLimit:Distributed:Enabled` | `true` for Accounts and Transfers in Compose, `false` in code |
| `RATE_LIMIT_REDIS` | `RateLimit:Distributed:Redis` (else `Redis:ConnectionString`) | `redis:6379` |
| `RATE_LIMIT_WHEN_STORE_UNAVAILABLE` | `RateLimit:Distributed:WhenStoreUnavailable` | `local` |
| (no variable) | `RateLimit:Distributed:StoreTimeoutMs`, `RateLimit:Distributed:BreakSeconds` | 250, 5 |
| `TENANT_QUOTA_WHEN_STORE_UNAVAILABLE` | `TenantQuota:WhenStoreUnavailable` | `open` (also accepts `local` and `closed`) |

Turning the shared limit on without any Redis configured, or using an unknown mode, keeps the service from starting. The `RateLimit:Global` and `RateLimit:Write` limits themselves don't change.

## Metrics

`lab.rate_limit.rejections` counts `rate_limited` 429s by `store`: `redis` when the shared limit refused and `local` when the in-memory limiter did, whether by default or because of an outage. `lab.rate_limit.store_unavailable` counts, by `mode` (`local`, `open`, `closed`), the decisions made without Redis. Together with the per-tenant quota metrics, which now also count `mode="local"`, they tell you whether a 429 came from the shared budget or from a replica, and how long Redis was gone.

## What proves each part

| Behavior | Test |
|---|---|
| Two Accounts instances on one real Redis add up to a single limit for the same caller, and both answer 429 with a `Retry-After` of 599 to 600 s; another caller doesn't notice | `DistributedRateLimitTests.Two_instances_sharing_one_redis_enforce_one_global_limit_for_a_caller` (integration) |
| Without Redis, the same two instances let twice the limit through | `DistributedRateLimitTests.Without_the_shared_store_two_instances_let_the_same_caller_through_twice_the_limit` |
| 200 parallel requests over two connections whose local clocks run 2 h ahead and 2 h behind get exactly 50 of 50 permits, and every refusal waits between 60 and 72 s | `DistributedRateLimitTests.Concurrent_bursts_from_two_stores_with_skewed_clocks_hand_out_exactly_the_permit` |
| After a burst, `Retry-After` is the real wait and exactly one call fits once it passes | `DistributedRateLimitTests.After_a_burst_the_retry_after_is_the_real_wait_and_one_call_fits_once_it_passes` |
| A write refused by the write rule doesn't spend the global rule | `DistributedRateLimitTests.A_call_refused_by_the_write_budget_does_not_spend_the_global_budget` |
| With Redis unreachable, reads and money writes fall back to the replica's limit and an export gets a 503 | `DistributedRateLimitTests.With_redis_unreachable_reads_and_money_writes_fall_back_to_the_local_limit_and_a_new_export_fails_closed` |
| Exact burst, a shrinking `Retry-After`, refusals that write nothing, idleness that doesn't pile up, a clock going back without refilling, a ceiling of twice the `permit` per window, an interval that doesn't divide evenly | `Lab.BuildingBlocks.Tests.DistributedRateLimitTests` (unit, over `Gcra.Take`) |
| The `local`, `open` and `closed` modes and the service default, on a real server with a fake store | the `With_the_store_down_*` tests and `The_service_wide_default_mode_applies_to_routes_that_name_none` in `Lab.BuildingBlocks.Tests.DistributedRateLimitTests` |
| The per-tenant quota in `local` mode, as a unit and with two writes against an unreachable Redis | `TenantQuotaTests.In_local_mode_a_store_that_cannot_answer_hands_the_decision_to_a_per_replica_bucket` and `TenantQuotaTests.With_the_store_unreachable_and_fail_local_each_replica_still_holds_the_tenant_to_its_quota` |

## What is not proven yet

- The two instances in the tests run in the same process against a local Redis. The limit has never been measured with replicas on different machines, under load, or with the Compose stack up, and the cost of one Redis round trip per request hasn't been measured.
- The ceiling of twice the `permit` per window is proven on `Gcra.Take` in C#. Against the Lua script, the tests prove the exact burst, the wait, refilling one call and the all-or-nothing check, but not that ceiling.
- Replica clocks don't matter because the script uses Redis's `TIME`, and that's what the skewed-clock test proves. Switching Redis to another node with a different clock (a failover) hasn't been tested, and there the stored TAT could end up ahead of or behind the new clock.
- The hash tag was designed for Redis Cluster, but the lab has never run on a cluster.
- The Compose Redis uses `allkeys-lru`. Under memory pressure it can evict a caller's key, which comes back with a full budget; that loosens the limit but never refuses more than it should.
- In `local` mode, the in-memory limiter starts empty when the outage begins, since it doesn't track what Redis counted. During the 5 s breaker, the replica decides on its own even if Redis is already back.
- When Redis takes longer than 250 ms, the replica stops waiting, but the script may still run and spend the budget. The same call then counts both in Redis and in the replica's limiter, which never lets extra calls through, and no test measures that effect.
- The 503 description in the OpenAPI contracts doesn't name `rate_limit_unavailable` yet, because the contracts and the TypeScript client weren't regenerated.
- The shared limit is only on for Accounts and Transfers in Compose. The BFF, Identity, the other services, the public demo and the Kubernetes manifests still keep the limit in memory, and Identity's per-address limits (login, registration) didn't move to Redis.
- The per-tenant quota keeps its token bucket, and its `local` mode isn't turned on anywhere by default. There is no per-tenant quota for reads.
