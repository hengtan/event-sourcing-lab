# SSE load: open streams and delivery latency

Portuguese original: [CARGA-SSE.md](../CARGA-SSE.md)

Use this page to rerun the load test for account streams, understand what each number measures, and see what a run on a single machine actually showed.

> First, the caveat: these were local runs on one machine, with the load generator and every container sharing the same CPU, and **none of the numbers here is a capacity claim**. Worse, other heavy processes were using the machine at the same time (the system load average reached 148 on an 8-core processor in the samples taken during the runs), so latency swung widely from one run to the next. What's worth keeping is what held in every run, and the last section tells you what that is.

## What the script does

`scripts/load/sse-load.mjs` has no dependencies and talks only to the BFF, the same way the console does: a session cookie, an allowed `Origin`, and `X-Lab-Csrf` on writes. It works like this:

1. It registers, confirms (reading the e-mail from Mailpit) and signs in `ceil(N / 5)` customers through the BFF, and opens one account for each.
2. It opens N streams on `/api/accounts/accounts/{id}/stream`, five per customer, which is the default per-customer limit (`Streams:MaxPerCustomer`). A customer's five streams watch the same account, so every deposit turns into five frames.
3. Each customer makes `SSE_DEPOSITS` deposits of 1 unit, one every `SSE_DEPOSIT_INTERVAL_MS`, starting at a random point inside the first interval so the writes spread out. The total deposit rate is `customers × 1000 / interval` per second.
4. It matches every frame it receives to the deposit that caused it by revision (the deposit response's `version` is the frame's `revision`) and computes the percentiles.

The first frame on each stream is the current state, and it stays out of the measurement, just as it does in the server histogram, because its revision comes before every deposit the script makes and matches none of them. Since frames are matched by revision rather than by position, a stream that opens before the account shows up in the read model doesn't lose its first live frame either.

| Variable | Default | Effect |
|---|---|---|
| `SSE_STREAMS` | `50` | How many streams to open |
| `SSE_STREAMS_PER_CUSTOMER` | `5` | Streams per customer, which sets how many customers get registered |
| `SSE_DEPOSITS` | `20` | Deposits per customer |
| `SSE_DEPOSIT_INTERVAL_MS` | `250` | Gap between one customer's deposits |
| `SSE_SETTLE_SECONDS` | `10` | How long to wait for the last frames after the last deposit |
| `BFF_URL`, `FRONT_ORIGIN`, `MAILPIT_URL` | local ports | Where to measure |
| `LOAD_OUT`, `LOAD_LABEL` | empty, `sse` | Writes the report as JSON |

The report carries two latencies, and the difference between them matters:

- `deliveryFromDepositSent` runs from the moment the script sent the deposit `POST` to the moment the frame reached the script. That covers the BFF, the EventStoreDB write, the projection, the push and the BFF again on the way back.
- `deliveryFromEventTime` runs from the event's `occurredAt`, stamped by the service, to the moment the frame reached the script. It's the same idea as the `lab.sse.delivery_latency` histogram, except it's measured at the client, with the host clock against the container clock. Those two clocks can drift, and any drift ends up in the number.

## How to run it again

You need Node 22 or newer and a stack with EventStoreDB, Mongo, Redis, MinIO, Accounts, Identity, Mailpit and the BFF running. To avoid fighting another stack on the same machine for ports, the runs below used a separate Compose project, with the ports moved through variables in the env file:

```bash
docker compose -p sseload -f infra/docker-compose.yml --env-file sse.env \
  --profile core --profile services up -d --build eventstore mongo redis minio accounts-api identity mailpit bff

BFF_URL=http://localhost:5294 MAILPIT_URL=http://localhost:8225 \
  SSE_STREAMS=1000 SSE_DEPOSITS=20 SSE_DEPOSIT_INTERVAL_MS=2500 \
  LOAD_OUT=/tmp/sse-1000.json node scripts/load/sse-load.mjs
```

Rate limits were relaxed in `sse.env` (`RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_WRITE_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`, `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_CONFIRM_PERMIT`, `BFF_RATE_LIMIT_GLOBAL_PERMIT` and `BFF_RATE_LIMIT_WRITE_PERMIT` set to 100000), because with the defaults, registering dozens of customers from one origin gets a 429 before the test even starts. The per-customer stream limit stayed at its default of 5.

## Environment

| Item | Value |
|---|---|
| Machine | Apple M2, 8 cores, 24 GB |
| Docker | 29.10.2, with 8 CPUs and 8 GB for the VM |
| Generator Node | 23.11.0, on the same machine |
| Replicas | one of each service, with the in-memory notifier (no `ACCOUNTS_REDIS_CONNECTION`) |
| Other processes | yes, heavy and outside the test's control, with a load average between 45 and 148 in the samples |

## What was measured

Every run used 20 deposits per customer and the same total rate, 80 deposits per second, so only the number of streams (and with it the frames per second) changes from one row to the next. With 5 streams per account, 80 deposits per second means 400 frames per second.

| Streams requested | Opened | Frames expected | Frames received | Deposit, p50 / p95 | Delivery from event, p50 / p95 / p99 | Run |
|---|---|---|---|---|---|---|
| 100 | 100 | 2,000 | 2,000 | 24 ms / 75 ms | 21 ms / 79 ms / 102 ms | 1 |
| 100 | 100 | 2,000 | 2,000 | 224 ms / 938 ms | 1.8 s / 4.1 s / 4.4 s | 2 |
| 500 | 500 | 9,000 | 9,000 | 158 ms / 21.4 s | 125 ms / 61.8 s / 62.2 s | 1 |
| 1,000 | 1,000 | 20,000 | 20,000 | 117 ms / 853 ms | 9.1 s / 14.6 s / 15.4 s | 1 |
| 1,000 | 1,000 | 20,000 | 20,000 | 17 ms / 176 ms | 13 ms / 2.0 s / 2.9 s | 2 |
| 2,000 | 1,908 | 38,160 | 38,160 | 62 ms / 369 ms | 3.5 s / 14.0 s / 14.3 s | 1 |

"Frames expected" only counts streams that opened and deposits that were accepted. In the 500-stream run, 200 deposits failed (100 with a 500 and 100 with a 504, and the cause wasn't recorded), which is why 9,000 frames were expected instead of 10,000. In the 2,000-stream run, 92 streams never opened: 52 with `ECONNREFUSED` on the BFF port, 37 with a 503 and 2 with a 500, plus one `EPIPE`.

## What you can conclude

- In every run, every stream that opened received every frame for the accepted deposits, with nothing lost and no early `end`. That includes 1,908 streams open at once through the BFF and 38,160 frames matched one by one.
- Up to 1,000 streams, all of them opened, in 0.7 s to 2.1 s. At 2,000, about 5% of connections were refused, and the cause wasn't isolated: it could be Docker Desktop's port proxy, the BFF's Kestrel, the generator's own Node process or simply the overloaded machine.
- The latencies are no good for comparing sizes, because the same setup gave 21 ms in one run and 1.8 s in another, and 1,000 streams were at one point faster than 100. Whenever delivery took seconds, the deposit was slow in that same run too, which points at the write and projection path competing for CPU with the rest of the machine rather than at the push itself. That reading is a hypothesis, because the server histogram and the projection lag (`lab.projection.event_age`) weren't collected during these runs.
- The runs with a p50 in the tens of milliseconds show what the path can do when there's CPU to spare, but none of them ran on a quiet machine, so you can't call that the normal behavior.

## What is not proven yet

- Capacity is still unknown, since no run happened on a dedicated machine, with the generator apart from the services, or repeated enough times to give a confidence interval.
- The bottleneck wasn't located. `lab.sse.open_streams`, `lab.sse.delivery_latency` and `lab.projection.event_age` weren't collected in Prometheus during the load, so the split between projection lag and push delay is inferred, not measured.
- The transfer stream was left out: the script only opens account streams, and the transfer stream, which reads Postgres every 250 ms per stream, never ran under load.
- Nothing ran with several replicas. It was one Accounts replica and one BFF, so delivery across instances through Redis under load wasn't measured.
- Nobody knows yet why connections were refused at 2,000 streams, or whether that goes away on Docker for Linux or with more file descriptors.
- The browser was left out, because the generator is Node, which doesn't have the browser's 6-connections-per-origin HTTP/1.1 limit, so the result says nothing about many tabs.
