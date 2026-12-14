# Cache stampede: one load per key and spread-out expiry

This page shows how the lab keeps a key that just expired, or was never cached, from turning into a burst of identical reads against the database, and what that does and doesn't prove. It comes down to two small building blocks in `Lab.Resilience`, `SingleFlight<TKey, TValue>` and `TtlJitter`, reused by both cache-aside paths in the repository.

Portuguese version: [../CACHE-STAMPEDE.md](../CACHE-STAMPEDE.md).

## The problem

A cache-aside read checks the cache and, on a miss, goes to the database and fills the cache. If a thousand requests ask for the same account right when its entry disappears, all thousand miss together and all thousand fetch the same document. That's a cache stampede. It gets worse when many keys were written together, say after a deploy or a replay, because they all expire in the same second.

## Where the lab reads cache-aside

| Path | Cache | Source on a miss | What changed |
|---|---|---|---|
| Displayed balance, `GET /accounts/{id}` without `X-Min-Revision` (`AccountQueries.GetAsync`) | `IHotReadCache`: `InMemoryHotReadCache` or `RedisHotReadCache`, behind `FailOpenHotReadCache` | Mongo read model (`IReadModelStore<AccountReadModel>`) | Concurrent misses for the same account share one read; jittered TTL in both adapters |
| Tenant cell in the Ledger (`TenantPlacements.ResolveAsync`) | In-memory dictionary, `Ledger:Placement:CacheSeconds` | Placement directory in the control Postgres | Concurrent misses for the same tenant share one read; jittered expiry |

Everything else was checked and isn't cache-aside. BFF sessions live in Redis as storage, not as a copy of another source; the per-tenant quota uses Redis as a counter; and `Cache-Control: no-store` on responses is an HTTP header. No code uses `IMemoryCache` or `IDistributedCache`.

## One load per key: `SingleFlight`

The first caller to find the key empty starts the load and registers its task in a `ConcurrentDictionary`. Anyone arriving while the load runs finds that task and awaits the same result, so 200 concurrent misses for one account become one Mongo read and one cache write. The load leaves the dictionary as soon as it finishes, before it hands out the result, which means the next miss after that starts a fresh load.

Three decisions shape the behavior:

- If the load fails, every waiter gets the same exception and nothing is kept, neither in the cache nor in the dictionary of loads. The next call tries again.
- Each caller waits on its own `CancellationToken` (`WaitAsync`). A caller that gives up stops waiting, but the shared load keeps going for everyone else because it runs with `CancellationToken.None`. So a client that drops its connection can't take down the read for the clients still waiting. The trade-off is that a load whose callers all gave up still runs to the end, bounded by the driver's own timeouts.
- Coalescing is per process. Each replica has its own dictionary, so N replicas facing the same empty key make up to N reads, one per replica. Coalescing across processes would need a distributed lock, which the lab doesn't have.

For the balance, the load includes filling the cache, so `SetIfNewer` runs once per burst. A hot account still stays out of the cache: its read is coalesced too, but the result goes back to the waiters and is never stored.

## Spread-out expiry: `TtlJitter`

Every accepted cache write gets a TTL drawn uniformly between `TTL × (1 − spread)` and `TTL × (1 + spread)`, with `spread` at 0.2 by default. Keys written in the same second therefore expire across a window instead of all at once. With the default 5 s TTL, each entry lives between 4 s and 6 s. A `spread` of 0 turns jitter off, and a value outside `[0, 1)` stops the service from starting.

| Key | Default | Where |
|---|---|---|
| `Cache__HotRead__TtlJitter` | 0.2 | Hot balance, in both the in-memory and Redis adapters |
| `Ledger__Placement__CacheJitter` | 0.2 | Ledger placement cache |

This changes a number other pages quote: the longest a cached balance can lag after a lost write went from `TtlSeconds` to `TtlSeconds × (1 + spread)`, which is 6 s with the defaults.

## What didn't change

- A read with `X-Min-Revision` goes through neither the cache nor the coalescing. It checks the stream, waits for the projection's signal and rereads Mongo (`FreshReads`), exactly as before.
- A debit never reads the cache. Withdrawals, card purchases and transfers decide on the aggregate loaded from EventStoreDB, and a test walks the dependencies of every Accounts `ICommandHandler` to make sure none of them reaches `IAccountQueries`, `IHotReadCache`, `FailOpenHotReadCache` or `HotReadFlights`.
- The `SetIfNewer` rule, the 250 ms timeout, the breaker and the fallback to Mongo when Redis is down all work as described in [CACHE-QUENTE.md](../CACHE-QUENTE.md).

## How it's proven

| What | Test |
|---|---|
| 200 concurrent calls on one key run exactly one load, and all of them get the value | `SingleFlightTests` (unit) |
| Different keys load independently, and a slow key doesn't hold up another | `SingleFlightTests` |
| A failing load (even one that throws before its first `await`) reaches every waiter, isn't kept, and the next call loads again | `SingleFlightTests` |
| A caller that cancels stops waiting; the load isn't cancelled and delivers the value to the rest | `SingleFlightTests` |
| Jitter stays within ±20% over 100,000 samples, covers the whole band and honors a configured `spread`; 0 turns it off; anything outside `[0, 1)` is refused | `SingleFlightTests` |
| 200 concurrent reads of an uncached account make one read-model read and one cache write | `CacheStampedeTests` (unit) |
| A failing read model: all 50 coalesced reads get the error, the cache stays empty, and the next read goes back to Mongo | `CacheStampedeTests` |
| Hot account: 100 coalesced reads, balance including the shards, nothing written to the cache | `CacheStampedeTests` |
| 2,000 entries written at the same instant with a 10 s TTL: all alive before 8 s, between 800 and 1,200 alive at 10 s, none at 12 s | `CacheStampedeTests` |
| No Accounts command handler depends on the cache or the coalesced reads | `CacheStampedeTests` |
| 200 concurrent resolutions of one tenant (in mixed case) make one directory read; another tenant makes its own; a failure reaches everyone and the next call asks again | `PlacementStampedeTests` (unit) |

The coalescing tests were also checked in reverse: with `SingleFlight` taken out of `AccountQueries`, the three burst tests fail.

## What isn't proven

- Coalescing across processes or replicas. It doesn't exist, and N replicas make up to N reads per key.
- The gain under real load. There was no load test with a key expiring mid-burst, and no measurement of how many Mongo reads coalescing saved in production; there's no metric for it either.
- Jitter in the Redis adapter is covered by the integration tests that were already there (`RedisHotPathTests`, including expiry with a 400 ms TTL and a 900 ms wait), which passed against a local Redis 7; CI starts a Redis before the integration tests. No test measures the distribution of `PEXPIRE` inside Redis itself.
