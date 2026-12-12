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
The console talks to a gateway on its own origin, the BFF. Sign-in happens there. Access and refresh tokens stay on the server, encrypted, and the browser gets a `HttpOnly`, `SameSite=Strict` cookie with an opaque id.

Every unsafe request must carry the `X-Lab-Csrf` header and an allowed `Origin`, or the answer is 403. Sessions expire after 15 minutes idle or 8 hours absolute.

If the session store is down, the BFF fails closed with 503. The limit is stated on the diagram: this stops token theft, not actions done by a script while the page is open.
