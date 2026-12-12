# Public demo at https://lab.mocktstudio.com

The console, the BFF, and the account services run on a dedicated VPS behind real TLS. This document covers what comes up, how to bring it up, how to reset it, and what the demo does not prove.

![Live console, light theme](imagens/live-console-light.png)
![Live console, dark theme](imagens/live-console-dark.png)

## What comes up

A Docker Compose stack in `/srv/lab` (project `lab`), with what is in `deploy/vps/docker-compose.yml`:

| Service | Role | Memory cap |
|---|---|---|
| `docs` (Caddy) | public documentation site (`docs-public`, static HTML, English and Portuguese, API reference in Scalar), image built on the server | 48 MB |
| `study` (Caddy) | study edition (`docs-site`, Docusaurus), behind a login at `/estudo/` | 48 MB |
| `edge` (Caddy) | serves the static console and forwards `/bff/*` and `/api/*` to the BFF | 64 MB |
| `bff` | cookie-based session, proxy to the services | 256 MB |
| `identity` | sign-up, login, TOTP | 256 MB |
| `accounts-api` | accounts, deposits, withdrawals, statement, SSE | 256 MB |
| `transfers` | transfer saga | 256 MB |
| `eventstore` | EventStoreDB | 768 MB (chunk and stream caches reduced) |
| `mongo` | projections and revocation (0.25 GB WiredTiger cache) | 512 MB |
| `postgres` | saga state | 256 MB |
| `redis` | BFF sessions and hot cache | 96 MB (`maxmemory` 64 MB) |
| `mailpit` | inbox for Identity's SMTP, internal network only | 64 MB |

The caps add up to about 2.8 GB. The consumption measured right after the deploy and the smoke run was about 1 GB.

What does not come up: Kafka, Debezium, the six checkout services (orders, inventory, payments, invoices, notifications, antifraud), Ledger, FakeBank, AgentTools, and observability. The orders screen, inventory, and privacy depend on checkout, so the public console is built with `VITE_LAB_COMMERCE=off`, which removes those items from the menu. The operations screen (Ledger) only appears for staff and is not available. These services remain in the repository and in the local stack.

## Two documentation editions

The repository keeps two editions, each with its own job:

- **Public, at `/docs/`** (`docs-public`): a small static site, English first with Portuguese one click away (`/docs/en/` and `/docs/pt/`), with a 9-step tour, the decisions, the architecture and the API reference (Scalar, with "Try it" running on the visitor's own session). Built by `docs-public/Dockerfile` and served by the `docs` container. This is what GitHub Pages publishes.
- **Study, at `/estudo/`** (`docs-site`, Docusaurus): the dense material, with guides, preparation and notes. It comes up as the `study` container, built by `docs-site/Dockerfile` with `DOCS_BASE_URL=/estudo/` and `DOCS_DIR=estudo`, and **opens only with a login** (HTTP basic auth in `edge`). It never goes to GitHub Pages and the public edition never points to it.

What matters:

- The study password is generated once by `scripts/deploy-vps.sh` (or `scripts/deploy-docs-vps.sh`) and lives **only** in `/srv/lab/.env`, in the variables `STUDY_BASIC_AUTH_USER`, `STUDY_BASIC_AUTH_PASSWORD` and `STUDY_BASIC_AUTH_HASH` (the bcrypt hash Caddy uses, in single quotes because of the `$` signs). To read it: `ssh darktube 'grep ^STUDY_BASIC_AUTH_ /srv/lab/.env'`. Compose fails when the hash is missing (`${VAR:?}`), so `/estudo/` can never come up open by mistake.
- Each edition ships its own CSP (generated at build time, `csp.txt`). In `edge`, the `/docs*` and `/estudo*` branches pass through the CSP of their own image; the console keeps its own on the other branches. The remaining security headers come from `edge`, which strips the duplicates. The `/estudo*` branch also sends `X-Robots-Tag: noindex` and `Cache-Control: private, no-store`.
- The three do not get in each other's way: the console files live under `/assets/*`, the public site files under `/docs/assets/*` and the study files under `/estudo/assets/*`; the console's cache and compression rules exclude `/docs` and `/estudo`. An unknown path under `/docs` answers the public site's 404, never the console's `index.html`.
- Scalar's "Try it" requests go to `/api/<service>/...` on the same origin, through the BFF, with the `X-Lab-Csrf: 1` header and the session the visitor opens in the site's sign-in panel. No credential comes pre-filled and none is stored.
- If the `edge` Caddyfile changes, the deploy reloads only `lab-edge` (the file is bind-mounted and the container does not re-read it by itself).
- `scripts/deploy-docs-vps.sh` publishes **only** the two editions: it waits for any other deploy to finish, records the HTTP codes of `mocktstudio.com`, `grana.mocktstudio.com` and `lab.mocktstudio.com` before and after (they must match), keeps a copy of the Caddyfile and the compose file on the server, validates the Caddyfile before reloading and rolls everything back if something fails. It does not rebuild the .NET services.
- Verified by `scripts/smoke-public.sh` (public site 200 in English and Portuguese, strict CSP, console CSP intact, a tour step, decisions, reference, merged OpenAPI, a diagram image, `/estudo/` answering 401 without credentials and no link from the public site to it) and by Playwright in `docs-site` (`tests/e2e-public/lab.spec.mjs`, one file at a time, with `docs-site/playwright.public.config.mjs`); the public site has its own tests in `docs-public/tests` (content guard, EN and PT parity, deterministic build, links, byte budget, axe in both themes, keyboard).
- Keeping both current: any behavior or architecture change updates the study edition (`docs/` in Portuguese and the English mirror) **and** the public page whose sources changed (`make docs-public-check` names which; `make docs-public-ack` records the review). Details in `docs/DOCUMENTACAO-VISUAL.md`.
- `LAB_SKIP_WEB=1 scripts/deploy-vps.sh` skips building and sending the console.

## Network and exposure

- The VPS proxy (`proxy-caddy`) terminates TLS (automatic Let's Encrypt) and forwards `lab.mocktstudio.com` to the `lab-edge` container over the `web` network. The script adds the Caddyfile block between the `# >>> lab` and `# <<< lab` markers, after taking a backup, and reloads only if `caddy validate` passes. If it fails, the file goes back to the backup.
- No port is published on the host beyond the proxy's pre-existing 80 and 443. Everything else lives on the `lab_internal` network (`internal: true`, no route to the outside, fixed subnet 10.77.77.0/24).
- Only `edge` touches both networks. Through the public domain, only the console and the BFF's `/bff/*` and `/api/*` routes are reachable. Kafka does not exist here; EventStoreDB, Mongo, Postgres, Redis, Identity, Accounts, Transfers, and Mailpit have no path from the outside.
- The visitor's IP is carried from `proxy-caddy` to `edge` (`X-Forwarded-For`), from `edge` to the BFF, and from the BFF to Identity, so the per-IP limit applies per person. The BFF and Identity only trust this header when it comes from 10.77.77.0/24.

## Production configuration

- `ASPNETCORE_ENVIRONMENT=Production` on all .NET services. The `fake` email provider and `/dev/outbox` refuse to start in Production and are not enabled (the endpoint answers 404 inside the network).
- `Bff:SecureCookies=true`: the cookie is `__Host-lab_session`, `HttpOnly`, `Secure`, `SameSite=Strict`, with no `Domain`.
- HSTS, CSP, and the other headers come from `deploy/vps/edge/Caddyfile` (the same ones as in `clients/web/deploy/Caddyfile`).
- Secrets: `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY`, `ADMIN_API_KEY`, `POSTGRES_PASSWORD`, and `DEMO_PASSWORD` are generated on the server on the first run and live in `/srv/lab/.env` (mode 600, owned by the deploy user). None of this goes into git. To read the demo password: `ssh darktube "grep DEMO_PASSWORD /srv/lab/.env"`.
- Limits are enabled and tighter than on the laptop: login 6 per minute per IP, sign-up 2, Identity global 120, BFF global 600 and writes 60 per minute, write concurrency 32, at most 200 transfers in flight (100 per tenant), 3 SSE streams per client, 3 emails per hour per address.

## Email and sign-up in the demo

Real email delivery has not been proven, and account confirmation requires opening the link received. For that reason open sign-up is **closed** in the demo: `edge` answers 403 (`demo.registration_closed`) to any `/api/identity/customers*` route. Entry is through pre-registered users, created through the real flow (sign-up, reading the token from the Mailpit inbox, confirmation, login) by `scripts/seed-demo.py`. The password is the value of `DEMO_PASSWORD` on the server; whoever publishes the demo shares it along with the address.

| User | Tenant and currency | What it has |
|---|---|---|
| `ana@uk.demo.test` | uk, GBP | checking and savings account |
| `diego@uk.demo.test` | uk, GBP | checking and savings account (the other user of the same tenant, for transfers between people) |
| `bruno@us.demo.test` | us, USD | checking and savings account |
| `carla@br.demo.test` | br, BRL | checking and savings account |
| `smoke@uk.demo.test` | uk, GBP | two empty accounts, used only by `smoke-public`, which deposits and transfers on them; do not use it to look at the demo |

Each of the first four gets two accounts and 60 days of history (`SEED_DAYS`, 30 to 90), from 60 days ago to one hour before the deploy. The timeline is computed backwards from the end of the window: the last large payment is always 8 to 12 days old (never inside the last 72 hours), so the chart does not end on a vertical wall. Each person has an income of their own: ana gets a monthly salary and irregular freelance work (GBP); diego gets payroll every 14 days (GBP); bruno gets payroll every 14 days (USD); carla gets an advance and a salary, plus Pix from acquaintances (BRL). Everyone has extra deposits and occasional refunds, so almost every week has an inflow. Checking opens with a transfer from another bank (the starting balance) and rent leaves on payday. Spending is varied: groceries, eating out, transport, fixed bills (electricity, water, phone and internet), subscriptions, larger purchases, health and cash withdrawals, with merchants and payers of each person's currency. That is 70 to 110 entries per person over 60 days, with a savings transfer in every pay cycle and interest on savings. The "savings" account is just the customer's second account: the model has no account name or type, and the console shows both as a checking account.

The generator is deterministic (the same seed per person) and adjusts flexible spending in every pay cycle, so that the checking balance stays between 20% and 130% of monthly income after day 10, ends between 25% and 110% of it, and the net of the window (not counting internal transfers) is 8% to 20% of the inflows. In the last 8 whole weeks every week has an outflow, at least 7 have an inflow, at least 2 are deficit weeks and 2 are surplus weeks, and no single inflow is above 55% of the total. This is proved offline by `python3 scripts/verify-seed-timeline.py` (or `make seed-check`): it builds the timeline of the four people for 30, 60 and 90 days over 400 different window ends, prints the weekly table (inflows, outflows, net, lowest and final balance) and fails if a target is broken; `--export DIR` writes one JSON per person. Two exceptions by construction: at 30 days ana has a single salary in the window, so the 55% cap does not apply to her, and below 4 whole weeks there is no alternation to measure. The verifier does not touch Identity, Transfers or the VPS, so it does not prove that the full seed runs on the server.

Transfers between a person's own accounts and between ana and diego (same tenant) enter the history as a debit at the source and a credit at the destination, with the simulated date. At the end the saga runs in real time: checking to savings for each user and ana with diego (completed), one from ana's savings for more than the balance (ends in `Compensated` with "Insufficient funds", without taking money), and bruno to ana and ana to bruno across tenants. The app does not let a transfer cross tenants: the debit happens, the destination account "was not found" and the saga compensates by returning the amount, which is the demonstration of a failed transfer with compensation. No transfer is left in progress: the saga finishes in milliseconds and there is no way to hold it midway without touching the storage, so that was not done.

### The history is synthetic, and how it was written

Account events store the time at which the service wrote them, so a plain seed produces everything at the same instant and a balance chart becomes a vertical spike. The events were not edited or dated afterwards: the Accounts service accepts, during the seed and only then, an internal `X-Seed-Clock` header with the simulated time, and writes the event with that time from the start. The header applies per request, in non-decreasing order per account, never in the future.

The mechanism is fenced (details in `docs/SEGURANCA-WEB.md`):

- Off by default (`Seed:ClockEnabled=false`). When off, the header is ignored.
- In Production it also requires `Seed:DemoMode=true`, otherwise the service does not start.
- It is on only during the seed: the deploy recreates `accounts-api` with the clock on and on the internal network, seeds, and recreates the service with the clock off. Afterwards it checks, with a test deposit, that the header is now ignored.
- The service refuses the header when it comes from a proxy (`X-Forwarded-For`), from an address outside the internal networks, from the future or going back in time on the same account.
- The BFF only forwards headers from a fixed list and `edge` removes `X-Seed-Clock`; `scripts/smoke-public.sh` sends the header from outside and checks that the event gets the real time.
- The credits between accounts in the history use a service token generated inside the seed container with the signing key, which never leaves the server.

Event time, statement, balance at a date (`balance-at`, the time travel) and the chart read the same event dates. Checked through the public URL for the eight accounts: the balance equals the sum of the statement lines, `balance-at` in the middle of the period equals the sum of the lines up to that instant and the lines are in time order. Account ids change on every reseed (`reset-vps.sh` wipes the volumes), so links and notes with old ids stop working. The saga transfers and the compensations carry the real deploy date, and Transfers does not know the seed clock.

Balances of checking and savings at the end of the history, before the live saga transfers (the window follows the deploy date, so the value varies; range seen over 400 dates): ana 1,743 to 2,638 GBP and about 606 GBP; diego 770 to 1,368 GBP and 605 to 875 GBP; bruno 1,485 to 2,638 USD and 1,178 to 1,508 USD; carla 2,980 to 4,583 BRL and about 1,425 BRL. The live transfers move 50 GBP, 75 USD or 150 BRL from checking to savings for each person, and a few GBP between ana and diego. Balances change as people use the demo, until the next `reset-vps.sh`.

The seed is idempotent: if every user already has accounts it does nothing; if it finds a user with only one account (an interrupted seed) it refuses and asks for `reset-vps.sh`. A stray account cannot be deleted through the real flow (the event log only grows), so cleaning up junk is the reset. Every write of the history needs a unique reference (the service treats a repeated reference as a duplicate), so the seed puts the date in the reference.

Mailpit stays on the internal network only, with no port and no public route. Its interface is not exposed, not even behind a password.

## Bringing up and updating

```bash
scripts/deploy-vps.sh
```

Idempotent. In order: checks the available memory (stops if there is less than 7 GB of headroom and the stack does not exist yet), builds the console, syncs the code with `rsync`, generates the missing secrets, builds the images one at a time with `nice` and `ionice` (so as not to compete with the other apps), brings up the stack, waits for the health checks, seeds the users (once), adds the proxy block, and runs `scripts/smoke-public.sh` against the public address. Variables: `LAB_SSH` (default `darktube`), `LAB_HOST`, `LAB_DIR`.

## Reset and removal

```bash
scripts/reset-vps.sh            # apaga os volumes do lab, semeia de novo
scripts/teardown-vps.sh --yes   # tira o bloco do proxy, a stack, as imagens e /srv/lab
```

Both only touch the `lab` project, the marked block of the Caddyfile, and `/srv/lab`.

## Verification

`scripts/smoke-public.sh` (`DEMO_PASSWORD` variable, `LAB_URL` optional) checks over HTTPS: valid certificate, HSTS and CSP, 80 to 443 redirect, `/dev/outbox` unavailable, sign-up closed, login without the CSRF header rejected, login through the BFF, `__Host-` cookie with `HttpOnly`/`Secure`/`SameSite=Strict`/no `Domain`, login body with no token, deposit, balance event arriving over SSE without buffering, transfer completed, write without CSRF rejected, logout, and cookie replay rejected.

Playwright against the public URL: `cd clients/web && DEMO_PASSWORD=... npx playwright test -c playwright.public.config.ts --output=/tmp/pw-public`.

## Limits, stated plainly

- It is a single node, with no high availability. If the VPS goes down, the demo goes down. The other applications on the VPS share CPU and disk with it.
- The data is demo data and can be wiped at any time (`reset-vps.sh`). There is no backup.
- Anyone with the demo password logs in as the three users and changes the same balances. This is on purpose, and the caps above limit the damage.
- Email delivery to real providers has not been exercised; only SMTP up to Mailpit.
- No Kafka, checkout, Ledger, or observability on the VPS. What the demo shows is the accounts and transfers part with event sourcing.
- The VPS proxy has no Cloudflare in front of this host (direct DNS). If the Cloudflare proxy is turned on, the client IP rule changes (see `Cf-Connecting-Ip`).
- No load test or offensive security test was run against the public URL.
