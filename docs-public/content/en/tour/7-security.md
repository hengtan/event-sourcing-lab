---
title: Security
short: Security
lead: The browser never holds a token, only an opaque cookie.
icon: shield
diagram: browser-cookie-session
sources:
  - docs/BFF.md
  - docs/AUTENTICACAO.md
  - docs/diagramas/fontes/browser-cookie-session.json
links:
  - BFF | area:bff
  - Decision: BFF instead of tokens in the browser | decision:bff
---
The console talks to a gateway on its own origin, the BFF, and that is where sign-in happens. The access and refresh tokens stay on the server, encrypted, and the browser only gets a `HttpOnly`, `SameSite=Strict` cookie holding an opaque id.

Every unsafe request has to carry the `X-Lab-Csrf` header and an allowed `Origin`, otherwise the answer is 403. Sessions expire after 15 minutes of inactivity or 8 hours in total, whichever comes first.

Behind the BFF, every service denies by default. A route that doesn't name a policy still requires a token, and only the health checks, the published contract, the public signing keys, sign-up and sign-in, and signed webhooks answer without one. A test reads each service's routing table and fails the build when a route is neither protected nor on a short, reviewed list of public routes.

If the session store is down, the BFF fails closed with 503. The diagram also states the limit of this design: it stops token theft, but not actions a script performs while the page is open.
