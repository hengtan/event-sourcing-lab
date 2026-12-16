# BFF: the browser never sees a token

> **Map of the authentication and security documents** (read in this order)
>
> | Document | Answers | In one line |
> |---|---|---|
> | [AUTENTICACAO.md](AUTENTICACAO.md) | What the Identity service offers | Endpoints, password, lockout, TOTP, token, refresh token |
> | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | How the back end resists attacks | Logout, revocation, rate limit, rotating refresh, e-mail confirmation |
> | [BFF.md](BFF.md) | Where the browser keeps the token | Nowhere: HttpOnly cookie, tokens on the server |
> | [SEGURANCA-WEB.md](SEGURANCA-WEB.md) | What the front-end audit found | SPA findings, CSRF, CSP, what is proven and what is not |
> | [MULTITENANCY.md](MULTITENANCY.md) | Who can see what across banks | Tenant in the token, roles, Keycloak |
>
> English summary: [en/AUTH-AND-SECURITY.md](en/AUTH-AND-SECURITY.md).


This page shows how the web console signs you in without the browser ever holding a token. The console talks to a same-origin server, the BFF (`src/Services/Bff`, port 5094), and the browser session is just an `HttpOnly` cookie holding an opaque id. The access token and the refresh token stay on the server, encrypted, and the BFF forwards them to the services. That's why no JavaScript on the page, not even an XSS payload, can read these tokens: they never get there.

## Architecture

```mermaid
flowchart LR
  B[Browser<br/>HttpOnly cookie] -->|/bff/session<br/>/api/service/path| X[BFF :5094]
  X -->|Authorization: Bearer| S[Accounts, Transfers, Ledger, Orders...]
  X -->|login, refresh, revoke| I[Identity :5088]
  X <-->|encrypted session| R[(Redis)]
```

- `POST /bff/session` receives email, password and TOTP code, calls Identity, stores the tokens and responds with the profile only (`customerId`, `tenantId`, `email`, `roles`, `expiresAt`), along with setting the cookie.
- `GET /bff/session` returns the same profile and counts as activity. The console calls it when the page opens, which is what keeps you signed in after a reload, and also uses it as a keepalive.
- Only four Identity routes work without a session, from a fixed list in `ProxyRules`: `POST /customers`, `POST /customers/confirm`, `POST /customers/confirmation` and `GET /banks`. Everything else under `/api/identity` requires a session, and `/sessions*` never goes through the proxy.
- `DELETE /bff/session` revokes the session in Identity, deletes it from the store and clears the cookie. It's idempotent, which means it returns 204 even without a session.
- `/api/{service}/{**path}` is the reverse proxy. The `service` comes from a fixed list (identity, accounts, transfers, ledger, orders, inventory, payments, invoices, notifications, antifraud) and the internal URLs come from `Bff:Upstreams:*`, so an unknown service gets 404 `bff.unknown_route`. The path also rejects `..`, `//`, `\`, `%` and control characters.

On the way to the service, the proxy:

- Builds `Authorization: Bearer` from the session, and never forwards the client's `Cookie` or `Authorization`.
- Forwards only an allowlist of request headers (`Accept`, `Content-Type`, `Idempotency-Key`, `traceparent`, `Last-Event-ID`, `X-Correlation-Id`, `If-Match` and a few more) and an allowlist of response headers, dropping hop-by-hop headers.
- Returns the service's status and `application/problem+json` untouched, including a status that came back without a body, which the BFF never turns into a problem of its own (`RelayAsIs`). The one change is that a relative `Location` gets the `/api/{service}` prefix.
- Forwards the client IP in `X-Forwarded-For`, so the per-IP limit in Identity keeps working (Identity trusts this header only when it comes from the compose network, `Proxy:TrustedNetworks`).
- Passes SSE through without buffering: it uses `ResponseHeadersRead`, flushes every chunk, propagates cancellation and leaves `Last-Event-ID` and the service's 15 s heartbeat intact.
- Continues the trace, because `traceparent` is forwarded to the service. That way Jaeger shows the BFF and the service in the same tree.

## Sequence

```mermaid
sequenceDiagram
  participant B as Browser
  participant X as BFF
  participant R as Redis
  participant I as Identity
  participant S as Service
  B->>X: POST /bff/session (Origin, X-Lab-Csrf)
  X->>I: POST /sessions (X-Forwarded-For)
  I-->>X: access + refresh
  X->>R: stores encrypted session (new 256-bit id)
  X-->>B: 200 profile + Set-Cookie HttpOnly (no token in the body)
  B->>X: POST /api/accounts/accounts (cookie, X-Lab-Csrf)
  X->>R: reads the session
  alt access expires in less than 30 s
    X->>R: lock (SET NX PX)
    X->>I: POST /sessions/refresh
    X->>R: stores (compare-and-swap)
  end
  X->>S: Authorization: Bearer
  S-->>X: response
  X-->>B: response untouched
```

![Login, rotating refresh and the BFF session](imagens/diagramas/auth-session.png)

*Figure: the browser only has the cookie, and the tokens stay on the server.*

## Server-side session

- The id is 256 bits from a cryptographic generator, encoded as base64url in 43 characters. A malformed id is rejected before it ever hits the store.
- The store sits behind the `ISessionStore` interface, with two implementations: in-memory, for tests and standalone runs with a single replica, and Redis (`Redis:ConnectionString`). In Redis each session is a hash, and Lua scripts create it, swap it with a version check, touch it and release the lock.
- It fails closed: if the store doesn't respond, the request becomes 503 `bff.session_store_unavailable` with `Retry-After`. There's never a fallback to "let it through" or to memory.
- A session expires after 15 minutes of inactivity (`Bff:IdleMinutes`) or 8 hours absolute (`Bff:AbsoluteHours`), whichever comes first. The Identity refresh token also caps the absolute deadline.
- At rest the session is encrypted with AES-256-GCM. The key is derived from `Bff:SessionKey` (`BFF_SESSION_KEY` in the compose file and in `.env.example`, at least 32 bytes, `openssl rand -base64 48`) through HKDF-SHA256, and the BFF refuses to start without it. The session id is used as associated data (AAD), so copying an encrypted record to another id won't decrypt it. The tokens and the email are encrypted, while the rest (roles, deadlines) stays in clear.
- The id changes on login and on a privilege change (confirming TOTP), and the old one stops working immediately. That's what shuts out session fixation.

## Silent refresh

When the access token expires in less than 30 s (`Bff:RefreshLeadSeconds`), the BFF refreshes it before forwarding the call. A few things matter here:

- The refresh is single-flight. Within one replica, concurrent calls wait for the same refresh; across replicas, a Redis lock (`SET NX PX`) is taken and the session is read again after acquiring it, so whoever lost the race uses the winner's result. This exists because Identity treats an already-used refresh token as theft and revokes the whole family, so two replicas refreshing with the same token would sign the user out.
- If Identity rejects the refresh token, the BFF deletes the session and responds 401 `session.expired`, and the console signs out with the reason `expired`.
- When a service answers 401, the BFF forces a refresh and retries the call once. A second 401 goes back to the client. A call carrying `X-Admin-Key` is never retried.
- If Identity is down, the call still goes through as long as the token is valid. With an expired token you get 503 `bff.identity_unavailable`, not a deleted session.

## Cookie

| Attribute | Value | Reason |
|---|---|---|
| `HttpOnly` | always | page scripts cannot read the cookie |
| `Secure` | `Bff:SecureCookies` (default `true`; the local compose uses `false`) | only travels over HTTPS outside localhost |
| `SameSite` | `Strict` | see below |
| `Path` | `/` | required by the `__Host-` prefix |
| `Domain` | absent | cookie bound to the host, no subdomains |
| Name | `__Host-lab_session` over HTTPS, `lab_session` over local HTTP | the `__Host-` prefix requires `Secure`, which the browser does not accept on `http://localhost` |
| Lifetime | session cookie (no `Max-Age`) | closing the browser ends it; the real deadline belongs to the server |

We chose `SameSite=Strict` because the console is a single-origin app and the login is its own form, with no redirect from an identity provider that has to send the person back with the cookie (the case that forces `Lax`). With `Strict`, a page from another site cannot even send the cookie on a forged request. The cost is that a link from outside to the console opens the page without the cookie, but the console is an SPA: it loads the static files and then calls `GET /bff/session` through a same-site `fetch`, which carries the cookie. If the login moves to OIDC with redirects, this choice needs to be revisited (`Lax`).

## CSRF

Every non-safe request (anything other than GET, HEAD or OPTIONS) to `/bff/*` and `/api/*` needs:

1. the `X-Lab-Csrf: 1` header; and
2. an allowed `Origin` (`Bff:AllowedOrigins`); without `Origin`, `Referer` is used as a fallback.

Any failure gets 403 `csrf.rejected`. The two checks run together because each covers the other. A site on another origin can't send the custom header without a preflight, and the preflight fails because CORS is disabled (`Cors:Disabled`). The browser sets `Origin` on its own, and JavaScript can't forge it. GET doesn't change state, so it skips the check. `Bff:AllowedOrigins` feeds only this check: the BFF answers no preflight and emits no `Access-Control-Allow-*`.

## Limits, metrics and logs

- The rate limiter and `WriteCapacity` are the ones from `Lab.Web`. For the BFF, non-safe methods count as writes (`WritesOnUnsafeMethods`), so the write window applies without requiring `Idempotency-Key` on the BFF itself.
- The metrics follow the `LabMetrics` style: `lab.bff.sessions` (event and reason), `lab.bff.refresh` (result), `lab.bff.csrf_rejections` (reason), `lab.bff.upstream.duration` (by service and status class) and `lab.bff.upstream.failures`.
- Logs carry no token, cookie, body or authorization header. A test captures the logger output during login, proxy, refresh and logout and searches it for those values.
- The request body is read into memory up to 1 MiB (`Bff:MaxRequestBodyBytes`); above that, the response is 413 `bff.body_too_large`. Buffering the body keeps the retry after a 401 simple.
- The proxy's own errors are 502 `bff.upstream_unreachable` and 504 `bff.upstream_timeout`.

## What was proven and how

Everything below ran in this phase, with the numbers from the final report:

| What | How |
|---|---|
| Encryption, CSRF (method matrix, origins, Referer), service list, headers, single-flight, fail closed, encryption at rest, session fixation | `Lab.Bff.Tests` unit tests |
| Proxy against a real upstream (Kestrel), SSE without buffering, `Last-Event-ID`, cancellation, 401 with retry, real Redis, real in-process Identity, per-client IP | `Lab.Bff.IntegrationTests` integration tests |
| Dependency rules (the BFF does not know service code) | `Lab.ArchitectureTests` |
| Published and complete contract for the generated client | `make openapi`, `make audit`, `make client` |
| HttpOnly cookie with no token in the body, proxied call, 403 without the header, 403 with a wrong Origin, cookie replay after logout, balance event over SSE | BFF section of `make smoke` |
| Transparent refresh with a 1-minute token | `make web-e2e-refresh` (smoke and `refresh.spec.ts`) |
| `document.cookie` without a session, storage without a token, no request carrying `Authorization`, cookie flags, forged POST, reload keeps the session, logout kills it | `security-bff.spec.ts` (Playwright) |

## What is not proven or does not exist

- An XSS can still act as the user while the page is open. Because it runs on the origin, an injected script can call `/api/*` with the right cookie and header. What it can't do anymore is carry a token away, since there's no token to read and the cookie is `HttpOnly`, which means the attack doesn't outlive the open tab. The defense against getting that far is still the CSP.
- The in-memory store only works for a single replica. If you run several, use Redis.
- If the BFF goes down between Identity's response to a refresh and the write to the store, the new refresh token is lost and the old one has already been used. The next refresh is read as reuse, the family is revoked and the person has to sign in again.
- There's no rotation of `Bff:SessionKey`, so changing the key invalidates every session and everyone has to sign in again.
- The server's inactivity timer counts requests, so someone who only reads the screen depends on the console keepalive (a `GET /bff/session` every 4 minutes while there is activity); without it the server would end the session at 15 minutes.
- The client IP in `X-Forwarded-For` is only reliable if Identity accepts traffic only from the BFF network. Because the compose file publishes the Identity port on the host, someone with direct access to it and to the trusted network could forge the header. In production, Identity must not be reachable from outside.
- The BFF was not exercised behind a real TLS proxy or with the `__Host-` prefix in the browser (the local environment is HTTP). The `Caddyfile` was validated with `caddy validate`, but `nginx.conf` wasn't, because nginx isn't installed here.
- The `GET /admin/reconciliation` route was not audited for state changes.
- A service 401 caused by a wrong `X-Admin-Key` is not retried, on purpose.
