---
title: Identity
lead: Sign-up, e-mail confirmation, passwords and their reset, optional second factor and short-lived tokens.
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

By default the access token is signed with HS256 and a shared key. Once you configure an ES256 key ring, Identity signs with a private key only it holds, publishes the public keys at `/.well-known/jwks.json`, and the other services validate against that JWKS, fetching it again when an unknown `kid` shows up. That lets you publish the next key, switch the signing key and retire the old one without dropping a single session.

Services accept two issuers at the same time, Keycloak and the lab's own, and the tenant claim looks the same in both. Staff can read only their own tenant's settings: asking for another tenant returns 404, just like a tenant that does not exist.

## Implementation guide

Sign-up returns 202 the same way for a new, a pending and an existing e-mail, so it never reveals which accounts exist. The confirmation link carries its token in the URL fragment, which the browser never sends to a server. In the console, sign-in goes through the BFF rather than straight to this service.

Password reset follows the same rules. The request returns the same 202 for any address and mails a single-use link that works for 30 minutes, with only its hash stored. Setting the new password revokes every refresh token of the account and puts each access token still alive on the shared revocation list, so every open session ends, while the second factor stays on. Pending accounts that are never confirmed are deleted after 7 days by default, which frees their e-mail for a new sign-up.

@operations

## Events

Instead of publishing domain events, Identity keeps security records: confirmation and password reset tokens (hashed, single use, with an expiry), refresh token families, the ids of the access tokens it issued and a revocation list.

## Errors and troubleshooting

A wrong e-mail or password gets 401. Sign-in allows 10 attempts per minute per address, a reset request 3 per hour per e-mail, and the other endpoints have their own limits; past any of them, the response is 429 with `Retry-After`. With the shared limit enabled, as in Compose and in the demo compose file, the per-address limits count once in Redis for every Identity replica, each response carries the IETF draft `RateLimit-Policy` and `RateLimit` headers with the calls left, and with Redis down each replica keeps its share of the limit. A malformed token falls through to the internal validator and gets 401, never 500. Because Argon2id is CPU and memory work, Identity caps how many hashes run at once, sized from the core count and a memory budget, with a short queue in front. When a burst fills both, sign-up, sign-in and the password reset confirmation return 503 `identity.hashing_saturated` with `Retry-After`; nothing changed, no failed attempt was counted and the reset link is still valid, so you can simply retry.

## Scope and limits

The Keycloak tests need a running realm, so they are skipped when there is none, and the realm and its users exist only for demonstration. There is no key rotation in Keycloak, no MFA in Keycloak and no federation.

ES256 is off by default, and rotating is a manual, three-step job with the private keys in environment variables. Even with it on, service tokens stay HS256 with the shared key, the Ledger still accepts operator tokens signed with that key so the agent tools can read from it, and a validator that can't reach the JWKS keeps accepting the keys it has cached, including one that was already retired.

Outside Development, Identity won't start without the current pepper key or with Argon2id parameters below the OWASP minimum. Until an account with a PBKDF2 hash signs in again, the response to a wrong password on it comes back faster than for an unknown e-mail, so the timing protection only covers migrated accounts, and accounts that never sign in stay on PBKDF2. The pepper lives in an environment variable rather than a vault, and removing an old pepper key locks out anyone who hasn't migrated yet until they reset their password. The web console has no reset screen yet, so the reset link from the e-mail is handled through the API for now. The hashing cap is per process, so N replicas allow N times as many hashes at once.
