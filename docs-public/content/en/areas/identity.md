---
title: Identity
lead: Sign-up, e-mail confirmation, passwords, optional second factor and short-lived tokens.
sources:
  - docs/AUTENTICACAO.md
  - docs/SEGURANCA-IDENTIDADE.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - src/Services/Identity
  - docs/en/CONCURRENCY-AND-PARALLELISM.md
---
## Fundamentals

Passwords must have at least 12 characters. Each one goes through HMAC-SHA256 with a secret pepper and then Argon2id (64 MiB, 3 passes and 4 lanes by default) with its own salt, and the stored hash records its version, its parameters and the pepper key id. That's what lets an account with an older hash, including the PBKDF2-SHA256 at 600,000 iterations used before, which already met the OWASP recommendation, move to the current format at its next sign-in, and it's how you rotate the pepper without resetting anyone. A second factor (TOTP) is optional. Access tokens last 5 minutes, while refresh tokens are opaque, rotate every time they are used, and are stored only as their SHA-256.

Services accept two issuers at the same time, Keycloak and the lab's own, and the tenant claim looks the same in both. Staff can read only their own tenant's settings: asking for another tenant returns 404, just like a tenant that does not exist.

## Implementation guide

Sign-up answers 202 the same way for a new, a pending and an existing e-mail, so it never reveals which accounts exist. The confirmation link carries its token in the URL fragment, which the browser never sends to a server. In the console, sign-in goes through the BFF rather than straight to this service.

@operations

## Events

Instead of publishing domain events, Identity keeps security records: confirmation tokens (hashed, single use, with an expiry), refresh token families and a revocation list.

## Errors and troubleshooting

A wrong e-mail or password gets 401. Sign-in allows 10 attempts per minute per address, and the other endpoints have their own limits; past any of them, the answer is 429 with `Retry-After`. A malformed token falls through to the internal validator and gets 401, never 500. Because Argon2id is CPU and memory work, Identity caps how many hashes run at once, sized from the core count and a memory budget, with a short queue in front. When a burst fills both, sign-up and sign-in answer 503 `identity.hashing_saturated` with `Retry-After`; nothing changed and no failed attempt was counted, so you can simply retry.

## Scope and limits

The Keycloak tests need a running realm, so they are skipped when there is none, and the realm and its users exist only for demonstration. There is no key rotation, no MFA in Keycloak and no federation.

Outside Development, Identity refuses to start without the current pepper key or with Argon2id parameters below the OWASP minimum. Until an account with a PBKDF2 hash signs in again, a wrong password on it answers faster than an unknown e-mail, so the timing protection only covers migrated accounts, and accounts that never sign in stay on PBKDF2. The pepper lives in an environment variable rather than a vault, and removing an old pepper key locks out anyone who hasn't migrated yet, with no password recovery to let them back in. The hashing cap is per process, so N replicas allow N times as many hashes at once.
