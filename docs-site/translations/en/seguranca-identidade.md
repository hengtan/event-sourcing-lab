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


This page shows how Identity holds up against the most common attacks on sign-in and sessions: what's guaranteed, what a test proves and what's still open. Nothing here promises "unbreakable". The document started as the fix for three back-end findings from the web audit (items 8, 9 and 10 of `docs/SEGURANCA-WEB.md`), and later gained the rotating refresh token in section 4 email confirmation in section 5, which closes enumeration through sign-up, and Argon2id password hashing with a pepper in section 6.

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
| Finding out which emails have an account through sign-up, resend or login | Any host | Privacy of registered users |
| Registering someone else's email (pre-hijacking, confirmation spam, email bombing) | Any host | The email owner and their inbox |
| Confirmation token guessed, reused or leaked in a log, proxy or Referer header | Any host, proxy operator | Ownership of an account |

## 1. Logout and revocation

### What exists

- `DELETE /sessions/current` (operation `logout`) requires a valid token, writes the `jti` of the token used in the call to a revocation list and returns 204. Repeating the call with the same token keeps returning 204, so the operation is idempotent. The `jti` comes from the authenticated token, never from the body, which means nobody can revoke another person's session.
- Every bearer validation (Identity, Accounts, Transfers, Ledger, Orders and the others that use `AddLabWeb`) checks the same list in the `OnTokenValidated` event, and a revoked token becomes 401. The code lives in a single place: `Lab.Auth/TokenRevocation.cs`.
- The list is an interface (`ITokenRevocationStore`) with two implementations: in memory (`Lab.Auth`) and Mongo (`Lab.Auth.Mongo`, database `auth`, collection `revoked_tokens`). Mongo stores `_id = jti` and `expiresAt = token exp + 30 s` with a TTL index (`expireAfterSeconds = 0`), so it deletes the entry on its own once the token would have expired anyway. Because reads filter on `expiresAt > now`, an expired entry never counts as revoked, even before the TTL monitor (which runs about every 60 s) deletes it.
- The in-memory implementation deletes expired entries on every write.
- You can configure the access token lifetime with `Auth:SessionMinutes` (default 5, accepts 1 to 1440). Before the refresh token the default was 30, so the window for a stolen token dropped to one sixth.

### What is guaranteed (proven by tests)

- After logout, Identity rejects the token (`GET /me` returns 401).
- If Identity and Accounts share the same list, Accounts rejects the revoked token too (`A_revoked_token_is_rejected_by_accounts_when_both_services_share_the_revocation_list`).
- On the real stack (`make smoke`, operation `logout`), Transfers, Ledger, Orders and Accounts accept the customer token before logout, and all four respond 401 after it.
- Logout revokes only the token used, so another login by the same customer stays valid.
- Tenants stay isolated: a logout by a customer of one bank doesn't affect another bank's customer.
- Tokens with the `service` role skip the check. Whoever holds the signing key issues them on every internal call and they last 5 minutes, so checking the list on every internal call would be cost with no gain.
- It fails closed: if the list can't be read (Mongo down), the token isn't trusted and the response is 401.
- Expired entries get cleaned up. In memory a purge test proves it; on Mongo, a verified TTL index and a read that ignores expired entries do.

### What is NOT guaranteed

1. Reach depends on who shares the list, and Compose now enables it everywhere. In `docker-compose`, Identity and Accounts use the Mongo `auth` database through `Mongo__ConnectionString`, while **Transfers, Ledger and the six checkout services (Orders, Inventory, Payments, Invoices, Antifraud, Notifications) receive `Auth__Revocation__ConnectionString` pointing to the same Mongo, enabled by default** (`AUTH_REVOCATION_CONNECTION_STRING` changes the target). Because it fails closed, a Mongo outage becomes 401 on all of them, which is why they now depend on a healthy Mongo (`depends_on: mongo: service_healthy`; `make up-checkout` brings up the `core` profile and Mongo). Outside Compose, on another orchestrator, whoever deploys the service has to set the same variable, because without it the list goes back to being per process. AgentTools was left out, since it doesn't accept customer tokens (only agent and operator roles). On top of that, `make audit` fails any Compose service that validates tokens without the shared list.
2. Without Mongo configured, the list is per process. It works within one process (Identity rejects its own token), but not across processes.
3. Keycloak tokens go through the same check, because they have a `jti`, but logout here only revokes validity on the services side. The Keycloak session stays alive in the IdP.
4. There's no "sign out of all devices". Logout revokes one access token and, when the body carries the refresh token, one family (one login). Revoking everything for a customer would need a per-customer "revoked before" timestamp, which isn't implemented.
5. A token without `jti` or without `exp` can't be revoked (`422 session.not_revocable`). Identity's own tokens always have both.
6. A logout with an already expired token returns 401, because there's nothing to revoke and the token is already invalid.
7. A stolen access token stays valid until logout or until it expires (5 minutes by default), and whatever the thief did before that isn't undone. The refresh token shrank that window from 30 to 5 minutes; a stolen refresh token is covered by the defense in section 4.
8. There's a latency cost: each authenticated customer request does one read indexed by `_id` in Mongo. There's deliberately no cache, because a cache would delay revocation.

## 2. Rate limiting and non-enumerable login

### What exists

- Identity uses the ASP.NET Core rate limiter (`Microsoft.AspNetCore.RateLimiting`), per client address. The global part is now shared by all services and is described in [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md); the login and sign-up rules stay here:
  - global: sliding window, `RateLimit:Global` (code default 600 per 60 s, the Identity Compose file uses 300), except `/health`, `/metrics`, `/openapi` and streams;
  - `POST /sessions`: fixed window, `RateLimit:Login` (default 10 per 60 s);
  - `POST /customers`: fixed window, `RateLimit:Register` (default 5 per 60 s);
  - `POST /sessions/refresh`: fixed window, `RateLimit:Refresh` (default 30 per 60 s), with its own budget that doesn't spend the login budget. The console renews about every 4 minutes, so 30 per minute per address comfortably covers a network with many users behind the same IP.
  Each rule accepts `Permit` and `WindowSeconds`, and a value below 1 stops the service from starting. In Compose, the variables are `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT` and `RATE_LIMIT_REFRESH_PERMIT`.
- Going over a limit returns 429 with a `Retry-After` header (in seconds, at least 1) and an `application/problem+json` body with `title = rate_limited`.
- Behind a proxy, `X-Forwarded-For` only counts when the connection comes from a proxy configured in `Proxy:TrustedProxies` (IPs) or `Proxy:TrustedNetworks` (CIDR). Without that configuration the header is ignored and the connection address is used. With a trusted proxy the service reads the rightmost entry (`Proxy:Hops`, default 1), so a forged entry on the left is discarded. IPv6 addresses are grouped by /64 prefix, so rotating the end of the address doesn't renew the budget.
- Login isn't enumerable. An unknown email and a wrong password return the same status and the same body, and the unknown branch verifies the password against a dummy Argon2id hash with the same parameters and pepper key as current accounts (section 6), so it spends comparable time. The attempt lockout applies to emails without an account too: after 5 failures the unknown email gets `429 identity.locked`, just like a real locked account. In both cases the lockout answers before the hash is computed.

### What is guaranteed (proven by tests)

The tests prove the 429 after the limit, with `Retry-After` and problem details, and a window that resets. They also prove that different addresses get independent budgets (IPv6 included), that the global limit works and that `/health` stays unrestricted. `X-Forwarded-For` is ignored without a trusted proxy and honored with one, with the chain read from the right. On the login side, the response is the same for an unknown email and a wrong password, the lockout of an unknown email matches that of a real account step by step, and the timings stay within the same order of magnitude.

### What is NOT guaranteed

1. Denial of access to an account is still possible. Whoever enters a wrong password 5 times locks the account for 15 minutes, and the per-IP limit only raises the cost (10 per minute per address): an attacker with many addresses can still do it. The real fix would be progressive lockout per (account, IP), CAPTCHA or device verification, and none of that is implemented.
2. Enumeration through sign-up was closed by email confirmation (section 5). `POST /customers` always returns **202** with the same body (`{"status":"accepted"}`) and no `Location`, whether the email is new, pending or already registered, and login only works once the address owner opens the link they were sent. Whoever registers `X` with password `Q` and tries to sign in gets the same 401 as for a nonexistent email until confirming, which means the "register and try to sign in" oracle no longer exists. The owner of an already registered email is now notified by email, and the customer id still comes from login, not from sign-up. Errors that don't depend on whether the account exists (invalid email 422, weak password 400, limit 429) stay as they were. The console, for its part, no longer signs in on its own after sign-up: it shows "check your email", with the same message for any address.
3. The counter for unknown emails lives in memory and is per process, capped at 50 thousand entries. With more than one Identity replica each one counts separately, and under a flood above the cap new emails stop being tracked (the per-IP limit still applies).
4. The limiter is also per process. With N replicas the effective limit is N times higher, unless the load balancer uses IP affinity.
5. Behind a corporate NAT many users share one IP, so adjust the limits through environment variables.
6. The timing test is statistical (median of 25 interleaved rounds, ratio between 0.7 and 1.4; see "Investigation of the login timing test" below). It catches a gross regression, but it doesn't prove there's no timing channel. With real Mongo, the wrong password branch still does one extra write (the failure counter's `ReplaceOne`) that the unknown email branch doesn't. The difference is milliseconds against the cost of the hash and wasn't measured here, because the test uses the in-memory store. Accounts that still have a PBKDF2 hash open another gap, described in section 6.
7. In the local `docker-compose`, every client reaches the container with the Docker network gateway IP, so they all share the same budget. For heavy e2e runs, raise the limits through environment variables.

## 3. Email validation

![Email confirmation](imagens/diagramas/email-confirmation.png)

*Figure: sign-up, single-use token and confirmation.*

### What exists

`Lab.SharedKernel/EmailAddress.cs` defines one rule for all services:

- it trims whitespace from the ends and converts to lowercase (invariant culture);
- it accepts at most 254 characters in total and 64 in the local part, with each domain label capped at 63;
- it requires a single `@` and a local part made only of `a-z 0-9 . _ - +`, with no leading, trailing or consecutive dot;
- it requires a domain with at least two labels of `a-z 0-9 -` (no hyphen at the ends) and a TLD with at least 2 characters that isn't numeric, which blocks `127.0.0.1`;
- it rejects `<`, `>`, quotes, backtick, apostrophe, slash, equals, parentheses, comma, semicolon, backslash, space, control characters, any non-ASCII character and the `[ip]` form.

The rule is deliberately stricter than RFC 5322, because the RFC allows quotes, comments and punctuation that only serve injection. As a result, addresses with accents (`josé@...`) and Unicode IDN are rejected; use the punycode domain (`xn--...`) instead.

In Identity, an invalid email returns **422** `identity.invalid_email` (problem details) and creates no account. The email is normalized before it's stored, and uniqueness was already checked on the normalized value, so `ANA@x.com` and `ana@x.com` are the same registration (the second attempt gets the same 202 response and doesn't change the account).

### Other services

- **Orders** (`customerEmail` in `POST /orders`) needed the rule and now uses the same one (`OrderRules.Place`), with 400 `order.invalid_customer_email` (the contract already documented 400) and the email normalized before it's protected and stored.
- No other service in the repository takes an email as input: `Accounts`, `Transfers`, `Ledger` and `Payments` have no email field.

### What is NOT guaranteed

- Shape validation confirms the syntax, not whether the address exists or who owns it. Ownership is proven by the confirmation in section 5.
- Existing accounts with an email stored outside this rule aren't migrated or revalidated at login, which only compares the normalized value.

## 4. Rotating refresh token

### What exists

- Login (`POST /sessions`) now also returns `refreshToken` and `refreshExpiresInSeconds`. The refresh token is opaque: 32 bytes from `RandomNumberGenerator` in base64url (43 characters), with no structure anyone can read or forge.
- Storage sits behind `IRefreshTokenStore` (`Lab.Identity/RefreshTokens.cs`), in memory or in Mongo (`MongoRefreshTokenStore`, in the same database as `MongoCustomerStore`, collection `refresh_tokens`). Only the hexadecimal SHA-256 is stored, along with `family`, `customer`, `tenant`, `issuedAt`, `expiresAt`, `usedAt` and `replacedBy`, and the token value exists in no document and no log. There's a unique index on `hash` and a TTL index on `expiresAt` (`expireAfterSeconds = 0`), which Mongo uses to delete the expired document.
- Rotation (`POST /sessions/refresh`, operation `refreshSession`) consumes the token with an atomic operation (`FindOneAndUpdate` with filter `hash` + `usedAt = null` + `expiresAt > now`; in memory, `TryUpdate` by comparison), writes `usedAt` and `replacedBy`, and issues a new access token and a new refresh token in the same family. The deadline is absolute: the new token inherits the old one's `expiresAt`, so rotating the token forever never goes beyond `Auth:RefreshHours` (default 8, accepts 1 to 720) after login.
- Reuse gets detected. If the token exists, hasn't expired and was already used, the whole family is deleted, the counter `lab.identity.refresh{outcome="reused"}` goes up and a warning is logged with the family id (never the token or the hash). The response is the same 401 as for an invalid token, and whoever holds the stolen token and whoever holds the legitimate one lose the session at the same instant.
- Every failure gets a single response. An unknown, empty, oversized (above 256 characters it's treated as empty before hashing), expired or reused token, or one belonging to a blocked or removed customer, always gets `401` `identity.invalid_refresh_token` with the same `application/problem+json` body. In the failure branches the service does a dummy customer read, so the work is of the same order as the success branch.
- The metric `lab.identity.refresh` carries the tag `outcome`, with the values `rotated`, `rejected` (unknown or expired), `reused` and `denied` (blocked or removed customer).
- Logout (`DELETE /sessions/current`) still revokes the access token's `jti`. If the body carries `refreshToken` (optional) and it belongs to the bearer's customer, the whole family is deleted. If the token belongs to another customer, is unknown or is missing, logout still returns 204 and nothing else happens; with only the bearer, as before, it keeps working.
- Refresh has its own rate limit (section 2), documented in the contract with 200, 401 and 429 with `Retry-After`.

### What is guaranteed (proven by tests)

The proof comes from unit tests (`RefreshTokenTests`), integration tests through the real HTTP pipeline (`RefreshTests`) and the real Mongo store (`MongoRefreshTokenStoreTests`, skipped without Mongo on `localhost:27017`):

- the token has 43 base64url characters and lasts 8 hours, and two logins never share a token or a family;
- storage keeps only the hash, and the raw value appears in no record (in memory) and no Mongo document;
- rotation returns a new pair, marks the old one as used, points `replacedBy` and keeps the family and the absolute deadline (90 consecutive rotations don't extend the deadline);
- reuse deletes the whole family, including the newest token, without touching the same customer's other login;
- with 16 simultaneous exchanges of the same token in memory, 12 over HTTP and 16 on real Mongo, exactly one wins;
- unknown, empty, huge, reused and expired tokens produce identical status, media type, title, detail and `type`, and one second before expiry the token is still valid, but at expiry it isn't;
- a blocked customer and a removed customer get 401;
- logout with the refresh token in the body takes down the access token and the family; with only the bearer it returns 204 and the refresh token stays valid; and someone else's refresh token revokes nothing and still returns 204;
- the reuse warning carries the family id and no token or hash, and the metric counts `rotated`, `rejected` and `reused`;
- the rate limit is its own, with `Retry-After`, and doesn't spend the login budget;
- `Auth:RefreshHours` outside 1 to 720 stops the service from starting, and the contract lists `refreshSession` with 200, 401 and 429, with `refreshToken` and `refreshExpiresInSeconds` required in `SessionResponse`;
- on Mongo, the unique index on `hash` and the TTL on `expiresAt` exist, and the complete flow survives a service restart;
- on the real stack, `make smoke` logs in and rotates, and proves that the spent token gives 401, that reuse takes down the newest token and that logout with the refresh token revokes the family.

### What is NOT guaranteed

1. A lost response turns into a logout. If the server performs the exchange and the response gets lost on the network, the client still holds the old token, and resending it looks like reuse to the server, so the family is revoked. There's no tolerance window (a common defense is to accept the same spent token for a few seconds). The console retries for up to 10 seconds when the exchange fails without a server response, and in that specific case the retry lands as reuse and the person has to sign in again. This wasn't proven in a real environment, only by design.
2. Consuming and then writing isn't a transaction. The old token is marked as used before the new one is inserted, so if the process dies between the two writes, the family is left with no live token and the person signs in again. It fails to the safe side, but it's a real window.
3. A logout with only the bearer doesn't revoke the refresh token. The access token doesn't carry the family id (the JWT didn't change), so only the logout body identifies the family, and whoever sends only the bearer leaves the refresh token alive until `Auth:RefreshHours`.
4. Reuse is only detected when the spent token shows up before it expires. After the absolute expiry the record disappears (TTL) and the token becomes "unknown": the response is the same 401, but with no revocation and no reuse metric. There's no reuse alert either, since the counter exists but no alert rule was written.
5. Theft without reuse isn't detected. Of the two possible cases, the attacker using the token while the owner never comes back, or the owner using it first and the attacker presenting the spent one, only the second triggers detection. Whoever steals and rotates before the owner only makes the owner lose the session, because the owner is the one who triggers the reuse.
6. Timing isn't identical across branches. The work is of the same order (one hash, one storage read, one customer read), but the reuse branch also deletes the family. Anyone able to measure that already has the spent token, so they already know it was used. There's no statistical timing test for refresh like there is for login.
7. With several Identity instances, Mongo performs the rotation atomically in the database, so all replicas share the same truth. That was proven with 16 concurrent tasks in the same process against real Mongo, not with separate replicas. In memory (without `Mongo:ConnectionString`) the state is per process, and a refresh token issued by one replica is unknown to the others.
8. A Mongo outage has no test for refresh. Going by the code, the exception propagates and ASP.NET responds 500, with no silent fallback to "accept" or to "reject with 401". The console treats any response that isn't 401 as "unavailable" and retries for up to 10 seconds, without dropping the session while the access token is valid.
9. A refresh token stolen from the browser is no longer a risk for the console, because the BFF keeps the refresh token encrypted on the server and the browser only holds an `HttpOnly` cookie (see [BFF.md](BFF.md)). The risk still applies to any other client that stores the token outside the server. Identity is still the only one that decides reuse: two renewals with the same refresh token revoke the family, which is why the BFF renews with a lock across replicas.
10. There's no "sign out of all devices", no list of a customer's sessions, and no binding of the refresh token to a device or address.

## 5. Email confirmation

### What exists

- New accounts start pending. `POST /customers` stores the customer with `Pending = true` (old accounts, without the field, count as confirmed) and sends an email with the confirmation link. Registering a pending email again replaces the password and the bank of the pending account, invalidates the previous link and sends a new one. Registering an email that already has an active account changes nothing and sends the owner a "you already have an account" notice, with no link.
- The token (`Lab.Identity/ConfirmationTokens.cs`) is 32 bytes from `RandomNumberGenerator` in base64url (43 characters), and only its SHA-256 goes into `IConfirmationTokenStore` (memory or Mongo, `email_confirmations`, unique index on `hash`, TTL on `expiresAt`). It's single use, enforced by an atomic exchange (`FindOneAndUpdate` with `usedAt = null` and `expiresAt > now`; in memory, `TryUpdate`). The deadline comes from `Auth:EmailConfirmationHours` (default 24, 1 to 168; outside that the service doesn't start), and issuing a new token deletes the account's previous ones. After the exchange, the recomputed hash is compared with the stored one using `CryptographicOperations.FixedTimeEquals`.
- The link carries the token in the URL fragment: `{Auth:ConsoleUrl}/#/confirm-email?token=...`. Since the fragment isn't sent in an HTTP request, the token doesn't show up in proxy logs, server logs or `Referer`. The console reads the token, removes the fragment from the address bar and calls `POST /customers/confirm`.
- **`POST /customers/confirm`** (`confirmEmail`) returns 204 on success. For an unknown, empty, huge, expired or used token, the response is always `400 identity.invalid_confirmation_token` with the same `application/problem+json` body. The limit is `RateLimit:Confirm` (10 per 60 s per IP address).
- Signing in to a pending account follows the "unknown email" branch: dummy Argon2id verification, the same failure counter, the same lockout after 5 failures and the same 401 `identity.invalid_credentials`. It doesn't matter whether the password is right.
- **`POST /customers/confirmation`** (`resendConfirmation`) returns the same 202 for a pending address (which gets a new link), an active one (which gets the "you already have an account" notice) and an unknown one (nothing is sent). For an invalid format it returns 422, and past the per-address ceiling, 429 with `Retry-After`. The per-IP limit is `RateLimit:Resend` (3 per 60 s).
- There's a per-address ceiling (`SendBudget`): at most `Auth:EmailMaxPerHour` emails (default 5) per address per hour, counting sign-up and resend together. It also counts addresses without an account, so the resend 429 is the same for any address. At sign-up, hitting the ceiling only stops the sending, and the response is still 202. The counter lives in memory, per process, capped at 50 thousand addresses.
- Sending happens outside the request path (`QueuedEmailSender`), through a bounded queue (1000) with three attempts and backoff between them. No address, body or token goes to the logs (only the message type and the exception type name), and the metric is `lab.identity.email{kind,outcome}`. That way a slow or unavailable provider never changes the sign-up response.
- `Email:Provider` is mandatory and has no default, which means the service won't start until someone picks a provider. `smtp` uses `System.Net.Mail` with `Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password` and `Email:From`, and the password only comes from an environment variable and is never logged. `fake` keeps messages in memory, **refuses to start in Production** and only exposes `GET`/`DELETE /dev/outbox` with `Email:DevOutbox=true` outside Production; in every other case that endpoint isn't even mapped, and it doesn't appear in the contract. The environment is read from `ASPNETCORE_ENVIRONMENT` and, with no value, counts as Production.
- In Compose, Mailpit (`axllent/mailpit`) receives the local SMTP, and the inbox is at `http://localhost:8025` (`MAILPIT_UI_PORT`). Seed, demo, load, smoke and e2e read the token from the Mailpit API.

### What is guaranteed (proven by tests)

The proof comes from unit tests (`EmailConfirmationTests`, `SendBudgetTests`) and integration tests through the HTTP pipeline (`EmailConfirmationHttpTests`, `EmailDeliveryTests`):

- the token has 43 base64url characters, two sign-ups never share a token, storage holds only the hash and the deadline is the configured one (one second before it's valid, at the deadline it isn't);
- confirming activates the account and login starts working, and before that login returns the same problem as a nonexistent email, step by step, including the lockout after 5 failures;
- repeating the token gives 400; a wrong, expired, used, empty, null and 50-thousand-character token all return the same status, title, detail, type and media type; and 16 simultaneous confirmations with the same token have exactly one winner (in memory and over HTTP);
- sign-up of a new, pending and already active email returns the same status, body, headers and `Location`; the active email gets the notice and its password doesn't change; and the sign-up time for a new and an existing email is of the same order (median of 9 interleaved samples, ratio between 0.4 and 2.5, in `TimingParityTests`);
- registering again before confirming replaces the password and invalidates the previous link, and resending invalidates the previous link too;
- resend returns the same 202 for pending, active and unknown; the per-address ceiling gives 429 with `Retry-After` and the same shape for an address that exists and one that doesn't; the ceiling comes back when the window ends; and hammering sign-up doesn't send more emails than the ceiling;
- resend and confirmation have their own per-IP limits, which don't spend the login budget;
- a provider that fails doesn't change the sign-up response, and the queue retries, moves on to the next message, doesn't log addresses or tokens and, when full, drops messages instead of failing;
- `SmtpEmailSender` speaks real SMTP with a test server (sender, recipient, subject, body), and the whole service delivers, the token from the email confirms and login passes;
- a missing or unknown `Email:Provider`, `fake` in Production, a missing SMTP host, `Auth:EmailConfirmationHours` outside 1 to 168, an invalid console URL and an invalid `Auth:EmailMaxPerHour` all stop the service from starting, and the dev endpoint doesn't exist without the `fake` provider and the flag, nor with SMTP;
- the contract lists `confirmEmail` and `resendConfirmation` and doesn't list `/dev/outbox`;
- the email text (pt-BR and en) carries no long dash or emoji;
- on the real stack (`make smoke`, `make seed`, console e2e), the email reaches Mailpit through SMTP, its token confirms, repeating gives 400, resend answers with the same 202 and the seed user signs in.

### What is NOT guaranteed

1. Pre-hijacking through repeated sign-up is still possible. Whoever registers the victim's email with a password they know leaves a pending account. If the victim registers later, their password replaces the attacker's (and the attacker's link dies). But if the attacker registers again after the victim and before the victim confirms, the attacker's password wins, and a victim who opens the newer email activates an account with the attacker's password. The per-hour email ceiling, the per-IP limit and the email text ("if you didn't ask for this, ignore it") mitigate the risk. What would close it for good is asking for the password on the confirmation screen, or binding activation to the device that registered, and neither is implemented.
2. Timing isn't identical across branches. The Argon2id hash at sign-up dominates and runs in all of them, and sending leaves the request, but the new-email branch still writes the account and the token. That was tested only with a ratio between medians (0.4 to 2.5) at sign-up, not at resend or confirmation.
3. ~~Pending accounts don't expire~~ Solved: a sweep deletes pending accounts older than `Auth:PendingAccountDays` (7 by default) and frees the email. The details and limits are in [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md).
4. The per-address email ceiling is per process and in memory (50 thousand addresses; above that, new addresses stop being counted). With N Identity replicas the effective ceiling is N times higher, and restarting the service resets the counter.
5. A message can get lost. The queue lives in memory, so if the process dies with emails in the queue they're lost and the user has to ask for a resend. After the three attempts, the email is dropped with a warning and the `failed` metric.
6. Real deliverability wasn't proven, only delivery over SMTP to a test server and to Mailpit. With a real provider you still need SPF, DKIM, DMARC, rejection and bounce handling, and a check that the provider accepts `StartTls`.
7. Confirmation consumes the token before it activates the account. If the process dies between the two writes, the token is spent and the account stays pending, so the user asks for a new link. It fails to the safe side.
8. The per-IP limit and the per-address ceiling can be used to deny resend for someone else's address, by exhausting its ceiling for one hour. The cost to the victim is asking again later.
9. Whoever controls the inbox controls the account. There's no second channel, and the link is the only proof of ownership.
10. The `localhost` link isn't proven over HTTPS. In production `Auth:ConsoleUrl` must be `https`, but validation only requires http or https.
11. ~~There's no password recovery~~ Solved with the same token mechanism, in a separate collection, and a reset signs out every session. See [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md).

## 6. Password hashing: Argon2id with a pepper, and the move off PBKDF2

This section shows how Identity stores passwords today, how an old account migrates on its own at the next login, and how you rotate the pepper without resetting anyone.

### Why change if PBKDF2 already met the bar

PBKDF2-SHA256 at 600 thousand iterations already met the OWASP Password Storage Cheat Sheet recommendation for PBKDF2, so this change doesn't fix a flaw. The value is the migration path: the new format records the algorithm, version, parameters and pepper key inside the hash itself, which means any future adjustment (more memory, another key, another scheme) happens at login, one account at a time, with no mass reset. On top of that, Argon2id is memory-hard, which makes a GPU attack more expensive in a way PBKDF2 can't.

### What exists

- The format is `argon2id$v=1$m=65536,t=3,p=4$k=p1$<salt>$<hash>`. `v` is the scheme version (only 1 exists today: Argon2id over the HMAC of the password), `m`, `t` and `p` are memory in KiB, passes and lanes, `k` is the pepper key id, and the salt (16 bytes) and hash (32 bytes) are base64. The code lives in `src/Services/Identity/Lab.Identity/Passwords.cs` (`PasswordHasher`).
- The library is `Konscious.Security.Cryptography.Argon2` 1.3.1, pinned in `Directory.Packages.props`, and a test checks the implementation against the RFC 9106 test vector.
- The pepper is applied before Argon2id: the password goes through HMAC-SHA256 with a secret key picked by id. The key comes from configuration (`PasswordHashing:Pepper:Keys:N:Id` and `:Secret`, base64 of at least 32 bytes; in compose, `PASSWORD_PEPPER` and `PASSWORD_PEPPER_KEY_ID`), never from code, and it never reaches a log or an error message. The current key is `PasswordHashing:Pepper:CurrentKeyId` or, when that's empty, the first one in the list.
- The default parameters in code are 64 MiB, 3 passes and 4 lanes (`PasswordHashing:Argon2:MemoryKiB`, `Iterations` and `Parallelism`). Outside Development, the service won't start below 19456 KiB and 2 passes, the OWASP minimum for Argon2id. The VPS compose file uses exactly that minimum (19 MiB, 2 passes, 1 lane), because the Identity container has 256 MB and every login in flight reserves the hash's full memory.
- Startup fails closed. Outside Development, Identity refuses to start without the current pepper key, or with a short key, invalid base64 or a duplicate id. In Development with no pepper configured, it generates an ephemeral one, so the passwords registered there stop working when the process restarts.
- Verification accepts the old PBKDF2 format (`pbkdf2-sha256$<iterations>$<salt>$<hash>`, no pepper) and every supported Argon2id version, with any pepper key still in the list. A malformed hash, an unknown version, parameters out of bounds (say, 1 GiB written into the database), a key that left the list or invalid base64 never verifies and never throws. The comparison runs in constant time.
- Rehashing is transparent. After a complete login (password and, when enabled, TOTP), a hash that is PBKDF2 or uses another version, other parameters or another key is redone with the current parameters and key. The new hash rides the same `ICustomerStore.SaveAsync` the login already made to reset the failure counter. Keep in mind that Identity isn't event sourced: the customer is a Mongo document (`MongoCustomerStore`), so that's its normal write path, and no side-channel write was added. The log records only the source scheme (`pbkdf2-sha256` or `argon2id`), never the password, the hash or the email.
- To rotate the pepper, make the new key current and keep the old one in the list (`PASSWORD_PEPPER_PREVIOUS` and `PASSWORD_PEPPER_PREVIOUS_KEY_ID` in compose). Each login moves the account to the new key, and the old one can leave the list once nobody depends on it. Anyone who hasn't signed in by then is left with a hash that no longer verifies.
- Login timing protection keeps the same design. `DummyHash` is now an Argon2id hash with the current parameters and key, built when the service is constructed, and the unknown-email and pending-account branches verify the password against it. So an unknown email pays for the same Argon2id as a migrated account.

### What is guaranteed (proven by tests)

The tests live in `tests/Unit/Lab.Identity.Tests/PasswordHashingTests.cs` and `tests/Integration/Lab.Identity.IntegrationTests/PasswordHashingConfigurationTests.cs`, and they prove that:

- the implementation matches the RFC 9106 vector, and a new hash is Argon2id with a version, parameters, a key id and its own salt;
- a customer with a PBKDF2 hash signs in and comes out with an Argon2id hash that then verifies as current, while a wrong password leaves the old hash untouched;
- raising the parameters makes the next good login redo the hash, but a login missing the required TOTP code redoes nothing;
- a wrong pepper under the same id doesn't verify, and rotation keeps the old hash valid while the old key is listed, moves it to the new key at login, and fails once the old key is gone;
- 24 malformed formats (unknown version, parameters out of bounds, unknown or empty key, invalid base64, too many or too few parts, absurd PBKDF2 iteration counts) fail without throwing, and tampering with a parameter or the stored hash fails too;
- outside Development (Production and Staging), the service won't start without a pepper, with the current key missing, with a short key or invalid base64, or with parameters below the OWASP minimum, and the error message never carries the key value;
- over the API, a new account is stored as Argon2id with the configured key and can sign in;
- the login timing test (section 2) and the sign-up timing test (section 5) still pass with the same bands, 0.7 to 1.4 and 0.4 to 2.5. In the integration tests only the Argon2id cost changes, and only through configuration (19456 KiB, 2 passes, 1 lane, the OWASP minimum), with a test pepper generated at random on every run.

### What is NOT guaranteed

1. While accounts with a PBKDF2 hash remain, a wrong password on one of them doesn't cost the same as an unknown email, which pays for Argon2id. On a development machine, over a few isolated runs, we measured about 300 ms for Argon2id with the default parameters and about 140 ms for PBKDF2 at 600 thousand iterations. Whoever measures that gap learns that the address has an old account that hasn't signed in since the switch. The channel closes on its own as accounts migrate, and no timing test covers this case.
2. Accounts that never sign in keep PBKDF2 forever. There's no batch migration, which would need the plaintext password, and no deadline that forces a reset.
3. Removing a pepper key locks out whoever hasn't migrated, and losing a key's value locks out everyone who depends on it. Password recovery ([RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md)) gives those accounts their access back, because it writes a new hash with the current key, but the owner has to ask for the reset.
4. The pepper sits in a process environment variable, not in an HSM or a vault with remote HMAC. Anyone who can read both the container environment and the database has everything for an offline attack.
5. Concurrent logins add up in memory: with the 64 MiB default, ten logins at once reserve about 640 MiB. The per-IP limit helps, but the process has no cap on concurrent hashes.
6. Two concurrent logins of the same outdated account can rehash twice. `ReplaceOne` doesn't check a version, so the last write wins, and both hashes are valid for the same password.
7. The cost on the VPS (0.75 of a core) wasn't measured. The 300 ms above comes from a development machine.

## Investigation of the login timing test

The test `An_unknown_email_costs_about_as_much_as_a_wrong_password` failed three times in CI and passed on repeat, once below the band (ratio 0.37) and twice above it (3.12 and 2.85). So we investigated whether there was a real leak.

- The code is symmetric. An unknown email, a pending account and a wrong password on an active account each do exactly one PBKDF2 verification with 600 thousand iterations. The `DummyHash` comes from `Passwords.Hash` with the same parameters as the real hashes, so the verification doesn't exit early. For a new email, nothing beyond one in-memory entry in `UnknownLoginTracker` is created as a lockout record.
- We measured 60 interleaved pairs on an 8 core machine. The medians of unknown against wrong password were, with the machine idle, 92.3 against 91.9 ms, 92.2 against 91.6 and 94.8 against 94.2 (ratio 1.00 to 1.01); with 8 CPU loops, 108.4 against 107.1 (1.01); and with 16 loops, 300.7 against 287.6 and 296.0 against 291.6 (1.05 and 1.02). The minimum of the two series is equal (ratio 0.99 to 1.03) in every scenario, which means there's no systematic difference.
- The probable cause of the failure is the test itself (inferred, not reproduced in CI). It timed a block of 7 unknown calls and then a block of 7 wrong password calls, each block about 0.6 s. On a shared runner, with other test projects running in parallel, CPU contention that lasts longer than one block inflates all 7 samples of that block, and the minimum doesn't escape. So the noise fell on one side only.
- The fix adds a warm-up of 6 discarded rounds and 25 measured rounds, with the three series (unknown, wrong password, pending) interleaved and the order rotated every round, and it compares the median of each series with a ratio between 0.7 and 1.4. The band came from the data: observed ratios were between 0.99 and 1.05, and omitting the hash in the unknown branch drives the ratio to about 0.01, far outside the band. The test now covers the pending branch as well.
- At the time of this investigation the hash was PBKDF2, and the numbers above are for it. After the switch to Argon2id (section 6), the three branches still do exactly one verification with the current parameters, and the test stayed as it was.
- On 2026-12-15 CI failed again, this time in two timing tests in the same run: the login test gave a ratio of 1.46 (band 0.7 to 1.4) and the password reset request test gave 0.21 (band 0.4 to 2.5). No branch became asymmetric in the code. The three login branches still do one Argon2id verification each, now through the same hashing gate, and locally a reset request takes about 0.2 ms for a known and an unknown address alike. What changed was the neighbourhood: the project gained classes that run in parallel with these tests and burn Argon2id on every core, such as the 24 login burst of the hashing gate test, and on a runner with few cores a measurement of fractions of a millisecond does not survive that contention. This is the probable cause, inferred and not reproduced in CI. The three timing ratio tests (login, sign-up and reset request) moved unchanged to `TimingParityTests.cs`, in a collection with `DisableParallelization`, which xUnit runs alone after every parallel test. The bands are the same. On the next CI run the sign-up test gave a ratio of 0.398, just under 0.4. The collection only isolates tests inside their own project, and `dotnet test` on the solution runs several test projects at once, in separate processes that compete for the same CPU. So the three tests got the `TimingParity` category: they leave the solution run and run in a CI step of their own, with the machine free, and in `make test-timing`, which `make test` calls at the end.

## Summary of what still needs an owner decision

1. ~~Enable the shared list on services without Mongo~~ Done in Compose (Transfers, Ledger and checkout). What's left is deciding whether to use another store (Redis) if Mongo isn't acceptable as a dependency for those services.
2. ~~Reduce `AUTH_SESSION_MINUTES` and introduce a refresh token~~ Done (section 4): a 5-minute access token and an 8-hour rotating refresh token. What's left is the tolerance window for a lost response, the reuse alert and the BFF with an `HttpOnly` cookie.
3. ~~Email confirmation at sign-up~~ Done (section 5). Cleanup of pending accounts and password recovery are done too ([RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md)). What's left is pre-hijacking through repeated sign-up and a real SMTP provider with SPF and DKIM.
4. Lockout per (account, IP) or CAPTCHA against denial of access to an account.
5. A distributed limiter, if Identity starts running more than one replica.
6. A deadline for accounts that still have a PBKDF2 hash (section 6): password recovery exists now, so what's left is deciding the deadline and the notice that force a reset after N months, and keeping the pepper in a vault with remote HMAC would take the secret out of the process environment.
