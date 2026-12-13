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

Passwords use PBKDF2-SHA256 with 600,000 iterations and a salt per password, with a 12-character minimum. A second factor (TOTP) is optional. Access tokens last 5 minutes. Refresh tokens are opaque, rotate on use, and only their SHA-256 is stored.

Services accept two issuers at once: Keycloak and the lab's own. The tenant claim is the same in both. Staff read the settings of their own tenant only; another tenant answers 404, like a tenant that does not exist.

## Implementation guide

Sign-up answers 202 in the same way for a new, a pending and an existing e-mail, so it does not reveal which accounts exist. The confirmation link carries its token in the URL fragment, which the browser never sends to a server. In the console, sign-in goes through the BFF, not directly to this service.

@operations

## Events

Identity keeps security records rather than publishing domain events: confirmation tokens (hashed, single use, with an expiry), refresh token families and a revocation list.

## Errors and troubleshooting

A wrong e-mail or password answers 401. Sign-in is limited to 10 attempts per minute per address, and the other endpoints have their own limits, answered with 429 and `Retry-After`. A malformed token falls to the internal validator and gets 401, never 500.

## Scope and limits

The Keycloak tests need a running realm and are skipped without one. The realm and the users are for demonstration. There is no key rotation, no MFA in Keycloak and no federation.
