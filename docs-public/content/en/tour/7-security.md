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

Every unsafe request has to carry the `X-Lab-Csrf` header and an allowed `Origin`, otherwise the response is 403. Sessions expire after 15 minutes of inactivity or 8 hours in total, whichever comes first.

Behind the BFF, every service denies by default. A route that doesn't name a policy still requires a token, and the few routes that respond without one were reviewed one by one. Some are public by nature: the health checks, the published contract, the public signing keys, the list of banks on the sign-up page, and Identity's sign-up, confirmation, sign-in, refresh and password reset. The rest check a credential of their own instead of a token: the signed webhooks, the operator routes with their admin key, the agent tools endpoint with its scoped agent token, and the BFF's session and proxy routes, which resolve the cookie and forward the token. Outside production, a fake e-mail outbox joins the list. A test reads the routing table of every service built on the shared web and auth libraries and fails the build when a route is neither protected nor on that reviewed list. A service started with no authentication configured rejects every call to a protected route with 401 instead of running open, and only a host that is itself started in Development, or a test host that asks for it, goes without enforcement. A configuration value that merely says Development doesn't count.

If the session store is down, the BFF fails closed with 503. The diagram also states the limit of this design: it stops token theft, but not actions a script performs while the page is open.
