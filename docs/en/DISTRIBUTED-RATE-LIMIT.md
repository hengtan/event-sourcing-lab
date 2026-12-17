# A rate limit shared across replicas

Read this page to see how the per-caller limit stopped being worth N times over with N replicas in Accounts, Transfers, Identity and the BFF, why the lab picked GCRA over a sliding window in Redis, how the `RateLimit-Policy` and `RateLimit` headers tell the client what's left, what each route does when Redis goes down, and which tests prove each part. The overview of every traffic defense is still the limits page, [LIMITES-E-DEGRADACAO.md](../LIMITES-E-DEGRADACAO.md).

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

## The RateLimit headers

Every response that went through Redis carries the two fields from the IETF draft `draft-ietf-httpapi-ratelimit-headers`, with one item per rule the call checked. `RateLimit-Policy` describes the rule, where `q` is the `permit` and `w` the window in seconds, and `RateLimit` says where the caller stands in it, where `r` is how many calls still fit right now and `t` the seconds until the whole `permit` is back, rounded up. A write to Accounts with the default limits gets, for example:

```
RateLimit-Policy: "all";q=600;w=60, "write";q=120;w=60
RateLimit: "all";r=599;t=1, "write";r=119;t=1
```

The script works out both numbers alongside the decision, from the same TAT, so they can never disagree with it: `r` is `(now + window - TAT) / interval` rounded down and `t` is `TAT - now`. A refusal writes nothing, which is why `r` stays at 0 for the rule that refused and its `t` describes the TAT that was already there; the other rules of the same call keep their own `r`, as the integration test shows, where a write the `write` rule rejects gets `r` 8 on `all` and 0 on `write`. The 429 still carries `Retry-After`, the wait until the next call fits, while `t` is the wait until the whole burst is back. The same arithmetic lives in C# (`Gcra.Quota`) for the unit tests.

The headers only go out when Redis answered. During an outage the replica decides on its own and has no idea how much the caller spent on the others, so it sends no numbers rather than wrong ones. There's one narrow exception: in Identity, if Redis answers the per-address check and the breaker opens before the per-caller check, the response carries headers for the address rule only, which came from Redis, and none for the caller rule. The BFF doesn't pass these fields on from the services behind it, because they aren't on the list of headers it returns, so the browser only sees the BFF's own limit.

## Per-address limits: login, registration and e-mail

On top of the per-caller limit, Identity has per-IP limits on every sensitive anonymous route: login (`identity-login`), registration, refresh, e-mail confirmation, resending the confirmation, requesting a password reset and resetting the password. They used to be named policies from `Microsoft.AspNetCore.RateLimiting`, with their state in memory. Now each route declares its own with `.RequireAddressRateLimit(scope, rule)`, and `Lab.Web` enforces them wherever the per-caller limit lives: in memory, as a fixed window, when the shared limit is off, and in Redis, through the same script, when it's on. When Redis is down, the per-address limit follows the route's mode with one exception: `open` becomes `local`. The limit is there to slow down password guessing and mass sign-ups, so no setting turns it off just because Redis went away, and choosing `RATE_LIMIT_WHEN_STORE_UNAVAILABLE=open` only opens the per-caller limit.

The key is `lab:rl:service:{ip:address}:scope`, where the address is the same one as before (`ClientAddress.Key`, with the /64 prefix for IPv6 and `X-Forwarded-For` only from a trusted proxy). The per-address limit runs before the per-caller one, in a separate Redis round trip, because the two can have different keys and the script needs every key of a call on the same slot. So a refusal by address doesn't spend the caller's budget, but a login the address limit accepts and the caller limit refuses has already spent the address budget. Since the login limit is far lower than the global one, that second case is rare, and it only tightens the limit, never loosens it. The per-address limit also applies to callers the per-caller limit exempts, such as a service token, just like the named policy it replaced.

The per-e-mail limit on resending the confirmation and on password resets (`Auth:EmailMaxPerHour`) still lives in each Identity instance's memory, inside `IdentityService`.

## Retry-After

The script returns the wait in microseconds, and the response rounds it up to whole seconds, never below 1 (`LabRateLimiting.RetryAfterSeconds`). A client that waits the time in the header is therefore never refused again for the same reason. The `application/problem+json` body repeats the value in `retryAfterSeconds`, just like the in-memory limit. With a limit of 6 per hour, the seventh call gets `Retry-After: 600` from either replica, as the two-instance test shows.

## When Redis goes down, the route decides

The lab's Redis has no replica, so each route has to say what it prefers when Redis doesn't answer within `StoreTimeoutMs` (250 ms). After a failure, a breaker skips Redis for `BreakSeconds` (5 s) on that replica, the same design as the hot cache and the per-tenant quota.

| Mode | What happens | Where it's used |
|---|---|---|
| `local` (the service default) | the replica uses its in-memory limiter with 1/N of each rule, where N is `RateLimit:Distributed:Replicas`, so the N replicas together stay close to the limit during the outage | reads, deposits, withdrawals, card purchases, transfers, login and everything else |
| `closed` | 503 `rate_limit_unavailable` with `Retry-After: 1`, and nothing is done | `POST /accounts/{id}/statement-exports` |
| `open` | the call goes through without the per-caller limit; a per-address limit, if the route has one, falls back to `local` | no route today; it's there for whoever needs it and covered by a unit test |

The service default comes from `RateLimit:Distributed:WhenStoreUnavailable`, and a route overrides it with `.WhenLimitStoreUnavailable(LimitStoreFailMode.Closed)`. Here's the reasoning behind each choice:

- Payments stay on `local` because money correctness doesn't depend on Redis. `Idempotency-Key`, the expected revision, journals that sum to zero and the balance check all still hold. Failing closed would turn a cache outage into a payments outage, and failing open would drop every protection against an abusive caller.
- Statement exports fail closed because every accepted request becomes a job that reads the ledger and writes a file to MinIO. During an outage, N replicas would accept N times more jobs, and the refusal is cheap, since nothing was done and the same `Idempotency-Key` can be sent again later.
- No read fails closed in the lab's configuration, because of the rule on the limits page: losing a read dependency never becomes an error for the reader. If you switch the service default to `closed`, you break that rule, since reads inherit the default.

The 1/N is integer division, rounded down and never below 1. With 600 per minute and 3 replicas, each one lets 200 through on its own, and the three together add up to 600, not 1,800. The replica count comes from configuration, not from discovery at runtime, so whoever scales the service has to change `RATE_LIMIT_REPLICAS` along with it. With fewer replicas running than configured the total stays below the limit, and with more it goes above it; the default of 1 keeps the old behavior. Counting the live replicas through heartbeats in Redis was ruled out, because the fallback only runs when that same Redis is down, and a count kept there would fail exactly when it's needed.

The per-tenant quota got the same middle ground. With `TenantQuota:WhenStoreUnavailable=local`, each replica holds the tenant to an in-memory bucket of its own during the outage, instead of letting everything through (`open`, still the default) or refusing everything (`closed`).

## Configuration

| Compose variable | Key | Default |
|---|---|---|
| `RATE_LIMIT_DISTRIBUTED_ENABLED` | `RateLimit:Distributed:Enabled` | `true` for Accounts, Transfers, Identity and the BFF in Compose and in the demo's Compose file, `false` in code |
| `RATE_LIMIT_REDIS` | `RateLimit:Distributed:Redis` (else `Redis:ConnectionString`) | `redis:6379` |
| `RATE_LIMIT_WHEN_STORE_UNAVAILABLE` | `RateLimit:Distributed:WhenStoreUnavailable` | `local` |
| `RATE_LIMIT_REPLICAS` | `RateLimit:Distributed:Replicas` | 1 (from 1 to 1,000) |
| (no variable) | `RateLimit:Distributed:StoreTimeoutMs`, `RateLimit:Distributed:BreakSeconds` | 250, 5 |
| `TENANT_QUOTA_WHEN_STORE_UNAVAILABLE` | `TenantQuota:WhenStoreUnavailable` | `open` (also accepts `local` and `closed`) |

Turning the shared limit on without any Redis configured, using an unknown mode or a replica count out of range keeps the service from starting. The `RateLimit:Global` and `RateLimit:Write` limits themselves don't change.

## Metrics

`lab.rate_limit.rejections` counts `rate_limited` 429s by `store`: `redis` when the shared limit refused and `local` when the in-memory limiter did, whether by default or because of an outage. `lab.rate_limit.store_unavailable` counts, by `mode` (`local`, `open`, `closed`), the decisions made without Redis. Because it counts decisions rather than requests, an Identity route with a per-address limit adds two per call during an outage (one for the address and one for the caller), so on Identity this metric's rate alone doesn't tell you how long Redis was gone. Together with the per-tenant quota metrics, which now also count `mode="local"`, they tell you whether a 429 came from the shared budget or from a replica, and how long Redis was gone.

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
| For every rule the script returns how many calls still fit and the time until the `permit` is whole again, and a refusal leaves those numbers alone | `DistributedRateLimitTests.The_script_reports_for_every_rule_the_calls_left_and_the_time_until_the_permit_is_back` (integration) |
| The same arithmetic in C#, and the `RateLimit-Policy` and `RateLimit` fields on every response Redis decided, the 429 included, and on no response during an outage | `The_quota_is_the_calls_left_at_once_and_the_time_until_the_whole_permit_is_back`, `Every_answer_from_the_shared_store_carries_the_ietf_ratelimit_policy_and_ratelimit_fields_for_each_rule` and `With_the_store_down_the_local_fallback_sends_no_ratelimit_fields_it_could_not_vouch_for` in `Lab.BuildingBlocks.Tests.DistributedRateLimitTests` |
| With Redis down and 3 replicas configured, three servers together let the limit through once, not three times | `With_the_store_down_three_replicas_together_admit_the_limit_once_not_three_times` (unit), `SharedRateLimitTests.With_redis_down_three_instances_each_hold_an_address_to_a_third_so_together_they_still_admit_the_limit` (Identity) and `SharedRateLimitTests.With_redis_down_three_bff_instances_each_take_a_third_so_together_they_still_admit_the_limit` (BFF) |
| Three Identity instances on one Redis hold an address to one login limit: 6 of 18 attempts get through, with the `RateLimit` fields on the response, another address doesn't notice and registration has a budget of its own | `SharedRateLimitTests.Three_instances_sharing_one_redis_hold_an_address_to_one_login_limit_not_three` (integration) |
| Three BFF instances on one Redis hold a caller to one limit and say so in the `RateLimit` fields | `SharedRateLimitTests.Three_bff_instances_sharing_one_redis_hold_a_caller_to_one_limit_and_say_so_in_the_ratelimit_fields` (integration) |
| The per-address limit goes to Redis before the per-caller one, under the address key, its refusal doesn't spend the caller's budget, and during an outage it falls back to its share on each replica | `An_address_limit_is_asked_of_the_shared_store_under_the_client_address_before_the_caller_rules`, `A_refused_address_limit_is_a_429_that_never_spends_the_caller_budget` and `With_the_store_down_an_address_limit_falls_back_to_its_share_on_each_replica` in `Lab.BuildingBlocks.Tests.DistributedRateLimitTests` |
| With Redis down and the `open` mode, whether it's the service default or the route's, the per-address limit doesn't go away: it falls back to `local` and rejects the fifth attempt against a limit of four, while the same route's per-caller limit stays open | `With_the_store_down_an_open_mode_never_switches_an_address_limit_off_and_it_counts_on_the_replica_instead` in `Lab.BuildingBlocks.Tests.DistributedRateLimitTests` |
| Without the shared limit, the per-address limit still counts in memory with the whole `permit`, and Identity's existing tests (login, registration, a window that resets, independent addresses, `X-Forwarded-For`) pass unchanged | `Without_the_shared_store_an_address_limit_still_counts_in_memory_with_the_whole_permit` and `Lab.Identity.IntegrationTests.RateLimitTests` |
| The demo smoke test checks `RateLimit-Policy` and `RateLimit` on a BFF response | `scripts/smoke-public.py` |
| The per-tenant quota in `local` mode, as a unit and with two writes against an unreachable Redis | `TenantQuotaTests.In_local_mode_a_store_that_cannot_answer_hands_the_decision_to_a_per_replica_bucket` and `TenantQuotaTests.With_the_store_unreachable_and_fail_local_each_replica_still_holds_the_tenant_to_its_quota` |

## What is not proven yet

- The two instances in the tests run in the same process against a local Redis. The limit has never been measured with replicas on different machines, under load, or with the Compose stack up, and the cost of one Redis round trip per request hasn't been measured.
- The ceiling of twice the `permit` per window is proven on `Gcra.Take` in C#. Against the Lua script, the tests prove the exact burst, the wait, refilling one call and the all-or-nothing check, but not that ceiling.
- Replica clocks don't matter because the script uses Redis's `TIME`, and that's what the skewed-clock test proves. Switching Redis to another node with a different clock (a failover) hasn't been tested, and there the stored TAT could end up ahead of or behind the new clock.
- The hash tag was designed for Redis Cluster, but the lab has never run on a cluster.
- In the demo's Compose file the limit shares Redis with the BFF sessions and the hot cache, in a container capped at 0.25 CPU and a `maxmemory` of 64 MB with `allkeys-lru`. Every request to Accounts, Transfers, Identity and the BFF now runs one or two scripts there, and an anonymous burst, which never reached that Redis before, now writes one key per address. Under memory pressure those keys compete with the sessions, and evicting a session signs the user out. Nothing measures that load yet.
- The Compose Redis uses `allkeys-lru`. Under memory pressure it can evict a caller's key, which comes back with a full budget; that loosens the limit but never refuses more than it should.
- In `local` mode, the in-memory limiter starts empty when the outage begins, since it doesn't track what Redis counted. During the 5 s breaker, the replica decides on its own even if Redis is already back.
- When Redis takes longer than 250 ms, the replica stops waiting, but the script may still run and spend the budget. The same call then counts both in Redis and in the replica's limiter, which never lets extra calls through, and no test measures that effect.
- The 503 description in the OpenAPI contracts doesn't name `rate_limit_unavailable` yet, because the contracts and the TypeScript client weren't regenerated.
- The shared limit is on for Accounts, Transfers, Identity and the BFF, in Compose and in the demo's Compose file. The other services and the Kubernetes manifests still keep the limit in memory. In the demo the change takes effect with the deploy that ships it, and the smoke test that checks the headers only runs during that deploy.
- The 1/N depends on `RATE_LIMIT_REPLICAS` being right. Nothing checks that number against the replicas actually running, and the lab's Compose runs one replica of each service, so the default there is 1.
- The per-e-mail limit (`Auth:EmailMaxPerHour`) still lives in each Identity instance's memory, so with N instances one address can receive up to N times as many messages.
- The `RateLimit-Policy` and `RateLimit` headers aren't declared in the OpenAPI contracts. They follow an IETF draft whose shape may still change.
- The per-tenant quota keeps its token bucket, and its `local` mode isn't turned on anywhere by default. There is no per-tenant quota for reads.
