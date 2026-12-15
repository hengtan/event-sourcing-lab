# Real time: Server-Sent Events

Portuguese original: [TEMPO-REAL.md](../TEMPO-REAL.md)

> **In plain words**
> - The console gets changes pushed to it instead of asking again and again, and polling stays as a plan B.
> - It uses Server-Sent Events (SSE): one long HTTP response in which the server sends small text events.
> - There are two streams, one for account balance changes and one for the steps of a transfer saga.
> - The browser reconnects by itself and resumes with `Last-Event-ID`, so a short drop loses nothing.
> - The honest limits: one instance without Redis, a load test that ran on one shared machine and proves no capacity, and revocation is checked every 15 seconds, not instantly.

The console gets changes pushed to it instead of asking for them, and polling stays in place as plan B. This page covers what exists, how it was proven and where it doesn't hold yet.

## What exists

| Route | Who | What it emits |
|---|---|---|
| `GET /accounts/{id}/stream` | Accounts (5080) | A `balance` event on every change to the account's read model, with `balance`, `currency`, `revision` and `occurredAt`. The frame `id` is the `revision`. |
| `GET /transfers/{id}/stream` | Transfers (5087) | A `transfer` event on every saga transition, with `state`, `step`, `at`, `revision` and `failureReason`. The frame `id` is the saga version, and once the saga reaches a terminal state the server sends `end` and closes. |

Both contracts live in `contracts/openapi/` as `text/event-stream`, and the payload type comes from `AccountChangedEvent` and `TransferStateEvent`.

The stream looks like this:

```
: open
id: 7
event: balance
data: {"balance":150,"currency":"BRL","revision":7,"occurredAt":"2026-12-10T12:00:00+00:00"}

: heartbeat
event: end
data: {"reason":"token_expired"}
```

`end` comes with one of three reasons: `completed` (terminal transfer), `token_expired` or `revoked`.

Diagram: [Server-Sent Events with Last-Event-ID](../imagens/diagramas/realtime-sse.png) (open, events, heartbeat, end and resume).

## How the server decides

1. Authentication is the same as on the other routes: a JWT in the `Authorization` header. `EventSource` doesn't send headers, which is why the client uses `fetch` (see below).
2. The check at open time matches `GET /accounts/{id}` and `GET /transfers/{id}`: no token gives 401; a revoked token gives 401 (same `jti` list); another customer's account in the same tenant gives 403 (`account.forbidden`); an account from another tenant, or one that doesn't exist, gives 404. The transfer route only checks the tenant, just like its `GET`.
3. Each customer can have 5 open streams (`Streams:MaxPerCustomer`), and the sixth gets 429 `stream.too_many`. The limit applies per instance and counts only open streams, so a stream that reaches its terminal state sends `end`, closes and frees its slot right away, the same as a client that disconnects.
4. After 15 s of silence, the server sends a `: heartbeat` comment (`Streams:HeartbeatSeconds`).
5. The stream closes on its own when the token expires (`exp`), with `end` and `token_expired`. On every heartbeat the server checks the revocation list again, so a token revoked mid-stream gets `end` and `revoked` within one heartbeat interval.
6. With `Last-Event-ID`, the server only resends the current state if its revision is greater than the one you sent. Without the header, the first frame is the current state.

## Where the signal comes from

After writing the read model, `AccountReadModelProjection` publishes an `AccountChange` to `IAccountChangeNotifier`. The `InProcessAccountChangeNotifier` implementation hands it to the channel of every open connection for that account, and each channel keeps only the latest value: a slow consumer gets the newest state, not a queue. Because every event carries the full state (balance and revision), skipping an intermediate one loses nothing.

`PublishAsync` must not throw or wait on a slow consumer, because it runs on the projection's hot path. The interface exists precisely so you can swap the implementation without touching the projection or the endpoint. With `Redis__ConnectionString` set, `RedisAccountChangeNotifier` also delivers to clients on other instances through Redis Pub/Sub (see [CACHE-QUENTE.md](../CACHE-QUENTE.md)); without it, the in-memory notifier applies.

The transfer route doesn't use a notifier. The saga runs in the same process but persists to Postgres, and the route reads the saga every 250 ms (`Streams:TransferPollMillis`) while the stream is open, emitting only when the version changes. In other words, it's polling on the server, not a push from the database.

## Typed client (`clients/typescript/src/stream.ts`)

`openAccountStream` and `openTransferStream` use `fetch`. Outside the browser (in the smoke test) they send the bearer in the header. In the console there's no token: the `credentials: "same-origin"` option makes the browser send the session cookie, and the BFF adds the `Authorization` when it calls the service. The client ships an incremental SSE parser (`SseParser`) and reconnects with backoff (500 ms, 1 s, 2 s, 4 s, 8 s), sending `Last-Event-ID`.

The failure count only resets when data arrives. The client stops for good on 401, 403, 404 and 429, on the `end` event, after 5 consecutive failures or when it's closed, and a connection that stays silent for more than 45 s is dropped and reopened.

## Console (`clients/web`)

`useStream` (`src/lib/useStream.ts`) only opens the stream with an active session and a visible tab, and closes it on unmount, on sign-out, on inactivity expiry (the session disappears and the effect cleans up) and when the tab is hidden. Its state is `off`, `connecting`, `live` or `polling`.

- In a hidden tab, the stream closes and the state goes to `off`, so the tab stops holding one of the customer's 5 slots and one of the browser's 6 connections. When the tab becomes visible again, a fresh stream opens without `Last-Event-ID`, and its first frame is the current state. Because that state carries the newest revision, the account rereads its balance and statement and the receipt rereads the transfer along the usual path, which means nothing that happened while the tab was hidden gets lost.

- On the account, an event with a revision greater than the one on screen triggers a read of the balance and statement, and the balance animation is the same as always. The echo of your own write doesn't trigger a re-read. If the stream gives up, the screen reads the account every 10 s while the tab is visible.
- On the transfer receipt, polling stops while the stream is active, and each transition triggers one read. If the stream drops after having been active, the old polling comes back.
- On the indicator, the "Synced" badge gets the pulsing dot (`data-live`) and the text ", live", which only screen readers read out. There's no new `aria-live` region, so there's no status announcement; the balance announcement is the one that already existed (`Amount`, `aria-live="polite"`, only when the value changes).
- On security, the CSP `connect-src` is only `'self'`. The stream goes to `/api/accounts/accounts/{id}/stream` or `/api/transfers/transfers/{id}/stream` on the same origin, through the BFF, which relays the SSE without buffering (flush on every chunk, `Last-Event-ID` and the 15 s heartbeat intact, cancellation propagated). Before it leaves the browser, the request goes through the same `requestGuard` (allowed origin and safe path segment).
- When the token expires, the service closes the stream with `end` and `token_expired` as the JWT the BFF sent runs out, because the BFF only renews on the next request. The client, which has no token to renew, reconnects once with `Last-Event-ID`, and that new connection goes through the BFF, which renews the session before opening. `refresh.spec.ts` (`make web-e2e-refresh`, 1-minute token) proves the reconnection and the renewal.

## Metrics

Every stream opened by `ServerSentEvents.PumpAsync` feeds two metrics on the `Lab` meter, so you can see how many connections each replica holds and how long push takes without running a load test.

| Metric | Type | Labels | What it measures |
|---|---|---|---|
| `lab.sse.open_streams` | up-down counter (`lab_sse_open_streams` in Prometheus) | `service`, `stream` (`account`, `transfer`), `tenant` | Streams open right now. It goes up when a stream starts and down when it ends for any reason: a normal finish, `end`, an expired or revoked token, a drain, or a client that disconnects without warning |
| `lab.sse.delivery_latency` | histogram, in seconds | `service`, `stream` | Time from the event happening (the deposit's `occurredAt` or the saga transition's `at`) to the frame being written and flushed to the socket |

`service` comes from `Otel:ServiceName`, falling back to the application name. `tenant` comes from the token's claim, or `none` when it's missing; there are only a few tenants, so the label doesn't blow up cardinality. Account and customer ids stay out for the same reason.

Only live frames go into the histogram. The first frame on every stream is the current state, which may be hours old, so it goes out without an event time and isn't measured. On the transfer stream, the latency includes the server's polling interval (250 ms), because a change is only seen on the next Postgres read. The event time comes from the clock of whoever wrote the event, so across machines the measurement also carries any clock skew.

To measure from the outside, `scripts/load/sse-load.mjs` opens N streams through the BFF, fires deposits and computes delivery percentiles. The run and its numbers are in [SSE load](SSE-LOAD.md).

## Proof

| What | Where |
|---|---|
| Notifier, projection publishing, cap, frame format | `Lab.Accounts.Tests`, `Lab.BuildingBlocks.Tests` |
| 401, 403, 404, token revoked before and during, initial state, `Last-Event-ID`, heartbeat, cap with 429, end by expiry | `AccountStreamTests` |
| Saga states through to the terminal one, `end`, `Last-Event-ID`, 401, 404 from another tenant, 429 with the limit taken by streams open on a transfer held in `Running`, and the slot back when one of them closes | `TransferStreamTests` (needs Postgres) |
| Against the containers: an event arrives after a deposit, 401 without a token, 403 for another customer, 404 for another tenant and for a nonexistent account, and a transfer finishes with `end` | `make smoke` (`clients/typescript/src/smoke.ts`) |
| Parser, reconnection, backoff, stop, hook, fallback, cleanup | `stream.test.ts`, `useStream.test.tsx`, `AccountStream.test.tsx`, `TransferStream.test.tsx` |
| A deposit made through the API shows up in the open console without a reload, with no `Authorization` on the browser's request, through the BFF origin; fallback with 429; axe in light and dark | `e2e/realtime.spec.ts` |
| The gauge goes up and down with every stream, including when the client disconnects, when the source ends on a final frame and when the frame source throws; latency runs from the event to the flush, and a frame without an event time isn't measured | `StreamMetricsTests` (`Lab.BuildingBlocks.Tests`) |
| On the account, an open stream counts in the gauge with `stream=account` and `tenant`, a live deposit records one latency, and disconnecting brings the gauge back to zero; on the transfer, the stream counts until `end` and only live transitions are measured | `AccountStreamTests`, `TransferStreamTests` (needs Postgres) |
| A hidden tab closes the stream, and a visible one opens another that delivers events again | `useStream.test.tsx` |
| SSE crosses the BFF without buffering, with `Last-Event-ID`, cancellation and heartbeat; balance event over cookie; reconnection after end by token expiry | `ProxyTests` (`Lab.Bff.IntegrationTests`), the BFF section of `make smoke`, `e2e/refresh.spec.ts` |

## Limits (read before claiming anything)

- Without Redis configured, there's a single instance, because the notifier lives in the process's memory. With Redis, delivery across instances was proven at the notifier level (two objects, one Redis), and then exercised by hand, with no automated test, with two real replicas behind the gateway, one of them projecting: the streams open on the replica that does not project received every deposit ([GATEWAY.md](GATEWAY.md)). The limit of 5 streams is still counted per replica, and if Redis goes down, push across instances stops and the console falls back to polling.
- The signal comes from the read model, which is eventually consistent. The event arrives after the projection has written, the screen re-reads the ledger and the statement, and the sync loop that already existed covers the statement's delay.
- Revocation mid-stream is checked on each heartbeat (15 s), not immediately.
- Each transfer stream queries Postgres every 250 ms. That's fine for the lab, not for thousands of connections.
- The browser limits HTTP/1.1 connections per origin (6). Account and transfer streams are on different ports, but several tabs on the same account compete for the same limit.
- Closing the stream in a hidden tab is proven in the hook, with `visibilitychange` simulated in jsdom. No real-browser test hides the tab.
- The BFF and the Vite proxy were exercised with SSE. The Caddy and nginx configs in `clients/web/deploy` were set up not to buffer (`flush_interval -1`, `proxy_buffering off`), but only the Caddyfile was validated, and only for syntax. No CDN was tested. The server sends `Cache-Control: no-store` and `X-Accel-Buffering: no`, and a proxy that accumulates the response breaks push without any warning.
- The open-streams metric and the delivery histogram exist and are tested, but no Grafana panel or alert uses them yet. The SSE load test ran on a single machine, and its numbers are not capacity ([SSE load](SSE-LOAD.md)).
- The k3s manifest and the front end's deploy headers were not changed or tested with SSE.
