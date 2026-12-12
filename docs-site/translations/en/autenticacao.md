# Authentication and authorization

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


## What exists

- **Identity service** (port 5088): `POST /customers` registers a pending account and sends the confirmation email (it responds with the same 202 for a new, pending or already existing email; the id comes with the login), `POST /customers/confirm` activates the account with the token from the email, `POST /customers/confirmation` resends the email (same 202 for any address), `POST /sessions` logs in and returns a 5-minute access token plus an 8-hour refresh token, `POST /sessions/refresh` exchanges the refresh token for a new pair, `DELETE /sessions/current` ends the session (revokes the access token and, if the body carries the refresh token, its family), `GET /me` shows the profile, `POST /me/totp` and `POST /me/totp/confirm` enable the second factor.
- **Passwords:** PBKDF2-SHA256 with 600 thousand iterations and a unique salt per password, constant-time comparison, minimum of 12 characters. The password is never stored or logged.
- **Lockout:** 5 wrong passwords lock the account for 15 minutes, even for the right password. A nonexistent email and a wrong password return exactly the same response, and logging in with a nonexistent email takes the same time as a real verification.
- **Second factor (TOTP, RFC 6238):** 6 digits, 30-second windows, accepts one step before and one after. A code that was already used is not valid again. The tests use the RFC reference vectors and the smoke test confirms a code computed in Node and validated in .NET.
- **Token:** JWT signed with HMAC-SHA256, with issuer, audience and lifetime verified, a 30-second clock skew tolerance, and only the expected algorithm accepted. The claims are `sub` (the customer id) and `role`.
- **Lifetime:** the access token lasts `Auth:SessionMinutes` (default 5, accepts 1 to 1440; `AUTH_SESSION_MINUTES` in the compose file). The refresh token lasts `Auth:RefreshHours` counted from login (default 8, accepts 1 to 720; `AUTH_REFRESH_HOURS`), and rotating the token does not extend this deadline.
- **Refresh token:** opaque, 256 bits from a cryptographic generator, in base64url. The server stores only the SHA-256, together with the family (one per login), the customer, the tenant, the issue time, the expiry, when it was used and the token that replaced it. Each exchange in `POST /sessions/refresh` returns a new access token and refresh token and marks the old one as used in a single atomic operation (in Mongo, `findOneAndUpdate`; in memory, compare-and-swap), so two simultaneous exchanges with the same token never both win. Presenting an already-used token is reuse: the whole family is deleted and the response is the same 401 as for an invalid token. An unknown, expired, reused token, or one from a blocked or removed customer: always the same 401 `identity.invalid_refresh_token`. Details and limits in `docs/SEGURANCA-IDENTIDADE.md`.

![Login, 5-minute access token, rotating refresh and the BFF session](imagens/diagramas/auth-session.png)

*Figure: login, refresh with reuse detection, BFF cookie and CSRF.*

## Email confirmation

An account is born **pending** and only becomes active when the owner of the address opens the link sent by email. Details, guarantees and limits in `docs/SEGURANCA-IDENTIDADE.md`, section 5.

- **Token:** opaque, 256 bits from a cryptographic generator, base64url. Only the SHA-256 is stored (Mongo, `email_confirmations` collection, with a TTL index), single use (atomic exchange) and with a deadline of `Auth:EmailConfirmationHours` (default 24, accepts 1 to 168; `AUTH_EMAIL_CONFIRMATION_HOURS` in the compose file). The recomputed hash is compared with the stored one in constant time.
- **Link:** `{Auth:ConsoleUrl}/#/confirm-email?token=...`. The token lives in the URL fragment, which the browser never sends to a server or proxy; the console reads the fragment, removes it from the address bar and calls `POST /customers/confirm`.
- **Single response:** an invalid, expired or already used token returns the same `400 identity.invalid_confirmation_token`. Logging in to a pending account returns the same response as a nonexistent email (`401 identity.invalid_credentials`), including the lockout after 5 failures.
- **Address that already has an account:** signup returns the same 202 and the owner receives a "you already have an account" email, with no activation link and no change to the account.
- **Resend and limits:** `POST /customers/confirmation` (`RateLimit:Resend`, default 3 per 60 s per IP address; `RateLimit:Confirm`, default 10 per 60 s, for the confirmation) and a cap of `Auth:EmailMaxPerHour` emails per address per hour (default 5), counted for addresses that exist or not.
- **Email providers** (`Email:Provider`, required, no default value): `smtp` (`Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password`, `Email:From`; credentials only through environment variables) or `fake`. The `fake` provider keeps messages in memory, refuses to start in Production and only opens `GET /dev/outbox?to=` with `Email:DevOutbox=true` outside Production. In the compose file the default is `smtp` to Mailpit (`make up-bff` starts it; inbox at `http://localhost:8025`). The seed, demo, load and smoke scripts read the token from the Mailpit API (`MAILPIT_URL`).

![Email confirmation](imagens/diagramas/email-confirmation.png)

*Figure: Pending signup, single-use token and confirmation.*

## How the browser signs in: the BFF

The web console does not talk to Identity and does not store a token. It calls `POST /bff/session` on the BFF (port 5094, same origin as the console), which logs in to Identity, stores the access token and the refresh token encrypted on the server and returns only the profile plus an `HttpOnly` cookie with an opaque id. On later calls (`/api/{service}/...`), the BFF sets the `Authorization: Bearer`, renews the access token when fewer than 30 seconds remain and retries once the call that got a 401. If Identity rejects the refresh token, the session is deleted and the console receives 401 `session.expired`. The services keep receiving the same JWT as before; what changed is who holds it. Non-browser clients (smoke tests, scripts) keep using `/sessions` directly. See [BFF.md](BFF.md).

## Who can do what

| Route | Requires |
|---|---|
| `/accounts/**` | customer token, and the account must belong to them |
| `POST /transfers` | token, and the source account must belong to them |
| `GET /transfers/{id}` | token |
| `POST /orders`, `GET /orders/{id}`, `DELETE /customers/{id}/personal-data` | token, and the order's customer must be the token's customer |
| `/admin/**` | `X-Admin-Key` |
| `/health`, `/openapi/v1.json`, signup and login | nothing |

Account ownership comes from the aggregate itself (`HolderId`), so there is no permissions table to keep in sync. Opening an account for another holder is 403.

The transfer saga talks to Accounts with a short-lived token (5 minutes) with the `service` role, never with the customer's identity. Transfers checks ownership of the source account by calling Accounts with the customer's own token before starting the saga.

## Configuration

`AUTH_SIGNING_KEY` in `.env`, with at least 32 bytes (`openssl rand -base64 48`). The compose file refuses to start without it, and so does Identity. Without the key, a service runs without enforcement, which is only suitable for tests and a standalone local run.

## Known limits

- The key is symmetric and shared: whoever validates could also sign. The next step is ES256 with a JWKS endpoint.
- There is revocation per access token (logout) and per refresh token family, with the reach of the revocation list limited to those who share it. A logout with only the bearer does not find the refresh token's family: it lives until `Auth:RefreshHours` or until someone presents the token. See `docs/SEGURANCA-IDENTIDADE.md`.
- Besides the per-account lockout there is a per-IP rate limit in Identity; there is no CAPTCHA. See `docs/SEGURANCA-IDENTIDADE.md`.
- The read-only checkout services (inventory, payments, invoices, notifications, antifraud) remain open: they are internal and should not be exposed outside a private network.
- There is no password recovery.
- Pending accounts that never confirm stay in the database (there is no cleanup), and their email stays reserved until the owner signs up again (the next signup replaces the pending account's password).
