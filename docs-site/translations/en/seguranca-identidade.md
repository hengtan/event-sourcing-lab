# Identity security: logout, refresh token, rate limiting and email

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


This closes three back-end findings from the web audit (items 8, 9 and 10 of `docs/SEGURANCA-WEB.md`). Nothing here promises "unbreakable": the text states what is guaranteed, what was proven by tests and what remains open. Section 4 adds the rotating refresh token and section 5 adds email confirmation, which closes enumeration through sign-up.

## Threat model

| Threat | Attacker | Target |
|---|---|---|
| A stolen token (XSS, shared machine, leaked log) stays valid after "Sign out" | Whoever obtained the JWT | Customer session |
| Brute force and email scanning on `POST /sessions` and `POST /customers` | Any host on the internet | Accounts and privacy of registered users |
| Denial of access: deliberately entering a wrong password to lock someone else's account | Any host | Availability of the victim's account |
| Markup or control characters in an email reaching other consumers (email, dashboard, log) | Whoever registers | Whoever renders or sends to that email |
| Forging `X-Forwarded-For` to escape the limit or to frame another address | Any host | The per-IP limiter |
| Refresh token stolen and used in parallel with its owner | Whoever copied the token (XSS, log, shared machine) | Customer session for up to 8 hours |
| Guessing or enumerating refresh tokens | Any host | `POST /sessions/refresh` |
| Discovering which emails have an account through sign-up, resend or login | Any host | Privacy of registered users |
| Registering someone else's email (pre-hijacking, confirmation spam, email bombing) | Any host | The email owner and their inbox |
| Confirmation token guessed, reused or leaked in a log, proxy or Referer header | Any host, proxy operator | Ownership of an account |

## 1. Logout and revocation

### What exists

- `DELETE /sessions/current` (operation `logout`): requires a valid token, writes the `jti` of the token used in the call to a revocation list and returns 204. Repeating the call with the same token keeps returning 204 (idempotent). The `jti` comes from the authenticated token, never from the body: nobody can revoke another person's session.
- Every bearer validation (Identity, Accounts, Transfers, Ledger, Orders and the others that use `AddLabWeb`) checks the same list in the `OnTokenValidated` event. The code lives in a single place: `Lab.Auth/TokenRevocation.cs`. A revoked token becomes 401.
- The list is an interface (`ITokenRevocationStore`) with two implementations: in memory (`Lab.Auth`) and Mongo (`Lab.Auth.Mongo`, database `auth`, collection `revoked_tokens`). Mongo stores `_id = jti` and `expiresAt = token exp + 30 s`, with a TTL index (`expireAfterSeconds = 0`): Mongo deletes the entry on its own once the token would have expired anyway. Reads filter on `expiresAt > now`, so an expired entry never counts as revoked even before the TTL monitor (which runs about every 60 s) deletes it.
- The in-memory implementation deletes expired entries on every write.
- The access token lifetime is configurable: `Auth:SessionMinutes` (default 5, accepts 1 to 1440). It was 30 before the refresh token; the window for a stolen token dropped to one sixth.

### What is guaranteed (proven by tests)

- After logout, the token is rejected by Identity (`GET /me` returns 401).
- If Identity and Accounts share the same list, the revoked token is also rejected by Accounts (`A_revoked_token_is_rejected_by_accounts_when_both_services_share_the_revocation_list`).
- On the real stack (`make smoke`, operation `logout`): before logout the customer token is accepted by Transfers, Ledger, Orders and Accounts; after logout all four respond 401.
- Logout revokes only the token used. Another login by the same customer stays valid.
- Tenant isolation: a logout by a customer of one bank does not affect another bank's customer.
- Tokens with the `service` role skip the check: they are issued on every internal call by whoever holds the signing key, last 5 minutes, and checking the list on every internal call would be cost with no gain.
- Fail closed: if the list cannot be read (Mongo down), the token is not trusted and the response is 401.
- Expired entries are cleaned up (memory: purge test; Mongo: TTL index verified and a read that ignores expired entries).

### What is NOT guaranteed

1. **Reach depends on who shares the list, and Compose now enables it everywhere.** In `docker-compose`, Identity and Accounts use the Mongo `auth` database through `Mongo__ConnectionString`; **Transfers, Ledger and the six checkout services (Orders, Inventory, Payments, Invoices, Antifraud, Notifications) receive `Auth__Revocation__ConnectionString` pointing to the same Mongo, enabled by default** (`AUTH_REVOCATION_CONNECTION_STRING` changes the target). Because of fail closed, a Mongo outage becomes 401 on all of them, which is why they now depend on a healthy Mongo (`depends_on: mongo: service_healthy`; `make up-checkout` brings up the `core` profile and Mongo). Outside Compose (another orchestrator), whoever deploys the service must set the same variable: without it the list goes back to being per process. AgentTools does not accept customer tokens (only agent and operator roles) and was left out. `make audit` fails a Compose service that validates tokens and does not have the shared list.
2. **Without Mongo configured the list is per process.** It works within a process (Identity rejects its own token), not across processes.
3. **Keycloak tokens** go through the same check (they have a `jti`), but logout here only revokes validity on the services side. The Keycloak session stays alive in the IdP.
4. **There is no "sign out of all devices".** Logout revokes one access token and, when the body carries the refresh token, one family (one login). Revoking everything for a customer would require a per-customer "revoked before" timestamp, which is not implemented.
5. **A token without `jti` or without `exp` cannot be revoked** (`422 session.not_revocable`). Identity's own tokens always have both.
6. **Logout with an already expired token** returns 401: there is nothing to revoke and the token is already invalid.
7. **A stolen access token stays valid until logout or until it expires (5 minutes by default).** Whoever stole it and used it before that is not undone. The window dropped from 30 to 5 minutes with the refresh token; a stolen refresh token is covered by the defense in section 4.
8. **Latency.** Each authenticated customer request performs one read indexed by `_id` in Mongo. There is deliberately no cache: a cache would delay revocation.

## 2. Rate limiting and non-enumerable login

### What exists

- ASP.NET Core rate limiter (`Microsoft.AspNetCore.RateLimiting`) in Identity, per client address. The global part is now shared by all services and is described in [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md); the login and sign-up rules stay here:
  - global: sliding window, `RateLimit:Global` (code default 600 per 60 s, the Identity Compose file uses 300), except `/health`, `/metrics`, `/openapi` and streams;
  - `POST /sessions`: fixed window, `RateLimit:Login` (default 10 per 60 s);
  - `POST /customers`: fixed window, `RateLimit:Register` (default 5 per 60 s);
  - `POST /sessions/refresh`: fixed window, `RateLimit:Refresh` (default 30 per 60 s), its own budget that does not spend the login budget. The console renews about every 4 minutes, so 30 per minute per address comfortably covers a network with many users behind the same IP.
  Each rule accepts `Permit` and `WindowSeconds`; a value below 1 prevents the service from starting. In Compose: `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`, `RATE_LIMIT_REFRESH_PERMIT`.
- Exceeding a limit returns 429 with a `Retry-After` header (seconds, at least 1) and an `application/problem+json` body with `title = rate_limited`.
- Behind a proxy: `X-Forwarded-For` only counts when the connection comes from a proxy configured in `Proxy:TrustedProxies` (IPs) or `Proxy:TrustedNetworks` (CIDR). Without configuration the header is ignored and the connection address is used. With a trusted proxy the rightmost entry is read (`Proxy:Hops`, default 1), so a forged entry on the left is discarded. IPv6 is grouped by /64 prefix, so rotating the end of the address does not renew the budget.
- Non-enumerable login: an unknown email and a wrong password return the same status and the same body, and the unknown one runs a dummy PBKDF2 verification to spend comparable time. The attempt lockout also applies to emails without an account: after 5 failures the unknown email responds `429 identity.locked`, just like a real locked account. In both cases the lockout answers before computing the hash.

### What is guaranteed (proven by tests)

429 after the limit, with `Retry-After` and problem details; a window that resets; independent addresses (including IPv6); global limit; `/health` unrestricted; `X-Forwarded-For` ignored without a trusted proxy and honored with a trusted proxy (chain read from the right); same response for unknown email and wrong password; lockout of an unknown email identical to that of a real one, step by step; timings of the same order of magnitude.

### What is NOT guaranteed

1. **Denial of access to an account is still possible.** Whoever enters a wrong password 5 times locks the account for 15 minutes. The per-IP limit raises the cost (10 per minute per address), but an attacker with many addresses can still do it. The real solution is progressive lockout per (account, IP), CAPTCHA or device verification. Not implemented.
2. **Enumeration through sign-up was closed by email confirmation (section 5).** `POST /customers` always returns **202** with the same body (`{"status":"accepted"}`) and no `Location`, for a new, pending or already registered email, and login only works after opening the link sent to the address owner. Whoever registers `X` with password `Q` and tries to sign in gets the same 401 as for a nonexistent email until confirming, so the "register and try to sign in" oracle no longer exists. The owner of an already registered email is now notified by email. The customer id still comes from login, not from sign-up. Errors that do not depend on existence (invalid email 422, weak password 400, limit 429) remain as they were. The console no longer signs in on its own after registering: it shows "check your email" with the same message for any address.
3. **The counter for unknown emails is in memory and per process**, capped at 50 thousand entries. With more than one Identity replica, each one counts separately. Under a flood above the cap, new emails stop being tracked (the per-IP limit still applies).
4. **The limiter is also per process.** With N replicas the effective limit is N times higher, unless the load balancer uses IP affinity.
5. **Behind a corporate NAT** many users share one IP. Adjust the limits through environment variables.
6. **The timing test is statistical** (median of 5 samples, ratio between 0.4 and 2.5): it catches a gross regression, it does not prove the absence of a timing channel.
7. In the local `docker-compose`, every client reaches the container with the Docker network gateway IP, so they all share the same budget. For heavy e2e runs, raise the limits through environment variables.

## 3. Email validation

![Email confirmation](imagens/diagramas/email-confirmation.png)

*Figure: sign-up, single-use token and confirmation.*

### What exists

`Lab.SharedKernel/EmailAddress.cs`, one rule for all services:

- trims whitespace from the ends and converts to lowercase (invariant culture);
- at most 254 characters in total and 64 in the local part; each domain label at most 63;
- a single `@`; local part only with `a-z 0-9 . _ - +`, with no leading, trailing or consecutive dot;
- domain with at least two labels of `a-z 0-9 -` (no hyphen at the ends), TLD with at least 2 characters and not numeric (this blocks `127.0.0.1`);
- rejects `<`, `>`, quotes, backtick, apostrophe, slash, equals, parentheses, comma, semicolon, backslash, space, control characters, any non-ASCII character and the `[ip]` form.

It is deliberately stricter than RFC 5322: the RFC allows quotes, comments and punctuation that only serve injection. Consequence: addresses with accents (`josé@...`) and Unicode IDN are rejected; use the punycode domain (`xn--...`).

In Identity, an invalid email returns **422** `identity.invalid_email` (problem details) and does not create an account. The email is normalized before being stored; uniqueness was already on the normalized value, so `ANA@x.com` and `ana@x.com` are the same registration (the second attempt gets the same 202 response and does not change the account).

### Other services

- **Orders** (`customerEmail` in `POST /orders`): needed the rule and now uses the same one (`OrderRules.Place`), with 400 `order.invalid_customer_email` (the contract already documented 400) and the email normalized before being protected and stored.
- No other service in the repository receives an email as input. `Accounts`, `Transfers`, `Ledger` and `Payments` have no email field.

### What is NOT guaranteed

- Shape validation confirms the syntax, not the existence or ownership of the address. Ownership is proven by the confirmation in section 5.
- Existing accounts with an email stored outside this rule are not migrated or revalidated at login (login only compares the normalized value).

## 4. Rotating refresh token

### What exists

- **Login** (`POST /sessions`) returns, in addition to what it already returned, `refreshToken` and `refreshExpiresInSeconds`. The refresh token is opaque: 32 bytes from `RandomNumberGenerator`, in base64url (43 characters), with no structure that can be read or forged.
- **Storage** behind `IRefreshTokenStore` (`Lab.Identity/RefreshTokens.cs`), in memory or Mongo (`MongoRefreshTokenStore`, same database as `MongoCustomerStore`, collection `refresh_tokens`). Only the hexadecimal SHA-256 is stored, plus `family`, `customer`, `tenant`, `issuedAt`, `expiresAt`, `usedAt` and `replacedBy`. The token value does not exist in any document or any log. Unique index on `hash` and TTL index on `expiresAt` (`expireAfterSeconds = 0`, Mongo deletes the expired document).
- **Rotation** (`POST /sessions/refresh`, operation `refreshSession`): consumes the token with an atomic operation (`FindOneAndUpdate` with filter `hash` + `usedAt = null` + `expiresAt > now`; in memory, `TryUpdate` by comparison), writes `usedAt` and `replacedBy`, and issues a new access token and a new refresh token in the same family. The deadline is absolute: the new token inherits the old one's `expiresAt`, so rotating the token forever never goes beyond `Auth:RefreshHours` (default 8, accepts 1 to 720) after login.
- **Reuse detection:** if the token exists, has not expired and had already been used, the entire family is deleted, the counter `lab.identity.refresh{outcome="reused"}` goes up and a warning is logged with the family id (never the token or the hash). The response is the same 401 as for an invalid token. Whoever holds the stolen token and whoever holds the legitimate token lose the session at the same instant.
- **A single response:** unknown, empty, too large (more than 256 characters is treated as empty before hashing), expired, reused, or belonging to a blocked or removed customer: always `401` `identity.invalid_refresh_token`, same `application/problem+json` body. In the failure branches the service performs a dummy customer read so the work is of the same order as the success branch.
- **Metric** `lab.identity.refresh` with the tag `outcome`: `rotated`, `rejected` (unknown or expired), `reused` and `denied` (blocked or removed customer).
- **Logout:** `DELETE /sessions/current` still revokes the access token's `jti`. If the body carries `refreshToken` (optional) and it belongs to the bearer's customer, the entire family is deleted. A token from another customer, unknown or absent: logout still responds 204 and nothing else happens. With only the bearer, as before, logout keeps working.
- **Rate limit** of its own (section 2), documented in the contract with 200, 401 and 429 with `Retry-After`.

### What is guaranteed (proven by tests)

Unit tests (`RefreshTokenTests`) and integration tests through the real HTTP pipeline (`RefreshTests`), plus the real Mongo storage (`MongoRefreshTokenStoreTests`, skipped without Mongo on `localhost:27017`):

- the token has 43 base64url characters, lasts 8 hours, and two logins never share a token or a family;
- storage keeps only the hash: the raw value appears in no record (in memory) and no Mongo document;
- rotation returns a new pair, marks the old one as used, points `replacedBy` and keeps the family and the absolute deadline (90 consecutive rotations do not extend the deadline);
- reuse deletes the entire family, including the newest token, and does not touch the same customer's other login;
- 16 simultaneous exchanges with the same token in memory, 12 over HTTP and 16 on real Mongo: exactly one wins;
- unknown, empty, huge, reused and expired produce identical status, media type, title, detail and `type`; one second before expiry it is still valid and at expiry it is not;
- a blocked customer and a removed customer get 401;
- logout with the refresh token in the body takes down the access token and the family; with only the bearer it still returns 204 and the refresh token remains valid; someone else's refresh token revokes nothing and still returns 204;
- the reuse warning carries the family id and no token or hash; the metric counts `rotated`, `rejected` and `reused`;
- its own rate limit with `Retry-After` and without spending the login budget;
- `Auth:RefreshHours` outside 1 to 720 prevents the service from starting; the contract lists `refreshSession` with 200, 401 and 429, and `refreshToken` and `refreshExpiresInSeconds` as required in `SessionResponse`;
- on Mongo, a unique index on `hash` and a TTL on `expiresAt` exist, and the complete flow survives a service restart;
- on the real stack, `make smoke` logs in, rotates, proves that the spent token gives 401, that reuse takes down the newest token and that logout with the refresh token revokes the family.

### What is NOT guaranteed

1. **A lost response becomes a logout.** If the server performs the exchange and the response is lost on the network, the client still holds the old token; resending it is, to the server, reuse, and the family is revoked. There is no tolerance window (a common defense is to accept the same spent token for a few seconds). The console retries for up to 10 seconds when the exchange fails without a server response, and in that specific case the retry lands as reuse and the person signs in again. It was not proven in a real environment, only by design.
2. **Consuming and then writing is not a transaction.** The old token is marked as used before the new one is inserted. If the process dies between the two writes, the family is left with no live token and the person signs in again. It fails to the safe side, but it is a real window.
3. **Logout with only the bearer does not revoke the refresh token.** The access token does not carry the family id (the JWT did not change), so only the logout body identifies the family. Whoever has only the bearer leaves the refresh token alive until `Auth:RefreshHours`.
4. **Reuse is detected only when the spent token shows up before it expires.** After the absolute expiry the record disappears (TTL) and the token becomes "unknown": same 401, but without revocation or a reuse metric. There is also no reuse alert: the counter exists, but no alert rule was written.
5. **Theft without reuse is not detected.** If the attacker uses the token and the owner never comes back, or if the owner uses it first and the attacker presents the spent one, only the second case triggers detection. Whoever steals and rotates before the owner only makes the owner lose the session (the owner is the one who triggers the reuse).
6. **Timing is not identical across branches.** The work is of the same order (one hash, one storage read, one customer read), but the reuse branch also deletes the family. Whoever measures this already has the spent token, so already knows it was used. There is no statistical timing test for refresh as there is for login.
7. **Several Identity instances.** On Mongo the rotation is atomic in the database, so several replicas share the same truth, and this was proven with 16 concurrent tasks in the same process against real Mongo, not with separate replicas. In memory (without `Mongo:ConnectionString`) the state is per process: a refresh token issued by one replica is unknown to the others.
8. **Mongo down.** There is no Mongo outage test for refresh. By the code, the exception propagates and ASP.NET responds 500; there is no silent degradation to "accept" or to "reject with 401". The console treats any response that is not 401 as "unavailable" and retries for up to 10 seconds without dropping the session while the access token is valid.
9. **A refresh token stolen from the browser** is no longer a risk for the console: the BFF keeps the refresh token encrypted on the server and the browser only has an `HttpOnly` cookie (see [BFF.md](BFF.md)). It still applies to any other client that stores the token outside the server. Identity is still the only one that decides reuse: two renewals with the same refresh token revoke the family, which is why the BFF renews with a lock across replicas.
10. **There is no "sign out of all devices"**, no list of a customer's sessions, and no binding of the refresh token to a device or address.

## 5. Email confirmation

### What exists

- **Pending account.** `POST /customers` stores the customer with `Pending = true` (old accounts, without the field, count as confirmed) and sends an email with the confirmation link. Registering a pending email again replaces the password and the bank of the pending account, invalidates the previous link and sends a new one. Registering an email with an active account changes nothing and sends the owner a "you already have an account" notice (no link).
- **Token** (`Lab.Identity/ConfirmationTokens.cs`): 32 bytes from `RandomNumberGenerator` in base64url (43 characters), only the SHA-256 in `IConfirmationTokenStore` (memory or Mongo, `email_confirmations`, unique index on `hash`, TTL on `expiresAt`). Single use through an atomic exchange (`FindOneAndUpdate` with `usedAt = null` and `expiresAt > now`; in memory, `TryUpdate`). Deadline `Auth:EmailConfirmationHours` (default 24, 1 to 168, outside that the service does not start). Issuing a new token deletes the account's previous ones. After the exchange, the recomputed hash is compared with the stored one using `CryptographicOperations.FixedTimeEquals`.
- **Link** in the URL fragment: `{Auth:ConsoleUrl}/#/confirm-email?token=...`. The fragment is not sent in an HTTP request, so the token does not appear in proxy logs, server logs or `Referer`. The console reads the token, removes the fragment from the address bar and calls `POST /customers/confirm`.
- **`POST /customers/confirm`** (`confirmEmail`): 204 on success; unknown, empty, huge, expired or used token: always `400 identity.invalid_confirmation_token`, same `application/problem+json` body. Limit `RateLimit:Confirm` (10 per 60 s per IP address).
- **Login of a pending account**: follows the "unknown email" branch (dummy PBKDF2 verification, same failure counter, same lockout after 5 failures, same 401 `identity.invalid_credentials`). It does not matter whether the password is correct.
- **`POST /customers/confirmation`** (`resendConfirmation`): the same 202 for a pending address (new link), an active one ("you already have an account" notice) and an unknown one (nothing is sent); 422 for an invalid format; 429 with `Retry-After` when the per-address ceiling is exceeded. Per-IP limit `RateLimit:Resend` (3 per 60 s).
- **Per-address ceiling** (`SendBudget`): at most `Auth:EmailMaxPerHour` emails (default 5) per address per hour, adding sign-up and resend together, also counted for addresses without an account, so the resend 429 is the same for any address. At sign-up, when the ceiling is exceeded it only stops sending; the response is still 202. The counter is in memory, per process, capped at 50 thousand addresses.
- **Sending outside the request path** (`QueuedEmailSender`): bounded queue (1000), three attempts with backoff, no address, body or token in logs (only the message type and the exception type name), metric `lab.identity.email{kind,outcome}`. A slow or unavailable provider never changes the sign-up response.
- **Providers.** `Email:Provider` is mandatory (no default: the service does not start without choosing one). `smtp` uses `System.Net.Mail` with `Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password` and `Email:From`; the password only comes from an environment variable and is never logged. `fake` keeps messages in memory, **refuses to start in Production** and only exposes `GET`/`DELETE /dev/outbox` with `Email:DevOutbox=true` outside Production; that endpoint is not even mapped in other cases and does not appear in the contract. The environment is read from `ASPNETCORE_ENVIRONMENT` and, with no value, counts as Production.
- **Compose:** Mailpit (`axllent/mailpit`) receives the local SMTP; the inbox is at `http://localhost:8025` (`MAILPIT_UI_PORT`). Seed, demo, load, smoke and e2e read the token from the Mailpit API.

### What is guaranteed (proven by tests)

Unit tests (`EmailConfirmationTests`, `SendBudgetTests`) and integration tests through the HTTP pipeline (`EmailConfirmationHttpTests`, `EmailDeliveryTests`):

- the token has 43 base64url characters, two sign-ups never share a token, storage holds only the hash and the deadline is the configured one (one second before it is valid, at the deadline it is not);
- confirming activates the account and login starts working; before that, login returns the same problem as a nonexistent email, step by step, including the lockout after 5 failures;
- repeating the token gives 400; a wrong, expired, used, empty, null and 50-thousand-character token return the same status, title, detail, type and media type; 16 simultaneous confirmations with the same token have exactly one winner (in memory and over HTTP);
- sign-up of a new, pending and already active email returns the same status, body, headers and `Location`; the active email receives the notice and its password does not change; the sign-up time for a new and an existing email is of the same order (median of 7 samples, ratio between 0.4 and 2.5);
- registering again before confirming replaces the password and invalidates the previous link; resending invalidates the previous link;
- resend returns the same 202 for pending, active and unknown; the per-address ceiling gives 429 with `Retry-After` and the same shape for an address that exists and one that does not; the ceiling comes back when the window ends; hammering sign-up does not send more than the email ceiling;
- its own per-IP limits for resend and confirmation, without spending the login budget;
- a provider that fails does not change the sign-up response; the queue retries, moves on to the next message, does not log addresses or tokens and drops messages instead of failing when full;
- `SmtpEmailSender` speaks real SMTP with a test server (sender, recipient, subject, body) and the whole service delivers, the token from the email confirms and login passes;
- `Email:Provider` missing or unknown, `fake` in Production, missing SMTP host, `Auth:EmailConfirmationHours` outside 1 to 168, an invalid console URL and an invalid `Auth:EmailMaxPerHour` prevent the service from starting; the dev endpoint does not exist without the `fake` provider and the flag, nor with SMTP;
- the contract lists `confirmEmail` and `resendConfirmation` and does not list `/dev/outbox`;
- the email text (pt-BR and en) carries no long dash or emoji;
- on the real stack (`make smoke`, `make seed`, console e2e): the email reaches Mailpit through SMTP, its token confirms, repeating gives 400, resend responds with the same 202 and the seed user signs in.

### What is NOT guaranteed

1. **Pre-hijacking through repeated sign-up.** Whoever registers the victim's email with a password they know leaves a pending account. If the victim registers later, their password replaces the attacker's (and the attacker's link dies). If the attacker registers again after the victim and before the victim confirms, the attacker's password wins, and a victim who opens the newer email activates an account with the attacker's password. What mitigates it: the per-hour email ceiling, the per-IP limit and the email text ("if you did not request this, ignore it"). What would close it: asking for the password on the confirmation screen, or binding activation to the device that registered. Not implemented.
2. **Timing is not identical across branches.** The PBKDF2 hash at sign-up dominates and runs in all of them, and sending leaves the request, but the new-email branch still writes the account and the token. Tested only by a ratio between medians (0.4 to 2.5) at sign-up, not at resend or confirmation.
3. **Pending accounts do not expire.** The email stays reserved until the owner registers again or asks for a new link. There is no cleanup of accounts that were never confirmed.
4. **The per-address email ceiling is per process and in memory** (50 thousand addresses; above that, new addresses stop being counted). With N Identity replicas the effective ceiling is N times higher. Restarting the service resets the counter.
5. **Lost message.** The queue is in memory: if the process dies with emails in the queue, they are lost and the user asks for a resend. After the three attempts the email is dropped with a warning and the `failed` metric.
6. **Real deliverability was not proven.** Only delivery over SMTP to a test server and to Mailpit was proven. With a real provider, SPF, DKIM, DMARC, rejection and bounce handling, and checking that the provider accepts `StartTls` are still missing.
7. **Confirmation consumes the token before activating the account.** If the process dies between the two writes, the token is spent and the account stays pending; the user asks for a new link. It fails to the safe side.
8. **The per-IP limit and the per-address ceiling can be used to deny resend** for someone else's address (exhausting its ceiling for one hour). The cost to the victim is asking again later.
9. **Whoever controls the inbox controls the account.** There is no second channel; the link is the only proof of ownership.
10. **The `localhost` link is not proven over HTTPS.** In production `Auth:ConsoleUrl` must be `https`; validation only requires http or https.
11. **There is no password recovery** (the same token mechanism would serve, it was not built).

## Investigation of the login timing test

The test `An_unknown_email_costs_about_as_much_as_a_wrong_password` failed three times in CI and passed on repeat: once below the band (ratio 0.37) and twice above it (3.12 and 2.85). We investigated whether it was a real leak.

- **The code is symmetric.** An unknown email, a pending account and a wrong password on an active account each do exactly one PBKDF2 verification with 600 thousand iterations. The `DummyHash` is produced by `Passwords.Hash` with the same parameters as the real hashes, so the verification does not exit early. No lockout record is created for a new email beyond one in-memory entry in `UnknownLoginTracker`.
- **Measured, 60 interleaved pairs, 8 core machine.** Medians of unknown against wrong password: idle 92.3 against 91.9 ms, 92.2 against 91.6 and 94.8 against 94.2 (ratio 1.00 to 1.01); with 8 CPU loops 108.4 against 107.1 (1.01); with 16 loops 300.7 against 287.6 and 296.0 against 291.6 (1.05 and 1.02). The minimum of the two series is equal (ratio 0.99 to 1.03) in every scenario. There is no systematic difference.
- **Probable cause of the failure: the test (inferred, not reproduced in CI).** It timed a block of 7 unknown calls and then a block of 7 wrong password calls, each block about 0.6 s. On a shared runner, with other test projects running in parallel, CPU contention that lasts longer than one block inflates all 7 samples of the same block and the minimum does not escape. The noise fell on one side only.
- **Test fix.** A warm-up of 6 discarded rounds, 25 measured rounds, the three series (unknown, wrong password, pending) interleaved with the order rotated every round, the median of each series and a ratio between 0.7 and 1.4. The band was chosen from the data: observed ratios were between 0.99 and 1.05, and omitting the hash in the unknown branch drives the ratio to about 0.01, far outside the band. The test also covers the pending branch.

## Summary of what still needs an owner decision

1. ~~Enable the shared list on services without Mongo~~ Done in Compose (Transfers, Ledger and checkout). What remains is the decision to use another store (Redis) if Mongo is not acceptable as a dependency for those services.
2. ~~Reduce `AUTH_SESSION_MINUTES` and introduce a refresh token~~ Done (section 4): 5-minute access token and an 8-hour rotating refresh token. What remains is the tolerance window for a lost response, the reuse alert and the BFF with an `HttpOnly` cookie.
3. ~~Email confirmation at sign-up~~ Done (section 5). What remains is pre-hijacking through repeated sign-up, cleanup of pending accounts, a real SMTP provider with SPF and DKIM, and password recovery.
4. Lockout per (account, IP) or CAPTCHA against account denial of access.
5. A distributed limiter if Identity starts having more than one replica.
