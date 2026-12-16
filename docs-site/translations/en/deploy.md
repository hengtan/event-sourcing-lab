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
| `redis` | BFF sessions and hot cache | 96 MB (`maxmemory` 64 MB) |
| `mailpit` | inbox for Identity's SMTP, internal network only | 64 MB |

The caps add up to about 2.8 GB, but the consumption measured right after the deploy and the smoke run was about 1 GB.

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

## Production configuration

- Every .NET service runs with `ASPNETCORE_ENVIRONMENT=Production`. The `fake` email provider and `/dev/outbox` refuse to start in Production, so they aren't enabled (the endpoint answers 404 inside the network).
- With `Bff:SecureCookies=true`, the cookie is `__Host-lab_session`, `HttpOnly`, `Secure`, `SameSite=Strict`, with no `Domain`.
- HSTS, CSP and the other headers come from `deploy/vps/edge/Caddyfile` (the same ones as in `clients/web/deploy/Caddyfile`).
- The secrets `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY`, `ADMIN_API_KEY`, `POSTGRES_PASSWORD` and `DEMO_PASSWORD` are generated on the server on the first run and live in `/srv/lab/.env` (mode 600, owned by the deploy user). None of this goes into git. To read the demo password, run `ssh darktube "grep DEMO_PASSWORD /srv/lab/.env"`.
- The limits are on and tighter than on the laptop: login 6 per minute per IP, sign-up 2, Identity global 120, BFF global 600 and writes 60 per minute, write concurrency 32, at most 200 transfers in flight (100 per tenant), 3 SSE streams per client and 3 emails per hour per address.

## Email and sign-up in the demo

Real email delivery hasn't been proven, and confirming an account requires opening the link you receive. That's why open sign-up is **closed** in the demo: `edge` answers 403 (`demo.registration_closed`) to any `/api/identity/customers*` route. You get in through pre-registered users, which `scripts/seed-demo.py` creates through the real flow (sign-up, reading the token from the Mailpit inbox, confirmation, login). The password is the value of `DEMO_PASSWORD` on the server, and whoever publishes the demo shares it along with the address.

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

The script is idempotent and runs in this order: it finds the release CI promoted, checks out that commit cleanly into a temporary directory, takes the deploy lock on the server, checks the available memory (and stops if there is less than 7 GB of headroom and the stack doesn't exist yet), builds the console, syncs the code with `rsync`, generates the missing secrets, writes the digests to `/srv/lab/images.env` and pulls the images, syncs the console, brings up the stack with `--no-build`, waits for the health checks, seeds the users (once), adds the proxy block and runs `scripts/smoke-public.sh` against the public address. The variables are `LAB_SSH` (default `darktube`), `LAB_HOST`, `LAB_DIR`, `LAB_RELEASE`, `LAB_WAIT_MINUTES`, `LAB_ALLOW_TAG_FALLBACK`, `LAB_BUILD_ON_VPS`, `LAB_ALLOW_DIRTY`, `LAB_HEALTH_TRIES`, `LAB_ROLLBACK`, `LAB_RESTORE_KEPT` and `LAB_REHEARSE_BROKEN`. Before it replaces anything, the script keeps the running release so it can go back to it, as the rollback section below explains.

This digest path is written but hasn't run against the server yet. Nothing is compiled on the VPS. Without `LAB_RELEASE`, the script takes the latest successful CI run for a push to `main`; with `LAB_RELEASE=<sha>`, it takes that commit's run and stops if it didn't pass. The digests come from the run's `release.json`, and if it can't be read the script stops; only with `LAB_ALLOW_TAG_FALLBACK=1` does it accept the digests the `sha-<commit>` tags point at now, which may have moved. The console, the compose file, the Caddyfile and the seed come from a clean checkout of the release commit (`git worktree add` into a temporary directory that is removed at the end), so no uncommitted file from your tree reaches the VPS. `images.env` is only replaced after the pull succeeds. If the anonymous pull fails because the GHCR packages are private, the script stops and explains the two ways out: make the packages public, or run `docker login ghcr.io` on the VPS with a token that has only `read:packages`. As an emergency path, `LAB_BUILD_ON_VPS=1 scripts/deploy-vps.sh` builds the images on the server from the current `HEAD`, one at a time under `nice` and `ionice`, and deletes `images.env` only after the build succeeds. It refuses a dirty working tree unless you pass `LAB_ALLOW_DIRTY=1`. The whole flow is in [PIPELINE-DE-CI.md](PIPELINE-DE-CI.md).

On your machine you need Node.js with npm, plus `ssh` and `rsync`. The console is built locally by `scripts/vps/build-console.sh`, which runs `npm ci` in `clients/typescript` and `clients/web` whenever `node_modules` is missing or `package-lock.json` changed since the last install. That matters because the console imports the typed client straight from `clients/typescript/src`, so a clean checkout without the client's dependencies used to fail the build with `TS2307` on `openapi-fetch`. You can run the script on its own to check the build without touching the server.

## Rollback by digest

This section shows what happens when a new release doesn't come up healthy, how to go back to the previous one without building anything, and why the rollback target only moves once a release has proven it is healthy.

The server keeps two copies of a release, and they do different jobs. The first, `/srv/lab/running`, is the release that was live when the run started: `images.env` with its digests, its commit (`release.sha`), the compose file, the Caddyfile, the console and the smoke (`smoke-public.py` and the `smoke-public.sh` wrapper that calls it). The script takes it before any file changes and uses it only to undo the run in progress. The second, `/srv/lab/prev`, holds the same things and is what `LAB_ROLLBACK=1` goes back to. It changes in exactly one place: once the new release passes its health checks and smoke, the script marks that release as proven in `/srv/lab/release.proven`, which records its digests and commit, and only then promotes the `running` copy to `prev`. So no failed deploy, no rehearsal and no rollback ever touches the target.

The proven mark fails closed. Right after the snapshot, and before any file on the server changes, the deploy deletes `release.proven`, and the docs deploy does the same. The mark comes back in only two ways: the release passes its health checks and smoke, or a deploy that stopped before the swap puts every file back from `running`, in which case the mark it had comes back with them. A put-back that fails leaves the live release unproven, so its digests can never become the target next to files of a release that never ran.

The replaced release only becomes the target when it meets three conditions, and when one fails the target stays where it was and the script tells you why. It has to pin all six images by digest, which rules out a first deploy, a stack built on the server and a release a docs deploy has changed, since that deploy drops `docs` and `study` from `images.env`. It has to have been marked as proven when the deploy started, which rules out a broken release left running because there was nothing to go back to, and a release whose files a docs deploy or a failed put-back left unchecked. And it has to differ from the new one, in its digests or its commit, because redeploying the live release must not wipe the target. That means the target can sit more than one release back: if the replaced release was built on the server, for example, `prev` keeps the last proven release pinned by digest that came before it. With a docs deploy between every two deploys by digest, the target never moves, which is the price of never trusting a release nobody checked.

If the deploy stops before it touches the stack, for example because the pull failed, the script puts the live release's compose file, Caddyfile and smoke back from `running` and exits with 1, since no container was replaced and `images.env` never changed. That also holds when the server has no `images.env` because the running stack was built on the server. The console is synced only after the swap, so a deploy that stops earlier never changes what the public page serves. If that put-back fails too, the script says so with `PUT-BACK FAILED` and exits with 3. Once the stack has been replaced, any failing step (the health checks, the seed, the proxy or the smoke) makes it restore the digests from `running`, run `compose up -d`, wait for the health checks, rerun that release's smoke, mark it as proven again and exit with 2, telling you a rollback happened. The message gives two times: how many seconds the lab ran the failed release, counted from the swap of `images.env` to the previous release's passing smoke, and how much of that the rollback itself took. Nothing before the swap counts, because no container changes until then.

The first deploy by digest replaces a stack built on the server, which has no `images.env`. If it fails, the rollback goes back to that stack: it puts its files back, removes `images.env` and runs `compose up -d --no-build`, which starts the `lab/*:local` images still on the server. That works only while those images exist, so a rollback after a `docker image prune` fails its health checks and exits with 3. When the failed run was itself a `LAB_BUILD_ON_VPS=1` build over a stack built on the server, it has just rebuilt those images, so the script does not pretend to roll back and exits with 3.

It exits with 3 when there is no previous release at all (nothing ran before the first deploy), when the previous one could not be put back, or when it came back but failed its health checks or smoke. The message says which of those happened.

The console comes back through `rsync --delete` into the same directory, because the edge bind-mounts `/srv/lab/web` and a recreated directory would leave the container serving the old one. A rollback doesn't undo a schema change, so until versioned migrations exist, a release that changes the schema can't count on it.

The copy in `running` is deleted only once the live release is proven again, or when it holds nothing to go back to. Every other ending keeps it: an exit 3, a put-back that failed, a run cut off before it settled. In those cases the script prints `KEPT:` with the commit it holds. Ctrl-C, SIGTERM and SIGHUP end the script with 128 plus the signal and go through the same cleanup, so a deploy stopped during its health wait still rolls back. The next deploy or `LAB_ROLLBACK=1` deletes a leftover `running` only when the live release is proven or is the same release, file for file. Otherwise it refuses and exits with 1 without changing anything, and `LAB_RESTORE_KEPT=1 scripts/deploy-vps.sh` puts the kept release back, brings up the stack, runs the smoke kept with it, marks it as proven and deletes the copy. If the kept release fails its checks, the script exits with 3 and keeps it. When you know nobody needs it, the refusal message gives the `rm -rf` that removes it instead.

To roll back on demand, run `LAB_ROLLBACK=1 scripts/deploy-vps.sh`. It takes the same lock, keeps the live release in `running`, restores the digests and files from `prev`, brings up the stack and runs the smoke that was kept with them. If the snapshot of the live release fails, it exits with 1 before touching anything. If the target doesn't pass, or the run is stopped before it does, the script puts the release that was live back, runs its smoke and exits with 2; if that one fails too, it exits with 3 and leaves the copy in `running`. No rollback, automatic or on demand, moves the target. So after an automatic rollback, `LAB_ROLLBACK=1` takes you to the release before the one that is live. After a `LAB_ROLLBACK=1`, `prev` and the live release are the same, and a second `LAB_ROLLBACK=1` refuses and exits with 1 without touching anything, because it would change nothing. It also exits with 1 when there is no target yet, which lasts until a proven release pinned by digest is replaced by another one that passes too. To move to any other release, deploy it with `LAB_RELEASE=<commit>`. There is only one step back: `prev` holds one release, not a history. The promotion swaps the whole directory in one go (the old target moves to `prev.old` and the new copy takes its place), and if it is cut off halfway, the next deploy or rollback puts the old target back before doing anything else.

Every deploy, rollback and docs deploy appends one line to `/srv/lab/releases.log`, which only grows: the UTC time, the commit, the result (`ok`, `failed-<step>`, `rolled-back`, `rollback-failed`, `manual-rollback`, `manual-rollback-failed`, `manual-rollback-interrupted`, `manual-rollback-undone`, `kept-restored`, `kept-restore-failed`, `docs-ok`, `docs-rolled-back` or `docs-rollback-failed`), the smoke result and the digests left running. `scripts/deploy-docs-vps.sh` shares the lock, the log and the edge restart, but keeps its own rollback, backing up the Caddyfile, the compose file and `images.env` in `/srv/lab/backups`. When that rollback cannot put one of them back, it says `DOCS ROLLBACK INCOMPLETE` and exits with 3. It doesn't touch `/srv/lab/prev`, so a `LAB_ROLLBACK=1` after a docs deploy undoes that deploy too: the old `docs` and `study` digests and the old Caddyfile come back. After a rollback like that, run `deploy-docs-vps.sh` again. Because a docs deploy drops `docs` and `study` from `images.env` and removes the proven mark, the release it leaves running doesn't become the target on the next deploy.

### Rehearsing a broken release

`LAB_REHEARSE_BROKEN=1 LAB_RELEASE=<live commit> scripts/deploy-vps.sh` rehearses the rollback without pushing broken code to `main`. The script only accepts the release that is already live, which means the resolved `images.env` has to match the server's byte for byte, so no schema changes. After a docs deploy that is never the case, and the script says so: deploy a release by digest first, then rehearse it. Like any deploy, the rehearsal keeps the live release in `running` and rolls back from there. It always ends before the point where the target moves, so `/srv/lab/prev` stays intact and a `LAB_ROLLBACK=1` after the rehearsal still takes you to the release before. The copy in `running` is deleted at the end, unless the rehearsal's rollback fails and someone needs it. The script writes a compose override that exists only for the rehearsal, `/srv/lab/rehearse-broken.yml`, which makes `transfers` listen on port 8081, where nothing calls it. The health check through the edge fails, the rollback brings the same release back without the override, the smoke passes and the script exits with 2. If the override breaks nothing, the rehearsal proved nothing: the script still restores the release and exits with 1. `LAB_HEALTH_TRIES` (90 attempts by default, one every 3 s) shortens the wait.

The rehearsal proves that the script notices a broken release and brings it back, but it puts back the same digests, so Compose recreates only `transfers`. A real rollback recreates every app service whose digest changed, so its time has to be measured with a real deploy of A, then B, then a rollback to A.

### What is proven

`make deploy-test` runs `tests/Scripts/deploy-rollback.test.sh`, which also runs in the CI checks job. The test runs the real `deploy-vps.sh` and `deploy-docs-vps.sh` against a fake server in a temporary directory: `ssh`, `docker`, `gh`, `npm`, `curl` and the smoke are replaced by local stand-ins, while the server's files are real. The fake `ssh` can drop the connection on a chosen command, and some scenarios send real signals to the script. It covers 41 scenarios in six groups.

- Deploys and automatic rollbacks: a healthy release gets recorded and marked as proven, with no target after the first deploy; a failed health check and a failed smoke both roll back, exit with 2, run the previous release's smoke and create no target; a first deploy with nothing to go back to and a broken previous release both exit with 3; a failed pull puts the files back, including on a stack built on the server; a failed first deploy by digest over a stack built on the server goes back to that stack, while a failed build on the server over one exits with 3 without claiming a rollback; a deploy stopped by SIGTERM during its health wait rolls back; the recovery message counts from the swap of `images.env`; the rollback runs the previous release's `smoke-public.sh`; and a healthy release still exits with 0 when its log line can't be written.
- When the target moves and when it doesn't: deploying A and then B makes A the target; a deploy that fails before the swap keeps A as the target and puts B's smoke back, so the next successful deploy promotes B with the right smoke; `LAB_ROLLBACK=1` right after a failed pull still takes you to A; an automatic rollback of C keeps A, so the next `LAB_ROLLBACK=1` takes you to A and a second one refuses; a broken first release never becomes the target; redeploying the live release keeps the target; a stack built on the server and a release changed by a docs deploy never become the target, not even after an automatic rollback brings that release back and marks it as proven; and an interrupted promotion puts the old target back.
- A put-back that fails or a run that stops: a deploy whose put-back fails exits with 3, leaves the console of B untouched and B unproven, the next deploy refuses, `LAB_RESTORE_KEPT=1` brings B back and only then does B become the target with its own compose file and smoke; a release kept after a rollback that could not put it back survives `LAB_ROLLBACK=1`; `LAB_RESTORE_KEPT=1` refuses when nothing is kept and keeps a release that fails its checks; and a leftover copy never blocks a deploy when the live release is the same or proven.
- On-demand rollbacks: going back to the previous release without moving the target; refusing when there is no target, after an automatic rollback of the second release and when run twice in a row; exiting with 1 and changing nothing when the snapshot of the live release fails; putting the live release back and exiting with 2 when the target fails or when Ctrl-C stops the run; and exiting with 3 when both fail, with nothing marked as proven and the copy in `running` kept.
- Rehearsals: one that breaks and recovers; one whose override breaks nothing, which still recovers, exits with 1 and creates no target; one that refuses a release that isn't live, and one that refuses after a docs deploy and says why; and one that leaves the target alone, so deploying A, deploying B, rehearsing B and then running `LAB_ROLLBACK=1` puts A back.
- Docs deploys: one that fails takes the proven mark away, one whose rollback cannot put the compose file back exits with 3 and that release never becomes the target, one stopped by SIGTERM rolls back, and one whose log line can't be written still exits with 0.

That proves the decision and the order of the steps, not the server. Neither the rollback nor `LAB_RESTORE_KEPT=1` has run against the VPS yet, and the recovery time of a real rollback still has to be measured with a real A to B to A run.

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
- There's no Kafka, checkout, Ledger or observability on the VPS, so what the demo shows is the accounts and transfers part with event sourcing.
- The VPS proxy has no Cloudflare in front of this host (direct DNS). If the Cloudflare proxy is turned on, the client IP rule changes (see `Cf-Connecting-Ip`).
- No load test or offensive security test was run against the public URL.
