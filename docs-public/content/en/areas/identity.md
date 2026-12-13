---
title: Identity
lead: Sign-up, e-mail confirmation, passwords, optional second factor and short-lived tokens.
sources:
  - docs/AUTENTICACAO.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - src/Services/Identity
---
## Fundamentals

Passwords must have at least 12 characters and are hashed with PBKDF2-SHA256, 600,000 iterations and a salt per password. A second factor (TOTP) is optional. Access tokens last 5 minutes, while refresh tokens are opaque, rotate every time they are used, and are stored only as their SHA-256.

Services accept two issuers at the same time, Keycloak and the lab's own, and the tenant claim looks the same in both. Staff can read only their own tenant's settings: asking for another tenant returns 404, just like a tenant that does not exist.

## Implementation guide

Sign-up answers 202 the same way for a new, a pending and an existing e-mail, so it never reveals which accounts exist. The confirmation link carries its token in the URL fragment, which the browser never sends to a server. In the console, sign-in goes through the BFF rather than straight to this service.

@operations

## Events

Instead of publishing domain events, Identity keeps security records: confirmation tokens (hashed, single use, with an expiry), refresh token families and a revocation list.

## Errors and troubleshooting

A wrong e-mail or password gets 401. Sign-in allows 10 attempts per minute per address, and the other endpoints have their own limits; past any of them, the answer is 429 with `Retry-After`. A malformed token falls through to the internal validator and gets 401, never 500.

## Scope and limits

The Keycloak tests need a running realm, so they are skipped when there is none, and the realm and its users exist only for demonstration. There is no key rotation, no MFA in Keycloak and no federation.
