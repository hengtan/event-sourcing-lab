---
title: BFF
lead: The console's gateway, which keeps the tokens on the server and gives the browser an opaque cookie instead.
sources:
  - docs/BFF.md
  - docs/LIMITES-E-DEGRADACAO.md
  - src/Services/Bff
---
## Fundamentals

The BFF runs on the same origin as the console. After sign-in it stores the access and refresh tokens encrypted, and sets one `HttpOnly`, `SameSite=Strict` cookie that holds only an opaque id. On every call it forwards, it adds the bearer token and leaves the cookie behind.

Sessions end after 15 minutes without activity or 8 hours in total, whichever comes first.

## Implementation guide

`POST /bff/session` takes the e-mail, the password and, if enabled, a TOTP code, and returns only the profile. `DELETE /bff/session` revokes the session and is idempotent. Calls to the services go to `/api/<service>/<path>` with the cookie and the `X-Lab-Csrf: 1` header.

@operations

## Events

The BFF exports these metrics: `lab.bff.sessions`, `lab.bff.refresh`, `lab.bff.csrf_rejections`, `lab.bff.upstream.duration` and `lab.bff.upstream.failures`.

## Errors and troubleshooting

A request without the CSRF header, or from a foreign origin, gets 403 `csrf.rejected`. When the session store is down, the response is 503 `bff.session_store_unavailable` with `Retry-After`, because the BFF never falls back to memory. The BFF's own per-caller limit counts once in Redis for every BFF replica, and each response it decided carries the `RateLimit-Policy` and `RateLimit` headers. Any other error comes from the service behind it and reaches the console exactly as the service wrote it, status and problem document included, even when the service sent no body at all.

## Scope and limits

The BFF prevents token theft, but it does not stop actions a script performs while the page is open. Sessions also depend on Redis being available.
