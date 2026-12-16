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
- `POST /customers/password-reset` asks for a password reset link, with the same 202 for any address, and `POST /customers/password-reset/confirm` stores the new password with the token from the e-mail and signs out every session of the account. The flow, the pending account cleanup and the security reasoning are in [PASSWORD-RESET.md](PASSWORD-RESET.md).

A few core rules sit behind those routes. Passwords go through HMAC-SHA256 with a secret pepper and then Argon2id (64 MiB, 3 passes, 4 lanes by default) with a unique salt per password, they're compared in constant time, and the minimum is 12 characters. The hash records its algorithm, version, parameters and pepper key id, so an older hash, including the PBKDF2-SHA256 at 600 thousand iterations used before (which already met the OWASP bar), is redone on its own at the next good login. The password itself is never stored or logged.

After 5 wrong passwords, the account locks for 15 minutes, and during that window even the right password is refused. An unknown e-mail and a wrong password return exactly the same answer, and a login with an unknown e-mail takes as long as a real check, so nobody can tell which addresses have an account.

The second factor is TOTP (RFC 6238): 6 digits, 30-second windows, with one step before and one after accepted. A code that was used once doesn't work again. The tests use the RFC reference vectors, and the smoke test confirms a code computed in Node and validated in .NET.

By default the token is a JWT signed with HMAC-SHA256. Once you configure an ES256 key ring, Identity signs with the active private key, publishes the public keys at `GET /.well-known/jwks.json`, and the other services validate against that JWKS with a cache that refetches when an unknown `kid` shows up. The setup, zero-downtime rotation and tests are in [JWT-KEY-ROTATION.md](JWT-KEY-ROTATION.md). In either mode, issuer, audience and expiry are checked, clocks get 30 seconds of tolerance, and only the expected algorithm is accepted. The claims are `sub` (the customer id) and `role`.

Both lifetimes are configurable. The access token lasts `Auth:SessionMinutes` (default 5, accepts 1 to 1440; `AUTH_SESSION_MINUTES` in compose). The refresh token lasts `Auth:RefreshHours` counted from login (default 8, accepts 1 to 720; `AUTH_REFRESH_HOURS`), and rotating the token does not extend that deadline.

The refresh token is opaque: 256 bits from a cryptographic generator, in base64url. The server stores only its SHA-256, plus the family (one per login), customer, tenant, issue time, expiry, when it was used and which token replaced it. Each swap at `POST /sessions/refresh` returns a new access token and refresh token and marks the old one as used in one atomic operation (in Mongo, `findOneAndUpdate`; in memory, compare-and-swap), which means two simultaneous swaps with the same token can never both win. Presenting a token that was already used counts as **reuse**: the whole family is deleted and the answer is the same 401 as for an invalid token. Unknown, expired, reused, blocked-customer and removed-customer tokens all get the same 401 `identity.invalid_refresh_token`.

Diagram: [login, 5-minute access token, rotating refresh and BFF session](../imagens/diagramas/auth-session.png).

## 2. Threat model (from SEGURANCA-IDENTIDADE.md)

The Portuguese document makes no promise that anything is "unbreakable". Instead, it tells you what is guaranteed, what a test proves and what is still open, starting from the threats below.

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

- `DELETE /sessions/current` (operation `logout`) requires a valid token, writes the `jti` of the token you used into a revocation list and returns 204. Calling it again with the same token still returns 204, so it's idempotent. Because the `jti` comes from the authenticated token and never from the body, nobody can revoke someone else's session.
- Every bearer validation (Identity, Accounts, Transfers, Ledger, Orders and the others that use `AddLabWeb`) checks the same list in the `OnTokenValidated` event, and that code lives in one place, `Lab.Auth/TokenRevocation.cs`. A revoked token gets 401.
- Every 401 and 403 the authentication layer answers carries an `application/problem+json` body, so you branch on `title` here too: `auth.unauthenticated` for a missing, expired, revoked or invalid token (the `WWW-Authenticate` challenge stays on the response) and `auth.forbidden` for a valid token whose role doesn't allow the operation. The same middleware gives the other errors the framework answers by itself a stable code (`request.invalid`, `route.not_found`, `request.method_not_allowed`, `request.unsupported_media_type`), and `FrameworkProblemsTests` proves each one. The full table is in [FRONT-CONTRACT.md](../FRONT-CONTRACT.md#erros).
- The list is an interface (`ITokenRevocationStore`) with two implementations: in memory (`Lab.Auth`) and Mongo (`Lab.Auth.Mongo`, database `auth`, collection `revoked_tokens`). Mongo stores `_id = jti` and `expiresAt = token exp + 30 s` with a TTL index, so Mongo deletes the entry on its own once the token would have expired anyway. Reads filter on `expiresAt > now`, which means an expired entry never counts as revoked, even before the TTL monitor (about every 60 s) removes it.
- The access token lifetime is configurable (`Auth:SessionMinutes`, default 5). It was 30 before the refresh token existed, so the window for a stolen token shrank to one sixth.

What is guaranteed (proven by test):

- After logout, Identity refuses the token (`GET /me` returns 401).
- If Identity and Accounts share the same list, Accounts refuses the revoked token too.
- On the real stack (`make smoke`, operation `logout`), Transfers, Ledger, Orders and Accounts accept the customer token before logout, and all four answer 401 after it.
- Logout revokes only the token you used, so another login of the same customer stays valid.
- Tenants stay isolated: one customer's logout in one bank doesn't affect another's.
- Tokens with the `service` role skip the check. They're issued per internal call and last 5 minutes, so checking the list on every internal call would cost something and gain nothing.
- It fails closed: if the list can't be read (Mongo down), the token isn't trusted and the answer is 401.
- Expired entries are cleaned up.

What is NOT guaranteed:

1. Reach depends on who shares the list. In `docker-compose`, Identity and Accounts use the Mongo `auth` database, and Transfers, Ledger and the six checkout services get `Auth__Revocation__ConnectionString` pointing at the same Mongo, on by default. Because the check fails closed, a Mongo outage turns into 401 in all of them. Outside Compose, whoever runs the service has to set the same variable, otherwise the list is per process, and `make audit` fails any Compose service that validates tokens without a shared list.
2. Without Mongo configured, the list is per process.
3. Keycloak tokens go through the same check (they have a `jti`), but logout here only revokes their validity on the services side, and the Keycloak session stays alive at the IdP.
4. There's no "sign out of all devices". Logout revokes one access token and, when the body carries the refresh token, one family (one login). Revoking everything for a customer would need a per-customer "revoked before" marker, which isn't implemented.
5. A token without `jti` or `exp` can't be revoked (`422 session.not_revocable`). Identity's own tokens always have both.
6. Logout with an already expired token returns 401.
7. A stolen access token stays valid until logout or expiry (5 minutes by default), and whatever the thief did with it before then isn't undone.
8. Each authenticated customer request pays some latency for one indexed read by `_id` in Mongo. There's deliberately no cache, since a cache would delay revocation.

## 4. Rate limit and non-enumerable login

Identity runs the ASP.NET Core limiter per client address. The global part is shared by all services and described in [LIMITES-E-DEGRADACAO.md](../LIMITES-E-DEGRADACAO.md). These are the limits that exist:

- global: sliding window, `RateLimit:Global` (code default 600 per 60 s, the Identity compose uses 300), except `/health`, `/metrics`, `/openapi` and streams;
- `POST /sessions`: fixed window, `RateLimit:Login` (default 10 per 60 s);
- `POST /customers`: `RateLimit:Register` (default 5 per 60 s);
- `POST /sessions/refresh`: `RateLimit:Refresh` (default 30 per 60 s), a budget of its own that doesn't spend the login one;
- `POST /customers/confirmation`: `RateLimit:Resend` (default 3 per 60 s); `POST /customers/confirm`: `RateLimit:Confirm` (default 10 per 60 s).

Going over a limit returns 429 with a `Retry-After` header (seconds, at least 1) and an `application/problem+json` body with `title = rate_limited`. A configured value below 1 stops the service from starting.

Behind a proxy, `X-Forwarded-For` only counts when the connection comes from a proxy configured in `Proxy:TrustedProxies` (IPs) or `Proxy:TrustedNetworks` (CIDR), and with no configuration the header is ignored. With a trusted proxy, the rightmost entry is read (`Proxy:Hops`, default 1), so a fake entry on the left is discarded. IPv6 is grouped by /64 prefix, which means rotating the tail of the address doesn't renew the budget.

Login is also non-enumerable. An unknown e-mail and a wrong password return the same status and body, and the unknown branch runs a dummy Argon2id check with the current parameters and pepper key, so it spends comparable time. Accounts that still hold a PBKDF2 hash cost less on a wrong password until they migrate, which is a known gap. Lockout applies to e-mails with no account as well: after 5 failures the unknown e-mail answers `429 identity.locked`, just like a real locked account.

Tests prove 429 after the limit with `Retry-After`, the window restarting, independent addresses (IPv6 included), the global limit, `/health` staying free, `X-Forwarded-For` ignored without a trusted proxy and honored with one, the same answer for an unknown e-mail and a wrong password, and the same timing order of magnitude.

What is NOT guaranteed:

1. Denial of access to one account is still possible. Failing the password 5 times locks the account for 15 minutes, and while the per-IP limit makes that costlier, an attacker with many addresses can still do it. A real fix (progressive lock per account and IP, CAPTCHA, device check) isn't implemented.
2. Sign-up enumeration was closed by e-mail confirmation, covered in section 5.
3. The counter of unknown e-mails lives in memory, per process, capped at 50 thousand entries. With more than one Identity replica, each one counts separately.
4. The limiter is per process too, so with N replicas the effective limit is N times larger, unless the load balancer uses IP affinity.
5. Behind a corporate NAT many users share one IP, so adjust the limits by environment variable.
6. The timing test is statistical (median of 5 samples, ratio between 0.4 and 2.5). It catches gross regressions, but it doesn't prove there's no timing channel.
7. In the local `docker-compose`, every client reaches the container with the Docker network gateway IP, so they all share one budget.

## 5. E-mail validation and e-mail confirmation

### E-mail validation

`Lab.SharedKernel/EmailAddress.cs` is the single rule for all services. It trims and lowercases (invariant culture), allows at most 254 characters in total and 64 in the local part, and requires exactly one `@`. The local part accepts only `a-z 0-9 . _ - +`, with no leading, trailing or double dot, and the domain needs at least two labels and a TLD of at least 2 characters that isn't numeric (this blocks `127.0.0.1`). It rejects `<`, `>`, quotes, backtick, apostrophe, slash, equals, parentheses, comma, semicolon, backslash, space, control characters, anything outside ASCII, and the `[ip]` form. It's stricter than RFC 5322 on purpose, which means accented addresses and Unicode IDN are refused, so use punycode (`xn--...`).

In Identity, an invalid e-mail returns **422** `identity.invalid_email` and creates no account. Orders (`customerEmail` on `POST /orders`) uses the same rule and answers 400 `order.invalid_customer_email`. No other service takes an e-mail as input.

What this doesn't guarantee: shape validation confirms syntax, not existence or ownership (confirmation is what proves ownership). Existing accounts stored outside this rule aren't migrated.

### Confirmation flow

An account is born **pending** and only becomes active when the owner of the address opens the link in the e-mail. Diagram: [e-mail confirmation](../imagens/diagramas/email-confirmation.png).

- `POST /customers` stores the customer as a pending account, with `Pending = true` (old accounts without the field count as confirmed), and sends the confirmation e-mail. Registering a pending e-mail again replaces the password and bank of the pending account, invalidates the previous link and sends a new one. Registering an e-mail that already has an active account changes nothing and sends the owner a "you already have an account" notice, with no link.
- The token (`Lab.Identity/ConfirmationTokens.cs`) is 32 bytes from `RandomNumberGenerator`, base64url (43 characters). Only its SHA-256 is stored (`IConfirmationTokenStore`, memory or Mongo collection `email_confirmations`, unique index on `hash`, TTL on `expiresAt`), and an atomic swap makes it single use. Its lifetime is `Auth:EmailConfirmationHours` (default 24, 1 to 168; outside that range the service doesn't start). Issuing a new token deletes the previous ones, and after the swap the recomputed hash is compared with the stored one in constant time.
- The link carries the token in the URL fragment: `{Auth:ConsoleUrl}/#/confirm-email?token=...`. A fragment is never sent in an HTTP request, so the token doesn't show up in proxy logs, server logs or `Referer`. The console reads the token, clears the fragment from the address bar and calls `POST /customers/confirm`.
- `POST /customers/confirm` returns 204 on success. An unknown, empty, huge, expired or used token always gets `400 identity.invalid_confirmation_token`, with the same `application/problem+json` body.
- Logging in to a pending account follows the "unknown e-mail" branch (dummy Argon2id, same failure counter, same 5-failure lockout, same 401 `identity.invalid_credentials`), whether or not the password is right.
- `POST /customers/confirmation` (`resendConfirmation`) returns the same 202 for pending (new link), active (notice) and unknown (nothing sent) addresses, 422 for an invalid format, and 429 with `Retry-After` past the per-address cap.
- The per-address cap (`SendBudget`) allows at most `Auth:EmailMaxPerHour` e-mails (default 5) per address per hour, counting sign-up and resend. It applies to addresses with no account too, so the resend 429 looks the same for any address.
- Sending happens off the request path (`QueuedEmailSender`): a bounded queue (1000), three attempts with waits, no address, body or token in logs, and the metric `lab.identity.email{kind,outcome}`. A slow or failing provider never changes the sign-up response.
- `Email:Provider` is mandatory (there's no default). `smtp` uses `System.Net.Mail` (`Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password`, `Email:From`), and the password comes only from an environment variable and is never logged. `fake` keeps messages in memory, **refuses to start in Production** and only exposes `GET`/`DELETE /dev/outbox` with `Email:DevOutbox=true` outside Production. Otherwise that endpoint isn't even mapped, and it isn't in the contract. The environment is read from `ASPNETCORE_ENVIRONMENT`, and no value counts as Production.
- In Compose, Mailpit (`axllent/mailpit`) receives the local SMTP and shows its inbox at `http://localhost:8025`. Seed, demo, load, smoke and e2e read the token from the Mailpit API.

Unit and HTTP pipeline tests prove the following:

- The token has the expected shape and only its hash is stored.
- Confirming activates the account and login works. Before that, login returns the same problem as an unknown e-mail, including the 5-failure lock.
- Repeating the token gives 400, and wrong, expired, used, empty, null and 50-thousand-character tokens all return the same answer.
- 16 simultaneous confirmations with one token have exactly one winner.
- Sign-up of a new, pending and active e-mail returns the same status, body, headers and `Location`, and resend is the same 202 for pending, active and unknown.
- The per-address cap returns 429 with the same shape for an existing and a non-existing address.
- A failing provider doesn't change the response, and SMTP delivery works against a test server.
- Invalid configuration stops the service from starting.
- The contract lists `confirmEmail` and `resendConfirmation` and not `/dev/outbox`.
- On the real stack (`make smoke`, `make seed`, console e2e), the e-mail reaches Mailpit by SMTP, its token confirms, repeating gives 400, resend answers the same 202, and the seed user logs in.

What is NOT guaranteed:

1. Pre-hijack by repeated sign-up is still possible. Someone who registers the victim's e-mail with a password they know leaves a pending account behind. If the victim registers later, the victim's password replaces the attacker's. But if the attacker registers again after the victim and before the victim confirms, the attacker's password wins, and a victim who opens the newest e-mail activates an account with the attacker's password. The hourly e-mail cap, the per-IP limit and the e-mail text ("if you did not ask, ignore it") mitigate this. Asking for the password on the confirmation screen, or tying activation to the device that registered, would close it, but neither is implemented.
2. Timing isn't identical between branches. Argon2id dominates and runs in all of them, and sending is off the request, but the new-e-mail branch still writes the account and token. This is tested only by a ratio of medians at sign-up, not at resend or confirmation.
3. ~~Pending accounts don't expire~~ Solved: a sweep deletes pending accounts older than `Auth:PendingAccountDays` (7 by default) and frees the e-mail. The details and limits are in [PASSWORD-RESET.md](PASSWORD-RESET.md).
4. The per-address cap is per process and in memory (50 thousand addresses). With N replicas the effective cap is N times larger, and a restart zeroes it.
5. A message can be lost. The queue is in memory, so if the process dies with e-mails queued, they're gone and the user has to ask for a resend.
6. Real deliverability wasn't proven, only SMTP delivery to a test server and to Mailpit. With a real provider, SPF, DKIM, DMARC, bounce handling and `StartTls` acceptance still need checking.
7. Confirmation consumes the token before activating the account. If the process dies between the two writes, the token is spent and the account stays pending, so the user asks for a new link. It fails to the safe side.
8. The per-IP limit and the per-address cap can be used to deny a resend to someone else's address, by exhausting their cap for an hour.
9. Whoever controls the inbox controls the account. There's no second channel, and the link is the only proof of ownership.
10. The `localhost` link isn't proven over HTTPS. In production `Auth:ConsoleUrl` must be `https`, but validation only requires http or https.
11. ~~There's no password recovery~~ Solved with the same token mechanism, in a separate collection, and a reset signs out every session. See [PASSWORD-RESET.md](PASSWORD-RESET.md).

## 6. Rotating refresh token

What exists:

- Login (`POST /sessions`) also returns `refreshToken` and `refreshExpiresInSeconds`. The token is opaque: 32 bytes from `RandomNumberGenerator`, base64url (43 characters), with no structure anyone can read or forge.
- Storage sits behind `IRefreshTokenStore` (`Lab.Identity/RefreshTokens.cs`), in memory or Mongo (`MongoRefreshTokenStore`, collection `refresh_tokens`). Only the hexadecimal SHA-256 is stored, plus `family`, `customer`, `tenant`, `issuedAt`, `expiresAt`, `usedAt` and `replacedBy`, so the token value appears in no document and no log. There's a unique index on `hash` and a TTL index on `expiresAt`.
- Rotation (`POST /sessions/refresh`, operation `refreshSession`) consumes the token atomically (`FindOneAndUpdate` filtering `hash` + `usedAt = null` + `expiresAt > now`; in memory, `TryUpdate`), writes `usedAt` and `replacedBy`, and issues a new access token and a new refresh token in the same family. The deadline is absolute, because the new token inherits the old `expiresAt`, which means rotating forever never gets past `Auth:RefreshHours` (default 8, 1 to 720) after login.
- Reuse is detected. If the token exists, hasn't expired and was already used, the whole family is deleted, the counter `lab.identity.refresh{outcome="reused"}` goes up, and a warning is logged with the family id (never the token or hash). The answer is the same 401 as an invalid token, so whoever holds the stolen token and whoever holds the legitimate one lose the session at the same moment.
- There's only one answer for failure. Unknown, empty, too large (over 256 characters is treated as empty before hashing), expired, reused, blocked customer or removed customer always get `401 identity.invalid_refresh_token`, with the same body. On failure branches the service does a dummy customer read, so the work is of the same order as on the success branch.
- The metric `lab.identity.refresh` carries the tag `outcome`: `rotated`, `rejected`, `reused`, `denied`.
- Logout (`DELETE /sessions/current`) still revokes the access token `jti`. If the body carries `refreshToken` (optional) and it belongs to the bearer's customer, the whole family is deleted. If the token is another customer's, unknown or absent, logout still answers 204 and nothing else happens.
- Refresh has its own rate limit (section 4), documented in the contract with 200, 401 and 429 with `Retry-After`.

The tests are the unit `RefreshTokenTests`, the HTTP integration `RefreshTests` and the real Mongo `MongoRefreshTokenStoreTests`, which is skipped without Mongo on `localhost:27017`. They prove the following:

- The token has the expected shape and lifetime, and only its hash is stored.
- Rotation returns a new pair, marks the old token as used, points `replacedBy`, and keeps the family and the absolute deadline (90 rotations in a row don't extend it).
- Reuse deletes the whole family, including the newest token, and doesn't touch another login of the same customer.
- With 16 simultaneous swaps of the same token in memory, 12 over HTTP and 16 on real Mongo, exactly one wins.
- Unknown, empty, huge, reused and expired tokens produce identical status, media type, title, detail and `type`, and blocked and removed customers get 401.
- Logout with the refresh token in the body drops the access token and the family. With only the bearer it stays 204 and the refresh token keeps working, and someone else's refresh token revokes nothing.
- The reuse warning carries the family id and no token or hash.
- `Auth:RefreshHours` outside 1 to 720 stops the service.
- On Mongo, the unique and TTL indexes exist and the full flow survives a service restart.
- On the real stack, `make smoke` logs in, rotates, proves the spent token gives 401, proves reuse kills the newest token, and proves logout with the refresh token revokes the family.

What is NOT guaranteed:

1. A lost response becomes a logout. If the server runs the swap and the response is lost on the network, the client still holds the old token, resending it counts as reuse, and the family is revoked. There's no tolerance window (a common defense is to accept the same spent token for a few seconds). The console retries for up to 10 seconds when the swap fails with no server answer, and in that specific case the retry lands on reuse and the person logs in again. This follows from the design and wasn't proven in a real environment.
2. Consume-then-write isn't a transaction. The old token is marked used before the new one is inserted, so if the process dies between the two writes, the family has no live token and the person logs in again. It fails to the safe side, but the window is real.
3. Logout with only the bearer doesn't revoke the refresh token. The access token doesn't carry the family id, so only the logout body identifies the family, and the refresh token stays alive until `Auth:RefreshHours`.
4. Reuse is only detected if the spent token shows up before it expires. After absolute expiry the record is gone (TTL) and the token becomes "unknown", which gets the same 401 but no revocation and no reuse metric. There's also no reuse alert: the counter exists, but no alert rule was written.
5. Theft without reuse isn't detected. If the attacker uses the token and the owner never comes back, nothing fires. A thief who rotates before the owner only makes the owner lose the session, because the owner is the one who triggers the reuse.
6. Timing isn't identical across branches. The work is of the same order, but the reuse branch also deletes the family, and there's no statistical timing test for refresh like the one for login.
7. With several Identity instances on Mongo, rotation is atomic in the database. That was proven with 16 concurrent tasks in one process against real Mongo, not with separate replicas. In memory (no `Mongo:ConnectionString`), state is per process.
8. There's no Mongo outage test for refresh. Going by the code, the exception bubbles up and ASP.NET answers 500, so there's no silent degradation to "accept" or to "reject with 401".
9. A refresh token stolen from the browser is no longer a risk for the console, because the BFF stores it encrypted on the server. It still applies to any other client that keeps the token outside a server. Identity alone decides on reuse, which is why the BFF refreshes behind a lock across replicas.
10. There's no "sign out of all devices", no list of a customer's sessions, and no binding of the refresh token to a device or address.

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
- It returns the service status and `application/problem+json` untouched, including a status that came back without a body, which the BFF never turns into a problem of its own (`RelayAsIs`). The one exception is that a relative `Location` gets the `/api/{service}` prefix.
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
| `/tenant-admin/**` | a token with the `admin` role and a `tenant` claim; the answer is always about the token's tenant |
| `PUT /stock/{sku}` | a staff token (`operator` or `admin`); a customer gets 403 |
| `GET /stock/{sku}`, `GET /payments/{orderId}`, `GET /invoices/{orderId}`, `GET /notifications/{orderId}`, `GET /flags/{orderId}` | token |
| `POST /webhooks/bank` and `/webhooks/bank/{provider}` | the bank's or the provider's signature, checked in the handler |
| `/health`, `/health/ready`, `/openapi/v1.json`, `/.well-known/jwks.json`, the bank list (`GET /banks`), sign-up (`POST /customers`), confirmation (`POST /customers/confirm`) and its resend (`POST /customers/confirmation`), password reset (`POST /customers/password-reset` and `/customers/password-reset/confirm`), login (`POST /sessions`) and refresh (`POST /sessions/refresh`) | nothing |
| `GET` and `DELETE /dev/outbox` | nothing, but they only exist outside Production and with `Email:DevOutbox=true` |
| any new route that doesn't say what it requires | token, through the fallback policy |

Account ownership comes from the aggregate itself (`HolderId`), so there's no permissions table to keep in sync, and opening an account for another holder is 403.

The transfer saga talks to Accounts with a short-lived (5 minutes) token with role `service`, never with the customer's identity. Before it starts the saga, though, Transfers checks the source ownership by calling Accounts with the customer's own token.

### Deny by default

Authorization is deny by default. When the signing key is set, `AddLabAuth` registers `RequireAuthenticatedUser` as the `FallbackPolicy`, so a route that forgot to ask for a policy still answers 401 to an anonymous caller. Only routes marked `AllowAnonymous` stay open: health checks, the OpenAPI contract, JWKS, Identity's public routes, the signed webhooks, the BFF routes (which resolve their own cookie and forward the token), the two `/admin` routes (which check `X-Admin-Key`) and AgentTools' `POST /mcp` (which validates the agent token and audits every refusal). A path that matches no route still answers 404, and a method the route does not serve still answers 405 with its `Allow` header. Neither runs a handler, and they're let through for two reasons: HTTP correctness, because those are the true answers, and the contract fuzzer, whose unsupported methods check expects the 405. This isn't a defense. It's the opposite: letting them through is what lets a scanner tell an existing path from a missing one, which a 401 for everything would hide. Revealing the paths costs little here, and how little depends on the host. Each of the eleven hosts built on `Lab.Web` already publishes an anonymous OpenAPI document that lists its API routes, so a scanner learns nothing new about those. That document leaves out the health probes and the routes marked `ExcludeFromDescription`, which are the Ledger's two bank webhooks, Identity's JWKS and dev outbox, and the BFF proxy `/api/{service}/{**path}`, and AgentTools publishes no document at all. For those routes, and for AgentTools' `POST /agent-tokens` and `GET /agent-audit`, the difference between a 401 and a 404 is exactly what tells a scanner the path exists. The lab accepts that because none of them counts on its path being unknown: each one is public on purpose, exists only outside Production, or is guarded by a credential of its own.

A host with no authentication configured (`Auth:SigningKey`, `Auth:Authority`, `Auth:JwksUrl` or `Auth:Es256:Keys`) fails closed. The same policies stay in place over a scheme that authenticates nobody, so every route that isn't anonymous answers 401, with or without a token, and the service says so once in its log at startup. Missing configuration used to swap the policies for ones that admitted any caller, which left even a `RequireStaff` route open. Running open is now something you have to ask for: the `Development` environment or, in a test host, `Auth:OpenWhenUnconfigured=true`, and neither one weakens a host that has authentication configured. Whether the host is in Development is up to its own `IHostEnvironment`, which it resolves from the `ASPNETCORE_ENVIRONMENT` and `DOTNET_ENVIRONMENT` variables and from `--environment`. A configuration key alone isn't enough, because an unprefixed `ENVIRONMENT` variable, a settings file or any other source can put Development under one of those keys while the host is in Production, and that host keeps answering 401. The three keys, `ASPNETCORE_ENVIRONMENT`, `DOTNET_ENVIRONMENT` and `environment`, can only take Development away: if the host is in Development and one of them names anything else, it doesn't run open. That means a variable that says Development doesn't open a host started with `--environment Production`. The lab refuses callers, rather than refusing to start, because of the BFF, which runs in production without the signing key on purpose: it authenticates with its session cookie, neither validates nor issues tokens, and has to keep starting to serve its anonymous routes. Identity and AgentTools are unchanged and still don't start without the key.

`tests/Architecture/Lab.ArchitectureTests/EndpointAuthorizationRules.cs` boots each host with authentication on, walks its `EndpointDataSource` and fails when a route has no authorization metadata, when an anonymous route is missing from the reviewed `ReviewedAnonymous` list (each entry carries its reason), and when a list entry no longer matches an anonymous route. It covers the twelve hosts built on `Lab.Web` or `Lab.Auth`: Accounts, Ledger, AgentTools, Identity, Transfers, the six checkout services and the BFF. The simulators and the gateway (FakeBank, FakeServiceBus, AlertSink, LegacyMonolith, Movements and Gateway) don't use that stack and stay out of scope. The same test boots ten of those hosts with no authentication, outside Development, and requires the fallback policy and the three named policies to keep refusing an anonymous caller; for the other two, Identity and AgentTools, it checks that they don't start. It also scans the files that deploy, build or start the lab, which are everything under `infra/`, `deploy/`, `.github/` and `scripts/`, plus `.env.example`, the `Makefile`, `docker-bake.hcl` and every `Dockerfile` and `appsettings*.json` under `src/`. It fails if one of them names `Auth:OpenWhenUnconfigured` or sets the environment to Development, whether that's a variable on one line, a manifest's `name` and `value` on two lines, an `--environment` argument or an `environment` key. The only files allowed to name Development are the `launchSettings.json` of Accounts and Ledger, and the test fails when a third one shows up. `tests/Unit/Lab.BuildingBlocks.Tests/DenyByDefaultTests.cs` proves the behaviour, and `tests/Integration/Lab.Bff.IntegrationTests/StaffOnlyWriteTests.cs` proves the whole browser path: a real customer signs in through the BFF, tries `PUT /api/inventory/stock/x` and gets 403 from Inventory itself, which writes nothing. The same test shows that a service token also gets 403 and that only a staff token writes.

To configure signing, put `AUTH_SIGNING_KEY` in `.env`, with at least 32 bytes (`openssl rand -base64 48`). Compose refuses to start without it, and so does Identity. A service without the key isn't open: outside Development it answers 401 on every route that isn't anonymous, as "Deny by default" describes above. For a standalone local run without a key, use Development (`ASPNETCORE_ENVIRONMENT=Development`, which the `launchSettings.json` of Accounts and Ledger already set). To turn on ES256, generate a key with `make jwt-key`, put the output in `AUTH_ES256_KEYS` and point `AUTH_JWKS_URL` at Identity's JWKS, always both together, as [JWT-KEY-ROTATION.md](JWT-KEY-ROTATION.md) explains. The password pepper goes in `PASSWORD_PEPPER` (base64 of at least 32 bytes, `make key`), and outside Development Identity refuses to start without it. To rotate, move the current pair to `PASSWORD_PEPPER_PREVIOUS` and `PASSWORD_PEPPER_PREVIOUS_KEY_ID` and set a new key and id; each login then rehashes onto the new key.

Keycloak is the second token issuer. These details come from `docs/MULTITENANCY.md` (see also `docs/SEGURANCA-IDENTIDADE.md`, section 1, item 3):

- `make up-identity` starts Keycloak 26 with the `lab` realm imported from `infra/keycloak/lab-realm.json`. It has the client `lab-web`, protocol mappers for `tenant`, `role` (flat list) and `aud=lab`, and the `basic` scope for `sub`. The users are demo users.
- Services accept both token issuers at the same time. A policy scheme picks the validator by the token's `iss`: Keycloak (JWKS) or the internal one (HS256, used between services). A malformed token falls to the internal one and gets 401, never 500.
- To turn it on in containers, set `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` and `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` in `.env`.
- What's proven: 5 tests against a real Keycloak (`KeycloakTests`) and 1 for staff roles (`KeycloakStaffTests`), enabled by `LAB_KEYCLOAK_URL` (they skip without a running realm). In containers, a Keycloak token opens a GBP account (201) and a garbage token gets 401.
- What's not proven: the realm and users are for demonstration only. There's no key rotation, no MFA in Keycloak and no federation. Logout in this repository only revokes validity on the services side, so the Keycloak session stays alive at the IdP.

## 10. What is not proven or not done (summary)

This summary pulls together the open items from the four Portuguese documents:

- Without ES256 the signing key is symmetric and shared, so anyone who validates could also sign. With ES256 on, customer tokens come from Identity's private key, but service tokens are still HS256 with the shared key, so whoever holds it can still mint a `service` token and, on the Ledger, an operator token too, which `Lab.AgentTools` uses to read. See [JWT-KEY-ROTATION.md](JWT-KEY-ROTATION.md).
- Revocation exists per access token and per refresh-token family, but its reach is limited to those who share the list, and logout with only the bearer doesn't find the refresh-token family.
- Besides the per-account lockout there's a per-IP rate limit in Identity, but no CAPTCHA.
- The checkout reads (stock, payment, invoice, notification and antifraud) require a token, but they don't check that the order belongs to the caller: any signed-in customer who knows an order id can read what those services keep about it, including the e-mail in the notification. Closing that gap belongs to the per-operation isolation matrix.
- The 404 and the 405 get past the fallback policy because the handler lets through every request that reached no endpoint. Today the eleven hosts on the shared web stack run these after the authorization middleware, in this order: the middleware that binds the idempotency scope to the caller's tenant and subject, the rate limit (ASP.NET's and, with `RateLimit:Distributed:Enabled`, the distributed one in Redis), the tenant quota and the write capacity. Accounts adds the seed clock (`UseSeedClock`), which only exists with `Seed:ClockEnabled`, and AgentTools has none. Each one either passes the request on or refuses it (429, 503 and, for the seed clock, 400), and none serves content on its own, such as static files, a `Map` branch, `UseHealthChecks` or the Prometheus middleware. If someone adds one of those there, it's open, and the architecture test won't notice, because it only walks the routes in `EndpointDataSource`.
- In a host that refuses because nothing is configured, the checks the handlers make on their own (ownership, tenant, staff role) still read a missing key as "open". That opens nothing today, because no request gets past the policy to reach them, but the guarantee lives in the policy, not in those checks.
- `Auth:OpenWhenUnconfigured=true` and the `Development` environment open a host without a key wherever someone sets them. The architecture test fails if one of the files it scans sets either one, but the scan reads text: it doesn't see a value that arrives indirectly, through a ConfigMap, a secret or a variable with another name, and nothing stops someone from setting them straight in a machine's environment.
- A keyless host runs open only when its own `IHostEnvironment` is Development and no environment key names anything else. A key alone never opens the host and a disagreement only closes it, so a machine that exports `ASPNETCORE_ENVIRONMENT` with another value makes the keyless test hosts answer 401. What the code can't stop is a host that really starts in Development without a key, for example because the platform set `DOTNET_ENVIRONMENT=Development`: it runs open, and within what the repository controls, the deployment file scan is what rules that out.
- The console has no sign-in path for staff. The BFF only signs in through Identity, which only issues customer tokens, so in a session the console created `PUT /stock/{sku}` answers 403, and the order and stock screens say that restocking is a staff task. Today a staff session only exists when someone writes it straight into the BFF's session store, as the e2e helper `seedStaffSession` (`clients/web/e2e/bff.ts`) does, and that takes both the signing key and the session key. Outside the console, an `operator` or `admin` token comes from Keycloak (`Auth:Authority`) or is signed with the shared key by the tooling (the smoke, `scripts/demo.sh` and the e2e `restockAsStaff`) and goes straight to the service.
- Password recovery works through the API, but the web console doesn't have the screen that opens the link from the e-mail yet. [PASSWORD-RESET.md](PASSWORD-RESET.md) lists what else is not proven.
- Pending accounts that never confirm are deleted after `Auth:PendingAccountDays` (7 by default), which frees the e-mail.
- An XSS still acts as the user while the page is open, and the CSP remains the defense against getting to that point.
- The in-memory session store serves one replica, so with several replicas use Redis.
- If the BFF dies between Identity's answer to a refresh and the write to the store, the new refresh token is lost and the old one is already used. The next refresh then reads as reuse, the family is revoked, and the person logs in again.
- There's no rotation of `Bff:SessionKey`, so changing the key invalidates all sessions.
- The server idle timer counts requests. Someone who only reads the screen relies on the console keepalive (a `GET /bff/session` every 4 minutes while there is activity), because without it the server would end the session at 15 minutes.
- The client IP in `X-Forwarded-For` only holds if Identity accepts traffic from the BFF network alone. Compose publishes the Identity port on the host, so someone with direct access to it and to the trusted network could forge the header, which is why Identity must not be reachable from outside in production.
- The BFF wasn't exercised behind a real TLS proxy or with the `__Host-` prefix in a browser, since the local environment is HTTP. The `Caddyfile` was validated with `caddy validate`, but `nginx.conf` wasn't.
- The route `GET /admin/reconciliation` wasn't audited for state change.
- A service 401 caused by a wrong `X-Admin-Key` is deliberately not repeated.
- The Portuguese document also lists open decisions for the owner: another store (Redis) for the revocation list if Mongo isn't acceptable for those services; a tolerance window for a lost response and a reuse alert; a per (account, IP) lock or CAPTCHA against denial of access; the pre-hijack by repeated sign-up and a real SMTP provider with SPF and DKIM (cleanup of pending accounts and password recovery are done); and a distributed limiter if Identity gets more than one replica.
