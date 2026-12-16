# L7 gateway: two Accounts replicas behind YARP

Portuguese original: [GATEWAY.md](../GATEWAY.md)

This page shows how the gateway (`src/Services/Gateway/Lab.Gateway`, port 5095) spreads requests across Accounts replicas, takes a sick replica out of rotation, retries only what is safe to repeat, and shuts down without cutting off a request or an SSE stream halfway through. It also spells out what was proven, by which test, and what was not.

## The design

```mermaid
flowchart LR
    C[Client or BFF] -->|HTTP and SSE| G[YARP gateway :5095]
    G -->|PowerOfTwoChoices| A1[accounts-api<br/>projects]
    G --> A2[accounts-api-2<br/>serves only]
    G -.->|GET /health/ready every 2 s| A1
    G -.-> A2
    A1 --> ES[(EventStoreDB)]
    A2 --> ES
    A1 --> M[(MongoDB)]
    A2 --> M
    A1 <-->|balance signal| R[(Redis)]
    A2 <--> R
```

The gateway is a .NET process running YARP, and it knows nothing about any service's code, which the architecture test `The_gateway_reaches_replicas_only_over_http_and_knows_no_service_code_or_store` enforces. All the routing policy lives in the `ReverseProxy` section of `appsettings.json`. The rest is four small pieces: the passive policy `ConsecutiveFailuresPassivePolicy`, the retry step `ReplayOnTransportFailure`, the stream closer `StreamDrainMiddleware`, and `ShutdownDrain`, which lives in `Lab.Web` and applies to every service.

Both replicas read and write the same EventStoreDB and the same Mongo, so either one can serve any account. In the local Compose stack only the first one runs the projections, and the second starts with `Projections:Run=false`, because two replicas projecting into the same Mongo without coordination would add monthly spending up twice. The service can already elect a leader through a Postgres lease, with a fencing token on every checkpoint write ([LEADER-ELECTION.md](LEADER-ELECTION.md)), but Compose does not turn that election on yet. The SSE balance signal comes out of the projection and reaches the other replica through Redis, so a stream open on replica 2 still sees a deposit that replica 1 projected.

## Load balancing: PowerOfTwoChoices, and why not LeastRequests

Both policies look at the same number: how many requests this gateway has in flight to each replica. What differs is how they pick.

- `LeastRequests` scans every replica, takes the one with the lowest count, and on a tie keeps the first in the list. With light, sequential traffic, which is what the lab sees, every count is zero, so everything lands on replica 1. With several gateways in front, they all see the same "emptiest" replica at the same moment and rush it together, the classic herd effect.
- `PowerOfTwoChoices` draws two replicas at random and keeps the less busy of the two. It costs O(1), spreads traffic even when nobody is busy because the draw breaks the tie, and still steers away from an overloaded replica under load, without several gateways agreeing on the same pick.

That is why the cluster uses `PowerOfTwoChoices`. One side effect matters for SSE: an open stream counts as an in-flight request for as long as it lasts, so a replica holding many streams gets fewer new requests. For cheap streams that is fine, but you should know it happens.

## Active health: `/health/ready`

Every service built on `Lab.Web` now answers on two routes:

| Route | Question | When it returns 503 |
|---|---|---|
| `/health` | Is the process alive? | Never because of draining |
| `/health/ready` | Can I take new work? | From the moment shutdown starts |

The gateway probes `/health/ready` on each replica every 2 s with a 1 s timeout. After 2 failures in a row (`ConsecutiveFailuresHealthPolicy.Threshold`) the replica leaves the pool, and one good probe brings it back. In the worst case a replica that stopped being ready still gets traffic for about 4 s, which sets the minimum drain time described below.

## Passive health: consecutive transport failures

The active probe sees a replica every 2 s, but real traffic sees trouble sooner. The `ConsecutiveFailures` policy counts transport failures in a row per replica: connection refused, connection dropped before the answer, timeout, and a body cut off by the replica. On the third one (`PassiveConsecutiveFailures.Threshold`) the replica is out for 10 s (`ReactivationPeriod`) and then comes back as "unknown", which means available until something says otherwise.

Only failures to talk to the replica count. A 4xx or 5xx is the service answering, so it does not count, because a 503 `ledger.tenant_migrating` or a 422 business rule says nothing about the process's health. A client that gave up does not count either. We picked consecutive failures over YARP's built-in failure rate (`TransportFailureRate`) because, with little traffic, a rate needs a minimum volume in its window before it can decide, while three failures in a row take a dead replica out within the first few requests.

## Retries: only what is safe to repeat

When the chosen replica cannot be reached, or drops the connection before answering, the gateway sends the same request to another replica it has not tried yet, up to 3 attempts in total. That applies only to:

- `GET`, `HEAD` and `OPTIONS`;
- writes that carry an `Idempotency-Key` with a body of up to 64 KiB, buffered in memory so it can be sent again. Repeating is safe because the service answers a repeated key with the first result, which is the money rule in [AGENTS.md](../../AGENTS.md).

A write without an `Idempotency-Key` is never repeated, and the caller gets a 502. Nothing is repeated once the first byte of the response has gone out to the client either, and that includes an SSE stream already open: it ends, and the client reconnects with `Last-Event-ID`.

### The documented bound when a replica dies

As long as at least one other replica is ready, no read and no keyed write fails because a replica died before answering. At most, these fail:

- writes without an `Idempotency-Key` that were in flight on the dead replica, plus the ones the gateway sent to it before taking it out (up to the third consecutive failure or the next active probe, whichever comes first);
- responses that had already started streaming, such as an open SSE stream or a large body halfway through the copy.

In the test `Killing_a_replica_under_load_fails_no_read_and_no_keyed_write`, 16 clients in parallel send reads, keyed writes and unkeyed writes for 3 s against three replicas that take 20 ms to answer, and one replica is killed with its connections aborted in the middle. Across five back-to-back runs, between 560 and 721 reads and between 555 and 720 keyed writes went through without a single failure, while 0 to 6 unkeyed writes (out of 550 to 715) came back as 502. The test requires zero failures for reads and keyed writes, and at most 16 for unkeyed writes, one per client in flight.

With the real Accounts service there is one more case that the stand-in replicas do not have. If the replica dies after reserving the `Idempotency-Key` in Mongo but before storing the result, the replay on the other replica finds the key reserved and answers 409 `idempotency.in_progress`. That 409 is safe, because nothing runs twice, but it is still a failure for the caller, who has to repeat the same key later, and the response's `Retry-After` says how long the reservation has left. Once the 30 s reservation is over, the repeat runs the command again and returns success without repeating the effect, as [The window between storing the event and storing the key](#the-window-between-storing-the-event-and-storing-the-key) explains. So the bound reads like this: with real replicas, keyed writes that were in flight on the dead replica may come back as 409 `idempotency.in_progress`, and reads still never fail.

## Draining: shutting down without cutting anyone off

Shutdown happens in two steps, set by `Shutdown:DrainSeconds` and `Shutdown:GraceSeconds`:

1. On `SIGTERM` the process starts answering 503 on `/health/ready` but keeps serving normally for `DrainSeconds`. That is the window for the balancer in front to notice and stop sending new work.
2. When the wait is over, open SSE streams get `event: end` with `{"reason":"draining"}`, and Kestrel stops accepting connections and waits up to `GraceSeconds` for the requests still running.

On the Accounts replicas, `make up-gateway` sets `DrainSeconds=5`, above the roughly 4 s the active probe needs to take a replica out. Without configuration the wait is zero and the grace is 30 s, the .NET default, so services that are not behind the gateway behave exactly as before.

The gateway drains the same way (5 s and 20 s in its `appsettings.json`). The hard case is an SSE stream passing through it: when YARP cancels a copy that has already started, it drops the connection on purpose, so the client never mistakes a truncated response for a complete one. For an event stream that is worse than ending it, because the client sees an error instead of a clean end. `StreamDrainMiddleware` handles it like this: when the drain says close, it waits for the end of the current frame (`\n\n`), writes the `end` event with `draining`, cancels the call to the replica, and completes the response properly, final chunk included. If the frame does not close within 1 s (`Gateway:Drain:FrameBoundaryWaitMs`), it drops the connection instead, because half an event would be worse.

## SSE without buffering

YARP writes each piece it reads from the replica into the response body as soon as it arrives, and Kestrel sends every write to the client without holding it back. On top of that, the gateway has no compression or any other middleware that would hold bytes. The test `Server_sent_events_cross_the_gateway_one_at_a_time_without_buffering` proves it without relying on timing: the replica sends the first event and then waits until the test has received that event through the gateway, and only then releases the second one. If the gateway held the response back, the test would never see the first event and would fail on a timeout.

## Routing by tenant to the Ledger cell: next step

This was left out on purpose. A Ledger cell today is a Postgres database, not a process: a single Ledger service routes each journal to the tenant's cell internally (`CellRoutedJournalStore`, with `TenantPlacements`), and there is no Ledger per cell for the gateway to choose. Routing by tenant at the gateway would first need one Ledger process per cell. Then the gateway would read the tenant from the token, which it does not validate today, and look up the placement through a cache. Building only half of that would create a route with nowhere to go. The next step is designed like this:

1. Run one Ledger per cell, each configured with only its own cell.
2. In the gateway, one YARP cluster per cell, and a per-request cluster choice from the tenant in the validated token, reading `TenantPlacements` with the same cache and single-flight the Ledger already uses.
3. Lean on the fence that already exists: a stale route lands on a cell where the tenant is `moved` or `frozen`, which answers 503 `ledger.tenant_migrating` with `Retry-After`, and the client retries with the same key once the gateway's cache has turned over.

## Kubernetes

The gateway did not go into the k3s manifests. Accounts, EventStoreDB and Mongo are not in the local cluster (`deploy/k8s` holds FakeBank, Ledger, AgentTools and the checkout consumers), and a gateway pointing at a service that does not exist there would be a manifest with nothing to prove. Inside a cluster, a `Service` already spreads load per connection (L4); an L7 gateway starts paying off once Accounts moves into the cluster, pointed at a headless `Service` so it sees each pod.

## How to run it

```bash
make up-gateway      # EventStoreDB, Mongo, Redis, MinIO, both replicas and the gateway at http://localhost:5095
curl -s localhost:5095/health/ready
make down-gateway    # stops the gateway and the second replica
```

`make up-gateway` turns on Redis in the replicas (`ACCOUNTS_REDIS_CONNECTION=redis:6379`) so SSE signals cross between them, and sets `ACCOUNTS_DRAIN_SECONDS=5`. The Compose `gateway` profile only starts when you ask for it, so the usual stack does not pay for the second replica's memory.

### What we saw with the real replicas

We ran the profile in an isolated Compose project, with rate limits raised so we would not be measuring the limiter, and a script that talks only to the gateway (with a token signed by the `.env` key, never printed). The numbers below come from several rounds on a single machine, so read them as proof of behavior, not capacity.

- Four SSE streams for the same account, opened through the gateway, landed two on each replica, and every one of them received the event for each of the 20 deposits made through the gateway. The streams on replica 2 got the deposits projected by replica 1 through Redis.
- With `docker stop` on replica 2 (5 s drain), in the four rounds we measured, the stop took 5.2 to 5.3 s, every deposit made during the drain (59 to 71 per round) came back 200, and the two streams pinned to replica 2 got `end` with `draining` 5.0 s after the stop, while the other two stayed open.
- With `docker kill` on replica 2 in the middle of the load (8 clients, reads and keyed deposits, one account per client), no read failed in six rounds (1,153 to 1,441 per round). Of the keyed writes, 0 to 2 per round came back as 409 `idempotency.in_progress`, as explained above. In two rounds the sum of the balances was one above the number of accepted deposits, which means one write that got a 409 had in fact been stored. In the three rounds where we repeated those keys 32 s later, every one returned 200 and the sum matched the accepted deposits, with no duplicate.
- With `docker stop` on the gateway itself and an SSE stream open through it, the stream got `end` with `draining` 5.2 s later, and the chunked response finished with its final chunk, with no connection reset.

The last point of the `docker kill` round exposed a gap that isn't the gateway's and applies to any process crash: the same key, repeated after its reservation expired, ran the command again. It has been reproduced and closed, and the next section shows how.

## The window between storing the event and storing the key

`IdempotentCommandHandler` reserves the key in Mongo, runs the command, which appends the event to EventStoreDB, and only then stores the key's result. Those are two databases with no transaction across them, so a process that dies between the two steps leaves the event stored and the key reserved with no result. The reservation expires after 30 s, and from then on the same key runs the command again. Until this change the aggregate only recognized a repeat by its `reference`, so a deposit, withdrawal or card purchase without a `reference` was applied twice.

### Reproduced before the fix

The `CrashedIdempotencyTests` suite (`tests/Unit/Lab.Accounts.Tests`) builds two processes that share one event store and one key store, the latter with the reservation rules of `MongoIdempotencyStore` and a clock the test moves forward. The first process dies right after the append, without completing or releasing the key. The second one gets the retry, answers 409 `idempotency.in_progress` while the reservation holds, and after 30 s runs the command again. On the previous code, a deposit of 25 without a `reference` on an account holding 100 ended at 150 instead of 125, and the withdrawal and the card purchase ended at 50 instead of 75.

The same suite found a second path that needs no crash at all. When the append succeeds and storing the result throws, the decorator releases the key, and an immediate retry applied the effect again. Against a real EventStoreDB and the real `MongoIdempotencyStore` (`CrashedIdempotencyRealInfraTests`, on one local machine), the previous code ended at 140 instead of 120 after a deposit, a withdrawal and a purchase were retried, and at 150 instead of 125 in the slow process case described below.

### The fix: the event id comes from the key

Every keyed write in Accounts now stores its event under an id derived from the operation, the account's stream and the `Idempotency-Key` (`DerivedId`, a version 8 UUID taken from SHA-256), and the aggregate remembers the derived ids of events that have no `reference`. Every attempt with the same key on the same account computes the same id, finds its own event on the account and does nothing, just like a repeated `reference`. Each account belongs to a single tenant, so the stream already carries the tenant, and putting the operation into the hash keeps a deposit and a withdrawal that share a key apart.

What closes the hardest case is that the check runs inside the aggregate's decision, not before it. If the first process didn't die but was only slow past the 30 s, both processes decide on the same version of the account, and whichever appends last fails the expected revision check. It then reloads the account, finds the other process's event and returns success without writing anything. The test `A_slow_first_attempt_that_appends_after_the_retry_already_did_is_turned_away_by_the_expected_revision` forces that order by holding the first process's append until the second one is done, and the version against a real EventStoreDB ends with a single deposit.

### Why not the other options

- Storing the key's result in the same unit as the event would mean moving the key into EventStoreDB or the event into Mongo. EventStoreDB has no transaction across streams, and a stream just for keys would be a second append with the same window.
- Searching the stream's metadata for an event carrying the key, when an expired reservation is taken over, handles the crash but not the slow process, which reloads after the revision conflict and decides again without looking at metadata. It would also force a read of the whole stream, because the account loads from its snapshot.
- Using the key as the `reference` would change the meaning of a field the client picks and sees on the statement, and it would confuse two different operations that happen to use the same key on the same account.

The derived id changes the shape of no event, because every event already had an `eventId`. The snapshot gained an optional `keyedEvents` field that older snapshots simply don't have, which is why the approved replay file changed only by that empty field. Events stored before this change have version 7 ids and stay out of the set, so the protection covers writes made by the new version, and a write from the old version that fell into the window just before the upgrade can still repeat.

### The paths covered

| Path | Why a retry after the crash doesn't repeat the effect | On the previous code |
|---|---|---|
| Deposit, withdrawal and card purchase without a `reference` | Id derived from the key, recognized by the account | Applied twice |
| Transfer debit (`transfers-out`) | The `reference` is the key itself, and the id is now derived too | Already safe |
| Transfer credit and refund | The saga's `{key}:credit` and `{key}:refund` references | Already safe |
| Credit to a hot account | The shard token is the `reference` or the key | Already safe |
| A deposit that landed on the account before it turned hot | The primary account recognizes the derived id before it routes the credit to a shard, and a process that already knew the account was hot checks the ids it held when it turned hot | Credited again on a shard |

The parameterized test runs the seven paths of the first four rows through both windows, the crash with an expired reservation and the error after the append, and the paths that were already safe stay in as regression guards. The last case has its own test, which also fails when the primary account check is taken out.

### The same hole in the Ledger

The Ledger used to keep its keys in memory only, so a restart forgot all of them. Fund holds already took their id from the tenant and the key, but card authorizations through the API, payout requests and term deposit openings minted a new id on every attempt, so a retry after a restart opened another authorization, payout or deposit and held the money again. All three now use `DerivedId` with the tenant and the key, the way fund holds do. The retry finds the existing aggregate and returns the same id, a payout the first process couldn't send goes out under the same bank reference, and the same key with a different body gets 422 `idempotency.key_reuse`. `RestartIdempotencyTests` (`tests/Unit/Lab.Ledger.Tests`) failed on all three before the change and passes now. Later, the Ledger's keys moved to Postgres, next to the book, so a retry also gets the original response back byte for byte after a restart ([LEDGER.md](LEDGER.md#durable-idempotency)).

### The gaps that were left, closed one by one

The derived id left five gaps behind. Each one first got a test that failed on the previous code, and only then the fix.

#### Keys scoped by tenant and by caller

The key store scoped a key by command type and nothing else, so two tenants, or two customers of the same tenant, that picked the same `Idempotency-Key` fought over the same document. With different bodies, the second one got 422 `idempotency.key_reuse` for a write it never made; with identical bodies, it would have received the other one's stored result. `IdempotentCommandHandler` now adds the tenant and the token's `sub` to the scope (`IdempotencyScope` receives them right after authentication, encoded so that a slash in a name can't merge two owners), which makes the Mongo id `{command}/{tenant}/{caller}|{key}`. The caller is the customer, or the service itself when another service makes the call, as the transfer credit does, and it is the same on every retry of a write. Outside an HTTP request the scope stays the command alone. Old documents don't record the tenant, so there is no way to move them to the new id. Instead, a key that finds no document under the new scope looks up the old one and reuses it only when the request hash is identical, and then stores the answer under the new scope as well. An identical hash takes the same command, with the same account or, for an opening, the same tenant and customer, and another tenant's account already answers 404 before the handler runs, which means the old path only ever answers the write that stored it. When the hash differs, the old key is ignored and blocks nobody. `TenantIsolationTests` showed 422 for the second tenant and for the second customer using the same key, and now shows 201 and 200, each with its own balance.

#### Opening an account

The account id now comes from `DerivedId.For("open-account", "{tenant}/{customer}", key)`. An opening repeated after a crash, or after an error that followed the append, finds the account that already exists and returns the same id, and the same key with another currency gets 422 `idempotency.key_reuse`. On the previous code, the new `CrashedIdempotencyTests` counted two accounts opened for the same customer instead of one.

#### A cancelled term deposit

When an opening can't lock the principal, the deposit is cancelled and the first answer is the error, for example 422 `ledger.insufficient_funds`. Since the decorator doesn't store failures, an immediate retry with the same key, no restart needed, used to return success with the id of the cancelled deposit. We chose to keep the retry an error, because the first attempt failed and a 2xx would make the caller believe the money was invested: the answer is 422 `deposit.cancelled`, with the deposit id in the message and an instruction to send a new key. Returning the resource with its current state would be the right call if the first answer had been a success, but a deposit only reaches cancelled without ever having been active, so the first answer was never a success. No money moves in either case, and a new key opens another deposit as usual.

#### A credit to an account that turned hot between attempts

A process that already knew the account was hot sent a credit without a `reference` straight to a shard. The hot account directory now keeps, next to the shard count, the derived ids the primary account held when it was seen hot. That set never changes again, because from then on every credit goes to a shard, so the check runs in memory without reading the primary. The new test turns the account hot in the very process that receives the retry, and it ended at 175 instead of 150.

#### The 409 while the reservation holds

The 409 `idempotency.in_progress` is still the contract, but it now carries `Retry-After` and `retryAfterSeconds` in the body. With Mongo, the value is the time left on the reservation, so it marks the point after which a retry is certain not to run into this reservation; retrying earlier is safe too and gets the stored result if the first attempt has finished. When the store doesn't know the reservation's age, as with the in-memory one, the value is 1 s. The OpenAPI contract describes the 409 with the header on every keyed write, and the TypeScript client was generated again.

### What is still out

- The set of derived ids grows with the account, like the set of references, and travels in the snapshot. The hot account directory keeps a copy of that set for each hot account in every process.
- The old document of a key, stored before the tenant scope, is only read when the new key has no document; no job deletes or converts the old ones, and Mongo still has no TTL on keys.
- While the reservation holds, the key still answers 409 for up to 30 s. `Retry-After` tells the caller how long to wait, but it doesn't shorten the wait after a crash.
- The tests trigger the crash by injecting a fault between the append and storing the key, in memory and against a real EventStoreDB and Mongo on one local machine. None of them kills a real process in the middle of an append, and the tenant scope was proven through the in-memory API and through `MongoIdempotencyStore` against a real Mongo, not with two replicas.


## Proof

| What | Where |
|---|---|
| Requests spread across three replicas (300 reads, each replica above 50) | `Requests_spread_across_every_replica` |
| A replica answering 503 on `/health/ready` stops getting requests (0 out of 100) and comes back after a good probe | `A_replica_that_reports_not_ready_stops_getting_traffic_and_gets_it_back_when_ready` |
| Three consecutive transport failures take the replica out, reads go to the other one without errors, and the replica returns after the period | `Consecutive_transport_failures_eject_a_replica_passively_and_the_reads_are_replayed_elsewhere` |
| Killing a replica under load fails no read and no keyed write | `Killing_a_replica_under_load_fails_no_read_and_no_keyed_write` |
| A write without a key is not repeated (502) | `A_write_without_an_idempotency_key_is_not_replayed` |
| SSE crosses the gateway one event at a time | `Server_sent_events_cross_the_gateway_one_at_a_time_without_buffering` |
| While draining, `/health/ready` turns 503 and an in-flight request finishes with 200 | `Draining_reports_not_ready_and_lets_an_in_flight_request_finish` |
| While draining, an open SSE stream ends with `end` `draining` and the gateway stops in under 5 s | `Draining_ends_an_open_event_stream_with_an_end_event_instead_of_a_reset` |
| A key repeated after a crash between the append and the key, or after an error that followed the append, applies the command once on every keyed Accounts path | `CrashedIdempotencyTests` (`Lab.Accounts.Tests`) |
| The same against a real EventStoreDB and Mongo, including the slow process that appends after the retry | `CrashedIdempotencyRealInfraTests` (`Lab.Accounts.IntegrationTests`) |
| Card authorizations, payouts and term deposits repeated after a Ledger restart land on the same aggregate; a deposit cancelled at opening answers a retry with 422 `deposit.cancelled` | `RestartIdempotencyTests` (`Lab.Ledger.Tests`) |
| The same key in two tenants or two customers neither blocks nor returns the other one's result | `TenantIsolationTests` (`Lab.Accounts.IntegrationTests`), `IdempotencyTests` (`Lab.BuildingBlocks.Tests`) |
| The Mongo id carries the tenant and the caller, and a document from before the scope only answers the identical request | `MongoIdempotencyScopeTests` (`Lab.Accounts.IntegrationTests`) |
| Opening an account again after a crash returns the same account | `CrashedIdempotencyTests` (`Lab.Accounts.Tests`) |
| The 409 `idempotency.in_progress` carries `Retry-After`, and the contract says so on every keyed write | `IdempotencyInProgressTests` (`Lab.Accounts.IntegrationTests`) |
| In a `Lab.Web` service: readiness at 503, `/health` at 200, a new request served during the wait, and SSE closed with `draining` | `ShutdownDrainTests` (`Lab.BuildingBlocks.Tests`) |

The gateway tests (`tests/Integration/Lab.Gateway.IntegrationTests`) start the real gateway in front of stand-in replicas, each on a Kestrel server with a real port, because what is under test is the gateway's behavior, and a stand-in lets the test control readiness, latency and death. They need no infrastructure and run in CI. To make sure they measure what they claim, each one was also checked in reverse: without retries (`Gateway:Retry:MaxAttempts=1`) the kill test fails, without passive health the passive test fails, and without `StreamDrainMiddleware` the draining SSE hangs until the grace period and the test fails.

## Limits (read before you claim anything)

- Real Accounts replicas behind the gateway were exercised only in the local Compose stack on one machine; no automated test starts two real replicas, and the public demo still runs one replica with no gateway.
- In the local Compose stack only replica 1 projects. If it goes down, read-model reads and SSE stop moving forward until it comes back, even though writes keep working on replica 2. Leader election with `Leadership:ConnectionString` fixes that and is proven by tests ([LEADER-ELECTION.md](LEADER-ELECTION.md)), but Compose does not turn it on yet.
- Without election, `HotAccountSweeper` and `StatementExportWorker` run on both replicas. With it, each one runs only on the holder of its own lease.
- The per-caller limit lives in each replica's memory, so with two replicas it doubles (already documented in [LIMITES-E-DEGRADACAO.md](../LIMITES-E-DEGRADACAO.md)). And since the gateway is not in the trusted proxy list, the per-address limit for callers without a token now sees the gateway's IP.
- There is one gateway, and it becomes a single point of failure itself; the resilience described here is about the replicas behind it.
- The gateway neither validates tokens nor applies rate limits. It only forwards, and the service still decides.
- There was no load test through the gateway and no measurement of the latency it adds.
