# Authentication and authorization

This page shows how a customer gets into the platform and what they can do once they're in: the Identity service endpoints, how passwords and the second factor are checked, how long each token lives, how the browser signs in through the BFF, and who can call each route.

> **Map of the authentication and security documents** (read in this order)
>
> | Document | Answers | In one line |
> |---|---|---|
> | [AUTENTICACAO.md](AUTENTICACAO.md) | What the Identity service offers | Endpoints, password, lockout, TOTP, token, refresh token |
> | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | How the back end resists attacks | Logout, revocation, rate limit, rotating refresh, e-mail confirmation |
> | [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md) | How someone who forgot the password gets back in | Single-use token, sessions signed out, pending account cleanup |
> | [BFF.md](BFF.md) | Where the browser keeps the token | Nowhere: HttpOnly cookie, tokens on the server |
> | [SEGURANCA-WEB.md](SEGURANCA-WEB.md) | What the front-end audit found | SPA findings, CSRF, CSP, what is proven and what is not |
> | [MULTITENANCY.md](MULTITENANCY.md) | Who can see what across banks | Tenant in the token, roles, Keycloak |
>
> English summary: [en/AUTH-AND-SECURITY.md](en/AUTH-AND-SECURITY.md).


## What exists

The Identity service runs on port 5088 and covers the whole account lifecycle:

- `POST /customers` registers a pending account and sends the confirmation email. It always answers with the same 202, whether the email is new, pending or already taken, and the id only comes back at login.
- `POST /customers/confirm` activates the account with the token from the email, and `POST /customers/confirmation` resends that email, again with the same 202 for any address.
- `POST /sessions` logs you in and returns a 5-minute access token plus an 8-hour refresh token. `POST /sessions/refresh` exchanges the refresh token for a new pair.
- `DELETE /sessions/current` ends the session: it revokes the access token and, if the body carries the refresh token, that token's family too.
- `GET /me` shows the profile, and `POST /me/totp` with `POST /me/totp/confirm` turn on the second factor.
- `POST /customers/password-reset` asks for a password reset link, with the same 202 for any address, and `POST /customers/password-reset/confirm` stores the new password with the token from the email and signs out every session of the account. The flow, the pending account cleanup and the security reasoning are in [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md).

Passwords go through HMAC-SHA256 with a secret pepper and then Argon2id (64 MiB, 3 passes and 4 lanes by default) with a unique salt per password, comparison runs in constant time, and the minimum length is 12 characters. The hash records the algorithm, version, parameters and pepper key id, so an older hash, including the PBKDF2-SHA256 at 600 thousand iterations used before, is redone on its own at the next login. The password itself is never stored or logged. Section 6 of `docs/SEGURANCA-IDENTIDADE.md` has the details.

After 5 wrong passwords the account locks for 15 minutes, and during that time even the right password is refused. A nonexistent email and a wrong password return exactly the same response, and a login with a nonexistent email takes as long as a real check, so the response never tells you which addresses have an account.

The second factor is TOTP as defined in RFC 6238: 6 digits, 30-second windows, and one step of tolerance before and after. A code that was already used doesn't work again. The tests use the RFC's own reference vectors, and the smoke test confirms a code computed in Node and validated in .NET.

By default the access token is a JWT signed with HMAC-SHA256. Once you configure an ES256 key ring, Identity signs with the active private key, publishes the public keys at `GET /.well-known/jwks.json`, and the other services validate against that JWKS with a cache that refetches when an unknown `kid` shows up. The setup, zero-downtime rotation and tests are in [ROTACAO-DE-CHAVES-JWT.md](ROTACAO-DE-CHAVES-JWT.md). In either mode the service checks the issuer, audience and lifetime, allows 30 seconds of clock skew, and accepts only the expected algorithm. The claims are `sub` (the customer id) and `role`.

Both lifetimes are configurable. The access token lasts `Auth:SessionMinutes` (default 5, accepts 1 to 1440; `AUTH_SESSION_MINUTES` in the compose file). The refresh token lasts `Auth:RefreshHours` counted from login (default 8, accepts 1 to 720; `AUTH_REFRESH_HOURS`), and rotating the token does not extend that deadline.

The refresh token is opaque: 256 bits from a cryptographic generator, in base64url. The server stores only its SHA-256, along with the family (one per login), the customer, the tenant, the issue time, the expiry, when it was used, and the token that replaced it. Each exchange in `POST /sessions/refresh` returns a new access token and refresh token and marks the old one as used in a single atomic operation (in Mongo, `findOneAndUpdate`; in memory, compare-and-swap), which means two simultaneous exchanges with the same token can never both win. Presenting a token that was already used counts as reuse: the whole family is deleted and the response is the same 401 as for an invalid token. Whether the token is unknown, expired, reused, or belongs to a blocked or removed customer, you always get the same 401 `identity.invalid_refresh_token`. Details and limits are in `docs/SEGURANCA-IDENTIDADE.md`.

![Login, 5-minute access token, rotating refresh and the BFF session](imagens/diagramas/auth-session.png)

*Figure: login, refresh with reuse detection, BFF cookie and CSRF.*

## Email confirmation

Every account starts out **pending** and only becomes active when the owner of the address opens the link sent by email. The full guarantees and limits are in `docs/SEGURANCA-IDENTIDADE.md`, section 5.

The confirmation token is opaque, 256 bits from a cryptographic generator, in base64url. Only its SHA-256 is stored (Mongo, `email_confirmations` collection, with a TTL index). It's single use, thanks to an atomic exchange, and valid for `Auth:EmailConfirmationHours` (default 24, accepts 1 to 168; `AUTH_EMAIL_CONFIRMATION_HOURS` in the compose file). The recomputed hash is compared with the stored one in constant time.

The link looks like `{Auth:ConsoleUrl}/#/confirm-email?token=...`. The token sits in the URL fragment, which the browser never sends to a server or proxy. The console reads the fragment, removes the token from the address bar and calls `POST /customers/confirm`.

The responses don't leak anything:

- An invalid, expired or already used token returns the same `400 identity.invalid_confirmation_token`.
- Logging in to a pending account returns the same response as a nonexistent email (`401 identity.invalid_credentials`), including the lockout after 5 failures.
- If the address already has an account, signup returns the same 202 and the owner gets a "you already have an account" email, with no activation link and no change to the account.

Resending goes through `POST /customers/confirmation`, with its own limits: `RateLimit:Resend`, default 3 per 60 s per IP address, and `RateLimit:Confirm`, default 10 per 60 s, for the confirmation. On top of that there's a cap of `Auth:EmailMaxPerHour` emails per address per hour (default 5), counted for addresses that exist and for those that don't.

The email provider comes from `Email:Provider`, which is required and has no default. The options are `smtp` (`Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password`, `Email:From`, with credentials only through environment variables) or `fake`. The `fake` provider keeps messages in memory, refuses to start in Production, and only opens `GET /dev/outbox?to=` with `Email:DevOutbox=true` outside Production. In the compose file the default is `smtp` pointing at Mailpit (`make up-bff` starts it; the inbox is at `http://localhost:8025`), and the seed, demo, load and smoke scripts read the token from the Mailpit API (`MAILPIT_URL`).

![Email confirmation](imagens/diagramas/email-confirmation.png)

*Figure: Pending signup, single-use token and confirmation.*

## How the browser signs in: the BFF

The web console doesn't talk to Identity and doesn't store any token. Instead, it calls `POST /bff/session` on the BFF (port 5094, same origin as the console). The BFF logs in to Identity, stores the access token and the refresh token encrypted on the server, and hands the browser only the profile and an `HttpOnly` cookie with an opaque id.

On later calls (`/api/{service}/...`), the BFF sets the `Authorization: Bearer` header, renews the access token when fewer than 30 seconds are left, and retries once a call that got a 401. If Identity rejects the refresh token, the session is deleted and the console receives 401 `session.expired`. The services keep receiving the same JWT as before; what changed is who holds it. Non-browser clients (smoke tests, scripts) keep calling `/sessions` directly. See [BFF.md](BFF.md) for the details.

## Who can do what

| Route | Requires |
|---|---|
| `/accounts/**` | customer token, and the account must belong to them |
| `POST /transfers` | token, and the source account must belong to them |
| `GET /transfers/{id}` | token |
| `POST /orders`, `GET /orders/{id}`, `DELETE /customers/{id}/personal-data` | token, and the order's customer must be the token's customer |
| `/admin/**` | `X-Admin-Key` |
| `/tenant-admin/**` | a token with the `admin` role and a `tenant` claim; the answer is always about the token's tenant |
| `PUT /stock/{sku}` | a staff token (`operator` or `admin`); a customer gets 403 |
| `GET /stock/{sku}`, `GET /payments/{orderId}`, `GET /invoices/{orderId}`, `GET /notifications/{orderId}`, `GET /flags/{orderId}` | token |
| `POST /webhooks/bank` and `/webhooks/bank/{provider}` | the bank's or the provider's signature, checked in the handler |
| `/health`, `/health/ready`, `/openapi/v1.json`, `/.well-known/jwks.json`, the bank list (`GET /banks`), signup (`POST /customers`), confirmation (`POST /customers/confirm`) and its resend (`POST /customers/confirmation`), password reset (`POST /customers/password-reset` and `/customers/password-reset/confirm`), login (`POST /sessions`) and refresh (`POST /sessions/refresh`) | nothing |
| `GET` and `DELETE /dev/outbox` | nothing, but they only exist outside Production and with `Email:DevOutbox=true` |
| any new route that doesn't say what it requires | token, through the fallback policy |

Account ownership comes from the aggregate itself (`HolderId`), so there's no permissions table to keep in sync. Trying to open an account for another holder returns 403.

The transfer saga talks to Accounts with a short-lived token (5 minutes) carrying the `service` role, never with the customer's identity. Before it starts the saga, though, Transfers checks that the customer owns the source account by calling Accounts with the customer's own token.

### Deny by default

When the signing key is set, `AddLabAuth` registers `RequireAuthenticatedUser` as the `FallbackPolicy`. That way a route that forgot to ask for a policy stays closed and answers 401 without a token. Only what is marked `AllowAnonymous` is open: the health checks, the OpenAPI contract, JWKS, Identity's public routes, the signed webhooks, the BFF routes (which resolve their own cookie and forward the token), the two `/admin` routes (which check `X-Admin-Key`) and AgentTools' `POST /mcp` (which validates the agent token and audits every refusal). A path that matches no route still answers 404, and a method the route does not serve still answers 405 with the `Allow` header. Neither runs a handler, and they're let through for two reasons: HTTP correctness, because those are the true answers, and the contract fuzzer, whose unsupported methods check expects the 405. This isn't a defense. It's the opposite: letting them through is what lets a scanner tell an existing path from a missing one, which a 401 for everything would hide. Revealing the paths costs little here, and how little depends on the host. Each of the eleven hosts built on `Lab.Web` already publishes an anonymous OpenAPI document that lists its API routes, so a scanner learns nothing new about those. That document leaves out the health probes and the routes marked `ExcludeFromDescription`, which are the Ledger's two bank webhooks, Identity's JWKS and dev outbox, and the BFF proxy `/api/{service}/{**path}`, and AgentTools publishes no document at all. For those routes, and for AgentTools' `POST /agent-tokens` and `GET /agent-audit`, the difference between a 401 and a 404 is exactly what tells a scanner the path exists. The lab accepts that because none of them counts on its path being unknown: each one is public on purpose, exists only outside Production, or is guarded by a credential of its own.

A host with no authentication configured (`Auth:SigningKey`, `Auth:Authority`, `Auth:JwksUrl` or `Auth:Es256:Keys`) fails closed. The same policies stay in place over a scheme that authenticates nobody, so every route that isn't anonymous answers 401, with or without a token, and the service says so once in its log at startup. Missing configuration used to swap the policies for ones that admitted any caller, which left even a `RequireStaff` route open. Running open is now something you have to ask for: the `Development` environment or, in a test host, `Auth:OpenWhenUnconfigured=true`, and neither one weakens a host that has authentication configured. Whether the host is in Development is up to its own `IHostEnvironment`, which it resolves from the `ASPNETCORE_ENVIRONMENT` and `DOTNET_ENVIRONMENT` variables and from `--environment`. A configuration key alone isn't enough, because an unprefixed `ENVIRONMENT` variable, a settings file or any other source can put Development under one of those keys while the host is in Production, and that host keeps answering 401. The three keys, `ASPNETCORE_ENVIRONMENT`, `DOTNET_ENVIRONMENT` and `environment`, can only take Development away: if the host is in Development and one of them names anything else, it doesn't run open. That means a variable that says Development doesn't open a host started with `--environment Production`. The lab refuses callers, rather than refusing to start, because of the BFF, which runs in production without the signing key on purpose: it authenticates with its session cookie, neither validates nor issues tokens, and has to keep starting to serve its anonymous routes. Identity and AgentTools are unchanged and still don't start without the key.

`tests/Architecture/Lab.ArchitectureTests/EndpointAuthorizationRules.cs` boots each host with authentication on, walks its `EndpointDataSource` and fails when a route has no authorization metadata, when an anonymous route is missing from the reviewed `ReviewedAnonymous` list (each entry carries its reason), and when a list entry no longer matches an anonymous route. It covers the twelve hosts built on `Lab.Web` or `Lab.Auth`: Accounts, Ledger, AgentTools, Identity, Transfers, the six checkout services and the BFF. The simulators and the gateway (FakeBank, FakeServiceBus, AlertSink, LegacyMonolith, Movements and Gateway) don't use that stack and stay out of scope. The same test boots ten of those hosts with no authentication, outside Development, and requires the fallback policy and the three named policies to keep refusing an anonymous caller; for the other two, Identity and AgentTools, it checks that they don't start. It also scans the files that deploy, build or start the lab, which are everything under `infra/`, `deploy/`, `.github/` and `scripts/`, plus `.env.example`, the `Makefile`, `docker-bake.hcl` and every `Dockerfile` and `appsettings*.json` under `src/`. It fails if one of them names `Auth:OpenWhenUnconfigured` or sets the environment to Development, whether that's a variable on one line, a manifest's `name` and `value` on two lines, an `--environment` argument or an `environment` key. The only files allowed to name Development are the `launchSettings.json` of Accounts and Ledger, and the test fails when a third one shows up. The behaviour itself is in `tests/Unit/Lab.BuildingBlocks.Tests/DenyByDefaultTests.cs`, and the whole browser path is in `tests/Integration/Lab.Bff.IntegrationTests/StaffOnlyWriteTests.cs`: a real customer signs in through the BFF, tries `PUT /api/inventory/stock/x` and gets 403 from Inventory itself, which writes nothing. The same test shows that a service token also gets 403 and that only a staff token writes.

## Configuration

The signing key lives in `AUTH_SIGNING_KEY` in `.env` and must be at least 32 bytes (`openssl rand -base64 48`). Without it the compose file refuses to start, and so does Identity. A service without the key isn't open: outside Development it answers 401 on every route that isn't anonymous, as the "Deny by default" section describes. For a one-off local run without a key, use Development (`ASPNETCORE_ENVIRONMENT=Development`, which the `launchSettings.json` of Accounts and Ledger already set). To turn on ES256, generate a key with `make jwt-key`, put the output in `AUTH_ES256_KEYS` and point `AUTH_JWKS_URL` at Identity's JWKS, always both together, as [ROTACAO-DE-CHAVES-JWT.md](ROTACAO-DE-CHAVES-JWT.md) explains.

The password pepper lives in `PASSWORD_PEPPER` (base64 of at least 32 bytes, `make key`), with its id in `PASSWORD_PEPPER_KEY_ID` (default `p1`). Outside Development, Identity won't start without it. Guard that value as carefully as the signing key, because without it no password verifies. You can tune the Argon2id cost with `PASSWORD_ARGON2_MEMORY_KIB`, `PASSWORD_ARGON2_ITERATIONS` and `PASSWORD_ARGON2_PARALLELISM`, and outside Development the service refuses anything below 19456 KiB and 2 passes.

## Known limits

- Without ES256 the key is symmetric and shared, which means whoever validates a token could also sign one. With ES256 on, customer tokens come from Identity's private key, but service tokens are still HS256 with the shared key, so whoever holds it can still mint a `service` token and, on the Ledger, an operator token too, which `Lab.AgentTools` uses to read. See [ROTACAO-DE-CHAVES-JWT.md](ROTACAO-DE-CHAVES-JWT.md).
- Revocation exists per access token (logout) and per refresh token family, but the revocation list only reaches the services that share it. A logout with only the bearer can't find the refresh token's family, which stays alive until `Auth:RefreshHours` or until someone presents the token. See `docs/SEGURANCA-IDENTIDADE.md`.
- Besides the per-account lockout, Identity has a per-IP rate limit, but there's no CAPTCHA. See `docs/SEGURANCA-IDENTIDADE.md`.
- The checkout reads (stock, payment, invoice, notification and antifraud) require a token, but they don't check that the order belongs to the caller: any signed-in customer who knows an order id can read what those services keep about it, including the email in the notification. Closing that is work for the per-operation isolation matrix.
- The 404 and the 405 get past the fallback policy because the handler lets through every request that reached no endpoint. Today the eleven hosts on the shared web stack run these after the authorization middleware, in this order: the middleware that binds the idempotency scope to the caller's tenant and subject, the rate limit (ASP.NET's and, with `RateLimit:Distributed:Enabled`, the distributed one in Redis), the tenant quota and the write capacity. Accounts adds the seed clock (`UseSeedClock`), which only exists with `Seed:ClockEnabled`, and AgentTools has none. Each one either passes the request on or refuses it (429, 503 and, for the seed clock, 400), and none serves content on its own, such as static files, a `Map` branch, `UseHealthChecks` or the Prometheus middleware. If someone adds one of those there, it's open, and the architecture test won't notice, because it only walks the routes in `EndpointDataSource`.
- In a host that refuses because nothing is configured, the checks the handlers make on their own (ownership, tenant, staff role) still read a missing key as "open". That opens nothing today, because no request gets past the policy to reach them, but the guarantee lives in the policy, not in those checks.
- `Auth:OpenWhenUnconfigured=true` and the `Development` environment open a host without a key wherever someone sets them. The architecture test fails if one of the files it scans sets either one, but the scan reads text: it doesn't see a value that arrives indirectly, through a ConfigMap, a secret or a variable with another name, and nothing stops someone from setting them straight in a machine's environment.
- A keyless host runs open only when its own `IHostEnvironment` is Development and no environment key names anything else. A key alone never opens the host and a disagreement only closes it, so a machine that exports `ASPNETCORE_ENVIRONMENT` with another value makes the keyless test hosts answer 401. What the code can't stop is a host that really starts in Development without a key, for example because the platform set `DOTNET_ENVIRONMENT=Development`: it runs open, and within what the repository controls, the deployment file scan is what rules that out.
- The console has no sign-in path for staff. The BFF only signs in through Identity, which only issues customer tokens, so in a session the console created `PUT /stock/{sku}` answers 403, and the order and stock screens say that restocking is a staff task. Today a staff session only exists when someone writes it straight into the BFF's session store, as the e2e helper `seedStaffSession` (`clients/web/e2e/bff.ts`) does, and that takes both the signing key and the session key. Outside the console, an `operator` or `admin` token comes from Keycloak (`Auth:Authority`) or is signed with the shared key by the tooling (the smoke, `scripts/demo.sh` and the e2e `restockAsStaff`) and goes straight to the service.
- Password recovery works through the API, but the web console doesn't have the screen that opens the link from the email yet. [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md) lists what else is not proven.
- Pending accounts that never confirm are deleted after `Auth:PendingAccountDays` (7 by default), which frees the email. Until then the email stays reserved, and the next signup replaces the pending account's password.
