# Demo guide: scripts, break-it-on-purpose and the public lab

> The two scripts below overlap, so there is now a single reference script: [the 12-minute tour](../../docs-public/content/en/walkthrough.md) ([PT](../../docs-public/content/pt/walkthrough.md)), five stops through the live demo where every claim names the test that proves it or a measured number. A CI check (`docs-public/tests/walkthrough.test.mjs`) fails when a quoted test disappears, a measured number no longer appears in its document or the run counts drift. Parts A and B stay here as study material.

Portuguese originals: [DEMO.md](../DEMO.md) (checkout and saga script, in Portuguese) and [DEPLOY.md](../DEPLOY.md) (public demo). The existing English script [DEMO-EN.md](../DEMO-EN.md) is kept as it is, and this file merges it with the Portuguese one.

> **In plain words**
> - There are two ten-minute scripts. Script A shows the money side (ledger, reconciliation, SLO alert, agent tools), and script B shows the checkout side (event sourcing, orchestrated saga, choreography, dual write).
> - Everything in the scripts was run for real. The output shown comes from `make demo-product` (script A) and `make demo` (script B).
> - Each script has a "break it on purpose" list: tests that kill, race or replay things and show that the system stays correct.
> - A public version of the lab runs at https://lab.mocktstudio.com on one VPS. Open sign-up is closed there, so it comes with pre-created users.
> - The last section of each part says what the demo does NOT prove: real banks, latency, several nodes.

Which script should you use? DEMO-EN.md is the more recent one, centered on the double-entry ledger, the simulated bank and the agent tools, while the Portuguese DEMO.md is the older checkout walkthrough (saga, choreography, dual write, hardening). Both are translated below. The test count quoted in script B (178) belongs to that older script and may be out of date, and this document doesn't re-verify it.

## Part A. Ten-minute demo, money lifecycle (from DEMO-EN.md)

Every command below was run against the stack in this repository, and the output shown is from `make demo-product`.

### Before you start

```bash
cp .env.example .env
make key                 # paste the value into PRIVACY_MASTER_KEY in .env
openssl rand -base64 48  # paste into AUTH_SIGNING_KEY in .env
openssl rand -base64 48  # paste into BFF_SESSION_KEY in .env (the BFF refuses to start without it)
make key                 # paste into PASSWORD_PEPPER in .env (Identity refuses to start without it)
make up-agents           # EventStoreDB, Postgres, FakeBank, Ledger and AgentTools
make demo-product        # the money lifecycle in about 2 seconds
```

Keep the Jaeger UI open at http://localhost:16687 (`make up-tracing`) and the console at http://localhost:5173 (`make web`, always through `localhost`).

### Script

| Time | Topic | Show | Say |
|---|---|---|---|
| 0:00 | Framing | The diagram in the README | "There's an event sourced core, a double-entry ledger as the source of truth for money, and everything external sits behind a port I can simulate now and swap later." |
| 1:30 | Money lifecycle | `make demo-product`, steps 1 to 3 | "We fund a wallet, open a term deposit with the merchant reward paid upfront, then authorize, capture and settle a card payment. Each step is a command against an aggregate and a balanced journal entry." |
| 3:30 | The books balance | Step 5, `balanced True, sumMinor 0` | "A trial balance that doesn't sum to zero is a bug, so both a test and an alert watch it." |
| 4:30 | Reconciliation | Step 4, then `docs/BANCO-SIMULADO.md` | "We compare the bank statement with our books. Anything that doesn't match opens an ops item with an owner and an SLA, instead of being fixed silently." |
| 6:00 | Failure on purpose | `docs/SLO.md`, the live proof section | "I stopped FakeBank under steady traffic. 40% of reconciliations returned 503, and the fast-burn page alert reached the alert sink about two minutes later. It resolved after I restarted the bank." |
| 7:30 | Agents | Step 6 | "The agent gets a token with one scope, the tenant comes from the token, and every call lands in a hash-chained audit log. A statement call without the scope is refused, and it's still audited." |
| 9:00 | Close | The proof matrix in the README | "Here's what I proved, what I simulated, and what I can't prove without the real provider." |

### Break it on purpose

1. Show concurrency with `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: four simultaneous withdrawals hit an account holding 100, and exactly three succeed.
2. Show replay by deleting the read model and rebuilding it from the event store: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.
3. Show duplicate and stale deliveries with `The_same_event_applied_twice_changes_nothing`, and with `A_replayed_webhook_is_refused_once_its_timestamp_is_too_old` for the webhook signature window.
4. Kill the orchestrator mid-saga. After a restart, the transfer finishes without debiting twice.

### If something goes wrong live

| Symptom | Likely cause | Fix |
|---|---|---|
| `AUTH_SIGNING_KEY is not set` | `.env` is missing the key | Generate one and rerun |
| 401 from the Ledger | The key differs between `.env` and the running containers | Recreate the containers after changing it |
| Step 6 fails | AgentTools isn't up | `make up-agents` |
| The screen says the service is unreachable | It was opened through `127.0.0.1` | Use `http://localhost:5173` |
| The console signs out right after sign in, or every call is 403 `csrf.rejected` | The page was opened from an origin that isn't in `Bff:AllowedOrigins` (`FRONT_ORIGIN`) | Use `http://localhost:5173`, or set `FRONT_ORIGIN` and recreate the BFF |
| A `BFF_SESSION_KEY` error when the stack starts | The key is missing from `.env` | Generate one and run `make up-bff` |

### What this demo does not prove

- It doesn't prove anything about real banks, real card networks or real KYC providers, because everything external is simulated.
- It doesn't prove latency or throughput, because nothing was measured.
- It doesn't prove a real Azure deployment. `deploy/azure/main.bicep` compiles and passes the linter in CI, but it was never deployed.
- It doesn't prove anything about several nodes, because every piece runs as a single instance.

## Part B. Ten-minute demo, checkout and saga (from the Portuguese DEMO.md)

Everything here was actually run, and the output shown comes from `make demo`.

### Before you start

```bash
make key                 # paste the value into PRIVACY_MASTER_KEY in .env, once
make up-checkout up-transfers   # also starts the BFF; needs BFF_SESSION_KEY in .env (openssl rand -base64 48)
make demo                # confirms everything is up; takes about 9 seconds
```

Keep EventStoreDB open at http://localhost:2113 (Stream Browser tab) and, if you ran `make up-all`, the Kafka UI at http://localhost:8080.

### Script

| Time | Topic | Show | Say |
|---|---|---|---|
| 0:00 | Opening | The diagram in the README | "There are three problems here: state that changes, writing to two places, and data that can't be erased." |
| 1:00 | Event sourcing | `make demo`, block 1. Then the stream `account-{id}` in EventStoreDB | "There's no balance column, because the balance is the sum of the events. And sending the same `Idempotency-Key` again doesn't debit twice." |
| 3:00 | Orchestrated saga | Block 2: the transfer to an account that doesn't exist | "The debit already happened, and you can't undo an event. So the saga records a refund. Look at the history: `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`." |
| 5:00 | Choreography | Block 3: a second order without stock | "Six services, and none of them calls another. Inventory publishes `stock.rejected` and Orders cancels by itself, which means the event is in charge." |
| 6:30 | Dual write | `docs/DUAL-WRITE.md` and the test `DualWriteTests` (English: [DUAL-WRITE.md](DUAL-WRITE.md)) | "Writing to the database and publishing to Kafka are two writes, so if the process crashes in the middle, a message is lost. The outbox writes both in the same transaction, and the test kills the process between them to prove nothing gets lost." |
| 8:00 | Hardening | Blocks 3 and 4 | "The same `correlation id` appears in Orders, Inventory, Payments and Invoices. And when the customer is erased, the e-mail disappears from the API, the table and the topic, because the key is gone." |
| 9:30 | Close | `make test` | "That's 178 tests against real EventStoreDB, MongoDB, Postgres and Kafka. What was left out is listed in the hardening document." (The 178 figure is from the original script.) |

### Break it on purpose

These demonstrations are worth more than the happy path, because they show the system recovering:

1. Kill the orchestrator mid-saga. The test `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` really does it and checks that the debit happened only once. To show it live, run `dotnet test --filter Killing_the_service`.
2. Show concurrency with `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: four simultaneous withdrawals hit an account of 100, and exactly three go through.
3. For dual write, run `DualWriteTests` and open the test that reproduces the lost message before you show the outbox fixing it.
4. For replay, delete the read model and rebuild it by replay: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.

### If something goes wrong live

| Symptom | Likely cause | Fix |
|---|---|---|
| A checkout service doesn't start | `PRIVACY_MASTER_KEY` is empty | Run `make key` and paste the value into `.env` |
| `make demo` hangs on block 3 | Kafka is still starting | Wait 20 seconds and run it again |
| EventStoreDB is slow | amd64 image emulated on an arm64 Mac | That's normal, it's just slower |
| Order stuck in `Pending` | Consumer restarting | Query again in a few seconds |

### What this demo does not prove

- Latency and throughput weren't measured. When it's idle, the orchestrator polls every 250 ms.
- The lab runs one node of each thing on purpose, so nothing here says anything about several nodes.
- The demo services publish the outbox through the relay, not through CDC. The Debezium connector has an automated test in its own containers (`make test-cdc`), but the demo does not register it for you.

## Part C. The public lab at https://lab.mocktstudio.com (from DEPLOY.md)

The console, the BFF and the account services run on a VPS of their own, behind real TLS. This part tells you what comes up, how to bring it up, how to reset it and what the demo doesn't prove. Screenshots: [light theme](../imagens/live-console-light.png) and [dark theme](../imagens/live-console-dark.png).

### What runs

It's a Docker Compose stack in `/srv/lab` (project `lab`), taken from `deploy/vps/docker-compose.yml`:

| Service | Role | Memory ceiling |
|---|---|---|
| `edge` (Caddy) | serves the static console and forwards `/bff/*` and `/api/*` to the BFF | 64 MB |
| `bff` | cookie session, proxy to the services | 256 MB |
| `identity` | sign-up, login, TOTP | 256 MB |
| `accounts-api` | accounts, deposits, withdrawals, statement, SSE | 256 MB |
| `transfers` | transfer saga | 256 MB |
| `eventstore` | EventStoreDB | 768 MB (chunk and stream caches reduced) |
| `mongo` | projections and revocation (WiredTiger cache of 0.25 GB) | 512 MB |
| `postgres` | saga state | 256 MB |
| `redis` | BFF sessions and hot cache | 96 MB (`maxmemory` 64 MB) |
| `mailpit` | inbox for Identity's SMTP, internal network only | 64 MB |

The ceilings add up to about 2.8 GB, while the consumption measured right after deploy and smoke was about 1 GB.

Kafka, Debezium, the six checkout services (orders, inventory, payments, invoices, notifications, antifraud), Ledger, FakeBank, AgentTools and observability don't run here. The orders, inventory and privacy screens depend on checkout, so the public console is built with `VITE_LAB_COMMERCE=off`, which removes those items from the menu. The operations screen (Ledger) only appears for staff and isn't available. All of these services stay in the repository and in the local stack.

### Network and exposure

- The VPS proxy (`proxy-caddy`) terminates TLS (automatic Let's Encrypt) and forwards `lab.mocktstudio.com` to the `lab-edge` container over the `web` network. The script adds the Caddyfile block between the markers `# >>> lab` and `# <<< lab`, after taking a backup, and reloads it only if `caddy validate` passes. If validation fails, the file goes back to the backup.
- No port is published on the host beyond ports 80 and 443 of the proxy that already existed. Everything else lives on the `lab_internal` network (`internal: true`, no route out, fixed subnet 10.77.77.0/24).
- Only `edge` touches both networks, so the public domain reaches only the console and the BFF's `/bff/*` and `/api/*` routes. Kafka doesn't exist here, and EventStoreDB, Mongo, Postgres, Redis, Identity, Accounts, Transfers and Mailpit have no path from outside.
- The visitor IP flows from `proxy-caddy` to `edge` (`X-Forwarded-For`), from `edge` to the BFF and from the BFF to Identity, which means the per-IP limit applies per person. The BFF and Identity only trust that header when it comes from 10.77.77.0/24.

### Hardened containers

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

### Production configuration

- Every .NET service runs with `ASPNETCORE_ENVIRONMENT=Production`. The `fake` e-mail provider and `/dev/outbox` refuse to start in Production, so they're not turned on (the endpoint answers 404 inside the network).
- With `Bff:SecureCookies=true`, the cookie is `__Host-lab_session`, `HttpOnly`, `Secure`, `SameSite=Strict`, with no `Domain`.
- HSTS, CSP and the other headers come from `deploy/vps/edge/Caddyfile` (the same as `clients/web/deploy/Caddyfile`).
- The secrets `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY`, `ADMIN_API_KEY`, `POSTGRES_PASSWORD` and `DEMO_PASSWORD` are generated on the server at first run and kept in `/srv/lab/.env` (mode 600, owned by the deploy user). None of it goes to git.
- The limits are on and tighter than on the laptop: login 6 per minute per IP, sign-up 2, Identity global 120, BFF global 600 and writes 60 per minute, write concurrency 32, at most 200 transfers in flight (100 per tenant), 3 SSE streams per customer, 3 e-mails per hour per address.

### E-mail and sign-up in the demo

Real e-mail delivery wasn't proven, and confirming an account requires opening the link you receive. That's why open sign-up is **closed** in the demo: `edge` answers 403 (`demo.registration_closed`) to any `/api/identity/customers*` route. You get in through pre-registered users, which `scripts/seed-demo.py` creates through the real flow (sign-up, reading the token from the Mailpit inbox, confirmation, login). The password is the server's `DEMO_PASSWORD` value, and whoever publishes the demo shares it together with the address. It isn't written in the repository documents.

In the demo, the console's sign-in screen says that sign-up is closed and points to the table below, and both that screen and the sidebar carry a link back to the documentation at `/docs/`. The note and the links come from three build variables (`VITE_LAB_DOCS_URL`, `VITE_LAB_DEMO_GUIDE_URL` and `VITE_LAB_DEMO_GUIDE_URL_PT`) that `scripts/vps/build-console.sh` sets, and the script fails if the address of the list doesn't reach the bundle. A local build without those variables shows neither the note nor the links. The list link points at this section's heading on GitHub, so renaming the heading means adjusting the script. The option to create an account is still on the screen, and anyone who uses it gets the refusal from `edge`.

| User | Tenant and currency | What it has |
|---|---|---|
| `ana@uk.demo.test` | uk, GBP | current account and savings |
| `diego@uk.demo.test` | uk, GBP | current account and savings (the other user in the same tenant, for transfers between people) |
| `bruno@us.demo.test` | us, USD | current account and savings |
| `carla@br.demo.test` | br, BRL | current account and savings |
| `smoke@uk.demo.test` | uk, GBP | two empty accounts, used only by `smoke-public`, which deposits and transfers into them; do not use it to look at the demo |

Each of the first four gets two accounts and 60 days of simulated history (payroll or salary on its own cycle, rent, bills, subscriptions, groceries, eating out, transport, larger purchases, refunds, cash withdrawals, savings transfers and interest), with amounts and merchant names in their currency, plus the transfers below. How the history is timed and proved is in [Public demo](../DEPLOY.md) (`scripts/verify-seed-timeline.py`). "Savings" is just the customer's second account: the model has no account name or type, so the console shows both as a current account.

The seed runs these transfers through the saga: current to savings for each person (completed), ana to diego and diego to ana (completed, same tenant), one from ana's savings that's larger than the balance (it ends `Compensated` with "Insufficient funds", without taking money), and bruno to ana and ana to bruno across tenants. The app doesn't let a transfer cross tenants, so the debit happens, the destination account "was not found", and the saga compensates by returning the amount. That's the demonstration of a failed transfer with compensation. No transfer is left in flight, because the saga finishes in milliseconds and can't be held in the middle without touching storage, so that wasn't done.

Balances at the end of the history vary with the deploy date (for example, ana ends between about 1,700 and 2,600 GBP on current, and about 606 GBP on savings). They also change as people use the demo, until the next `reset-vps.sh`.

The seed is idempotent. If all users already have accounts, it does nothing, and if it finds a user with only one account (an interrupted seed), it refuses and asks for `reset-vps.sh`. A stray account can't be deleted through the real flow (the event log only grows), so cleaning up junk means running the reset.

Mailpit stays on the internal network only, with no port and no public route, and its interface isn't exposed, not even behind a password.

### Deploy and update

```bash
scripts/deploy-vps.sh
```

The script is idempotent and runs in this order: it checks available memory (and stops if there is less than 7 GB of headroom and the stack doesn't exist yet), builds the console, syncs the code with `rsync`, generates the missing secrets, builds the images one at a time with `nice` and `ionice` (so they don't compete with the other apps), brings the stack up, waits for the health checks, checks the hardening of every container, seeds the users (once), adds the proxy block and runs `scripts/smoke-public.sh` against the public address. The variables are `LAB_SSH` (default `darktube`), `LAB_HOST` and `LAB_DIR`.

### Reset and remove

```bash
scripts/reset-vps.sh            # deletes the lab volumes, seeds again
scripts/teardown-vps.sh --yes   # removes the proxy block, the stack, the images and /srv/lab
```

Both touch only the `lab` project, the marked Caddyfile block and `/srv/lab`.

### Verification

`scripts/smoke-public.sh` (variable `DEMO_PASSWORD`, optional `LAB_URL`) checks all of this over HTTPS: a valid certificate, HSTS and CSP, a redirect from 80 to 443, `/dev/outbox` down, sign-up closed, a login without the CSRF header refused, a login through the BFF, the `__Host-` cookie with `HttpOnly`/`Secure`/`SameSite=Strict`/no `Domain`, a login body with no token, a deposit, a balance event arriving over unbuffered SSE, a completed transfer, a receipt code that leads back to the same transfer and a malformed code answering 404, statement search finding text from the statement and an empty search answering 400, tenant analytics answering 403 to a plain customer, a forged waiting room token refused, a write without CSRF refused, logout and a refused replay of the cookie.

To run Playwright against the public URL: `cd clients/web && DEMO_PASSWORD=... npx playwright test -c playwright.public.config.ts --output=/tmp/pw-public`.

### Limits, stated plainly

- It's a single node, with no high availability, so if the VPS goes down, the demo goes down too. The other applications on the VPS share CPU and disk with it.
- The data is demonstration data and can be wiped at any time (`reset-vps.sh`). There's no backup.
- Anyone with the demo password logs in as the demo users and changes the same balances. That's on purpose, and the ceilings above limit the damage. (The Portuguese document says "the three users" in this sentence, while its table lists four plus the smoke user.)
- E-mail delivery to real providers wasn't exercised, only SMTP to Mailpit.
- There's no Kafka, checkout, Ledger or observability on the VPS, so what the demo shows is the accounts and transfers part with event sourcing.
- The VPS proxy has no Cloudflare in front of this host (direct DNS). If the Cloudflare proxy is turned on, the client IP rule changes (see `Cf-Connecting-Ip`).
- No load test and no offensive security test was run against the public URL.
