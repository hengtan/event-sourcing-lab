# Real time: Server-Sent Events

Portuguese original: [TEMPO-REAL.md](../TEMPO-REAL.md)

> **In plain words**
> - The console gets changes pushed to it instead of asking again and again. Polling stays as a plan B.
> - It uses Server-Sent Events (SSE): one long HTTP response where the server sends small text events.
> - There are two streams: account balance changes, and the steps of a transfer saga.
> - The browser reconnects by itself and resumes with `Last-Event-ID`, so a short drop loses nothing.
> - Honest limits: one instance without Redis, no load test, and revocation is checked every 15 seconds, not instantly.

The console receives changes by push instead of asking. Polling stays in place as plan B. This document says what exists, how it was proven and where it does not hold yet.

## What exists

| Route | Who | What it emits |
|---|---|---|
| `GET /accounts/{id}/stream` | Accounts (5080) | Event `balance` on every change of the account read model: `balance`, `currency`, `revision`, `occurredAt`. The frame `id` is the `revision`. |
| `GET /transfers/{id}/stream` | Transfers (5087) | Event `transfer` on every saga transition: `state`, `step`, `at`, `revision`, `failureReason`. The frame `id` is the saga version. On reaching a terminal state the server sends `end` and closes. |

Both contracts are in `contracts/openapi/` as `text/event-stream`. The payload type comes from `AccountChangedEvent` and `TransferStateEvent`.

Stream format:

```
: open
id: 7
event: balance
data: {"balance":150,"currency":"BRL","revision":7,"occurredAt":"2026-12-10T12:00:00+00:00"}

: heartbeat
event: end
data: {"reason":"token_expired"}
```

Reasons for `end`: `completed` (terminal transfer), `token_expired`, `revoked`.

Diagram: [Server-Sent Events with Last-Event-ID](../imagens/diagramas/realtime-sse.png) (open, events, heartbeat, end and resume).

## How the server decides

1. Same authentication as the other routes: a JWT in the `Authorization` header. `EventSource` cannot send headers, which is why the client uses `fetch` (see below).
2. Check at open time, the same as `GET /accounts/{id}` and `GET /transfers/{id}`: no token is 401; a revoked token is 401 (same `jti` list); an account of another customer in the same tenant is 403 (`account.forbidden`); an account of another tenant or a missing one is 404. The transfer route only checks the tenant, like its `GET`.
3. Per-customer limit: 5 open streams (`Streams:MaxPerCustomer`); the sixth gets 429 `stream.too_many`. The limit is per instance and counts only open streams: a stream that reaches the terminal state sends `end`, closes and frees its slot at once, as does a client that disconnects.
4. Heartbeat: a `: heartbeat` comment after every 15 s of silence (`Streams:HeartbeatSeconds`).
5. The stream closes by itself when the token expires (`exp`), with `end` and `token_expired`. At every heartbeat the server checks the revocation list again; a token revoked mid-stream gets `end` and `revoked`, within one heartbeat interval.
6. `Last-Event-ID`: the server only resends the current state if its revision is greater than the one given. Without the header, the first frame is the current state.

## Where the signal comes from

`AccountReadModelProjection` publishes an `AccountChange` to `IAccountChangeNotifier` after writing the read model. The `InProcessAccountChangeNotifier` implementation delivers to the channel of each open connection of that account. Each channel keeps only the latest value: a slow client receives the newest state, not a queue. Because every event carries the full state (balance and revision), skipping an intermediate one loses no information.

`PublishAsync` must not throw or wait for a slow consumer, because it runs on the hot path of the projection. The interface exists so the implementation can be swapped without touching the projection or the endpoint. With `Redis__ConnectionString` set, `RedisAccountChangeNotifier` also delivers to clients on other instances through Redis Pub/Sub (see [CACHE-QUENTE.md](../CACHE-QUENTE.md)). Without it, the in-memory notifier applies.

The transfer route does not use a notifier: the saga runs in the same process but persists in Postgres, and the route reads the saga every 250 ms (`Streams:TransferPollMillis`) while the stream is open, emitting only when the version changes. That is polling on the server, not a push from the database.

## Typed client (`clients/typescript/src/stream.ts`)

`openAccountStream` and `openTransferStream` use `fetch`. Outside the browser (smoke) they send the bearer in the header; in the console there is no token: the option `credentials: "same-origin"` makes the browser send the session cookie and the BFF adds the `Authorization` when calling the service. The client has an incremental SSE parser (`SseParser`) and reconnects with backoff (500 ms, 1 s, 2 s, 4 s, 8 s) sending `Last-Event-ID`. The failure count only resets when data arrives. It stops for good on 401, 403, 404, 429, on the `end` event, after 5 failures in a row, or on close. A connection silent for more than 45 s is dropped and reopened.

## Console (`clients/web`)

`useStream` (`src/lib/useStream.ts`) opens the stream only with an active session and closes on unmount, on sign out and on idle expiry (the session goes away and the effect cleans up). The state is `off`, `connecting`, `live` or `polling`.

- Account: an event with a revision greater than the one shown triggers a read of balance and statement; the balance animation is the usual one. An echo of its own write does not re-read. If the stream gives up, the screen reads the account every 10 s while the tab is visible.
- Transfer receipt: with the stream active, polling stops; each transition triggers a read. If the stream drops after being active, the old polling returns.
- Indicator: the "Synced" badge gets a pulsing dot (`data-live`) and the text ", live" only for screen readers. There is no new `aria-live` region, so there is no status announcement. The balance announcement is the existing one (`Amount`, `aria-live="polite"`, only when the value changes).
- Security: the CSP `connect-src` is only `'self'`: the stream goes to `/api/accounts/accounts/{id}/stream` or `/api/transfers/transfers/{id}/stream` on its own origin, through the BFF, which passes the SSE without buffering (flush per chunk, `Last-Event-ID` and the 15 s heartbeat intact, cancellation propagated). Opening goes through the same `requestGuard` (allowed origin and safe path segment) before leaving the browser.
- End by token expiry: the service closes the stream with `end` and `token_expired` when the JWT the BFF sent expires (the BFF only renews on the next request). The client, with no token to renew, reconnects once with `Last-Event-ID`; the new connection goes through the BFF, which renews the session before opening. `refresh.spec.ts` (`make web-e2e-refresh`, 1-minute token) proves this reconnect and the renewal.

## Proof

| What | Where |
|---|---|
| Notifier, projection publishes, cap, frame format | `Lab.Accounts.Tests`, `Lab.BuildingBlocks.Tests` |
| 401, 403, 404, token revoked before and during, initial state, `Last-Event-ID`, heartbeat, cap with 429, end by expiry | `AccountStreamTests` |
| Saga states up to terminal, `end`, `Last-Event-ID`, 401, 404 for another tenant, 429 with the limit taken by streams open on a transfer held in `Running`, and the slot back when one of them closes | `TransferStreamTests` (needs Postgres) |
| Against the containers: event arrives after a deposit, 401 without token, 403 another customer, 404 another tenant and missing account, transfer ends with `end` | `make smoke` (`clients/typescript/src/smoke.ts`) |
| Parser, reconnection, backoff, stop, hook, fallback, cleanup | `stream.test.ts`, `useStream.test.tsx`, `AccountStream.test.tsx`, `TransferStream.test.tsx` |
| A deposit made by the API shows up in the open console without reload, with no `Authorization` on the browser request, through the BFF origin; fallback with 429; axe clean in light and dark | `e2e/realtime.spec.ts` |
| SSE crosses the BFF unbuffered, with `Last-Event-ID`, cancellation and heartbeat; balance event by cookie; reconnect after the token-expiry end | `ProxyTests` (`Lab.Bff.IntegrationTests`), BFF section of `make smoke`, `e2e/refresh.spec.ts` |

## Limits (read before claiming anything)

- Without Redis configured it is one instance only: the notifier is in process memory. With Redis, delivery across instances was proven at the notifier level (two objects, one Redis), not with two real API replicas running projections. The limit of 5 streams is still counted per replica. If Redis is down, push between instances is lost and the console falls back to polling.
- The signal comes from the read model, which is eventually consistent. The event arrives after the projection wrote; the screen re-reads the ledger and statement, and the sync loop that already existed covers statement delay.
- Revocation in the middle of a stream is checked at every heartbeat (15 s), not instantly.
- Each transfer stream queries Postgres every 250 ms. That suits the lab, not thousands of connections.
- The browser limits HTTP/1.1 connections per origin (6). Account and transfer streams are on different ports, but several tabs of the same account compete for the same limit.
- A hidden tab keeps its stream open.
- The BFF and the Vite proxy were exercised with SSE; the Caddy and nginx in `clients/web/deploy` were configured not to buffer (`flush_interval -1`, `proxy_buffering off`), but only the Caddyfile was validated, and only for syntax. No CDN was tested. The server sends `Cache-Control: no-store` and `X-Accel-Buffering: no`; a proxy that accumulates the response breaks the push without warning.
- No load test and no metric for open streams.
- The k3s manifest and the front deploy headers were not changed or tested with SSE.
