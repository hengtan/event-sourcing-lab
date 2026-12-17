# Hot read cache and Redis notifier

This page shows how the Accounts hot balance and real-time signal use Redis, which rule keeps the cache consistent, and what was measured. Both pieces on the read side now have a Redis adapter behind a port, but Mongo is still the source of truth for the read model, and EventStoreDB for the domain. Without `Redis:ConnectionString`, everything runs in memory, as before.

## What exists

| Piece | Port | Adapters |
|---|---|---|
| Hot balance (`GET /accounts/{id}`) | `IHotReadCache` | `InMemoryHotReadCache` (default), `RedisHotReadCache` |
| SSE signal (`GET /accounts/{id}/stream`) | `IAccountChangeNotifier` | `InProcessAccountChangeNotifier` (default), `RedisAccountChangeNotifier` |

The port and the in-memory adapter live in `Lab.Accounts.Application`. The Redis adapters live in `Lab.Accounts.Infrastructure`, the only project that knows `StackExchange.Redis`, and the architecture test forbids the application layer and the domain from depending on that package.

Configuration comes from environment variables, where `__` becomes `:`:

| Key | Default | Effect |
|---|---|---|
| `Redis__ConnectionString` | empty | Empty: everything in memory. Set: both Redis adapters. |
| `Cache__HotRead__TtlSeconds` | 5 | Lifetime of an entry since the last accepted write, before jitter. |
| `Cache__HotRead__TtlJitter` | 0.2 | Spreads each TTL by ±20%, so with 5 s an entry lives between 4 s and 6 s ([CACHE-STAMPEDE.md](en/CACHE-STAMPEDE.md)). |

In Compose, `ACCOUNTS_REDIS_CONNECTION=redis:6379` connects `accounts-api` to the `redis` service (profile `core`, 128 MB, `allkeys-lru`, no persistence, since it's a cache), and `ACCOUNTS_HOT_CACHE_TTL_SECONDS` changes the TTL.

![Reads, projections, and notifications](imagens/diagramas/account-read-path.png)

*Figure: the hot cache and the notifier on the read path.*

## The cache consistency rule

Here's the exact rule, which avoids checking the revision against Mongo on every read:

1. Only the `AccountReadModelProjection` projection writes to the cache on purpose, and only after Mongo has confirmed. The order is Mongo, cache, notifier, so whoever receives the SSE signal and rereads already finds a revision in the cache equal to or greater than the one in the signal.
2. The write is `SetIfNewer`: it only writes if the revision is strictly greater than the stored one. In Redis that's a Lua script (`HGET rev`, compare, `HSET`, `PEXPIRE`), atomic on the server; in the in-memory adapter it's an `AddOrUpdate` with the same comparison. So the revision never regresses, neither with concurrent writers nor with a slow fill that read Mongo earlier.
3. Reads are read-through. A hit returns the cache value without touching Mongo, while a miss reads Mongo and fills the cache with the same `SetIfNewer` rule. A nonexistent account is not stored.
4. Only an accepted write renews the TTL, and reading doesn't. That's why an entry that missed an update dies at most `TtlSeconds × (1 + TtlJitter)` after the last accepted write (6 s with the defaults), and the next read goes to Mongo. Concurrent misses for the same account in one process share a single Mongo read and a single fill, as [CACHE-STAMPEDE.md](en/CACHE-STAMPEDE.md) explains.
5. When Redis is down, the read falls back to Mongo and the write is discarded, so it never becomes an error for the client. Each call has a 250 ms timeout (`OperationTimeout`) and goes through a `CircuitBreaker` (`Lab.Resilience`): 3 consecutive failures open it for 5 s, and during that time the cache is skipped at no cost. After that, the breaker lets a probe call through.

What the rule guarantees, and what it doesn't:

- The revision in the cache never moves backward and never gets ahead of what Mongo has already had, except after a projection rebuild (item below).
- A cache response is at most `TtlSeconds × (1 + TtlJitter)` stale relative to the last accepted write, even if Redis has lost writes since then.
- The rule doesn't guarantee strong reads. Between the commit in Mongo and the write to the cache there's a window of milliseconds in which a read returns the previous revision, and if the cache write fails (Redis down), the old entry can be served for up to the TTL. If you need a strong read, use `GET /accounts/{id}/ledger`, which reads from EventStoreDB and doesn't go through the cache; the body carries `version`, so the client can compare.
- The rule doesn't cover rebuilds either. `POST /admin/projections/{name}/rebuild` wipes Mongo and reprojects, but the cache is not invalidated. Because the replay reproduces the same revisions, the stored value stays the same, unless the projector logic changed between versions; in that case, the old entry lives until the TTL. There is no `InvalidateAll`.
- The cache stores only `AccountView` (balance, revision, currency, holder, tenant). The statement, the monthly spend and the daily spend don't go through it, and the tenant and owner check still happens after the read, on top of the `AccountView` that came from the cache.

## The Redis notifier

`RedisAccountChangeNotifier` wraps the in-process notifier, so clients connected to the same instance receive through the local path, with no round trip to Redis. The `PUBLISH` to the other instances goes out with `FireAndForget`, on one channel per account (`lab:accounts:changes:{id}`), with the identity of the originating instance inside the message so that the instance does not deliver twice to clients that already received it locally.

Each instance subscribes to an account's channel only while it has at least one SSE client on that account (reference counting), and the last client to leave cancels the subscription. The limit of 5 streams per client is still counted per instance.

If Redis goes down, publishing doesn't block the projection (`FireAndForget`) and clients on the same instance keep receiving. Clients on other instances stop getting the push, though, and the console falls back to the polling that already existed. The stream endpoint still discards repeated revisions, so a duplicate delivery is harmless.

## Reading your own write with X-Min-Revision

Every Accounts write already returns `version`, the stream revision after the command. If you just made a deposit and want the new balance from the read model, send that number in `X-Min-Revision` on `GET /accounts/{id}` or `GET /accounts/{id}/statement`, and the read waits for the projection to get there before it answers. Without the header nothing changes: the read still goes through the hot cache, with the staleness described above.

With the header, the read goes like this:

1. A value that isn't a non-negative integer gets a 400 `read.invalid_min_revision`.
2. The read checks the stream in EventStoreDB. An unknown account is a 404, and a revision the stream never reached gets a 400 `read.revision_not_written` right away, because waiting would not fix it.
3. The read subscribes to the account's notifier before it reads Mongo, so a change that lands between the read and the wait isn't lost. If the read model is already at the requested revision, the answer goes out immediately.
4. Otherwise the read waits for the signal the projection already publishes after it writes to Mongo. Nothing polls: each read makes one Mongo query before the wait and one after, and the wait lasts at most `ReadYourWrites:MaxWaitMilliseconds` (1000 ms by default).
5. If the projection caught up, you get a 200 with the document read again from Mongo, bypassing the cache. If it didn't, you get a 409 `projection.behind` with `Retry-After: 1` and the `minRevision` and `currentRevision` fields in the body.

The 409 is a deliberate choice. 425 Too Early exists for replayed TLS early data (RFC 8470), and an HTTP client may handle it in ways that have nothing to do with projections. A 503 would say the service is down, burn error budget and page someone, when the read is correct and only arrived too early. A 409 says the resource's current state doesn't yet satisfy what the request requires, and `Retry-After` makes it clear the condition is temporary. If you can't wait, `GET /accounts/{id}/ledger` reads the stream.

The wait is bounded at both ends: the time cap holds whatever the cause, including Redis being down or a stopped projection, and a client that gives up cancels the wait along with its request. A read with the header costs one stream read (with a snapshot), one or two Mongo queries and one notifier subscription while it waits.

## How it was proven

| What | Test |
|---|---|
| An equal or lower revision never replaces; concurrent writers; TTL; entry cap | `HotReadCacheTests` (unit) |
| A hit does not touch Mongo; a nonexistent account is not stored; a slow fill does not overwrite the projection | `HotReadCacheTests` |
| A cache that is down, stuck (timeout), or behind an open breaker falls back to the read model and never fails; a caller that gives up does not count as a failure | `HotReadCacheTests`; the test for a caller that gives up cancels the token right after the call, not with a 50 ms timer, which on a slow runner fired after the cache's 250 ms cap and turned into a cache failure |
| An entry that missed an update dies at the TTL and Mongo wins | `HotReadCacheTests` |
| The projection writes to the cache after the read model and does not fail with a broken cache | `HotReadCacheTests` |
| The same regression and TTL cases against real Redis, including 300 parallel writers | `RedisHotPathTests` (integration) |
| Two notifier instances wired to the same Redis: an event published on one reaches the client of the other, exactly once, and does not reach someone watching another account | `RedisHotPathTests` |
| Unreachable Redis (`localhost:1`): reads come from the read model and the notifier stays local | `RedisHotPathTests` (requires no infrastructure) |
| In-process API with Redis: balance cached after the projection and the stream delivers the change | `RedisHotPathTests` |
| Against the containers with `accounts-api` connected to Redis: `make smoke` 59/59, and `e2e/realtime.spec.ts` 5/5 | executed |
| With Redis stopped: `make smoke` 59/59, with the `Hot read cache ... failed` warnings in the log | executed |
| `X-Min-Revision`: an immediate answer when the read model is already there, a wait that ends on the signal of the requested revision, giving up at the cap with the current revision, an account not projected yet, cancellation by the client | `FreshReadsTests` (unit) |
| With real EventStoreDB and Mongo and a 600 ms delay injected into the account's projection: without the header the balance is still the old one, with the header the answer is a 200 with the new balance, and the statement shows the withdrawal right after it | `ReadYourWritesTests` (integration) |
| The account's projection stopped: 409 `projection.behind` with `Retry-After: 1` after a 0.8 s wait, on the statement too, and a 200 as soon as the projection resumes | `ReadYourWritesTests` |
| A revision never written and a malformed header get a 400 without waiting; an unknown account is a 404 | `ReadYourWritesTests` |

## Measured latency

The numbers come from `HotReadLatencyTests` (`LAB_BENCH_SAMPLES=2000`) on a local machine with one node of each (Mongo 7, Redis 7 in containers on Docker Desktop). The call goes in process to `AccountQueries.GetAsync`, without HTTP, against a read model document with 200 statement lines, with 50 warm-up reads discarded and 2000 samples per case. There were two consecutive runs, in ms:

| Path | run | mean | p50 | p95 | p99 | max |
|---|---|---|---|---|---|---|
| Mongo (cache bypassed) | 1 | 1.92 | 0.96 | 10.46 | 11.22 | 24.76 |
| Mongo (cache bypassed) | 2 | 1.53 | 1.13 | 3.79 | 7.94 | 11.54 |
| Redis hit | 1 | 0.32 | 0.28 | 0.49 | 0.74 | 10.29 |
| Redis hit | 2 | 0.34 | 0.30 | 0.55 | 0.95 | 10.18 |
| In-memory hit | 1 and 2 | 0.001 | 0.001 | 0.001 | 0.002 | 0.019 |

Read these numbers with care:

- This is loopback, on one node, with no concurrency and no load, so it says nothing about production, networking between machines or Redis in a cluster.
- The Mongo tail varied considerably between the two runs (p95 from 10.46 ms to 3.79 ms), and I didn't investigate the cause. The Redis median is about 3 to 4 times lower than Mongo's, while the Mongo tail is what changes the most. In other words, treat the number as an order of magnitude, not a guarantee.
- The gain depends on document size. The `AccountView` stored in the cache is small, whereas Mongo returns the document with the entire statement and `AccountQueries.GetAsync` discards the statement afterward, which means the difference shrinks with a smaller document.
- I did not measure the effect under continuous writes or the real hit rate under user traffic.

## Limits

- No load test was run, and no test of Redis failing in the middle of a burst of writes.
- Two `accounts-api` instances running projections at the same time against the same Mongo were not tested. Cross-instance delivery is proven at the notifier level, with two objects and one Redis, not with two API processes.
- The ordering between events of the same account in Pub/Sub is Redis's ordering for a single connection. Across `PUBLISH` calls from different instances there is no global order, and the endpoint handles this by discarding revisions that are not greater than the last one sent.
- The Redis connection in Compose has no authentication or TLS, and Redis listens only on the host's `127.0.0.1` and on the Compose network.
- The `X-Min-Revision` wait was proven in a single process. With the Redis notifier switched on the test passes, but the signal arrives through the local path of the same instance; a projection running on one replica while the read lands on another was not tested. There's also no metric for how many reads end in a 409.
- The metric `lab_cache_reads_total{outcome}` (`hit`, `miss`, `error`, `bypassed`) exists, but it has no dashboard or alert.
