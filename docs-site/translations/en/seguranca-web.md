# Web front-end security

> **Map of the authentication and security documents** (read in this order)
>
> | Document | Answers | In one line |
> |---|---|---|
> | [AUTENTICACAO.md](AUTENTICACAO.md) | What the Identity service offers | Endpoints, password, lockout, TOTP, token, refresh token |
> | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | How the back end resists attacks | Logout, revocation, rate limit, rotating refresh, e-mail confirmation |
> | [BFF.md](BFF.md) | Where the browser keeps the token | Nowhere: HttpOnly cookie, tokens on the server |
> | [SEGURANCA-WEB.md](SEGURANCA-WEB.md) | What the front-end audit found | SPA findings, CSRF, CSP, what is proven and what is not |
> | [MULTITENANCY.md](MULTITENANCY.md) | Who can see what across banks | Tenant in the token, roles, Keycloak |
>
> English summary: [en/AUTH-AND-SECURITY.md](en/AUTH-AND-SECURITY.md).


This page covers the audit and hardening of the SPA in `clients/web`: what we did, what a test proves and what is still open. Nothing here promises "unbreakable".

## What protects and what does not

| Layer | Control | Proof |
|---|---|---|
| Tokens | The browser has none. The access token and the refresh token stay in the BFF (`docs/BFF.md`), encrypted at rest. The page keeps only the profile (`customerId`, `tenantId`, `email`, `roles`, `expiresAt`) in memory. | `e2e/security-bff.spec.ts`, `e2e/security.spec.ts`, `src/lib/security/security.test.ts` |
| Session | Cookie `HttpOnly; SameSite=Strict; Path=/`, no `Domain`, `__Host-` and `Secure` under HTTPS. The id is opaque (256 bits) and changes on login. Renewal is handled by the BFF and the page never knows about it. | `e2e/security-bff.spec.ts`, `e2e/refresh.spec.ts` (`make web-e2e-refresh`) |
| Deadlines | 15 minutes idle and 8 hours total, on both sides. The page signs out on its own after 15 min without activity (`IDLE_TIMEOUT_MS`) and revokes the session on the server; the server ends it by itself if nobody calls. A `GET /bff/session` every 4 minutes of activity keeps the server awake. Signing out, 401 `session.expired` and absolute expiry clear the session and leave the reason in `lab.session.ended` (`idle`, `expired`, `unauthorized`). | `src/lib/security/security.test.ts`, `e2e/security.spec.ts` |
| CSRF | Every non-safe method on `/bff/*` and `/api/*` requires `X-Lab-Csrf: 1` and an allowed `Origin` (or `Referer`). Without them, 403 `csrf.rejected`. CORS is disabled on the BFF. | `CsrfTests` tests, `security-bff.spec.ts`, `make smoke` |
| CSP | `default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'` (the page only talks to its own origin, the BFF); `object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'`. | `e2e/security.spec.ts` |
| Headers | `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy: no-referrer`, `Permissions-Policy`, COOP and CORP `same-origin`. | same |
| Ids in routes and paths | `parseRoute` already required a UUID. Before anything leaves the browser, the API layer rejects any path segment with a character outside `[A-Za-z0-9._~-]` and any origin other than the configured ones. | `security.test.ts`, `security.spec.ts` |
| `localStorage` | Known accounts, customer and last order are validated on read. Locale and the engineering flag were already validated. | same |

## Findings

| # | Severity | Evidence | Status |
|---|---|---|---|
| 1 | High | The token sat in `sessionStorage["lab.session"]` the whole time: any XSS could read it with one line. | Fixed at the root by the BFF: the browser has no token. Before that it was mitigated (in memory only, and during reload). Residual risk below. |
| 2 | High | No CSP or headers on the dev server, on preview or in deployment. | Fixed: `vite.config.ts` (dev with the hash of the single inline script, strict preview) and `deploy/`. |
| 3 | Medium | The session only expired through `exp`; no inactivity timeout; nothing brought the UI down at the moment of expiry. | Fixed. |
| 4 | Medium | `localStorage` read without validation (account ids, `lab.customer`, `lab.lastOrder`). | Fixed. |
| 5 | Medium | API paths built from free-form values (e.g. SKU in `/stock/{sku}`). | Fixed in the API layer. |
| 6 | Medium | Service URLs taken from the environment without validation; only `accounts` was configurable. | No longer exists: the console only calls its own origin (`/bff` and `/api/<service>`), and the internal URLs live in the BFF (`Bff:Upstreams`), validated at startup. |
| 7 | Low | `VITE_JAEGER_URL` without scheme checking. | Fixed (`safeHttpUrl`). |
| 8 | Low (back end) | Identity accepts HTML markup in the email (`<img/src=x/onerror=...>@example.com` returns 201). The front end escapes it, other consumers may not. | Fixed in the back end: 422 (see `SEGURANCA-IDENTIDADE.md`). |
| 9 | High (back end) | There is no logout or revocation endpoint: "Sign out" only deletes the token from the browser; the JWT stays valid until `exp`. | Mitigated: `DELETE /sessions/current` revokes, and Compose enables the same list (Mongo `auth.revoked_tokens`) in Identity, Accounts, Transfers, Ledger and the six checkout services; `make smoke` proves 401 after logout in Transfers, Ledger, Orders and Accounts. Remaining limit: outside Compose each service needs the `Auth__Revocation__ConnectionString` variable (`SEGURANCA-IDENTIDADE.md`). |
| 10 | Medium (back end) | Brute-force lockout is per account (5 failures, then `LockedUntil`). There is no per-IP or per-route limit in Identity. This allows denying access to someone else's account and does not stop email scanning. | Partial: per-IP limit, non-enumerable login, single-response signup and email confirmation (account stays pending until the link is opened; enumeration through "sign up and sign in" no longer exists); denial of access per account remains possible (`SEGURANCA-IDENTIDADE.md`). |
| 11 | Low | `npm audit` (production and dev): 0 vulnerabilities. `package-lock.json` v3 with `integrity` on all 180 packages. | No action. |

There is no `dangerouslySetInnerHTML`, `innerHTML`, `eval`, `new Function`, `javascript:` or `postMessage` in `src`. Both `target="_blank"` links have a `rel` with `noopener` or `noreferrer`. Server error text is never rendered: `messageFor` only returns phrases from the local dictionary.

## Honest limit: what the BFF closes and what it does not

What the BFF closed is the token's presence in the browser. Before, an XSS could read the token and the refresh token from memory, or from `sessionStorage` during a reload, and use them from somewhere else for up to 8 hours. Now the session is an `HttpOnly` cookie, which JavaScript can't read, and the tokens stay encrypted on the server. So an XSS can't carry away anything that works outside the tab.

What stays open is that an XSS can still act as the user while the page is open. The script runs on the origin, so it calls `/api/*` with the cookie the browser attaches and with the `X-Lab-Csrf` header that it sets itself. The strict CSP (no inline script, no `eval`, no script from another origin) remains the main defense against reaching that point, and the damage window becomes that of the open tab, not that of a stolen token. Nothing here says XSS was neutralized.

You'll find the details and the proofs in [BFF.md](BFF.md).

There are a few more limits:

- The development CSP allows `'unsafe-inline'` in styles (Vite injects `<style>`) and a hash for the React Refresh preamble. Production doesn't allow `'unsafe-inline'`. Because the `sonner` 2.0.8 library creates a `<style>` at runtime, the production `style-src` carries two fixed hashes (`src/lib/security/styleHashes.ts`: one for the empty element and one for the sonner CSS). Upgrading `sonner` changes the hash, and the CSP test against the production build flags it; when that happens, recompute and update the three places (`styleHashes.ts`, `Caddyfile`, `security-headers.conf`). Attribute styles written by React go through the CSSOM API, which CSP doesn't block.
- The production CSP was exercised with `vite build` and `vite preview` on the routes the test loads, not with every dialog or selector open. If another library injects a style when a component opens, the console will report a violation.
- `vite.config.ts` imports `.ts` files without an extension, and Vite warns that `configLoader: 'native' ` (the future default) doesn't accept this, but `tsconfig` doesn't allow the `.ts` extension in imports.
- Reloading the page keeps the session, because on load the console asks the BFF (`GET /bff/session`) who owns the cookie. The old problem of a reload breaking the refresh went away along with the token in the browser.
- The page's idle timeout is only a convenience, since a malicious script can ignore it. The limit that counts is the server's (15 minutes without a request, 8 hours in total).
- There is a single cookie per browser, so tabs share the session; signing out in one tab drops the others on their next request.
- The console only calls its own origin, and in development Vite proxies `/bff` and `/api` to the BFF (`BFF_URL`, default `http://localhost:5094`), with the SSE response unbuffered.
- `COEP` isn't enabled, because it brings no gain without cross-origin isolation and it would break calls without CORP.

## Production

- `deploy/Caddyfile`, `deploy/nginx.conf` and `deploy/security-headers.conf` (a snippet included by nginx) hold the edge configuration; replace `lab.example.com` and `LAB_BFF_UPSTREAM` with the real values. Both files proxy `/bff/*` and `/api/*` to the BFF without buffering (`flush_interval -1` in Caddy, `proxy_buffering off` in nginx) and without compression on those routes, which SSE requires. A test (`security.test.ts`) compares the CSP in these files with `buildCsp`, so changing one without the other breaks the build. The Caddyfile was validated with `caddy validate`, but nginx wasn't installed, so its syntax wasn't validated.
- `upgrade-insecure-requests` and HSTS only make sense over HTTPS and appear only in the deployment files.
- There's no CSP `<meta>`, because the headers can be set and the meta tag doesn't support `frame-ancestors`.
- The BFF doesn't use CORS (`Cors:Disabled`), since the console and the BFF share the same origin, and internal services don't need `Cors:Origins` when only the BFF calls them. Over HTTPS, enable `BFF_SECURE_COOKIES=true`, so the cookie becomes `__Host-lab_session` with `Secure`.
- In CI, use `npm ci` (respects the lockfile and fails if it diverges), `npm audit --omit=dev` and `gitleaks`.

## Seed clock of the public demo

The public demo has about 60 days of history, and for that the Accounts service accepts, in a seed mode, the event time from the caller. Choosing the time of a financial entry is a dangerous capability, so it's fenced in like this:

- `Seed:ClockEnabled` is false by default, and false means the `X-Seed-Clock` header is not even read.
- In Production, turning it on requires an explicit `Seed:DemoMode=true`; without it the host does not start (`SeedClockTests`).
- The header is refused with 400 `seed_clock.rejected` if it comes with `X-Forwarded-For`, from an address outside loopback and the private ranges, from the future or before the last entry of the same account (event order stays consistent with time).
- The BFF only forwards headers from a fixed list (`X-Seed-Clock` is covered by a test) and the edge proxy strips the header, so a browser can't reach it. On top of that, the service isn't published outside the internal network.
- The deploy turns the mode on only during the seed and turns it off afterwards, and `smoke-public` proves through the public URL that a header sent from outside does not change the event time.

The honest limit is that, during the seed, anyone who reaches Accounts over the internal network with a valid token could choose times. In that window, which lasts a few minutes, nothing but the seed container reaches the service. The resulting history is synthetic, and the demo documentation says so.

## Where the UI team needs to act

1. `App.tsx` should use `useSignOutReason()` from `lib/session` to show the right notice (`idle`, `expired`, `unauthorized`). Today it uses `wasSignedIn`, which disappears after a reload.
2. `parseRoute` already validates UUIDs with `isAccountId`, and any new route with an id must go through the same validator (`isUuid` in `lib/security/ids`).
3. `strictIds` is **on by default** in `lib/lab.ts`: every path parameter `id` or `*Id` must be a UUID, with `/tenants/{id}/settings` as the only declared exception (the id is a slug such as `uk`). The test in `features/auth/auth.test.tsx` that used `id: "x"` now uses a UUID.

## How to reproduce

```bash
cd clients/web
npm run check && npm test
npx playwright test e2e/security.spec.ts
npx playwright test e2e/security-bff.spec.ts
npx vite build && npx vite preview --port 4173 &
SECURITY_BASE_URL=http://localhost:4173 npx playwright test e2e/security.spec.ts -g "strict CSP|no route violates|inline script"
```
