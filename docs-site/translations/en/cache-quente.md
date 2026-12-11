# Hot read cache and Redis notifier

Two pieces on the read side of Accounts now have a Redis adapter behind a port. Mongo remains the source of truth for the read model, and EventStoreDB for the domain. Without `Redis:ConnectionString` everything runs in memory, as before.

## What exists

| Piece | Port | Adapters |
|---|---|---|
| Hot balance (`GET /accounts/{id}`) | `IHotReadCache` | `InMemoryHotReadCache` (default), `RedisHotReadCache` |
| SSE signal (`GET /accounts/{id}/stream`) | `IAccountChangeNotifier` | `InProcessAccountChangeNotifier` (default), `RedisAccountChangeNotifier` |

The port and the in-memory adapter live in `Lab.Accounts.Application`. The Redis adapters live in `Lab.Accounts.Infrastructure`, the only project that knows `StackExchange.Redis`. The architecture test forbids the application layer and the domain from depending on that package.

Configuration (environment variables, `__` becomes `:`):

| Key | Default | Effect |
|---|---|---|
| `Redis__ConnectionString` | empty | Empty: everything in memory. Set: both Redis adapters. |
| `Cache__HotRead__TtlSeconds` | 5 | Maximum lifetime of an entry since the last accepted write. |

In Compose, `ACCOUNTS_REDIS_CONNECTION=redis:6379` connects `accounts-api` to the `redis` service (profile `core`, 128 MB, `allkeys-lru`, no persistence: it is a cache). `ACCOUNTS_HOT_CACHE_TTL_SECONDS` changes the TTL.

![Reads, projections, and notifications](imagens/diagramas/account-read-path.png)

*Figure: the hot cache and the notifier on the read path.*

## The cache consistency rule

The exact rule, with no revision check against Mongo on every read:

1. Only the `AccountReadModelProjection` projection writes to the cache on purpose, and only after Mongo has confirmed. The order is Mongo, cache, notifier. Whoever receives the SSE signal and rereads already finds in the cache a revision equal to or greater than the one in the signal.
2. The write is `SetIfNewer`: it only writes if the revision is strictly greater than the stored one. In Redis this is a Lua script (`HGET rev`, compare, `HSET`, `PEXPIRE`), atomic on the server. In the in-memory adapter it is an `AddOrUpdate` with the same comparison. The revision never regresses, neither with concurrent writers nor with a slow fill that read Mongo earlier.
3. Reads are read-through. A hit returns the cache value without touching Mongo. A miss reads Mongo and fills the cache with the same `SetIfNewer` rule. A nonexistent account is not stored.
4. The TTL is only renewed by an accepted write. Reading does not renew it. An entry that missed an update dies at most `TtlSeconds` after the last accepted write, and the next read goes to Mongo.
5. Redis down: the read falls back to Mongo and the write is discarded, never becoming an error for the client. Each call has a 250 ms timeout (`OperationTimeout`) and goes through a `CircuitBreaker` (`Lab.Resilience`): 3 consecutive failures open it for 5 s, and during that time the cache is skipped at no cost. After that the breaker lets a probe call through.

What this guarantees and what it does not:

- Guarantees: the revision in the cache never moves backward and never gets ahead of what Mongo has already had, except after a projection rebuild (item below).
- Guarantees: a cache response is at most `TtlSeconds` stale relative to the last accepted write, even if Redis has lost writes since then.
- Does not guarantee: strong reads. Between the commit in Mongo and the write to the cache there is a window of milliseconds in which a read returns the previous revision. If the cache write fails (Redis down), the old entry can be served for up to the TTL. Anyone who needs a strong read uses `GET /accounts/{id}/ledger`, which reads from EventStoreDB and does not go through the cache. The body carries `version`, and the client can compare.
- Does not cover rebuild: `POST /admin/projections/{name}/rebuild` wipes Mongo and reprojects. The cache is not invalidated. Because the replay reproduces the same revisions, the stored value is the same, unless the projector logic changed between versions. In that case the old entry lives until the TTL. There is no `InvalidateAll`.
- The cache stores only `AccountView` (balance, revision, currency, holder, tenant). The statement, the monthly spend, and the daily spend do not go through it. The tenant and owner check still happens after the read, on top of the `AccountView` that came from the cache.

## The Redis notifier

`RedisAccountChangeNotifier` wraps the in-process notifier. Clients connected to the same instance receive through the local path, with no round trip to Redis. The `PUBLISH` to the other instances goes out with `FireAndForget`, on one channel per account (`lab:accounts:changes:{id}`), with the identity of the originating instance inside the message so that the instance does not deliver twice to clients that already received it locally.

Each instance subscribes to an account's channel only while it has at least one SSE client on that account (reference counting). The last client to leave cancels the subscription. The limit of 5 streams per client is still counted per instance.

If Redis goes down: publishing does not block the projection (`FireAndForget`) and clients on the same instance keep receiving. Clients on other instances stop receiving the push. The console falls back to the polling that already existed. The stream endpoint still discards repeated revisions, so a duplicate delivery is harmless.

## How it was proven

| What | Test |
|---|---|
| An equal or lower revision never replaces; concurrent writers; TTL; entry cap | `HotReadCacheTests` (unit) |
| A hit does not touch Mongo; a nonexistent account is not stored; a slow fill does not overwrite the projection | `HotReadCacheTests` |
| A cache that is down, stuck (timeout), or behind an open breaker falls back to the read model and never fails; a caller that gives up does not count as a failure | `HotReadCacheTests` |
| An entry that missed an update dies at the TTL and Mongo wins | `HotReadCacheTests` |
| The projection writes to the cache after the read model and does not fail with a broken cache | `HotReadCacheTests` |
| The same regression and TTL cases against real Redis, including 300 parallel writers | `RedisHotPathTests` (integration) |
| Two notifier instances wired to the same Redis: an event published on one reaches the client of the other, exactly once, and does not reach someone watching another account | `RedisHotPathTests` |
| Unreachable Redis (`localhost:1`): reads come from the read model and the notifier stays local | `RedisHotPathTests` (requires no infrastructure) |
| In-process API with Redis: balance cached after the projection and the stream delivers the change | `RedisHotPathTests` |
| Against the containers with `accounts-api` connected to Redis: `make smoke` 59/59, and `e2e/realtime.spec.ts` 5/5 | executed |
| With Redis stopped: `make smoke` 59/59, with the `Hot read cache ... failed` warnings in the log | executed |

## Measured latency

Measured by `HotReadLatencyTests` (`LAB_BENCH_SAMPLES=2000`): local machine, one node of each (Mongo 7, Redis 7 in containers on Docker Desktop), in-process call to `AccountQueries.GetAsync` without HTTP, a read model document with 200 statement lines, 50 warm-up reads discarded, 2000 samples per case. Two consecutive runs, in ms:

| Path | run | mean | p50 | p95 | p99 | max |
|---|---|---|---|---|---|---|
| Mongo (cache bypassed) | 1 | 1.92 | 0.96 | 10.46 | 11.22 | 24.76 |
| Mongo (cache bypassed) | 2 | 1.53 | 1.13 | 3.79 | 7.94 | 11.54 |
| Redis hit | 1 | 0.32 | 0.28 | 0.49 | 0.74 | 10.29 |
| Redis hit | 2 | 0.34 | 0.30 | 0.55 | 0.95 | 10.18 |
| In-memory hit | 1 and 2 | 0.001 | 0.001 | 0.001 | 0.002 | 0.019 |

Read with care:

- This is loopback, one node, no concurrency, and no load. It says nothing about production, networking between machines, or Redis in a cluster.
- The Mongo tail varied considerably between the two runs (p95 from 10.46 ms to 3.79 ms) and I did not investigate the cause. The Redis median is about 3 to 4 times lower than Mongo's; the Mongo tail is what changes the most. The number serves as an order of magnitude, not as a guarantee.
- The gain depends on document size: the `AccountView` stored in the cache is small, whereas Mongo returns the document with the entire statement and `AccountQueries.GetAsync` discards the statement afterward. With a smaller document, the difference shrinks.
- I did not measure the effect under continuous writes or the real hit rate under user traffic.

## Limits

- No load test was run, and no test of Redis failing in the middle of a burst of writes.
- Two `accounts-api` instances running projections at the same time against the same Mongo were not tested. The proof of cross-instance delivery is at the notifier level, with two objects and one Redis, not with two API processes.
- The ordering between events of the same account in Pub/Sub is Redis's ordering for a single connection. Across `PUBLISH` calls from different instances there is no global order, and the endpoint handles this by discarding revisions that are not greater than the last one sent.
- No authentication or TLS on the Redis connection in Compose: it listens only on the host's `127.0.0.1` and on the Compose network.
- The metric `lab_cache_reads_total{outcome}` (`hit`, `miss`, `error`, `bypassed`) exists, with no dashboard or alert.
