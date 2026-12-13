# Load testing, with honest numbers

This page shows you how to run the load test again, what it measured and where the stack saturated.

> First, the caveat: this is a local run on a single node in Docker, and **it is not a capacity claim**. The numbers below describe how this machine behaved on one afternoon, with the load generator running on the same machine as the services. So use them to find bottlenecks and to compare before and after a change, not to predict production.

## How to run it again

You need the stack up (`make up-services`, `make up-transfers`, `make up-ledger`, as in [DEMO.md](DEMO.md)) and Node 22 or newer. The script has no dependencies: it registers and authenticates the customers through Identity, opens an account with a balance for each one, and only then starts measuring.

```bash
make load
LOAD_STEPS=1,4,16,64,128 LOAD_TRANSFER_STEPS=1,4,16,64 LOAD_OUT=/tmp/carga.json node scripts/load/load.mjs
```

| Variable | Default | Effect |
|---|---|---|
| `LOAD_SCENARIOS` | `reads,deposits,transfers` | Scenarios, in order |
| `LOAD_STEPS` | `1,4,16,64` | Concurrency steps (virtual clients, each with its own account) |
| `LOAD_TRANSFER_STEPS` | same as `LOAD_STEPS` | Steps for transfers only |
| `LOAD_STEP_SECONDS` | `10` | Duration of each step |
| `LOAD_PAUSE_SECONDS` | `0` | Pause between steps. Use 65 with the default limits: the limit windows are 60 s, so the budget of one step leaks into the next |
| `LOAD_DRAIN_SECONDS` | `600` | How long to wait for sagas to finish after the last step |
| `LOAD_OUT` | empty | Writes the report as JSON |
| `IDENTITY_URL`, `ACCOUNTS_URL`, `TRANSFERS_URL` | local ports | Where to measure |

Each virtual client is a closed loop with no think time between calls, which means it sends the next request as soon as the previous one returns. Latency is measured from the client's point of view, so it includes the local network and Node. A 2xx counts as success, a 429 as rate limited and a 503 as rejected for capacity, and everything else (network failures included) counts as an error.

### The two modes

- Relaxed mode measures capacity: set `RATE_LIMIT_GLOBAL_PERMIT` and `RATE_LIMIT_WRITE_PERMIT` to 100000 in `.env`, then run `docker compose ... up -d --force-recreate accounts-api transfers`. That way you measure the service with the limiter out of the way.
- Default mode exercises the limiter with the values from [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md): 600 per minute on the global rule and 120 on the write rule, per client.

## Scenarios

| Scenario | What each call does | What it measures |
|---|---|---|
| `reads` | Authenticated `GET /accounts/{id}`, always the client's own account | Hot read. The balance cache is the in-memory one (no `ACCOUNTS_REDIS_CONNECTION` in `.env`), so almost everything is a cache hit |
| `deposits` | `POST /accounts/{id}/deposits`, a new key on every call | Write path: EventStoreDB, idempotency in Mongo, projection |
| `transfers` | `POST /transfers` from one of the client's accounts to another client's account | The time to **accept** the transfer (202). Afterwards, a sample of 100 sagas is followed until they finish |

## Environment

Apple M2, 8 cores, 24 GB; Docker Desktop with 8 cores and 8 GB for the VM, about 25 containers of the stack running together (EventStoreDB, Mongo, Postgres, Kafka, the services, Redis, plus a k3s from another study). The load generator is a single Node process on the same machine, and each step lasts 10 s. There was one run per mode with no repetition, so there is no error bar.

Two conditions change the result, and they're worth knowing:

- Mongo was limited to a 1 GB WiredTiger cache (`MONGO_CACHE_GB`, new in Compose). Without the limit, Mongo grew to 2.7 GB and was killed by the Docker VM's OOM killer (exit code 137) three times during the preliminary tests. With the limit, it was killed once more, while a Docker image was being built in the same VM (the probable cause, not verified).
- In the final tests, Jaeger, Prometheus, Grafana, Alertmanager and Keycloak were stopped to relieve the VM's memory, so the traffic produced no traces and no collected metrics.

## Result 1: relaxed limits (service capacity)

### Reading an account (cache hit)

| Concurrency | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Errors |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 449.56 | 1.86 | 3.91 | 7.45 | 4496 | 0 | 0 | 0 |
| 4 | 1480.08 | 2.29 | 5.12 | 8.6 | 14804 | 0 | 0 | 0 |
| 16 | 2533.88 | 5.32 | 12.11 | 20.76 | 25342 | 0 | 0 | 0 |
| 64 | 4849.77 | 12.35 | 21.99 | 29.95 | 48521 | 0 | 0 | 0 |
| 128 | 5252.77 | 22.42 | 40.18 | 80.05 | 52586 | 0 | 0 | 0 |

### Deposit (write)

| Concurrency | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Errors |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 84.64 | 11.01 | 18.19 | 24.42 | 847 | 0 | 0 | 0 |
| 4 | 173.08 | 20.75 | 38.85 | 56.63 | 1735 | 0 | 0 | 0 |
| 16 | 357.69 | 40.87 | 70.34 | 95.16 | 3588 | 0 | 0 | 0 |
| 64 | 575.83 | 99.98 | 183.37 | 281.6 | 5832 | 0 | 0 | 0 |
| 128 | 574.27 | 209.3 | 362.3 | 403.13 | 5905 | 0 | 0 | 0 |

### Transfer (accepting the request)

| Concurrency | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Errors |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 90.44 | 10.03 | 17.81 | 28.04 | 906 | 0 | 0 | 0 |
| 4 | 246.12 | 14.25 | 27.38 | 53.28 | 2464 | 0 | 0 | 0 |
| 16 | 518.74 | 27.38 | 56.39 | 78.23 | 5202 | 0 | 0 | 0 |
| 64 | 758.29 | 77.32 | 151.18 | 209.27 | 7624 | 0 | 0 | 0 |

### End-to-end transfer

Accepting a transfer is fast because the service only writes the saga and replies 202. A single background loop in Transfers runs the steps afterwards. Here's what was measured:

| | |
|---|---|
| Transfers accepted across the 4 steps | 16196 |
| Acceptance throughput at the best step | 758 per second |
| End-to-end throughput (accepted divided by the time until the last one finished) | 30.56 per second |
| Time to finish, sample of 100 sagas: p50 / p95 / max | 263.47 s / 467.6 s / 489.91 s |
| Sample that ended as Completed | 100 of 100 |
| Total wait for the queue to drain after the last acceptance | 489.91 s |

Acceptance ran at 758 per second while execution moved at about 30 per second, and the rest piled up as a queue in Postgres. The saga stayed correct (none of the sample failed), but **a transfer accepted under load took minutes to complete**. This was fixed, as the next section shows.

### Transfer backpressure: cause, fix and measurement

#### Why only ~30 per second

The executor was a single loop: it listed up to 50 open sagas and carried **one at a time** to the final state (a `foreach` with `await`). Each saga makes two HTTP calls to Accounts (debit and credit, each one a write to EventStoreDB) plus four state writes to Postgres, which adds up to a few dozen milliseconds. A serial loop therefore yields 1 divided by that time, close to 30 per second, no matter how much CPU is left over. The problem wasn't the polling wait interval (50 ms with a queue, 250 ms without) or Postgres. It was the absence of parallelism.

#### Fix 1: parallelism with per-saga ordering

The executor now drives up to `Transfers:RunnerConcurrency` sagas at the same time (default 32, variable `TRANSFERS_RUNNER_CONCURRENCY`). Each saga id lives in at most one task per process, so the steps of a single transfer stay in order. Across processes, the protection is the one that already existed: the write checks the version. The idle wait also dropped from 250 to 100 ms (`Transfers:RunnerIdleMillis`).

#### Side effect found and fixed

With parallelism, two transfers from the same source account started running together, and Accounts answered one of them with 409 `aggregate.concurrency`. The gateway treated that as a business refusal, so the saga ended Compensated (13 out of 5000 in one run with 48 in parallel). That 409 is now treated as a transient failure (an exception, which the orchestrator retries with the same idempotent reference), and the default of `Transfers:RetryAttempts` went from 3 to 5. The test fires 24 transfers from the same account in parallel, and they all end Completed with the exact balance.

#### Fix 2: admission control

Even with a faster executor, accepting without limit only pushes the problem down the road. So `POST /transfers` now refuses with **503**, `Retry-After` and `application/problem+json` (title `service_saturated`, the same code as the write cap) when there are too many sagas in flight:

| Variable | Default | Effect |
|---|---|---|
| `TRANSFERS_MAX_IN_FLIGHT` | 5000 | Global cap on non-terminal sagas (Running or Compensating). 0 disables it |
| `TRANSFERS_MAX_IN_FLIGHT_PER_TENANT` | 2000 | Per-tenant cap. 0 disables it |
| `TRANSFERS_ADMISSION_RETRY_AFTER_SECONDS` | 5 | Value of `Retry-After` |

A refusal writes nothing, so you can repeat the same `Idempotency-Key` later. **A key that was already accepted never gets a 503**: repeating it returns the original transfer. The count uses the partial index of open sagas (and a per-tenant index, `ix_sagas_open_tenant`) and stops at the cap, which keeps it cheap even when the cap is full. The cap is approximate, because two simultaneous requests right at the limit can both get through, by a few units.

#### Measurement, before and after

The measurement was local, on a single node, with the same machine and the same script (`LOAD_SCENARIOS=transfers LOAD_TRANSFER_STEPS=16 LOAD_STEP_SECONDS=3`), one run each with no repetition, and the relaxed limits from the local `.env`. The step is deliberately small, so as not to inflate the development stack.

| | Before (serial executor) | After (32 in parallel, default caps) | After, global cap 300 |
|---|---:|---:|---:|
| Transfers accepted (202) | 2391 | 731 | 655 |
| Refused with 503 | 0 | 0 | 699 |
| Acceptance, req/s (2xx only) | 794 | 237 | 218 |
| Acceptance p50 / p95, ms | 19 / 31 | 61 / 114 | 16 / 99 |
| End-to-end throughput, sagas/s | 34.5 | 129.6 | 146.1 |
| Queue drained after the last acceptance | 66.4 s | 2.8 s | 1.7 s |
| Sample of 100: p50 / max to finish | 35.2 s / 66.4 s | 2.3 s / 2.9 s | 2.0 s / 2.8 s |
| Sample completed | 100 of 100 | 100 of 100 | 100 of 100 |
| Errors | 0 | 0 | 0 |

Acceptance dropped from 794 to 237 per second because the executor now competes with acceptance for CPU and for Accounts, on the same machine. What matters is that an accepted transfer finishes in seconds instead of minutes, and that end-to-end throughput rose from about 34 to about 130 per second. With the cap at 300, the service accepted 655, refused 699 with 503 (p50 of 16 ms, so refusing is cheap) and the queue never went past the cap. In intermediate runs with 16 and 48 in parallel, end-to-end throughput was 91 and 133 per second (one 5 s step), so the gain from 32 to 48 is small and the default stayed at 32.

The same caveats still apply: one node, the generator on the same machine, no repetition and no claim of production capacity. The backlogs of 16,000 to 60,000 from the large runs were not reproduced again, because only the small step was measured.

## Result 2: default limits, the limiter in action

Here the limits are 600 per minute on the global rule and 120 on the write rule, per client, with 10 s steps and a 65 s pause between them. Each virtual client is a different authenticated client.

| Concurrency | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Errors |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 821.4 | 0.81 | 3.29 | 6.94 | 598 | 7616 | 0 | 0 |
| 16 | 5610.07 | 2.06 | 6.77 | 11.55 | 9600 | 46507 | 0 | 0 |

| Concurrency | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Errors |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 1012.06 | 0.74 | 1.41 | 10.48 | 120 | 10001 | 0 | 0 |
| 16 | 2338.58 | 3.05 | 37.85 | 57.3 | 1920 | 21468 | 0 | 0 |

| Concurrency | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Errors |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 990.48 | 0.65 | 2.2 | 8.04 | 120 | 9785 | 0 | 0 |
| 16 | 3008.41 | 2.58 | 21.61 | 42.9 | 1920 | 28166 | 0 | 0 |

What the numbers show:

- The budget is exact: with 1 client, 598 reads get through (limit 600) and 120 writes get through (limit 120). With 16 clients, 9600 reads (16 times 600) and 1920 writes (16 times 120). Each client has its own budget, and none of them spends another's.
- Everything above the budget becomes a 429 at no cost, with a p50 below 1 ms for 1 client. The limiter rejects faster than the service answers, which is why the raw "throughput" in the Req/s column is higher here than in relaxed mode. **The Req/s column includes the 429s, so useful throughput is the 2xx column divided by 10 s**.
- There were no errors and no 503s in either mode. In the transfer scenario, the ownership check that Transfers makes against Accounts (`GET /accounts/{id}/ledger` with the client's token) also spends the client's global budget in Accounts. If it overflows, Transfers returns Accounts' 429 to the client, with the same `Retry-After` (implemented in `OwnershipProblemAsync`, with no dedicated test).
- In the saga, the 2040 accepted transfers took a p50 of 58.98 s and a max of 135.8 s to finish, in the sample.

## Where it saturated (what was observed, and what was not)

- Reads climb to about 5,000 per second from 64 clients on, and latency keeps rising (p50 from 12 ms to 22 ms when doubling to 128). We don't know whether the bottleneck is the service or the load generator (a single Node process), because this wasn't measured separately.
- Deposits saturate near 575 per second (64 and 128 clients give the same throughput, and latency doubles). No profiling was done, so there's no claim about whether the limit is EventStoreDB, the idempotency in Mongo or the projection.
- Transfer acceptance reaches 758 per second with 64 clients, and p50 latency rises from 10 to 77 ms. The real bottleneck was the serial saga executor, now fixed (see above).
- The write cap (503) never fired in the load tests, because the maximum number of virtual clients (128) does not exceed 128 slots and each deposit lasts a few milliseconds. The 503 is proven only by the automated test with a blocked dependency (see [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)).

## What the load found in the stack (beyond what was asked)

1. The VM's OOM killer took Mongo down under sustained writes with the default cache configuration. The mitigation applied is `--wiredTigerCacheSizeGB` with `MONGO_CACHE_GB` (default 1) in Compose. Each time Mongo went down, Accounts writes and reads started failing with 500, and the sagas stayed stalled until it came back.
2. Postgres ran out of connections ("too many clients already", 284 occurrences in the Transfers log) while an earlier version of the script was following 200 transfers with 200 simultaneous `GET /transfers/{id}` reads. The capacity cap covers writes only, so transfer reads have no protection of their own, and the current script limits follow-up to 8 simultaneous reads. The exact cause was not isolated beyond this coincidence.
3. The saga queue had no bound. The parallel executor and admission control described above fixed that.

## After the load

`make smoke` passed 59 of 59 operations after the saga queue drained and with the limits back to the relaxed mode from `.env`.

## What this does not prove

- It doesn't prove production capacity, behavior across multiple nodes or a real network.
- There was one run per mode with 10 s per step, so variation between runs was not measured.
- The generator and the services compete for the same CPUs, so the numbers from the slowest generator (the read loop) may be limited by it.
- Latency is measured on the client in milliseconds, and the script itself rounds it to two decimal places.
