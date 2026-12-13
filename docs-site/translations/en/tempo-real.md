# Real time: Server-Sent Events

The console receives changes by push instead of asking. Polling stays in place as plan B. This document says what exists, how it was proven, and where it does not yet hold.

## What exists

| Route | Who | What it emits |
|---|---|---|
| `GET /accounts/{id}/stream` | Accounts (5080) | A `balance` event on every change to the account's read model: `balance`, `currency`, `revision`, `occurredAt`. The frame `id` is the `revision`. |
| `GET /transfers/{id}/stream` | Transfers (5087) | A `transfer` event on every saga transition: `state`, `step`, `at`, `revision`, `failureReason`. The frame `id` is the saga version. On reaching a terminal state the server sends `end` and closes. |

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

![Server-Sent Events with Last-Event-ID](imagens/diagramas/realtime-sse.png)

*Figure: open, events, heartbeat, end and resume.*

## How the server decides

1. Same authentication as the other routes: JWT in the `Authorization` header. `EventSource` does not send headers, which is why the client uses `fetch` (see below).
2. Check at open time, the same as `GET /accounts/{id}` and `GET /transfers/{id}`: no token gives 401; a revoked token gives 401 (same `jti` list); another customer's account in the same tenant gives 403 (`account.forbidden`); an account from another tenant or one that does not exist gives 404. The transfer route only checks the tenant, like its `GET`.
3. Per-customer limit: 5 open streams (`Streams:MaxPerCustomer`); the sixth gets 429 `stream.too_many`. The limit applies per instance and counts only open streams: a stream that reaches the terminal state sends `end`, closes and frees its slot at once, as does a client that disconnects.
4. Heartbeat: a `: heartbeat` comment after every 15 s of silence (`Streams:HeartbeatSeconds`).
5. The stream closes on its own when the token expires (`exp`), with `end` and `token_expired`. At each heartbeat the server checks the revocation list again; a token revoked mid-stream receives `end` and `revoked`, within one heartbeat interval.
6. `Last-Event-ID`: the server only resends the current state if its revision is greater than the one provided. Without the header, the first frame is the current state.

## Where the signal comes from

`AccountReadModelProjection` publishes an `AccountChange` to `IAccountChangeNotifier` after writing the read model. The `InProcessAccountChangeNotifier` implementation delivers it to the channel of every open connection for that account. Each channel keeps only the latest value: a slow consumer receives the newest state, not a queue. Because each event carries the full state (balance and revision), skipping an intermediate one loses no information.

`PublishAsync` must not throw or wait on a slow consumer, because it runs on the projection's hot path. The interface exists so the implementation can be swapped without touching the projection or the endpoint. With `Redis__ConnectionString` set, `RedisAccountChangeNotifier` also delivers to clients on other instances through Redis Pub/Sub (see [Hot cache and Redis](CACHE-QUENTE.md)). Without it, the in-memory notifier applies.

The transfer route does not use a notifier: the saga runs in the same process but persists to Postgres, and the route reads the saga every 250 ms (`Streams:TransferPollMillis`) while the stream is open, emitting only when the version changes. It is polling on the server, not a push from the database.

## Typed client (`clients/typescript/src/stream.ts`)

`openAccountStream` and `openTransferStream` use `fetch`. Outside the browser (smoke) they send the bearer in the header; in the console there is no token: the `credentials: "same-origin"` option makes the browser send the session cookie, and the BFF adds the `Authorization` when calling the service. They include an incremental SSE parser (`SseParser`) and reconnection with backoff (500 ms, 1 s, 2 s, 4 s, 8 s) sending `Last-Event-ID`. The failure count only resets when data arrives. It stops for good on 401, 403, 404, 429, on the `end` event, after 5 consecutive failures, or on close. A connection that stays silent for more than 45 s is dropped and reopened.

## Console (`clients/web`)

`useStream` (`src/lib/useStream.ts`) opens the stream only with an active session and closes it on unmount, on sign-out, and on inactivity expiry (the session disappears and the effect cleans up). The state is `off`, `connecting`, `live` or `polling`.

- Account: an event with a revision greater than the one displayed triggers a read of the balance and statement; the balance animation is the same as always. The echo of the client's own write does not trigger a re-read. If the stream gives up, the screen reads the account every 10 s while the tab is visible.
- Transfer receipt: with the stream active, polling stops; each transition triggers one read. If the stream drops after having been active, the old polling comes back.
- Indicator: the "Synced" badge gains the pulsing dot (`data-live`) and the text ", live" only for screen readers. There is no new `aria-live` region, so there is no status announcement. The balance announcement is the one that already existed (`Amount`, `aria-live="polite"`, only when the value changes).
- Security: the CSP `connect-src` is only `'self'`: the stream goes to `/api/accounts/accounts/{id}/stream` or `/api/transfers/transfers/{id}/stream` on the same origin, through the BFF, which relays the SSE without buffering (flush on every chunk, `Last-Event-ID` and the 15 s heartbeat intact, cancellation propagated). Opening goes through the same `requestGuard` (allowed origin and safe path segment) before leaving the browser.
- End by token expiry: the service closes the stream with `end` and `token_expired` when the JWT the BFF sent expires (the BFF only renews on the next request). The client, with no token to renew, reconnects once with `Last-Event-ID`; the new connection goes through the BFF, which renews the session before opening. `refresh.spec.ts` (`make web-e2e-refresh`, 1-minute token) proves this reconnection and the renewal.

## Proof

| What | Where |
|---|---|
| Notifier, projection publishes, cap, frame format | `Lab.Accounts.Tests`, `Lab.BuildingBlocks.Tests` |
| 401, 403, 404, token revoked before and during, initial state, `Last-Event-ID`, heartbeat, cap with 429, end by expiry | `AccountStreamTests` |
| Saga states through to the terminal one, `end`, `Last-Event-ID`, 401, 404 from another tenant, 429 with the limit taken by streams open on a transfer held in `Running`, and the slot back when one of them closes | `TransferStreamTests` (needs Postgres) |
| Against the containers: an event arrives after a deposit, 401 without a token, 403 for another customer, 404 for another tenant and for a nonexistent account, a transfer finishes with `end` | `make smoke` (`clients/typescript/src/smoke.ts`) |
| Parser, reconnection, backoff, stop, hook, fallback, cleanup | `stream.test.ts`, `useStream.test.tsx`, `AccountStream.test.tsx`, `TransferStream.test.tsx` |
| A deposit made through the API shows up in the open console without a reload, with no `Authorization` on the browser's request, through the BFF origin; fallback with 429; axe in light and dark | `e2e/realtime.spec.ts` |
| SSE crosses the BFF without buffering, with `Last-Event-ID`, cancellation and heartbeat; balance event over cookie; reconnection after end by token expiry | `ProxyTests` (`Lab.Bff.IntegrationTests`), the BFF section of `make smoke`, `e2e/refresh.spec.ts` |

## Limits (read before claiming anything)

- Without Redis configured, a single instance: the notifier is in the process's memory. With Redis, delivery across instances was proven at the notifier level (two objects, one Redis), not with two real API replicas running projections. The limit of 5 streams is still counted per replica. Redis going down removes push across instances and the console falls back to polling.
- The signal comes from the read model, which is eventually consistent. The event arrives after the projection has written; the screen re-reads the ledger and the statement, and the sync loop that already existed covers the statement's delay.
- Revocation mid-stream is checked at each heartbeat (15 s), not immediately.
- Each transfer stream queries Postgres every 250 ms. That is fine for the lab, not for thousands of connections.
- The browser limits HTTP/1.1 connections per origin (6). Account and transfer streams are on different ports, but several tabs on the same account compete for the same limit.
- A hidden tab keeps its stream open.
- The BFF and the Vite proxy were exercised with SSE; the Caddy and nginx configs in `clients/web/deploy` were set up not to buffer (`flush_interval -1`, `proxy_buffering off`), but only the Caddyfile was validated, and only for syntax. No CDN was tested. The server sends `Cache-Control: no-store` and `X-Accel-Buffering: no`; a proxy that accumulates the response breaks push silently.
- No load test and no metric for open streams.
- The k3s manifest and the front end's deploy headers were not changed or tested with SSE.
