# Authentication, identity security, web security and the BFF

This page gives you the whole security story in English: how customers sign up and sign in, how the Identity service resists attacks, how the browser gets a session without ever holding a token, and what the front-end audit found. The Portuguese originals are [AUTENTICACAO.md](../AUTENTICACAO.md), [SEGURANCA-IDENTIDADE.md](../SEGURANCA-IDENTIDADE.md), [SEGURANCA-WEB.md](../SEGURANCA-WEB.md) and [BFF.md](../BFF.md), and the Keycloak details live in [MULTITENANCY.md](../MULTITENANCY.md).

> **In plain words**
> - Users sign up, get an e-mail with a one-time link, and only then can they log in. Until the link is opened, the account stays "pending".
> - The access token lives 5 minutes, and a refresh token (8 hours, one-time use) gets you a new pair. If an old refresh token shows up again, the whole login family is revoked.
> - The browser never holds a token. A small server on the same origin (the BFF) keeps the tokens encrypted and gives the browser only an `HttpOnly` cookie.
> - CSRF, CSP and rate limits are on, and each one has a test that proves it. What is NOT proven is listed at the end of each section, and the biggest open point is that an XSS can still act as the user while the tab is open.
> - This is a lab: single node, a demo realm, and no real e-mail provider has been tested.

This file is a condensed, faithful English version, so it makes no claim that the Portuguese documents don't make. When a section says "not guaranteed", that limit is part of the answer, not an omission.

## Map: which Portuguese document covers what

| Portuguese document | What it covers | Section below |
|---|---|---|
| `docs/AUTENTICACAO.md` | The overview: Identity endpoints, passwords, lockout, TOTP, JWT, refresh token, e-mail confirmation, how the browser gets in (BFF), who can do what, configuration, known limits | 1, 5, 7, 9, 10 |
| `docs/SEGURANCA-IDENTIDADE.md` | The deep dive on the Identity service: threat model, logout and revocation, rate limit, e-mail validation, rotating refresh token, e-mail confirmation, each with "what is guaranteed" and "what is NOT guaranteed" | 2, 3, 4, 5, 6 |
| `docs/SEGURANCA-WEB.md` | Audit and hardening of the web SPA in `clients/web`: what protects, findings table, honest limits, production headers | 8 |
| `docs/BFF.md` | The BFF: architecture, server-side session, silent refresh, cookie, CSRF, limits, what was proven and what was not | 7, 8 |
| `docs/MULTITENANCY.md` | Tenant in the token and Keycloak (second token issuer) | 9 |

## 1. What exists in the Identity service

The Identity service runs on port 5088 and exposes these routes:

- `POST /customers` registers a **pending** account and sends the confirmation e-mail. It answers with the same 202 for a new, a pending and an already existing e-mail, and the customer id only comes back at login.
- `POST /customers/confirm` activates the account with the token from the e-mail.
- `POST /customers/confirmation` resends the e-mail, with the same 202 for any address.
- `POST /sessions` logs you in and returns an access token (5 minutes) and a refresh token (8 hours).
- `POST /sessions/refresh` swaps the refresh token for a new pair.
- `DELETE /sessions/current` ends the session. It revokes the access token and, if the body carries the refresh token, that token's family too.
- `GET /me` returns the profile.
- `POST /me/totp` and `POST /me/totp/confirm` turn on the second factor.

A few core rules sit behind those routes. Passwords use PBKDF2-SHA256 with 600 thousand iterations and a unique salt per password, they're compared in constant time, and the minimum is 12 characters. The password itself is never stored or logged.

After 5 wrong passwords, the account locks for 15 minutes, and during that window even the right password is refused. An unknown e-mail and a wrong password return exactly the same answer, and a login with an unknown e-mail takes as long as a real check, so nobody can tell which addresses have an account.

The second factor is TOTP (RFC 6238): 6 digits, 30-second windows, with one step before and one after accepted. A code that was used once doesn't work again. The tests use the RFC reference vectors, and the smoke test confirms a code computed in Node and validated in .NET.

The token is a JWT signed with HMAC-SHA256. Issuer, audience and expiry are checked, clocks get 30 seconds of tolerance, and only the expected algorithm is accepted. The claims are `sub` (the customer id) and `role`.

Both lifetimes are configurable. The access token lasts `Auth:SessionMinutes` (default 5, accepts 1 to 1440; `AUTH_SESSION_MINUTES` in compose). The refresh token lasts `Auth:RefreshHours` counted from login (default 8, accepts 1 to 720; `AUTH_REFRESH_HOURS`), and rotating the token does not extend that deadline.

The refresh token is opaque: 256 bits from a cryptographic generator, in base64url. The server stores only its SHA-256, plus the family (one per login), customer, tenant, issue time, expiry, when it was used and which token replaced it. Each swap at `POST /sessions/refresh` returns a new access token and refresh token and marks the old one as used in one atomic operation (in Mongo, `findOneAndUpdate`; in memory, compare-and-swap), which means two simultaneous swaps with the same token can never both win. Presenting a token that was already used counts as **reuse**: the whole family is deleted and the answer is the same 401 as for an invalid token. Unknown, expired, reused, blocked-customer and removed-customer tokens all get the same 401 `identity.invalid_refresh_token`.

Diagram: [login, 5-minute access token, rotating refresh and BFF session](../imagens/diagramas/auth-session.png).

## 2. Threat model (from SEGURANCA-IDENTIDADE.md)

The Portuguese document states that nothing in it promises "unbreakable". It says what is guaranteed, what a test proves, and what stays open.

| Threat | Attacker | Target |
|---|---|---|
| A stolen token (XSS, shared machine, leaked log) keeps working after "Sign out" | Whoever got the JWT | The customer's session |
| Brute force and e-mail scanning on `POST /sessions` and `POST /customers` | Any host on the internet | Accounts and the privacy of registered people |
| Denial of access: failing the password on purpose to lock someone else's account | Any host | The victim's account availability |
| Markup or control characters in an e-mail reaching other consumers (mail, panel, log) | Whoever registers | Whoever renders or sends to that e-mail |
| Forging `X-Forwarded-For` to escape the limit or to frame another address | Any host | The per-IP limiter |
| A stolen refresh token used in parallel with its owner | Whoever copied the token | The customer's session for up to 8 hours |
| Guessing or enumerating refresh tokens | Any host | `POST /sessions/refresh` |
| Finding out which e-mails have an account through sign-up, resend or login | Any host | Privacy of registered people |
| Registering someone else's e-mail (pre-hijack, confirmation spam, e-mail bomb) | Any host | The e-mail owner and their inbox |
| A confirmation token guessed, reused, or leaked in a log, proxy or Referer header | Any host, proxy operator | Ownership of an account |

## 3. Logout and revocation

What exists:

- `DELETE /sessions/current` (operation `logout`) requires a valid token, writes the `jti` of the token used into a revocation list, and returns 204. Repeating the call with the same token still returns 204 (idempotent). The `jti` comes from the authenticated token, never from the body, so nobody can revoke someone else's session.
- Every bearer validation (Identity, Accounts, Transfers, Ledger, Orders and the others that use `AddLabWeb`) checks the same list in the `OnTokenValidated` event. The code is in one place: `Lab.Auth/TokenRevocation.cs`. A revoked token becomes 401.
- The list is an interface (`ITokenRevocationStore`) with two implementations: in memory (`Lab.Auth`) and Mongo (`Lab.Auth.Mongo`, database `auth`, collection `revoked_tokens`). Mongo stores `_id = jti` and `expiresAt = token exp + 30 s` with a TTL index, so Mongo deletes the entry itself once the token would have expired anyway. Reads filter `expiresAt > now`, so an expired entry never counts as revoked even before the TTL monitor (about every 60 s) removes it.
- The access token lifetime is configurable (`Auth:SessionMinutes`, default 5). It was 30 before the refresh token existed, so the window of a stolen token dropped to one sixth.

What is guaranteed (proven by test):

- After logout the token is refused by Identity (`GET /me` returns 401).
- If Identity and Accounts share the same list, the revoked token is also refused by Accounts.
- On the real stack (`make smoke`, operation `logout`): before logout the customer token is accepted by Transfers, Ledger, Orders and Accounts; after logout all four answer 401.
- Logout revokes only the token used. Another login of the same customer stays valid.
- Tenant isolation: one customer's logout in one bank does not affect another's.
- Tokens with the `service` role skip the check. They are issued per internal call, last 5 minutes, and checking the list on every internal call would be cost without gain.
- Fail closed: if the list cannot be read (Mongo down), the token is not trusted and the answer is 401.
- Expired entries are cleaned up.

What is NOT guaranteed:

1. **Reach depends on who shares the list.** In `docker-compose`, Identity and Accounts use the Mongo `auth` database, and Transfers, Ledger and the six checkout services receive `Auth__Revocation__ConnectionString` pointing at the same Mongo, on by default. Because of fail closed, a Mongo outage becomes 401 in all of them. Outside Compose, whoever runs the service must set the same variable, otherwise the list is per process. `make audit` fails a Compose service that validates tokens and has no shared list.
2. Without Mongo configured the list is per process.
3. **Keycloak tokens** go through the same check (they have a `jti`), but logout here only revokes validity on the services side. The Keycloak session stays alive at the IdP.
4. **There is no "sign out of all devices".** Logout revokes one access token and, when the body carries the refresh token, one family (one login). Revoking everything for a customer would need a per-customer "revoked before" marker, not implemented.
5. A token without `jti` or `exp` cannot be revoked (`422 session.not_revocable`). Identity's own tokens always have both.
6. Logout with an already expired token returns 401.
7. **A stolen access token stays valid until logout or expiry (5 minutes by default).** Whoever stole and used it before that is not undone.
8. **Latency.** Each authenticated customer request does one indexed read by `_id` in Mongo. There is deliberately no cache, because a cache would delay revocation.

## 4. Rate limit and non-enumerable login

What exists (the ASP.NET Core limiter in Identity, per client address; the global part is shared by all services and described in [LIMITES-E-DEGRADACAO.md](../LIMITES-E-DEGRADACAO.md)):

- global: sliding window, `RateLimit:Global` (code default 600 per 60 s, the Identity compose uses 300), except `/health`, `/metrics`, `/openapi` and streams;
- `POST /sessions`: fixed window, `RateLimit:Login` (default 10 per 60 s);
- `POST /customers`: `RateLimit:Register` (default 5 per 60 s);
- `POST /sessions/refresh`: `RateLimit:Refresh` (default 30 per 60 s), its own budget that does not spend the login one;
- `POST /customers/confirmation`: `RateLimit:Resend` (default 3 per 60 s); `POST /customers/confirm`: `RateLimit:Confirm` (default 10 per 60 s).

Overflow returns 429 with a `Retry-After` header (seconds, at least 1) and an `application/problem+json` body with `title = rate_limited`. A value below 1 stops the service from starting.

Behind a proxy, `X-Forwarded-For` counts only when the connection comes from a proxy configured in `Proxy:TrustedProxies` (IPs) or `Proxy:TrustedNetworks` (CIDR). With no configuration the header is ignored. With a trusted proxy the rightmost entry is read (`Proxy:Hops`, default 1), so a fake entry on the left is discarded. IPv6 is grouped by /64 prefix, so rotating the tail of the address does not renew the budget.

Non-enumerable login: an unknown e-mail and a wrong password return the same status and body, and the unknown one runs a dummy PBKDF2 check to spend comparable time. Lockout also applies to e-mails with no account: after 5 failures the unknown e-mail answers `429 identity.locked`, like a real locked account.

Proven by test: 429 after the limit with `Retry-After`; the window restarts; independent addresses (IPv6 included); global limit; `/health` free; `X-Forwarded-For` ignored without a trusted proxy and honored with one; same answer for unknown and wrong password; same timing order of magnitude.

What is NOT guaranteed:

1. **Denial of access to one account is still possible.** Failing the password 5 times locks the account for 15 minutes. The per-IP limit makes it costlier, but an attacker with many addresses can still do it. A real fix (progressive lock per account and IP, CAPTCHA, device check) is not implemented.
2. **Sign-up enumeration was closed by e-mail confirmation** (section 5). See there.
3. The counter of unknown e-mails is in memory and per process, capped at 50 thousand entries. With more than one Identity replica, each counts separately.
4. **The limiter is per process too.** With N replicas the effective limit is N times larger, unless the load balancer uses IP affinity.
5. Behind a corporate NAT many users share one IP. Adjust the limits by environment variable.
6. **The timing test is statistical** (median of 5 samples, ratio between 0.4 and 2.5). It catches gross regressions, it does not prove the absence of a timing channel.
7. In the local `docker-compose` every client reaches the container with the Docker network gateway IP, so all share one budget.

## 5. E-mail validation and e-mail confirmation

### E-mail validation

`Lab.SharedKernel/EmailAddress.cs` is the single rule for all services: trim and lowercase (invariant culture); at most 254 characters total and 64 in the local part; one `@`; local part only `a-z 0-9 . _ - +`, no leading, trailing or double dot; domain with at least two labels, TLD of at least 2 characters and not numeric (this blocks `127.0.0.1`); it rejects `<`, `>`, quotes, backtick, apostrophe, slash, equals, parentheses, comma, semicolon, backslash, space, control characters, anything outside ASCII, and the `[ip]` form. It is stricter than RFC 5322 on purpose. Consequence: accented addresses and Unicode IDN are refused; use punycode (`xn--...`).

In Identity an invalid e-mail returns **422** `identity.invalid_email` and creates no account. Orders (`customerEmail` on `POST /orders`) uses the same rule, with 400 `order.invalid_customer_email`. No other service receives an e-mail as input.

Not guaranteed: shape validation confirms syntax, not existence or ownership (ownership is proven by confirmation). Existing accounts stored outside this rule are not migrated.

### Confirmation flow

An account is born **pending** and becomes active only when the address owner opens the e-mailed link. Diagram: [e-mail confirmation](../imagens/diagramas/email-confirmation.png).

- **Pending account.** `POST /customers` stores the customer with `Pending = true` (old accounts without the field count as confirmed) and sends the confirmation e-mail. Registering a pending e-mail again replaces the password and bank of the pending account, invalidates the previous link and sends a new one. Registering an e-mail that has an active account changes nothing and sends the owner a "you already have an account" notice (no link).
- **Token** (`Lab.Identity/ConfirmationTokens.cs`): 32 bytes from `RandomNumberGenerator`, base64url (43 characters). Only the SHA-256 is stored (`IConfirmationTokenStore`, memory or Mongo collection `email_confirmations`, unique index on `hash`, TTL on `expiresAt`). Single use through an atomic swap. Lifetime `Auth:EmailConfirmationHours` (default 24, 1 to 168; outside that the service does not start). Issuing a new token deletes the previous ones. After the swap, the recomputed hash is compared with the stored one in constant time.
- **Link** in the URL fragment: `{Auth:ConsoleUrl}/#/confirm-email?token=...`. The fragment is never sent in an HTTP request, so the token does not appear in proxy logs, server logs or `Referer`. The console reads the token, clears the fragment from the address bar and calls `POST /customers/confirm`.
- **`POST /customers/confirm`**: 204 on success. An unknown, empty, huge, expired or used token always gives `400 identity.invalid_confirmation_token`, same `application/problem+json` body.
- **Login of a pending account** follows the "unknown e-mail" branch (dummy PBKDF2, same failure counter, same 5-failure lockout, same 401 `identity.invalid_credentials`). It does not matter whether the password is right.
- **`POST /customers/confirmation`** (`resendConfirmation`): the same 202 for pending (new link), active (notice) and unknown (nothing sent) addresses; 422 for invalid format; 429 with `Retry-After` past the per-address cap.
- **Per-address cap** (`SendBudget`): at most `Auth:EmailMaxPerHour` e-mails (default 5) per address per hour, counting sign-up and resend, also for addresses with no account, so the resend 429 is the same for any address.
- **Sending is off the request path** (`QueuedEmailSender`): a bounded queue (1000), three attempts with waits, no address, body or token in logs, metric `lab.identity.email{kind,outcome}`. A slow or failing provider never changes the sign-up response.
- **Providers.** `Email:Provider` is mandatory (no default). `smtp` uses `System.Net.Mail` (`Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password`, `Email:From`); the password comes only from an environment variable and is never logged. `fake` keeps messages in memory, **refuses to start in Production** and only exposes `GET`/`DELETE /dev/outbox` with `Email:DevOutbox=true` outside Production; that endpoint is not even mapped otherwise and is not in the contract. The environment is read from `ASPNETCORE_ENVIRONMENT`; with no value it counts as Production.
- **Compose:** Mailpit (`axllent/mailpit`) receives the local SMTP; its inbox is at `http://localhost:8025`. Seed, demo, load, smoke and e2e read the token from the Mailpit API.

Proven by test (unit and HTTP pipeline): token shape and hash-only storage; confirming activates the account and login works (before that login returns the same problem as an unknown e-mail, including the 5-failure lock); repeating the token gives 400; wrong, expired, used, empty, null and 50-thousand-character tokens all return the same answer; 16 simultaneous confirmations with one token have exactly one winner; sign-up of a new, pending and active e-mail returns the same status, body, headers and `Location`; resend is the same 202 for pending, active and unknown; the per-address cap returns 429 with the same shape for an existing and a non-existing address; a failing provider does not change the response; SMTP delivery works against a test server; invalid configuration stops the service from starting; the contract lists `confirmEmail` and `resendConfirmation` and not `/dev/outbox`. On the real stack (`make smoke`, `make seed`, console e2e) the e-mail reaches Mailpit by SMTP, its token confirms, repeating gives 400, resend answers the same 202, and the seed user logs in.

What is NOT guaranteed:

1. **Pre-hijack by repeated sign-up.** Someone who registers the victim's e-mail with a password they know leaves a pending account. If the victim registers later, the victim's password replaces the attacker's. If the attacker registers again after the victim and before the victim confirms, the attacker's password wins, and a victim who opens the newest e-mail activates an account with the attacker's password. Mitigations: the hourly e-mail cap, the per-IP limit and the e-mail text ("if you did not ask, ignore it"). What would close it: asking for the password on the confirmation screen, or tying activation to the device that registered. Not implemented.
2. **Timing is not identical between branches.** PBKDF2 dominates and runs in all, and sending is off the request, but the new-e-mail branch still writes the account and token. Tested only by a ratio of medians at sign-up, not at resend or confirmation.
3. **Pending accounts do not expire.** The e-mail stays reserved until the owner registers again or asks for a new link. There is no cleanup of never-confirmed accounts.
4. **The per-address cap is per process and in memory** (50 thousand addresses). With N replicas the effective cap is N times larger. Restarting zeroes it.
5. **Lost message.** The queue is in memory: if the process dies with e-mails queued, they are lost and the user asks for a resend.
6. **Real deliverability was not proven.** Only SMTP delivery to a test server and to Mailpit. With a real provider SPF, DKIM, DMARC, bounce handling and `StartTls` acceptance still need checking.
7. Confirmation consumes the token before activating the account. If the process dies between the two writes, the token is spent and the account pending; the user asks for a new link. It fails to the safe side.
8. The per-IP limit and per-address cap can be used to deny a resend to someone else's address (exhaust their cap for an hour).
9. **Whoever controls the inbox controls the account.** There is no second channel; the link is the only proof of ownership.
10. The `localhost` link is not proven over HTTPS. In production `Auth:ConsoleUrl` must be `https`; validation only requires http or https.
11. **There is no password recovery** (the same token mechanism would serve; not done).

## 6. Rotating refresh token

What exists:

- **Login** (`POST /sessions`) also returns `refreshToken` and `refreshExpiresInSeconds`. The token is opaque: 32 bytes from `RandomNumberGenerator`, base64url (43 characters), with no structure that can be read or forged.
- **Storage** behind `IRefreshTokenStore` (`Lab.Identity/RefreshTokens.cs`), in memory or Mongo (`MongoRefreshTokenStore`, collection `refresh_tokens`). Only the hexadecimal SHA-256 is stored, plus `family`, `customer`, `tenant`, `issuedAt`, `expiresAt`, `usedAt` and `replacedBy`. The token value exists in no document and no log. Unique index on `hash`, TTL index on `expiresAt`.
- **Rotation** (`POST /sessions/refresh`, operation `refreshSession`): consumes the token with an atomic operation (`FindOneAndUpdate` filtering `hash` + `usedAt = null` + `expiresAt > now`; in memory, `TryUpdate`), writes `usedAt` and `replacedBy`, and issues a new access token and a new refresh token of the same family. The deadline is absolute: the new token inherits the old `expiresAt`, so rotating forever never passes `Auth:RefreshHours` (default 8, 1 to 720) after login.
- **Reuse detection:** if the token exists, has not expired and was already used, the whole family is deleted, the counter `lab.identity.refresh{outcome="reused"}` goes up, and a warning is logged with the family id (never the token or hash). The answer is the same 401 as an invalid token. Whoever holds the stolen token and whoever holds the legitimate one lose the session at the same moment.
- **One answer only:** unknown, empty, too large (over 256 characters is treated as empty before hashing), expired, reused, blocked customer or removed customer: always `401 identity.invalid_refresh_token`, same body. On failure branches the service does a dummy customer read so the work is of the same order as the success branch.
- **Metric** `lab.identity.refresh` with tag `outcome`: `rotated`, `rejected`, `reused`, `denied`.
- **Logout:** `DELETE /sessions/current` still revokes the access token `jti`. If the body carries `refreshToken` (optional) and it belongs to the bearer's customer, the whole family is deleted. A token from another customer, unknown or absent: logout still answers 204 and nothing else happens.
- Its own rate limit (section 4), documented in the contract with 200, 401 and 429 with `Retry-After`.

Proven by test (unit `RefreshTokenTests`, HTTP integration `RefreshTests`, real Mongo `MongoRefreshTokenStoreTests`, skipped without Mongo on `localhost:27017`): token shape and lifetime; hash-only storage; rotation returns a new pair, marks the old as used, points `replacedBy`, and keeps family and absolute deadline (90 rotations in a row do not extend it); reuse deletes the whole family including the newest token and does not touch the same customer's other login; 16 simultaneous swaps with the same token in memory, 12 over HTTP and 16 on real Mongo: exactly one wins; unknown, empty, huge, reused and expired produce identical status, media type, title, detail and `type`; blocked and removed customers get 401; logout with the refresh token in the body drops access token and family; with only the bearer it stays 204 and the refresh token keeps working; someone else's refresh token revokes nothing; the reuse warning carries the family id and no token or hash; `Auth:RefreshHours` outside 1 to 720 stops the service; on Mongo the unique and TTL indexes exist and the full flow survives a service restart; on the real stack `make smoke` logs in, rotates, proves the spent token gives 401, proves reuse kills the newest token, and proves logout with the refresh token revokes the family.

What is NOT guaranteed:

1. **A lost response becomes a logout.** If the server runs the swap and the response is lost on the network, the client still holds the old token; resending it is reuse for the server, and the family is revoked. There is no tolerance window (a common defense is to accept the same spent token for a few seconds). The console retries for up to 10 seconds when the swap fails with no server answer, and in that specific case the retry lands on reuse and the person logs in again. Not proven in a real environment, only by design.
2. **Consume-then-write is not a transaction.** The old token is marked used before the new one is inserted. If the process dies between the two writes, the family has no live token and the person logs in again. It fails to the safe side, but it is a real window.
3. **Logout with only the bearer does not revoke the refresh token.** The access token does not carry the family id, so only the logout body identifies the family. The refresh token stays alive until `Auth:RefreshHours`.
4. **Reuse is detected only if the spent token shows up before it expires.** After absolute expiry the record is gone (TTL) and the token becomes "unknown": same 401 but no revocation and no reuse metric. There is also no reuse alert: the counter exists, no alert rule was written.
5. **Theft without reuse is not detected.** If the attacker uses the token and the owner never returns, nothing fires. A thief who rotates before the owner only makes the owner lose the session (the owner triggers the reuse).
6. **Timing is not identical across branches.** The work is of the same order, but the reuse branch also deletes the family. There is no statistical timing test for refresh as there is for login.
7. **Several Identity instances.** On Mongo rotation is atomic in the database, proven with 16 concurrent tasks in one process against real Mongo, not with separate replicas. In memory (no `Mongo:ConnectionString`) state is per process.
8. **Mongo down.** There is no Mongo outage test for refresh. By the code the exception bubbles and ASP.NET answers 500; there is no silent degradation to "accept" or to "reject with 401".
9. **A refresh token stolen from the browser** is no longer a risk of the console, because the BFF stores it encrypted on the server. It still applies to any other client that keeps the token outside a server. Identity alone decides reuse, which is why the BFF refreshes behind a lock across replicas.
10. There is no "sign out of all devices", no list of a customer's sessions, and no binding of the refresh token to a device or address.

## 7. How the browser gets in: the BFF

The web console doesn't talk to Identity and holds no token. Instead it calls `POST /bff/session` on the BFF (port 5094, same origin as the console). The BFF logs in at Identity, stores the access and refresh tokens encrypted on the server, and returns only the profile plus an `HttpOnly` cookie with an opaque id. On later calls (`/api/{service}/...`) the BFF adds `Authorization: Bearer`, renews the access token when fewer than 30 seconds remain, and repeats once a call that got 401. If Identity refuses the refresh token, the session is deleted and the console gets 401 `session.expired`. Services still receive the same JWT as before; what changed is who holds it. Non-browser clients (smoke, scripts) still use `/sessions` directly.

```mermaid
flowchart LR
  B[Browser<br/>HttpOnly cookie] -->|/bff/session<br/>/api/service/path| X[BFF :5094]
  X -->|Authorization: Bearer| S[Accounts, Transfers, Ledger, Orders...]
  X -->|login, refresh, revoke| I[Identity :5088]
  X <-->|encrypted session| R[(Redis)]
```

The BFF exposes these routes:

- `POST /bff/session` takes e-mail, password and TOTP code, calls Identity, stores the tokens and sets the cookie. The answer carries only the profile (`customerId`, `tenantId`, `email`, `roles`, `expiresAt`).
- `GET /bff/session` returns the same profile and counts as activity. The console calls it when the page opens, which is what keeps the person logged in after a reload, and also as a keepalive.
- A fixed list in `ProxyRules` names the Identity routes that need no session: `POST /customers`, `POST /customers/confirm`, `POST /customers/confirmation` and `GET /banks`. Everything else under `/api/identity` needs a session, and `/sessions*` never goes through the proxy.
- `DELETE /bff/session` revokes the session at Identity, deletes it from the store and clears the cookie. It's idempotent, so you get 204 even without a session.
- `/api/{service}/{**path}` is the reverse proxy. `service` comes from a fixed list (identity, accounts, transfers, ledger, orders, inventory, payments, invoices, notifications, antifraud), and the internal URLs come from `Bff:Upstreams:*`. An unknown service answers 404 `bff.unknown_route`, and the path accepts no `..`, `//`, `\`, `%` or control characters.

The proxy does several things on each call:

- It sets `Authorization: Bearer` from the session, so the client's `Cookie` and `Authorization` never go any further.
- It forwards only an allow-list of request headers (`Accept`, `Content-Type`, `Idempotency-Key`, `traceparent`, `Last-Event-ID`, `X-Correlation-Id`, `If-Match` and a few more) and of response headers.
- It returns the service status and `application/problem+json` untouched, except that a relative `Location` gets the `/api/{service}` prefix.
- It forwards the client IP in `X-Forwarded-For`, so Identity's per-IP limit keeps working. Identity trusts that header only from the compose network (`Proxy:TrustedNetworks`).
- It passes SSE through without buffering (`ResponseHeadersRead`, flush per chunk, cancellation propagated, `Last-Event-ID` and the 15 s heartbeat intact).
- It continues the trace (`traceparent`), so Jaeger shows the BFF and the service in one tree.

Diagram: [login, rotating refresh and BFF session](../imagens/diagramas/auth-session.png). The sequence diagram is in [BFF.md](../BFF.md).

### Server-side session

- The id is 256 bits from a cryptographic generator, in base64url, 43 characters long. An id in the wrong format is refused without a trip to the store.
- The store sits behind the `ISessionStore` interface, which has two implementations: memory (tests and a standalone run, one replica) and Redis (`Redis:ConnectionString`). Redis keeps one hash per session and uses Lua scripts to create, swap with a version comparison, touch and release the lock.
- The session fails closed. If the store doesn't answer, the request becomes 503 `bff.session_store_unavailable` with `Retry-After`, and there is never a fallback that lets the call through or switches to memory.
- A session ends after 15 minutes idle (`Bff:IdleMinutes`) or 8 hours in total (`Bff:AbsoluteHours`), whichever comes first. Identity's refresh token also caps the absolute deadline.
- Records are encrypted at rest with AES-256-GCM. The key comes from `Bff:SessionKey` (`BFF_SESSION_KEY` in compose and `.env.example`, at least 32 bytes, `openssl rand -base64 48`) through HKDF-SHA256. The session id is the associated data (AAD), so an encrypted record copied to another id won't open. The BFF refuses to start without the key. Tokens and e-mail are encrypted, while the rest (roles, deadlines) is in clear.
- The id rotates at login and on a privilege change (confirming TOTP). The old id stops working immediately, which closes off session fixation.

### Silent refresh

When the access token expires in less than 30 seconds (`Bff:RefreshLeadSeconds`), the BFF renews it before forwarding the call.

- Renewal is single-flight. Inside one replica, simultaneous calls wait for the same renewal. Across replicas there's a Redis lock (`SET NX PX`), and whoever gets it reads the session again, so the replica that lost the race uses the winner's result. This matters because Identity treats an already used refresh token as theft and revokes the whole family, so two replicas refreshing with the same token would log the user out.
- If Identity refuses the refresh token, the BFF deletes the session and answers 401 `session.expired`, and the console signs out with reason `expired`.
- If a service answers 401, the BFF forces a renewal and repeats the call once. A second 401 goes back to the client, and a call with `X-Admin-Key` is never repeated.
- If Identity is down, a call with a still valid token goes ahead, while a call with an expired token gets 503 `bff.identity_unavailable` instead of a deleted session.

### The cookie

| Attribute | Value | Reason |
|---|---|---|
| `HttpOnly` | always | page script cannot read the cookie |
| `Secure` | `Bff:SecureCookies` (default `true`; local compose uses `false`) | only travels over HTTPS outside localhost |
| `SameSite` | `Strict` | see below |
| `Path` | `/` | required by the `__Host-` prefix |
| `Domain` | absent | cookie bound to the host, no subdomains |
| Name | `__Host-lab_session` on HTTPS, `lab_session` on local HTTP | the `__Host-` prefix needs `Secure`, which the browser does not accept on `http://localhost` |
| Lifetime | session cookie (no `Max-Age`) | closing the browser ends it; the real deadline is the server's |

The cookie uses `SameSite=Strict` because the console is a single-origin app and login is its own form. There's no redirect from an identity provider that has to send the person back with the cookie, which is the case that forces `Lax`. With `Strict`, a page from another site can't even send the cookie in a forged request. The cost is that an outside link to the console opens the page without a cookie, but the console is an SPA: it loads static files and then calls `GET /bff/session` by `fetch` from its own site, and that call carries the cookie. If login ever moves to OIDC with redirects, this choice has to be revisited (`Lax`).

### CSRF

Every unsafe request (anything but GET, HEAD or OPTIONS) on `/bff/*` and `/api/*` needs both of these:

1. the header `X-Lab-Csrf: 1`; and
2. an allowed `Origin` (`Bff:AllowedOrigins`); with no `Origin`, `Referer` is the fallback.

Any failure is 403 `csrf.rejected`. The two checks work together because each covers the other. A site on another origin can't send the custom header without a preflight, and the preflight fails because CORS is off (`Cors:Disabled`). The browser also sets `Origin` itself, so JavaScript can't forge it. GET doesn't change state, so it skips the check. `Bff:AllowedOrigins` feeds only this check: the BFF answers no preflight and emits no `Access-Control-Allow-*`.

### Limits, metrics and logs

- The rate limiter and `WriteCapacity` are the ones from `Lab.Web`. For the BFF, unsafe methods count as writes (`WritesOnUnsafeMethods`), so the write window applies without the BFF itself requiring `Idempotency-Key`.
- The BFF emits `lab.bff.sessions` (event and reason), `lab.bff.refresh` (result), `lab.bff.csrf_rejections` (reason), `lab.bff.upstream.duration` (by service and status class) and `lab.bff.upstream.failures`.
- Logs carry no token, cookie, body or authorization header. A test captures the logger output during login, proxy, renewal and logout and searches it for those values.
- The request body is read into memory up to 1 MiB (`Bff:MaxRequestBodyBytes`), and anything larger gets 413 `bff.body_too_large`. Proxy errors come back as 502 `bff.upstream_unreachable` or 504 `bff.upstream_timeout`.

### What was proven, and how (BFF)

| What | How |
|---|---|
| Encryption, CSRF (method matrix, origins, Referer), service list, headers, single-flight, fail closed, encryption at rest, session fixation | unit tests `Lab.Bff.Tests` |
| Proxy against a real upstream (Kestrel), unbuffered SSE, `Last-Event-ID`, cancellation, 401 with repeat, real Redis, real Identity in process, per-client IP | integration tests `Lab.Bff.IntegrationTests` |
| Dependency rules (the BFF knows no service code) | `Lab.ArchitectureTests` |
| Published and complete contract for the generated client | `make openapi`, `make audit`, `make client` |
| HttpOnly cookie with no token in the body, proxied call, 403 without header, 403 with wrong Origin, cookie replay after logout, balance event over SSE | BFF section of `make smoke` |
| Transparent renewal with a 1-minute token | `make web-e2e-refresh` (smoke and `refresh.spec.ts`) |
| `document.cookie` without a session, storage without a token, no request with `Authorization`, cookie flags, forged POST, reload keeps the session, logout kills it | `security-bff.spec.ts` (Playwright) |

## 8. Web front-end security (SEGURANCA-WEB.md)

This section covers the audit and hardening of the SPA in `clients/web`: what was done, what a test proved, and what is still open.

### What protects, and what does not

| Layer | Control | Proof |
|---|---|---|
| Tokens | The browser has none. Access and refresh tokens stay in the BFF, encrypted at rest, and the page keeps only the profile (`customerId`, `tenantId`, `email`, `roles`, `expiresAt`) in memory. | `e2e/security-bff.spec.ts`, `e2e/security.spec.ts`, `src/lib/security/security.test.ts` |
| Session | Cookie `HttpOnly; SameSite=Strict; Path=/`, no `Domain`, `__Host-` and `Secure` under HTTPS. The id is opaque (256 bits) and changes at login. Renewal belongs to the BFF, and the page doesn't even know it happens. | `e2e/security-bff.spec.ts`, `e2e/refresh.spec.ts` (`make web-e2e-refresh`) |
| Deadlines | 15 minutes idle and 8 hours total, on both sides. The page signs out after 15 minutes without activity (`IDLE_TIMEOUT_MS`) and revokes the session on the server, and the server ends it on its own if nobody calls. A `GET /bff/session` every 4 minutes of activity keeps the server awake. Sign out, 401 `session.expired` and absolute expiry clear the session and leave the reason in `lab.session.ended` (`idle`, `expired`, `unauthorized`). | `security.test.ts`, `security.spec.ts` |
| CSRF | Every unsafe method on `/bff/*` and `/api/*` needs `X-Lab-Csrf: 1` and an allowed `Origin` (or `Referer`), otherwise it gets 403 `csrf.rejected`. CORS is off on the BFF. | `CsrfTests`, `security-bff.spec.ts`, `make smoke` |
| CSP | `default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'` (the page talks only to its own origin, the BFF); `object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'`. | `e2e/security.spec.ts` |
| Headers | `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy: no-referrer`, `Permissions-Policy`, COOP and CORP `same-origin`. | same |
| Ids in route and path | `parseRoute` already required a UUID. Before anything leaves the browser, the API layer refuses any path segment with a character outside `[A-Za-z0-9._~-]` and any origin that isn't configured. | `security.test.ts`, `security.spec.ts` |
| `localStorage` | Known accounts, customer and last order are validated on read. Locale and the engineering flag were already validated. | same |

### Findings

| # | Severity | Evidence | State |
|---|---|---|---|
| 1 | High | The token sat in `sessionStorage["lab.session"]` all the time, so any XSS could read it in one line. | Fixed at the root by the BFF: the browser has no token. Before that it was mitigated (memory only, and during reload). Residual risk below. |
| 2 | High | No CSP or headers on the dev server, preview or deploy. | Fixed: `vite.config.ts` (dev with the hash of the single inline script, strict preview) and `deploy/`. |
| 3 | Medium | The session only expired by `exp`; there was no idle timeout, and nothing dropped the UI at the moment of expiry. | Fixed. |
| 4 | Medium | `localStorage` read without validation. | Fixed. |
| 5 | Medium | API paths built from free values (for example SKU in `/stock/{sku}`). | Fixed in the API layer. |
| 6 | Medium | Service URLs from the environment without validation. | Gone: the console only calls its own origin (`/bff` and `/api/<service>`), and internal URLs stay in the BFF (`Bff:Upstreams`), validated at startup. |
| 7 | Low | `VITE_JAEGER_URL` without scheme check. | Fixed (`safeHttpUrl`). |
| 8 | Low (back end) | Identity accepted HTML markup in the e-mail (`<img/src=x/onerror=...>@example.com` returned 201). The front escapes it, but other consumers may not. | Fixed in the back end: 422. |
| 9 | High (back end) | There was no logout endpoint or revocation: "Sign out" only deleted the token in the browser, and the JWT stayed valid until `exp`. | Mitigated: `DELETE /sessions/current` revokes, and Compose turns on the same list (Mongo `auth.revoked_tokens`) in Identity, Accounts, Transfers, Ledger and the six checkout services; `make smoke` proves 401 after logout on Transfers, Ledger, Orders and Accounts. Remaining limit: outside Compose each service needs `Auth__Revocation__ConnectionString`. |
| 10 | Medium (back end) | The brute-force lockout was per account only, with no per-IP or per-route limit. | Partial: per-IP limit, non-enumerable login, a single sign-up answer and e-mail confirmation; denial of access per account is still possible. |
| 11 | Low | `npm audit` (production and dev): 0 vulnerabilities. `package-lock.json` v3 with `integrity` on all 180 packages. | No action. |

There's no `dangerouslySetInnerHTML`, `innerHTML`, `eval`, `new Function`, `javascript:` or `postMessage` in `src`. The two `target="_blank"` links carry `noopener` or `noreferrer`. Server error text is never rendered, because `messageFor` only returns phrases from the local dictionary.

### The honest limit: what the BFF closes and what it does not

The BFF closed one thing for good: the token no longer exists in the browser. Before, an XSS could read the access and refresh tokens from memory, or from `sessionStorage` during reload, and carry them off to use elsewhere for up to 8 hours. Now the session is an `HttpOnly` cookie that JavaScript can't read, and the tokens stay on the server, encrypted. An XSS carries nothing away that works outside the tab.

What it did not close is this: **an XSS can still act as the user while the page is open**, because the script runs on the origin and can call `/api/*` with the cookie the browser attaches and the `X-Lab-Csrf` header it sets itself. The strict CSP (no inline script, no `eval`, no script from another origin) remains the main defense against getting that far, and the damage window shrinks to the open tab instead of a stolen token. Nothing here says the XSS was neutralized.

### Other limits

- The development CSP allows `'unsafe-inline'` in styles, because Vite injects `<style>`, plus a hash for the React Refresh preamble. Production does not allow `'unsafe-inline'`. The `sonner` 2.0.8 library creates a `<style>` at runtime, so the production `style-src` has two fixed hashes (`src/lib/security/styleHashes.ts`). Updating `sonner` changes the hash and makes the CSP test against the production build fail; when that happens, recompute and update the three places (`styleHashes.ts`, `Caddyfile`, `security-headers.conf`).
- The production CSP was exercised with `vite build` and `vite preview` on the routes the test loads, not with every dialog or selector open. If another library injects a style when a component opens, the console reports a violation.
- **Reloading the page keeps the session**, because on opening the console asks the BFF (`GET /bff/session`) who owns the cookie.
- The page's idle timeout is a convenience that a malicious script can ignore. The limit that counts is the server's (15 minutes without requests, 8 hours total).
- There's one cookie per browser, so tabs share the session, and signing out in one tab drops the others on their next request.
- The console only calls its own origin. In development, Vite proxies `/bff` and `/api` to the BFF (`BFF_URL`, default `http://localhost:5094`), with the SSE response unbuffered.
- `COEP` is not enabled, since there's no gain without cross-origin isolation and it would break calls without CORP.

### Production

- The deploy files are `deploy/Caddyfile`, `deploy/nginx.conf` and `deploy/security-headers.conf`; replace `lab.example.com` and `LAB_BFF_UPSTREAM` with the real values. Both proxy `/bff/*` and `/api/*` to the BFF without buffering (`flush_interval -1` in Caddy, `proxy_buffering off` in nginx) and without compression on those routes, which SSE requires. A test (`security.test.ts`) compares the CSP in these files with `buildCsp`, so changing one without the other breaks the build. The Caddyfile was validated with `caddy validate`, but nginx was not installed, so its syntax was not validated.
- `upgrade-insecure-requests` and HSTS only make sense on HTTPS, so they're only in the deploy files.
- There's no CSP `<meta>`, because headers can be set and meta doesn't support `frame-ancestors`.
- The BFF doesn't use CORS (`Cors:Disabled`), since console and BFF share an origin. On HTTPS, turn on `BFF_SECURE_COOKIES=true` so the cookie becomes `__Host-lab_session` with `Secure`.
- In CI, use `npm ci`, `npm audit --omit=dev` and `gitleaks`.

### How to reproduce

```bash
cd clients/web
npm run check && npm test
npx playwright test e2e/security.spec.ts
npx playwright test e2e/security-bff.spec.ts
npx vite build && npx vite preview --port 4173 &
SECURITY_BASE_URL=http://localhost:4173 npx playwright test e2e/security.spec.ts -g "strict CSP|no route violates|inline script"
```

## 9. Who can do what, configuration and Keycloak

| Route | Requires |
|---|---|
| `/accounts/**` | customer token, and the account must be theirs |
| `POST /transfers` | token, and the source account must be theirs |
| `GET /transfers/{id}` | token |
| `POST /orders`, `GET /orders/{id}`, `DELETE /customers/{id}/personal-data` | token, and the order's customer must be the token's |
| `/admin/**` | `X-Admin-Key` |
| `/health`, `/openapi/v1.json`, sign-up and login | nothing |

Account ownership comes from the aggregate itself (`HolderId`), so there's no permissions table to keep in sync, and opening an account for another holder is 403. The transfer saga talks to Accounts with a short-lived (5 minutes) token with role `service`, never with the customer's identity. Before it starts the saga, Transfers checks the source ownership by calling Accounts with the customer's own token.

To configure signing, put `AUTH_SIGNING_KEY` in `.env`, with at least 32 bytes (`openssl rand -base64 48`). Compose refuses to start without it, and so does Identity. Without the key a service runs without enforcement, which only suits tests and a standalone local run.

Keycloak is the second token issuer. These details come from `docs/MULTITENANCY.md` (see also `docs/SEGURANCA-IDENTIDADE.md`, section 1, item 3):

- `make up-identity` starts Keycloak 26 with the `lab` realm imported from `infra/keycloak/lab-realm.json`. It has the client `lab-web`, protocol mappers for `tenant`, `role` (flat list) and `aud=lab`, and the `basic` scope for `sub`. The users are demo users.
- Services accept both token issuers at the same time. A policy scheme picks the validator by the token's `iss`: Keycloak (JWKS) or the internal one (HS256, used between services). A malformed token falls to the internal one and gets 401, never 500.
- To turn it on in containers, set `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` and `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` in `.env`.
- What's proven: 5 tests against a real Keycloak (`KeycloakTests`) and 1 for staff roles (`KeycloakStaffTests`), enabled by `LAB_KEYCLOAK_URL` (they skip without a running realm). In containers, a Keycloak token opens a GBP account (201) and a garbage token gets 401.
- What's not proven: the realm and users are for demonstration only. There's no key rotation, no MFA in Keycloak and no federation. Logout in this repository only revokes validity on the services side, so the Keycloak session stays alive at the IdP.

## 10. What is not proven or not done (summary)

From the four Portuguese documents:

- The signing key is symmetric and shared: whoever validates could also sign. The next step is ES256 with a JWKS endpoint.
- Revocation exists per access token and per refresh-token family, with reach limited to those who share the list. Logout with only the bearer does not find the refresh-token family.
- Besides the per-account lockout there is a per-IP rate limit in Identity; there is no CAPTCHA.
- The read-only checkout services (inventory, payments, invoices, notifications, antifraud) remain open: they are internal and should not be exposed outside a private network.
- There is no password recovery.
- Pending accounts that never confirm stay in the database (no cleanup).
- **An XSS still acts as the user while the page is open.** The defense against reaching that point remains the CSP.
- The in-memory session store serves one replica. With several replicas use Redis.
- If the BFF dies between Identity's answer to a refresh and the write to the store, the new refresh token is lost and the old one is already used: the next refresh reads as reuse, the family is revoked, and the person logs in again.
- There is no rotation of `Bff:SessionKey`: changing the key invalidates all sessions.
- The server idle timer counts requests. Someone who only reads the screen needs the console keepalive (a `GET /bff/session` every 4 minutes while there is activity); without it the server would end the session at 15 minutes.
- The client IP in `X-Forwarded-For` only holds if Identity accepts traffic only from the BFF network. Compose publishes the Identity port on the host, so someone with direct access to it and to the trusted network could forge the header. In production Identity must not be reachable from outside.
- The BFF was not exercised behind a real TLS proxy or with the `__Host-` prefix in a browser (the local environment is HTTP). The `Caddyfile` was validated with `caddy validate`; `nginx.conf` was not.
- The route `GET /admin/reconciliation` was not audited for state change.
- A service 401 caused by a wrong `X-Admin-Key` is deliberately not repeated.
- Open owner decisions listed in the Portuguese document: another store (Redis) for the revocation list if Mongo is not acceptable for those services; a tolerance window for a lost response, a reuse alert; per (account, IP) lock or CAPTCHA against denial of access; the pre-hijack by repeated sign-up, cleanup of pending accounts, a real SMTP provider with SPF and DKIM, and password recovery; a distributed limiter if Identity gets more than one replica.
