---
title: BFF
lead: The gateway of the console. It keeps the tokens on the server and gives the browser an opaque cookie.
sources:
  - docs/BFF.md
  - docs/LIMITES-E-DEGRADACAO.md
  - src/Services/Bff
---
## Fundamentals

The BFF runs on the same origin as the console. After sign-in it stores the access and refresh tokens encrypted, and sets one `HttpOnly`, `SameSite=Strict` cookie that holds only an opaque id. It adds the bearer token to each call it forwards and never forwards the cookie.

Sessions end after 15 minutes without activity or 8 hours in total, whichever comes first.

## Implementation guide

`POST /bff/session` takes the e-mail, the password and, if enabled, a TOTP code, and answers only the profile. `DELETE /bff/session` revokes the session and is idempotent. Service calls go to `/api/<service>/<path>` with the cookie and the `X-Lab-Csrf: 1` header.

@operations

## Events

The BFF exports metrics: `lab.bff.sessions`, `lab.bff.refresh`, `lab.bff.csrf_rejections`, `lab.bff.upstream.duration` and `lab.bff.upstream.failures`.

## Errors and troubleshooting

A request without the CSRF header or with a foreign origin answers 403 `csrf.rejected`. When the session store is down the answer is 503 `bff.session_store_unavailable` with `Retry-After`. The BFF does not fall back to memory.

## Scope and limits

The BFF prevents token theft. It does not stop actions done by a script while the page is open. Sessions depend on Redis being available.
