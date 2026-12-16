# Public demo at https://lab.mocktstudio.com

This page tells you what runs in the public demo, how to bring it up, how to reset it and what it doesn't prove. The console, the BFF and the account services run on a dedicated VPS, behind real TLS.

![Live console, light theme](imagens/live-console-light.png)
![Live console, dark theme](imagens/live-console-dark.png)

## What comes up

It's a Docker Compose stack in `/srv/lab` (project `lab`), with what is in `deploy/vps/docker-compose.yml`:

| Service | Role | Memory cap |
|---|---|---|
| `docs` (Caddy) | public documentation site (`docs-public`, static HTML, English and Portuguese, API reference in Scalar), image built in CI and pulled by digest | 48 MB |
| `study` (Caddy) | study edition (`docs-site`, Docusaurus), behind a login at `/estudo/` | 48 MB |
| `edge` (Caddy) | serves the static console and forwards `/bff/*` and `/api/*` to the BFF | 64 MB |
| `bff` | cookie-based session, proxy to the services | 256 MB |
| `identity` | sign-up, login, TOTP | 256 MB |
| `accounts-api` | accounts, deposits, withdrawals, statement, SSE | 256 MB |
| `transfers` | transfer saga | 256 MB |
| `eventstore` | EventStoreDB | 768 MB (chunk and stream caches reduced) |
| `mongo` | projections and revocation (0.25 GB WiredTiger cache) | 512 MB |
| `postgres` | saga state | 256 MB |
| `redis` | BFF sessions, hot cache and the shared rate limit counters | 96 MB (`maxmemory` 64 MB) |
| `mailpit` | inbox for Identity's SMTP, internal network only | 64 MB |

The caps add up to about 2.8 GB, but the consumption measured right after the deploy and the smoke run was about 1 GB. `ledger-migrate` (192 MB) doesn't stay up: it's a one-off job that the deploy runs and removes, as [Ledger roles on the Postgres that already exists](#ledger-roles-on-the-postgres-that-already-exists) explains.

Kafka, Debezium, the six checkout services (orders, inventory, payments, invoices, notifications, antifraud), Ledger, FakeBank, AgentTools and observability don't come up. Because the orders, inventory and privacy screens depend on checkout, the public console is built with `VITE_LAB_COMMERCE=off`, which removes those items from the menu. The operations screen (Ledger) only appears for staff and isn't available. All of these services remain in the repository and in the local stack.

## Two documentation editions

The repository keeps two documentation editions, and each one has its own job:

- The public edition lives at `/docs/` (`docs-public`). It's a small static site, English first with Portuguese one click away (`/docs/en/` and `/docs/pt/`), with a 9-step tour, the decisions, the architecture and the API reference (Scalar, with "Try it" running on the visitor's own session). It's built by `docs-public/Dockerfile`, served by the `docs` container, and it's what GitHub Pages publishes.
- The study edition lives at `/estudo/` (`docs-site`, Docusaurus) and holds the dense material, with guides, preparation and notes. It comes up as the `study` container, built by `docs-site/Dockerfile` with `DOCS_BASE_URL=/estudo/` and `DOCS_DIR=estudo`, and it **opens only with a login** (HTTP basic auth in `edge`). It never goes to GitHub Pages, and the public edition never points to it.

A few things matter here:

- The study password is generated once by `scripts/deploy-vps.sh` (or by `scripts/deploy-docs-vps.sh`) and lives **only** in `/srv/lab/.env`, in the variables `STUDY_BASIC_AUTH_USER`, `STUDY_BASIC_AUTH_PASSWORD` and `STUDY_BASIC_AUTH_HASH` (the bcrypt hash Caddy uses, in single quotes because of the `$` signs). To read it, run `ssh darktube 'grep ^STUDY_BASIC_AUTH_ /srv/lab/.env'`. Compose fails when the hash is missing (`${VAR:?}`), so `/estudo/` can never come up open by mistake.
- Each edition ships its own CSP, generated at build time (`csp.txt`). In `edge`, the `/docs*` and `/estudo*` branches pass through the CSP of their own image, while the console keeps its own on the other branches. The remaining security headers come from `edge`, which strips the duplicates, and the `/estudo*` branch also sends `X-Robots-Tag: noindex` and `Cache-Control: private, no-store`.
- The three don't get in each other's way, because the console files live under `/assets/*`, the public site files under `/docs/assets/*` and the study files under `/estudo/assets/*`, and the console's cache and compression rules exclude `/docs` and `/estudo`. An unknown path under `/docs` answers the public site's 404, never the console's `index.html`.
- Scalar's "Try it" requests go to `/api/<service>/...` on the same origin, through the BFF, with the `X-Lab-Csrf: 1` header and the session the visitor opens in the site's sign-in panel. No credential comes pre-filled and none is stored.
- If the `edge` Caddyfile changes, the deploy reloads only `lab-edge`, because the file is bind-mounted and the container doesn't re-read it by itself.
- `scripts/deploy-docs-vps.sh` publishes **only** the two editions. It takes the deploy lock on the server (`/srv/lab/.deploy.lock`, the same one `scripts/deploy-vps.sh` uses) and waits for any build or pull in progress to finish, records the HTTP codes of `mocktstudio.com`, `grana.mocktstudio.com` and `lab.mocktstudio.com` before and after (they must match), keeps a copy of the Caddyfile and the compose file on the server, validates the Caddyfile before reloading and rolls everything back if something fails. It doesn't rebuild the .NET services.
- Verification comes from `scripts/smoke-public.sh` (public site 200 in English and Portuguese, strict CSP, console CSP intact, a tour step, decisions, reference, merged OpenAPI, a diagram image, `/estudo/` answering 401 without credentials and no link from the public site to it) and from Playwright in `docs-site` (`tests/e2e-public/lab.spec.mjs`, one file at a time, with `docs-site/playwright.public.config.mjs`). The public site also has its own tests in `docs-public/tests` (content guard, EN and PT parity, deterministic build, links, byte budget, axe in both themes, keyboard).
- To keep both current, any behavior or architecture change updates the study edition (`docs/` in Portuguese and the English mirror) **and** the public page whose sources changed. `make docs-public-check` names which page that is, and `make docs-public-ack` records the review. The details are in `docs/DOCUMENTACAO-VISUAL.md`.
- `LAB_SKIP_WEB=1 scripts/deploy-vps.sh` skips building and sending the console.

## Network and exposure

- The VPS proxy (`proxy-caddy`) terminates TLS (automatic Let's Encrypt) and forwards `lab.mocktstudio.com` to the `lab-edge` container over the `web` network. The script adds the Caddyfile block between the `# >>> lab` and `# <<< lab` markers, after taking a backup, and reloads only if `caddy validate` passes. If validation fails, the file goes back to the backup.
- No port is published on the host beyond the proxy's pre-existing 80 and 443. Everything else lives on the `lab_internal` network (`internal: true`, no route to the outside, fixed subnet 10.77.77.0/24).
- Only `edge` touches both networks, so the public domain reaches only the console and the BFF's `/bff/*` and `/api/*` routes. Kafka doesn't exist here, and EventStoreDB, Mongo, Postgres, Redis, Identity, Accounts, Transfers and Mailpit have no path from the outside.
- The visitor's IP is carried from `proxy-caddy` to `edge` (`X-Forwarded-For`), from `edge` to the BFF and from the BFF to Identity, so the per-IP limit applies per person. The BFF and Identity only trust this header when it comes from 10.77.77.0/24.

## Hardened containers

This leaves a compromised service on the VPS with very little to work with: it can't write to its own filesystem, holds no kernel capability, can't gain privileges through a setuid binary and doesn't run as root. Every service in `deploy/vps/docker-compose.yml` starts with:

- `read_only: true`. The paths each image really writes, found with `docker diff` on the containers already running on the VPS, become small tmpfs mounts: `/tmp` everywhere, `/home/app` for the .NET services (where ASP.NET Core would keep Data Protection keys; none of these services uses them, since there's no cookie, antiforgery or other protected payload, so losing them on a restart costs nothing), `/run/postgresql` for Postgres, `/opt/eventstore/.aspnet` for EventStoreDB, and `/config` and `/data` for the three Caddy containers. The data stays in the same named volumes.
- `cap_drop: [ALL]`. Only the three Caddy containers (`docs`, `study` and `edge`) get `NET_BIND_SERVICE` back, because the Caddy binary carries it as a file capability and the kernel refuses to run it when that capability isn't in the bounding set. With `no-new-privileges` and a regular user the process doesn't keep it; `edge` still listens on port 80 because Docker opens the low ports inside the container (`net.ipv4.ip_unprivileged_port_start=0`).
- `security_opt: [no-new-privileges:true]`, a `pids_limit` (from 64 for Redis and Mailpit up to 512 for EventStoreDB and 1024 for Mongo) and the `mem_limit` that was already there. Mongo gets the most room because `mongod` runs one thread per connection, and the three .NET services that talk to it can each open up to 100 pooled connections, which alone would come close to 512. The other limits come from what the services run today, not from a load test. Mongo's health check also runs `mongosh` with `HOME=/tmp`, because the `mongodb` user's home is `/data/db` and `mongosh` would otherwise write its logs into the data volume every five seconds.
- An explicit non-root `user`: `app` for the .NET services, `eventstore`, `mongodb`, `postgres` and `redis` for the official images, and 65534 (nobody) for Mailpit and Caddy. Before, Postgres, Mongo and Redis started as root and switched user in their entrypoint, and Mailpit and Caddy ran as root the whole time. The volumes already belonged to those users (999 for Mongo and Postgres, 1000 for EventStoreDB), so the deploy changes no owner and deletes no volume.

The six third-party images (EventStoreDB, Mongo, Postgres, Redis, Mailpit and Caddy) are pinned by digest as `name:tag@sha256:...`. The digests are the ones the VPS was running when the hardening landed, so the next deploy changes the flags and not a single image byte. Upgrading one of them is now a commit that changes its digest. The images built here still come from `LAB_IMAGE_*`, which the deploy fills with the digest CI tested.

Three things prove it:

- `make vps-policy`, in the `guardrails` job, reads the compose file and fails when a service is missing one of these flags, runs as root or without a `user`, asks for another capability or `privileged`, shares a host namespace (`network_mode`, `pid`, `ipc`, `uts`, `userns_mode` or `cgroup`), turns off seccomp, AppArmor or SELinux, mounts the Docker socket, the host root or a system path such as `/etc`, `/proc` or `/var/lib/docker`, or uses a third-party image without a digest. The tests in `tests/deploy/test_vps_compose_policy.py` change the real file service by service and check that every change gets caught.
- The `vps-boot` job boots `deploy/vps/docker-compose.yml` itself on the runner with the deploy's own library (`scripts/vps/lib.sh`), checks every container with `docker inspect` and `docker top` (read-only root, `CapDrop` equal to `ALL`, no `CapAdd` other than `NET_BIND_SERVICE`, `no-new-privileges`, limits and no process with uid 0), seeds through the real flow, runs `scripts/smoke-public.sh` behind a Caddy with a local CA, like the server's `proxy-caddy`, runs the `ledger-migrate` container, hardened like the others, to split the Ledger roles and verify the book, and finally checks that `mongosh` left nothing in `/data/db`. The tests in `tests/deploy/test_vps_lib.py` run that check against a fake `docker` and confirm that each missing flag, a runtime `cap_add` and a root process all fail it.
- `scripts/deploy-vps.sh` runs the same check (`hardening_check`) on the server right after the stack turns healthy, and stops if any container isn't hardened. `scripts/deploy-docs-vps.sh` runs it on the three containers it recreates (`docs`, `study` and `edge`) and rolls back if one fails. Before either deploy starts the containers, `edge_mounts_readable` makes the console in `/srv/lab/web` and the edge Caddyfile readable by others, because the edge used to run as root and now reads those bind mounts as uid 65534.

What's left out: the Dockerfile base images (`dotnet/sdk`, `dotnet/aspnet`, `node`, `caddy`) are still pulled by tag, the .NET runtime is the full `aspnet:9.0` rather than the chiseled variant, the one-off containers the deploy runs (the seed's `python:3.12-alpine` and the `caddy:2-alpine` that hashes the study password) aren't covered by the policy, and there was no CVE scan before and after. The live databases on the VPS haven't come up under the new flags yet: the only evidence is the volume ownership read over ssh and the `vps-boot` job, which starts from empty volumes. The first deploy with this file recreates every database container at once, so expect a short outage while they come back.

## Production configuration

- Every .NET service runs with `ASPNETCORE_ENVIRONMENT=Production`. The `fake` email provider and `/dev/outbox` refuse to start in Production, so they aren't enabled (the endpoint answers 404 inside the network).
- With `Bff:SecureCookies=true`, the cookie is `__Host-lab_session`, `HttpOnly`, `Secure`, `SameSite=Strict`, with no `Domain`.
- HSTS, CSP and the other headers come from `deploy/vps/edge/Caddyfile` (the same ones as in `clients/web/deploy/Caddyfile`).
- The secrets `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY`, `ADMIN_API_KEY`, `POSTGRES_PASSWORD`, `LEDGER_APP_PASSWORD` and `DEMO_PASSWORD` are generated on the server on the first run and live in `/srv/lab/.env` (mode 600, owned by the deploy user). None of this goes into git. To read the demo password, run `ssh darktube "grep DEMO_PASSWORD /srv/lab/.env"`.
- The limits are on and tighter than on the laptop: login 6 per minute per IP, sign-up 2, Identity global 120, BFF global 600 and writes 60 per minute, write concurrency 32, at most 200 transfers in flight (100 per tenant), 3 SSE streams per client and 3 emails per hour per address.

## Email and sign-up in the demo

Real email delivery hasn't been proven, and confirming an account requires opening the link you receive. That's why open sign-up is **closed** in the demo: `edge` answers 403 (`demo.registration_closed`) to any `/api/identity/customers*` route. You get in through pre-registered users, which `scripts/seed-demo.py` creates through the real flow (sign-up, reading the token from the Mailpit inbox, confirmation, login). The password is the value of `DEMO_PASSWORD` on the server, and whoever publishes the demo shares it along with the address.

In the demo, the console's sign-in screen says that sign-up is closed and points to the table below, and both that screen and the sidebar carry a link back to the documentation at `/docs/`. The note and the links come from three build variables (`VITE_LAB_DOCS_URL`, `VITE_LAB_DEMO_GUIDE_URL` and `VITE_LAB_DEMO_GUIDE_URL_PT`) that `scripts/vps/build-console.sh` sets, and the script fails if the address of the list doesn't reach the bundle. A local build without those variables shows neither the note nor the links. The list link points at this section's heading on GitHub, so renaming the heading means adjusting the script. The option to create an account is still on the screen, and anyone who uses it gets the refusal from `edge`.

| User | Tenant and currency | What it has |
|---|---|---|
| `ana@uk.demo.test` | uk, GBP | checking and savings account |
| `diego@uk.demo.test` | uk, GBP | checking and savings account (the other user of the same tenant, for transfers between people) |
| `bruno@us.demo.test` | us, USD | checking and savings account |
| `carla@br.demo.test` | br, BRL | checking and savings account |
| `smoke@uk.demo.test` | uk, GBP | two empty accounts, used only by `smoke-public`, which deposits and transfers on them; do not use it to look at the demo |

Each of the first four gets two accounts and 60 days of history (`SEED_DAYS`, 30 to 90), from 60 days ago to one hour before the deploy. The timeline is computed backwards from the end of the window, and the last large payment is always 8 to 12 days old (never inside the last 72 hours), so the chart doesn't end on a vertical wall.

Each person has an income of their own. Ana gets a monthly salary and irregular freelance work (GBP), diego gets payroll every 14 days (GBP), bruno also gets payroll every 14 days (USD), and carla gets an advance and a salary, plus Pix from acquaintances (BRL). Everyone has extra deposits and occasional refunds, so almost every week has an inflow. Checking opens with a transfer from another bank (the starting balance), and rent leaves on payday. Spending is varied: groceries, eating out, transport, fixed bills (electricity, water, phone and internet), subscriptions, larger purchases, health and cash withdrawals, with merchants and payers in each person's currency. That adds up to 70 to 110 entries per person over 60 days, with a savings transfer in every pay cycle and interest on savings. The "savings" account is just the customer's second account, because the model has no account name or type, and the console shows both as a checking account.

The generator is deterministic (the same seed per person) and adjusts flexible spending in every pay cycle. As a result, the checking balance stays between 20% and 130% of monthly income after day 10 and ends between 25% and 110% of it, and the net of the window (not counting internal transfers) is 8% to 20% of the inflows. In the last 8 whole weeks, every week has an outflow, at least 7 have an inflow, at least 2 are deficit weeks and 2 are surplus weeks, and no single inflow is above 55% of the total.

This is proved offline by `python3 scripts/verify-seed-timeline.py` (or `make seed-check`). The script builds the timeline of the four people for 30, 60 and 90 days over 400 different window ends, prints the weekly table (inflows, outflows, net, lowest and final balance) and fails if a target is broken, and `--export DIR` writes one JSON per person. There are two exceptions by construction: at 30 days ana has a single salary in the window, so the 55% cap doesn't apply to her, and below 4 whole weeks there's no alternation to measure. The verifier doesn't touch Identity, Transfers or the VPS, which means it doesn't prove that the full seed runs on the server.

Transfers between a person's own accounts and between ana and diego (same tenant) enter the history as a debit at the source and a credit at the destination, with the simulated date. At the end the saga runs in real time: checking to savings for each user and ana with diego (completed), one from ana's savings for more than the balance (it ends in `Compensated` with "Insufficient funds", without taking money), and bruno to ana and ana to bruno across tenants. The app doesn't let a transfer cross tenants, so the debit happens, the destination account "was not found" and the saga compensates by returning the amount. That's the demonstration of a failed transfer with compensation. No transfer is left in progress, because the saga finishes in milliseconds and there's no way to hold it midway without touching the storage, so that wasn't done.

### The history is synthetic, and how it was written

Account events store the time at which the service wrote them, so a plain seed would produce everything at the same instant and turn the balance chart into a vertical spike. The events weren't edited or re-dated afterwards. Instead, the Accounts service accepts, during the seed and only then, an internal `X-Seed-Clock` header with the simulated time, and writes the event with that time from the start. The header applies per request, in non-decreasing order per account, and never in the future.

The mechanism is fenced in on every side (details in `docs/SEGURANCA-WEB.md`):

- It's off by default (`Seed:ClockEnabled=false`), and when it's off the header is ignored.
- In Production it also requires `Seed:DemoMode=true`, otherwise the service doesn't start.
- It's on only during the seed. The deploy recreates `accounts-api` with the clock on and on the internal network, seeds, and recreates the service with the clock off. Afterwards it checks, with a test deposit, that the header is now ignored.
- The service refuses the header when it comes from a proxy (`X-Forwarded-For`), from an address outside the internal networks, from the future or going back in time on the same account.
- The BFF only forwards headers from a fixed list and `edge` removes `X-Seed-Clock`. `scripts/smoke-public.sh` sends the header from outside and checks that the event gets the real time.
- The credits between accounts in the history use a service token generated inside the seed container with the signing key, which never leaves the server.

Event time, the statement, the balance at a date (`balance-at`, the time travel) and the chart all read the same event dates. This was checked through the public URL for the eight accounts: the balance equals the sum of the statement lines, `balance-at` in the middle of the period equals the sum of the lines up to that instant, and the lines are in time order. Account ids change on every reseed (`reset-vps.sh` wipes the volumes), so links and notes with old ids stop working. The saga transfers and the compensations carry the real deploy date, because Transfers doesn't know the seed clock.

The checking and savings balances at the end of the history, before the live saga transfers, vary with the deploy date, because the window follows that date (range seen over 400 dates): ana 1,743 to 2,638 GBP and about 606 GBP; diego 770 to 1,368 GBP and 605 to 875 GBP; bruno 1,485 to 2,638 USD and 1,178 to 1,508 USD; carla 2,980 to 4,583 BRL and about 1,425 BRL. The live transfers move 50 GBP, 75 USD or 150 BRL from checking to savings for each person, and a few GBP between ana and diego. After that, balances change as people use the demo, until the next `reset-vps.sh`.

The seed is idempotent. If every user already has accounts, it does nothing, and if it finds a user with only one account (an interrupted seed), it refuses and asks for `reset-vps.sh`. A stray account can't be deleted through the real flow (the event log only grows), so cleaning up junk means running the reset. Every write of the history needs a unique reference, because the service treats a repeated reference as a duplicate, so the seed puts the date in the reference.

Mailpit stays on the internal network only, with no port and no public route, and its interface isn't exposed, not even behind a password.

## Bringing up and updating

```bash
scripts/deploy-vps.sh
```

The script is idempotent and runs in this order: it finds the release CI promoted, checks the signatures of its images, checks out that commit cleanly into a temporary directory, takes the deploy lock on the server, checks the available memory (and stops if there is less than 7 GB of headroom and the stack doesn't exist yet), builds the console, syncs the code with `rsync`, generates the missing secrets, writes the digests to `/srv/lab/images.env` and pulls the images, brings up the stack with `--no-build`, waits for the health checks, checks the hardening of every container, applies the Ledger roles to Postgres and checks the book, seeds the users (once), adds the proxy block and runs `scripts/smoke-public.sh` against the public address. The variables are `LAB_SSH` (default `darktube`), `LAB_HOST`, `LAB_DIR`, `LAB_RELEASE`, `LAB_WAIT_MINUTES`, `LAB_ALLOW_TAG_FALLBACK`, `LAB_REQUIRE_SIGNATURES`, `LAB_SKIP_SIGNATURE_CHECK`, `LAB_BUILD_ON_VPS` and `LAB_ALLOW_DIRTY`.

This digest path is written but hasn't run against the server yet. Nothing is compiled on the VPS. Without `LAB_RELEASE`, the script takes the latest successful CI run for a push to `main`; with `LAB_RELEASE=<sha>`, it takes that commit's run and stops if it didn't pass. The digests come from the run's `release.json`, and if it can't be read the script stops; only with `LAB_ALLOW_TAG_FALLBACK=1` does it accept the digests the `sha-<commit>` tags point at now, which may have moved. The console, the compose file, the Caddyfile and the seed come from a clean checkout of the release commit (`git worktree add` into a temporary directory that is removed at the end), so no uncommitted file from your tree reaches the VPS. Before the checkout and the lock, if your machine has cosign, the script checks that every digest of the release was signed by `ci.yml` on `main` for that commit and carries its SBOM attestation, and it stops if any of them fails; without cosign it prints `SIGNATURE CHECK SKIPPED` and carries on, unless `LAB_REQUIRE_SIGNATURES=1` is set. A release promoted before CI started signing images has no signatures, so a rollback with `LAB_RELEASE=<older sha>` on a machine with cosign stops with `NOT SIGNED`; to go back to it on purpose, pass `LAB_SKIP_SIGNATURE_CHECK=1`, which also warns that the check was skipped. `images.env` is only replaced after the pull succeeds. If the anonymous pull fails because the GHCR packages are private, the script stops and explains the two ways out: make the packages public, or run `docker login ghcr.io` on the VPS with a token that has only `read:packages`. As an emergency path, `LAB_BUILD_ON_VPS=1 scripts/deploy-vps.sh` builds the images on the server from the current `HEAD`, one at a time under `nice` and `ionice`, and deletes `images.env` only after the build succeeds. It refuses a dirty working tree unless you pass `LAB_ALLOW_DIRTY=1`. The whole flow is in [PIPELINE-DE-CI.md](PIPELINE-DE-CI.md).

On your machine you need Node.js with npm, plus `ssh` and `rsync`. The console is built locally by `scripts/vps/build-console.sh`, which runs `npm ci` in `clients/typescript` and `clients/web` whenever `node_modules` is missing or `package-lock.json` changed since the last install. That matters because the console imports the typed client straight from `clients/typescript/src`, so a clean checkout without the client's dependencies used to fail the build with `TS2307` on `openapi-fetch`. You can run the script on its own to check the build without touching the server.

## Ledger roles on the Postgres that already exists

The VPS Postgres already holds data, because the Accounts statement search and the saga state live in the `ledger` database. The deploy applies the Ledger role split to it ([LEDGER.md](en/LEDGER.md#least-privilege-in-postgres-and-the-book-check)) without wiping anything. The next run of `scripts/deploy-vps.sh` does the following, and every later run repeats it with no side effect:

1. It writes `LEDGER_APP_PASSWORD` to `/srv/lab/.env` if it isn't there yet (`openssl rand -hex 24`). The password is never printed.
2. It adds the `ledger` image to the ones read from `release.json` and to the pull by digest, which now writes `LAB_IMAGE_LEDGER` to `/srv/lab/images.env`.
3. Once the stack is healthy, it runs `docker compose --profile migrate run --rm -T ledger-migrate` against the same `postgres-data` volume. The job connects as `lab` and, in a single transaction, creates the Ledger tables that are missing, the append-only and `TRUNCATE` triggers, the `ledger_app` role and its privileges. Tables that already exist, like the `statement_search_*` ones, don't change, and `ledger_app` gets nothing on them. The job also revokes any membership `ledger_app` holds in another role and takes `TEMPORARY` on the `ledger` database away from `PUBLIC`, which affects no service on the VPS, because every other one connects as `lab`, a superuser. If the job refuses, the deploy stops with the stack up and the database as it was.
4. It runs `verify` as `ledger_app`, read only, and prints the result per tenant. A drift becomes a warning in the deploy log and doesn't take the demo down.

`ledger-migrate` lives in the `migrate` profile, so the usual `up -d` neither starts it nor leaves anything of it running. The deploy only runs steps 3 and 4 when the release's compose file defines the service, so rolling back to an older release keeps working, and the tables and the role stay where they are. To repeat it by hand on the server, with the images of the release that is live:

```bash
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate'
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate verify'
```

When `verify` reports a drift, no journal booked through the service clears it, and the ops item reopens every night. The runbook is in [Closing an incident](en/LEDGER.md#closing-an-incident), and the owner's commands run through the same job, once you've investigated. For an edited line, `correct-journal` books the correction onto the tenant's suspense account, sets the balances and accepts the journal in one transaction. `repair-balances` is only for a balance edited on its own, and refuses while an edited journal is left uncorrected. `accept-journal` is for a journal whose money was already settled some other way:

```bash
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate correct-journal TENANT REFERENCE ACCOUNT "incident"'
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate repair-balances'
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate accept-journal TENANT REFERENCE "incident and how its money was settled"'
```

To check the role without opening `.env`, run `ssh darktube "cd /srv/lab/app/deploy/vps && docker compose --env-file /srv/lab/.env -p lab exec -T postgres psql -U lab -d ledger -c '\du ledger_app'"`. The output has to show the role without `Superuser`, `Create role` and `Create DB`, and swapping `\du ledger_app` for `\drg ledger_app` must list no membership at all. If the role ever has to go, run this as `lab` in the `ledger` database: `DROP OWNED BY ledger_app; DROP ROLE ledger_app;`.

## Reset and removal

```bash
scripts/reset-vps.sh            # apaga os volumes do lab, semeia de novo
scripts/teardown-vps.sh --yes   # tira o bloco do proxy, a stack, as imagens e /srv/lab
```

Both touch only the `lab` project, the marked block of the Caddyfile and `/srv/lab`.

## Verification

`scripts/smoke-public.sh` (`DEMO_PASSWORD` variable, `LAB_URL` optional) checks all of this over HTTPS: a valid certificate, HSTS and CSP, the 80 to 443 redirect, `/dev/outbox` unavailable, sign-up closed, a login without the CSRF header rejected, a login through the BFF, the `__Host-` cookie with `HttpOnly`/`Secure`/`SameSite=Strict`/no `Domain`, a login body with no token, a deposit, a balance event arriving over SSE without buffering, a completed transfer, a receipt code that leads to the same transfer and a malformed code answered with 404, a statement search that finds a text from the statement and an empty search answered with 400, tenant analytics answered with 403 for a regular customer, a forged waiting room token rejected, a write without CSRF rejected, logout, and a rejected cookie replay.

To run Playwright against the public URL: `cd clients/web && DEMO_PASSWORD=... npx playwright test -c playwright.public.config.ts --output=/tmp/pw-public`.

## Limits, stated plainly

- It's a single node, with no high availability, so if the VPS goes down, the demo goes down with it. The other applications on the VPS share CPU and disk with it.
- `accounts-api` runs as a single replica with no L7 gateway. The two replicas behind YARP, with a readiness probe and draining, exist only in the local stack (`make up-gateway`, [GATEWAY.md](en/GATEWAY.md)).
- The data is demo data and can be wiped at any time (`reset-vps.sh`). There's no backup.
- Anyone with the demo password logs in as the three users and changes the same balances. That's on purpose, and the caps above limit the damage.
- Email delivery to real providers hasn't been exercised, only SMTP up to Mailpit.
- There's no Kafka, checkout, Ledger or observability on the VPS, so what the demo shows is the accounts and transfers part with event sourcing. The Ledger migration job runs there on every deploy, but it only prepares the database and the `ledger_app` role, and so far the path has been proven in CI and against a local Postgres 16, not on the VPS.
- The VPS proxy has no Cloudflare in front of this host (direct DNS). If the Cloudflare proxy is turned on, the client IP rule changes (see `Cf-Connecting-Ip`).
- No load test or offensive security test was run against the public URL.
