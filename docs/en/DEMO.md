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
make bootstrap           # writes .env and fills PRIVACY_MASTER_KEY, AUTH_SIGNING_KEY, BFF_SESSION_KEY and PASSWORD_PEPPER
make up-agents           # EventStoreDB, Postgres, FakeBank, Ledger and AgentTools
make demo-product        # the money lifecycle in about 2 seconds
```

`make bootstrap` never replaces a secret that's already set, so you can run it on an existing `.env` too. If you want the whole lab with the console open and three seeded banks instead, `make lab` does all of it in one command (see the [quick start](../../README.md#quick-start)).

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
| 9:00 | Close | The [proof matrix](PROOF-MATRIX.md) | "Here's what I proved, what I simulated, and what I can't prove without the real provider." |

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
| A `BFF_SESSION_KEY` error when the stack starts | The key is missing from `.env` | Run `make bootstrap`, which fills only the missing secrets, then `make up-bff` |
| Something else refuses to start | A tool or a secret is missing | `make doctor` names what's missing and how to fix it |

### What this demo does not prove

- It doesn't prove anything about real banks, real card networks or real KYC providers, because everything external is simulated.
- It doesn't prove latency or throughput, because nothing was measured.
- It doesn't prove a real Azure deployment. `deploy/azure/main.bicep` compiles and passes the linter in CI, but it was never deployed.
- It doesn't prove anything about several nodes, because every piece runs as a single instance.

## Part B. Ten-minute demo, checkout and saga (from the Portuguese DEMO.md)

Everything here was actually run, and the output shown comes from `make demo`.

### Before you start

```bash
make bootstrap           # writes .env with every required secret; running it again changes nothing
make up-checkout up-transfers   # also starts the BFF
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
- `scripts/deploy-vps.sh` runs the same check (`hardening_check`) on the server right after the stack turns healthy. Because that happens after the swap, a container that isn't hardened fails the deploy and triggers the rollback by digest. `scripts/deploy-docs-vps.sh` runs it on the three containers it recreates (`docs`, `study` and `edge`) and rolls back if one fails. Before either deploy starts the containers, `edge_mounts_readable` makes the console in `/srv/lab/web` and the edge Caddyfile readable by others, because the edge used to run as root and now reads those bind mounts as uid 65534.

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
scripts/deploy-vps.sh                 # ships the release CI promoted, through the server's hook
scripts/deploy-vps.sh status          # what runs now, and whether the installed hook matches this tree
scripts/deploy-vps.sh install-hook    # installs or replaces the hook, only from here
```

This section shows how a release gets from `main` to the VPS, why the deploy runs on the server itself from the exact commit, and which requests the server turns down.

The deploy runs on the server, from the commit CI promoted, and the manual path goes through the same hook the `deploy` workflow calls for every green `main`, described below. On your machine, `scripts/deploy-vps.sh` only finds the release CI promoted (without `LAB_RELEASE`, the latest successful CI run for a push to `main`; with `LAB_RELEASE=<sha>`, that commit's run, and it stops if the run didn't pass), and calls `/srv/lab/bin/deploy-hook deploy <sha>` over SSH, sending nothing but the sha. The hook checks the request, fetches the release CI promoted for that commit on its own (with the commit's own `scripts/vps/fetch-release.sh`, an anonymous pull of the `release:promoted-<commit>` image, which carries the `release.json` with the digests, and of the console image it pins), exports the commit with `git archive` and runs the exported tree's `scripts/deploy-vps.sh` with `LAB_SSH=local`, which means the same script now runs every step on the server itself. It goes in this order: it takes the deploy lock, checks the available memory (and stops if there is less than 7 GB of headroom and the stack doesn't exist yet), keeps the running release so it can go back to it, syncs the code with `rsync`, generates the missing secrets, writes the digests to `/srv/lab/images.env` and pulls the images, syncs the console that came from the console image, brings up the stack with `--no-build`, waits for the health checks, checks the hardening of every container, applies the Ledger roles to Postgres and checks the book, seeds the users (once), adds the proxy block and runs the full public smoke (`scripts/smoke-public.py`, in a `python:3.12-alpine` container with `--network host`, against the public address). A failing smoke fails the deploy and triggers the rollback by digest described below, so no release stays live without passing it. That smoke depends on the server reaching its own public address, and a flaky check now causes an automatic rollback, so keep an eye on `releases.log` for the first few weeks. At the end, your machine asks the hook for `status` and prints the answer.

Because the deploy logic now comes from the commit being deployed, a commit on `main` changes what the deploy user runs on the server. That's inherent to the design and is only as strong as the protection on `main`: anyone who can merge to `main` can change the deploy. The hook, on the other hand, doesn't come from the commit. It lives in `/srv/lab/bin`, outside what the deploy overwrites, and the intended way to install or replace it is `scripts/deploy-vps.sh install-hook`, run from a workstation. That limits what a leaked key can ask for, not what `main` can do. The deploy runs the exported commit's code as the deploy user, which has to write to `/srv/lab` and use Docker, and anyone who can use Docker on the server effectively has root. In other words, a commit on `main` can do anything on the server, including rewriting the hook, `deploy-hook.conf` (which the hook loads, `LAB_GIT_URL` included) and `authorized_keys`, and no file permission changes that. The boundary that protects the server from a commit is the protection on `main`, and the `HOOK DRIFT` warning from `status` (below) is what shows you a hook that no longer matches the repository.

The variables are `LAB_SSH` (default `darktube`), `LAB_HOST`, `LAB_DIR`, `LAB_RELEASE`, `LAB_WAIT_MINUTES`, `LAB_ALLOW_TAG_FALLBACK`, `LAB_BUILD_ON_VPS`, `LAB_ALLOW_DIRTY`, `LAB_HEALTH_TRIES`, `LAB_DIRECT`, `LAB_ROLLBACK`, `LAB_RESTORE_KEPT` and `LAB_REHEARSE_BROKEN`. The ones that change what the deploy does (`LAB_ROLLBACK`, `LAB_RESTORE_KEPT`, `LAB_REHEARSE_BROKEN`, `LAB_BUILD_ON_VPS` and `LAB_DIRECT=1`) don't go through the hook: with them, your machine drives each step over SSH as before, so they need a key with a shell on the server. `LAB_DIRECT=1` is the way out when the hook itself is broken, and it runs the same deploy of the promoted release without the hook's refusal rules.

The digests come from the run's `release.json`, and if it can't be read the script stops; only with `LAB_ALLOW_TAG_FALLBACK=1` does it accept the digests the `sha-<commit>` tags point at now, which may have moved. `images.env` is only replaced after the pull succeeds. If the anonymous pull fails because the GHCR packages are private, the script stops and explains the two ways out: make the packages public, or run `docker login ghcr.io` on the VPS with a token that has only `read:packages`. As an emergency path, `LAB_BUILD_ON_VPS=1 scripts/deploy-vps.sh` builds the images on the server from the current `HEAD`, one at a time under `nice` and `ionice`, and deletes `images.env` only after the build succeeds. It refuses a dirty working tree unless you pass `LAB_ALLOW_DIRTY=1`. The whole flow is in [CI-PIPELINE.md](CI-PIPELINE.md).

To build the console off the server, as the `LAB_DIRECT=1` path does, you need Node.js with npm, plus `ssh` and `rsync`. `scripts/vps/build-console.sh` runs `npm ci` in `clients/typescript` and `clients/web` whenever `node_modules` is missing or `package-lock.json` changed since the last install. That matters because the console imports the typed client straight from `clients/typescript/src`, so a clean checkout without the client's dependencies used to break the build with `TS2307` on `openapi-fetch`. You can run the script on its own to check the build without touching the server.

#### The hook and what it refuses

The hook accepts only two requests, `deploy <40-character sha>` and `status`, and answers each refusal with its own code without touching anything. The codes that come from the deploy itself stay the same: 1 when it stopped before the swap, 2 when it rolled back and 3 when the server needs a person.

| Code | When |
|---|---|
| 64 | The request isn't `deploy` followed by exactly one full lowercase sha, nor `status` on its own. Any other text, including `id`, `sh -c ...`, a short sha or a second line, is refused |
| 65 | The commit isn't in the history of `main`. The hook keeps a bare repository in `/srv/lab/repo.git` and fetches `main` anonymously on every request, since the repository is public |
| 66 | CI never promoted the commit: there's no `ghcr.io/hengtan/event-sourcing-lab/release:promoted-<commit>` image, which only the promotion job publishes after a green run on a push to `main`. A release image that exists but doesn't check out (its `release.json` is for another commit, or an image isn't pinned by digest in the repository's registry) is refused with 1, and so is a registry that can't be reached |
| 75 | Another deploy has held the kernel lock on `/srv/lab/deploy.flock` for more than 20 minutes |
| 78 | `/srv/lab/HOLD` exists. Create the file to hold deploys while you look into something, and delete it to let them through. The hook checks for it when the request arrives, again as soon as it takes the kernel lock and again right before the deploy starts, so a `HOLD` created while a deploy waits in line or fetches its release stops it too. A deploy that has already started runs to the end |
| 0 with no deploy | The commit is older than the live one (it's an ancestor of the commit in `/srv/lab/release.sha`, ignoring the `-built-on-server` suffix). The hook says so and does nothing, so an out-of-order run never takes production back. To go back on purpose, use `LAB_ROLLBACK=1` |

Promotion on `main` is a CI job that depends on every other job, so the `promoted-<commit>` tag only exists for a commit whose whole run passed. The caller sends nothing but the sha, and the server keeps no credential at all, because the repository and the packages are public. So a leaked key can only ask again for a release CI already promoted. The guarantee is only as strong as write access to the repository, since any run with `packages: write` can rewrite a `promoted-<commit>` tag.

One deploy at a time, with two locks. The hook takes a `flock` on `/srv/lab/deploy.flock` and waits up to 20 minutes, and because it's a kernel lock it goes away on its own when the process ends and can never be orphaned. Inside the deploy, the script still takes the usual directory lock (`/srv/lab/.deploy.lock`), owned by `deploy-hook <sha>`, so the docs deploy, the reset and the modes driven from a workstation keep locking each other out with the hook path. A directory lock whose owner ran on this same server and whose process no longer exists is removed with a notice. A workstation's lock is never removed automatically, because the server can't tell whether that process is still alive, and the deploy stops with the message that says who holds it and how to remove it.

The deploy runs detached from the SSH session (`setsid` and `nohup`), with its output written to `/srv/lab/logs/deploy-<time>-<sha>.log` and its exit code next to it in a `.rc` file. The hook follows the log and passes it on to the caller while the deploy runs. That way a cancelled runner or a dropped connection can't stop the deploy between the swap and the rollback: it finishes, records its code and releases the locks.

`status` shows the commit in `/srv/lab/release.sha`, whether it's proven, the rollback target, whether there's a `HOLD`, whether a deploy holds the lock, the last line of `releases.log` and the sha256 of the installed hook. `scripts/deploy-vps.sh status` compares that sha256 with `scripts/vps/deploy-hook` in your tree and warns with `HOOK DRIFT` when they differ, because a hook changed in the repository and never reinstalled keeps running the old version.

#### Automatic deploy on every green `main`

`.github/workflows/deploy.yml` makes the same request the manual path makes, without anyone having to remember it. It runs when the `ci` workflow completes on `main`, and its one job, "Deploy to production", only goes ahead when that run succeeded, came from a push and belongs to this repository. The event clause and the head repository clause are the real gate, because the `branches: [main]` filter of `workflow_run` also matches a fork branch named `main`. Since `promote` is a `ci` job that needs every other job, a green push run on `main` is already a promoted release. You can also start it by hand, only from `main`, with an optional commit; left empty, it uses the tip of `main`.

The job runs in the `production` environment, which only accepts `main`, and reads three secrets from it: `VPS_DEPLOY_KEY` (the private automation key), `VPS_KNOWN_HOSTS` (the server's host key line, verified on the server itself) and `VPS_TARGET` (`user@host`). The values reach `scripts/cd-deploy.sh` through `env` and are never written into the script, and before any connection the script rejects a commit that isn't 40 lowercase hex characters, an empty secret, a target that isn't plain `user@host` and a `known_hosts` with a wildcard, a negation, a marker or no line for the target's host. It then writes the key and the host key to a directory that only exists during the step, with mode 600, and connects with `-F /dev/null`, `IdentitiesOnly=yes`, no agent, `BatchMode=yes`, `StrictHostKeyChecking=yes` and the pinned host key as the only `known_hosts`, so the runner never trusts a server on first use. It sends `deploy <sha>`, streams the server's log as it runs and turns every hook exit code into a named annotation on the run: 1 "Stopped before the swap", 2 "Rolled back", 3 "Needs a person", 64 "Request rejected", 65 "Not on main", 66 "Not promoted", 75 "Lock busy", 78 "On hold" and 255 "SSH failed", and the run fails with the same code. On 0 it asks for `status`, and it only ends green when the server runs that commit and marked it proven, or when the hook said the commit is older than the live one and the live commit really contains it. An installed hook that differs from `scripts/vps/deploy-hook` on `main` becomes a "Hook drift" warning without failing the deploy. The directory holding the key is removed on exit, whether the run passed or not.

The workflow has the hygiene a job next to a production key needs. Its only action is `actions/checkout`, pinned by SHA and keeping no token; its permissions are `contents: read` and nothing else; the job has a 45-minute limit, because the hook can wait up to 20 minutes for the lock before a deploy that takes several; and the `deploy-production` group, which never cancels a run in progress, keeps two deploys from running at once. GitHub keeps one pending run per group, so when three merges land in a row the middle one is cancelled and the newest, which contains it, goes ahead. `scripts/cd-guard.py` runs in `guardrails` and fails CI when the workflow gets another trigger, loses any clause of its gate, leaves the `production` environment, asks for more permissions, changes its concurrency, puts a `${{ }}` inside a script, reads another secret, calls `ssh`, `scp` or `rsync` directly or uses `continue-on-error`.

It stays inert until the owner sets the repository variable `LAB_CD` to `on`: without it, every run of the workflow ends with its job skipped, with nothing red and no deploy. That's why merging the workflow deployed nothing, and the automatic deploy is ready, not enabled, until the first real run in the checklist below.

The security model has two separate boundaries. Against a leaked key, the forced command holds: whoever has it can only ask for `deploy` of a commit CI promoted on `main` that isn't older than the live one, or for `status`. Against a bad commit, the protection on `main` holds, because the deploy runs the deployed commit's code as a user that can use Docker. Today the `main` ruleset requires a pull request and blocks deleting the branch and force pushes, but doesn't require `ci-ok`; since the workflow only goes ahead after a green `ci`, a red pull request that gets merged isn't deployed, but nothing stops it from reaching `main` either.

#### Preparing the server once

This hasn't been done on the server or on GitHub yet. It's the checklist the owner follows once, from a workstation with shell access to the server and `gh` signed in with admin rights on the repository, and it ends with the first run of the automatic deploy:

1. Install the hook: `scripts/deploy-vps.sh install-hook`. It writes `/srv/lab/bin/deploy-hook` and `/srv/lab/bin/deploy-hook.conf` (directory, repository, host and proxy) and prints the `authorized_keys` line the automation key needs.
2. Generate a key pair just for the automatic deploy, on your machine: `ssh-keygen -t ed25519 -N '' -C lab-deploy -f ./lab-deploy`.
3. On the server, add the public key to the deploy user's `~/.ssh/authorized_keys` with exactly this prefix: `restrict,command="/srv/lab/bin/deploy-hook" ssh-ed25519 AAAA... lab-deploy`. Without the prefix, the key gets a shell.
4. Run the negative test before going on: `ssh -i ./lab-deploy <user>@<server> id` must print the hook's refusal and exit with 64, never a uid. `ssh -i ./lab-deploy <user>@<server> status` must answer with the status.
5. Build the host key line on the server itself, over the admin session you already trust, and never from a first connection from outside: `printf '%s %s\n' <host> "$(cut -d' ' -f1,2 /etc/ssh/ssh_host_ed25519_key.pub)" > ./known_hosts.deploy`, with `<host>` written exactly as it goes in `VPS_TARGET`. Check the fingerprint with `ssh-keygen -lf ./known_hosts.deploy` against `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` run on the server.
6. Create the `production` environment so it only accepts `main`: `gh api -X PUT repos/hengtan/event-sourcing-lab/environments/production -F 'deployment_branch_policy[protected_branches]=false' -F 'deployment_branch_policy[custom_branch_policies]=true'`, then `gh api -X POST repos/hengtan/event-sourcing-lab/environments/production/deployment-branch-policies -f name=main -f type=branch`. Check it with `gh api repos/hengtan/event-sourcing-lab/environments/production/deployment-branch-policies`, which must list `main` and nothing else.
7. Store the three secrets in the environment, never in the repository: `gh secret set VPS_DEPLOY_KEY --env production < ./lab-deploy`, `gh secret set VPS_KNOWN_HOSTS --env production < ./known_hosts.deploy` and `gh secret set VPS_TARGET --env production --body '<user>@<host>'`. Then delete the local private key with `rm ./lab-deploy`; the public half can stay.
8. Recommended before you enable it: add `ci-ok` to the required checks of the `main` ruleset, because the protection on `main` is the boundary that protects the server from a bad commit.
9. Check that the tip of `main` is promoted: `gh run list --workflow ci.yml --branch main --event push --limit 1` must show `success` for the tip commit.
10. Enable the workflow and run it by hand the first time, because a workflow only fires on its own once it's on `main`: `gh variable set LAB_CD --body on`, `gh workflow run deploy.yml --ref main` and `gh run watch`. The run must end green with the "Deployed" annotation and a summary showing the server's `status`; if "Hook drift" shows up, reinstall the hook with step 1 and run it again. Check it from your machine with `scripts/deploy-vps.sh status`.
11. Record the proof: that run's number goes into the table in [CI-PIPELINE.md](CI-PIPELINE.md), and the automatic deploy stops being "ready, not enabled" in the README, in the requirements and on the public "From commit to production" page. From then on, every green `main` deploys itself.

There are two ways to pause it. `gh variable set LAB_CD --body off` makes the workflow inert again, and the next merges don't reach the server until you turn it back on and dispatch it by hand. A `/srv/lab/HOLD` file on the server, on the other hand, holds deploys without touching GitHub, and every run that arrives while it exists fails with "On hold", which is what you want to see while you look into something.

#### Rotating the automation key

1. Generate a new pair, as in step 2 above.
2. On the server, replace the old line in `authorized_keys` with the new one, keeping the same `restrict,command="/srv/lab/bin/deploy-hook"` prefix.
3. Run the negative test from step 4 with the new key.
4. Update the secret with `gh secret set VPS_DEPLOY_KEY --env production < ./lab-deploy` and delete the local copy. If the server's host key ever changes, update `VPS_KNOWN_HOSTS` too, always with a line built on the server itself as in step 5. Finally, dispatch the workflow by hand once (`gh workflow run deploy.yml --ref main`) to prove the new key.

There's no repository key to rotate, because the hook fetches `main` anonymously.

### Rollback by digest

This section shows what happens when a new release doesn't come up healthy, how to go back to the previous one without building anything, and why the rollback target only moves once a release has proven it is healthy.

The server keeps two copies of a release, and they do different jobs. The first, `/srv/lab/running`, is the release that was live when the run started: `images.env` with its digests, its commit (`release.sha`), the compose file, the Caddyfile, the console and the smoke (`smoke-public.py` and the `smoke-public.sh` wrapper that calls it). The script takes it before any file changes and uses it only to undo the run in progress. The second, `/srv/lab/prev`, holds the same things and is what `LAB_ROLLBACK=1` goes back to. It changes in exactly one place: once the new release passes its health checks and smoke, the script marks that release as proven in `/srv/lab/release.proven`, which records its digests and commit, and only then promotes the `running` copy to `prev`. So no failed deploy, no rehearsal and no rollback ever touches the target.

The proven mark fails closed. Right after the snapshot, and before any file on the server changes, the deploy deletes `release.proven`, and the docs deploy does the same. The mark comes back in only two ways: the release passes its health checks and smoke, or a deploy that stopped before the swap puts every file back from `running`, in which case the mark it had comes back with them. A put-back that fails leaves the live release unproven, so its digests can never become the target next to files of a release that never ran.

The replaced release only becomes the target when it meets three conditions, and when one fails the target stays where it was and the script tells you why. It has to pin by digest every image its own compose file uses, so a release from before the `ledger` image still counts as a target, and that rules out a first deploy, a stack built on the server and a release a docs deploy has changed, since that deploy drops `docs` and `study` from `images.env`. It has to have been marked as proven when the deploy started, which rules out a broken release left running because there was nothing to go back to, and a release whose files a docs deploy or a failed put-back left unchecked. And it has to differ from the new one, in its digests or its commit, because redeploying the live release must not wipe the target. That means the target can sit more than one release back: if the replaced release was built on the server, for example, `prev` keeps the last proven release pinned by digest that came before it. With a docs deploy between every two deploys by digest, the target never moves, which is the price of never trusting a release nobody checked.

If the deploy stops before it touches the stack, for example because the pull failed, the script puts the live release's compose file, Caddyfile and smoke back from `running` and exits with 1, since no container was replaced and `images.env` never changed. That also holds when the server has no `images.env` because the running stack was built on the server. The console is synced only after the swap, so a deploy that stops earlier never changes what the public page serves. If that put-back fails too, the script says so with `PUT-BACK FAILED` and exits with 3. Once the stack has been replaced, any failing step (the health checks, the seed, the proxy or the smoke) makes it restore the digests from `running`, run `compose up -d`, wait for the health checks, rerun that release's smoke, mark it as proven again and exit with 2, telling you a rollback happened. The message gives two times: how many seconds the lab ran the failed release, counted from the swap of `images.env` to the previous release's passing smoke, and how much of that the rollback itself took. Nothing before the swap counts, because no container changes until then.

The first deploy by digest replaces a stack built on the server, which has no `images.env`. If it fails, the rollback goes back to that stack: it puts its files back, removes `images.env` and runs `compose up -d --no-build`, which starts the `lab/*:local` images still on the server. That works only while those images exist, so a rollback after a `docker image prune` fails its health checks and exits with 3. The same holds for a stack a docs deploy changed: its `images.env` no longer pins docs and study, which start from the `lab/docs:local` and `lab/study:local` images, so the rollback puts back the digests it still pins and starts the other two from the local images. When the failed run was itself a `LAB_BUILD_ON_VPS=1` build over either kind of stack, it has just rebuilt those images, so the script does not pretend to roll back and exits with 3.

A `LAB_BUILD_ON_VPS=1` build that fails or is stopped partway also leaves a trace for later runs. The build retags the `lab/*:local` images one service at a time, and a build stopped with Ctrl-C can keep going on the server after the lock is released, so the script writes `/srv/lab/local-images.rebuilt` before the build starts. If the build stops, the script puts the compose file, Caddyfile and smoke of the live stack back, and its containers keep running the images they started with, but it doesn't mark that stack as proven again and exits with the build's own code. From then on every rollback to a stack that runs `lab/*:local` images refuses, whether it was built on the server or is a stack by digest that a docs deploy changed so its `images.env` no longer pins every image: an automatic rollback exits with 3 without claiming anything, `LAB_RESTORE_KEPT=1` exits with 1 without changing anything, and the put-back of a `LAB_ROLLBACK=1` exits with 3. The mark goes away only when a `LAB_BUILD_ON_VPS=1` deploy passes its health checks and smoke, because only then do the local images match a proven stack.

It exits with 3 when there is no previous release at all (nothing ran before the first deploy), when the previous one could not be put back, or when it came back but failed its health checks or smoke. The message says which of those happened.

The console comes back through `rsync --delete` into the same directory, because the edge bind-mounts `/srv/lab/web` and a recreated directory would leave the container serving the old one. A rollback doesn't undo a schema change, so until versioned migrations exist, a release that changes the schema can't count on it.

The copy in `running` is deleted only once the live release is proven again, or when it holds nothing to go back to. Every other ending keeps it: an exit 3, a put-back that failed, a run cut off before it settled. In those cases the script prints `KEPT:` with the commit it holds. Ctrl-C, SIGTERM and SIGHUP end the script with 128 plus the signal and go through the same cleanup, so a deploy stopped during its health wait still rolls back. A second Ctrl-C during that rollback kills the ssh command in flight and leaves the rollback halfway, so the script exits with 3 and keeps the copy in `running` for `LAB_RESTORE_KEPT=1`. When the promotion itself can't reach the server after a passing smoke, the new release stays live without the proven mark and the script says so; if `running` is still on the server afterwards, remove it by hand instead of running `LAB_RESTORE_KEPT=1`, which would put the older release back over the good one. The next deploy or `LAB_ROLLBACK=1` deletes a leftover `running` only when the live release is proven or is the same release, file for file. Otherwise it refuses and exits with 1 without changing anything, and `LAB_RESTORE_KEPT=1 scripts/deploy-vps.sh` puts the kept release back, brings up the stack, runs the smoke kept with it, marks it as proven and deletes the copy. If the kept release fails its checks, the script exits with 3 and keeps it. When you know nobody needs it, the refusal message gives the `rm -rf` that removes it instead.

To roll back on demand, run `LAB_ROLLBACK=1 scripts/deploy-vps.sh`. It takes the same lock, keeps the live release in `running`, restores the digests and files from `prev`, brings up the stack and runs the smoke that was kept with them. If the snapshot of the live release fails, it exits with 1 before touching anything. If the target doesn't pass, or the run is stopped before it does, the script puts the release that was live back, runs its smoke and exits with 2; if that one fails too, it exits with 3 and leaves the copy in `running`. No rollback, automatic or on demand, moves the target. So after an automatic rollback, `LAB_ROLLBACK=1` takes you to the release before the one that is live. After a `LAB_ROLLBACK=1`, `prev` and the live release are the same, and a second `LAB_ROLLBACK=1` refuses and exits with 1 without touching anything, because it would change nothing. It also exits with 1 when there is no target yet, which lasts until a proven release pinned by digest is replaced by another one that passes too. To move to any other release, deploy it with `LAB_RELEASE=<commit>`. There is only one step back: `prev` holds one release, not a history. The promotion swaps the whole directory in one go (the old target moves to `prev.old` and the new copy takes its place), and if it is cut off halfway, the next deploy or rollback puts the old target back before doing anything else.

Every deploy, rollback and docs deploy appends one line to `/srv/lab/releases.log`, which only grows: the UTC time, the commit, the result (`ok`, `failed-<step>`, `rolled-back`, `rollback-failed`, `manual-rollback`, `manual-rollback-failed`, `manual-rollback-interrupted`, `manual-rollback-undone`, `kept-restored`, `kept-restore-failed`, `docs-ok`, `docs-rolled-back` or `docs-rollback-failed`), the smoke result and the digests left running. `scripts/deploy-docs-vps.sh` shares the lock, the log and the edge restart, but keeps its own rollback, backing up the Caddyfile, the compose file and `images.env` in `/srv/lab/backups`. When that rollback cannot put one of them back, it says `DOCS ROLLBACK INCOMPLETE` and exits with 3. It doesn't touch `/srv/lab/prev`, so a `LAB_ROLLBACK=1` after a docs deploy undoes that deploy too: the old `docs` and `study` digests and the old Caddyfile come back. After a rollback like that, run `deploy-docs-vps.sh` again. Because a docs deploy drops `docs` and `study` from `images.env` and removes the proven mark, the release it leaves running doesn't become the target on the next deploy. A docs deploy that rolls itself back doesn't restore the proven mark either, so even a release it brings back unchanged waits one deploy before it can become the target.

#### Rehearsing a broken release

`LAB_REHEARSE_BROKEN=1 LAB_RELEASE=<live commit> scripts/deploy-vps.sh` rehearses the rollback without pushing broken code to `main`. The script only accepts the release that is already live, which means the resolved `images.env` has to match the server's byte for byte, so no schema changes. After a docs deploy that is never the case, and the script says so: deploy a release by digest first, then rehearse it. Like any deploy, the rehearsal keeps the live release in `running` and rolls back from there. It always ends before the point where the target moves, so `/srv/lab/prev` stays intact and a `LAB_ROLLBACK=1` after the rehearsal still takes you to the release before. The copy in `running` is deleted at the end, unless the rehearsal's rollback fails and someone needs it. The script writes a compose override that exists only for the rehearsal, `/srv/lab/rehearse-broken.yml`, which makes `transfers` listen on port 8081, where nothing calls it. The health check through the edge fails, the rollback brings the same release back without the override, the smoke passes and the script exits with 2. If the override breaks nothing, the rehearsal proved nothing: the script still restores the release and exits with 1. `LAB_HEALTH_TRIES` (90 attempts by default, one every 3 s) shortens the wait.

The rehearsal proves that the script notices a broken release and brings it back, but it puts back the same digests, so Compose recreates only `transfers`. A real rollback recreates every app service whose digest changed, so its time has to be measured with a real deploy of A, then B, then a rollback to A.

#### What is proven

`make deploy-test` runs `tests/Scripts/deploy-rollback.test.sh`, which also runs in the CI checks job. The test runs the real `deploy-vps.sh` and `deploy-docs-vps.sh` against a fake server in a temporary directory: `ssh`, `docker`, `gh`, `npm`, `curl` and the smoke are replaced by local stand-ins, while the server's files are real. The fake `ssh` can drop the connection on a chosen command, and some scenarios send real signals to the script. The rollback scenarios drive the deploy from the workstation over SSH (`LAB_DIRECT=1`), and the hook scenarios install the hook with `install-hook`, build a fake `main` from the tree under test, publish the release and console images to a fake registry and call the hook the way `sshd` runs a forced command. It covers 63 scenarios in seven groups.

- Deploys and automatic rollbacks: a healthy release gets recorded and marked as proven, with no target after the first deploy; a failed health check and a failed smoke both roll back, exit with 2, run the previous release's smoke and create no target; a container that isn't hardened fails the deploy after the swap and brings the previous release back; a first deploy with nothing to go back to and a broken previous release both exit with 3; a failed pull puts the files back, including on a stack built on the server; a failed first deploy by digest over a stack built on the server goes back to that stack, while a failed build on the server over one exits with 3 without claiming a rollback; a build on the server that fails or is stopped by Ctrl-C leaves the stack it replaced unproven and marked as rebuilt, so the next failed deploy by digest exits with 3 instead of rolling back to it, until a build on the server passes again; the same two refusals over a stack a docs deploy changed, both after a build on the server that failed partway and when the failing build on the server rebuilt it itself; a failed prune of the release checkout doesn't hide the rollback's exit code; a promotion that can't reach the server says not to restore the older release; a deploy stopped by SIGTERM during its health wait rolls back; the recovery message counts from the swap of `images.env`; the rollback runs the previous release's `smoke-public.sh`; and a healthy release still exits with 0 when its log line can't be written.
- When the target moves and when it doesn't: deploying A and then B makes A the target, even when A is from before the `ledger` image; a deploy that fails before the swap keeps A as the target and puts B's smoke back, so the next successful deploy promotes B with the right smoke; `LAB_ROLLBACK=1` right after a failed pull still takes you to A; an automatic rollback of C keeps A, so the next `LAB_ROLLBACK=1` takes you to A and a second one refuses; a broken first release never becomes the target; redeploying the live release keeps the target; a stack built on the server and a release changed by a docs deploy never become the target, not even after an automatic rollback brings that release back and marks it as proven; and an interrupted promotion puts the old target back.
- A put-back that fails or a run that stops: a deploy whose put-back fails exits with 3, leaves the console of B untouched and B unproven, the next deploy refuses, `LAB_RESTORE_KEPT=1` brings B back and only then does B become the target with its own compose file and smoke; a release kept after a rollback that could not put it back survives `LAB_ROLLBACK=1`; `LAB_RESTORE_KEPT=1` refuses when nothing is kept, refuses a kept stack built on the server once its images were rebuilt, and keeps a release that fails its checks; and a leftover copy never blocks a deploy when the live release is the same or proven.
- On-demand rollbacks: going back to the previous release without moving the target; refusing when there is no target, after an automatic rollback of the second release and when run twice in a row; exiting with 1 and changing nothing when the snapshot of the live release fails; putting the live release back and exiting with 2 when the target fails or when Ctrl-C stops the run; and exiting with 3 when both fail, with nothing marked as proven and the copy in `running` kept.
- Rehearsals: one that breaks and recovers; one whose override breaks nothing, which still recovers, exits with 1 and creates no target; one that refuses a release that isn't live, and one that refuses after a docs deploy and says why; and one that leaves the target alone, so deploying A, deploying B, rehearsing B and then running `LAB_ROLLBACK=1` puts A back.
- Docs deploys: one that fails takes the proven mark away, one whose rollback cannot put the compose file back exits with 3 and that release never becomes the target, one stopped by SIGTERM rolls back, and one whose log line can't be written still exits with 0.
- The hook: the manual path ships the release through the hook, which fetches the promoted release image, runs `deploy-vps.sh` from the exported commit, publishes the console from the console image and runs the smoke in a container on the server, streams the log back to the caller and ends with `status`; through the forced command, a release that fails its health checks or its smoke rolls back by digest and exits with 2, running the previous release's smoke; the hook refuses thirteen malformed requests with 64 (empty, `id`, `sh -c id`, a short sha, an uppercase one, one with extra words or with `;id`, an unknown verb, a second line after `deploy <sha>` or after `status`, a trailing `\r`), a commit off `main` or one that doesn't exist with 65, a commit with no promoted release image with 66, an unreachable registry, a release with an image from another registry and one whose `release.json` names another commit with 1, leaving nothing behind, `HOLD` with 78, including one created while the deploy waited for the kernel lock or fetched its release, and a busy kernel lock with 75, and skips a commit older than the live one with 0, also over a stack built on the server; the forced command ignores `LAB_ROLLBACK`, `LAB_SKIP_WEB`, `LAB_BUILD_ON_VPS`, `LAB_DIR` and the other operator switches; `status` shows the commit, the proof, the last log line and the checksum, and `HOOK DRIFT` shows up when the installed hook differs; the manual path refuses without a hook and server mode refuses a tree that isn't the hook's export; a directory lock left by a dead process on this server is removed while one held by a live process or another machine isn't; and a deploy runs to the end and records its code when the SSH session that started it gets SIGHUP.

The GitHub side has its own tests, which run in CI. `tests/Scripts/cd-deploy.test.sh` (`make cd-test`, in the `checks` job) runs the real `scripts/cd-deploy.sh` against a fake `ssh` that records every request, and covers 38 scenarios: a healthy deploy sends only `deploy <sha>` and then `status`, with the key at mode 600, the pinned host key as the only `known_hosts` and the strict options, and ends green; every hook code (1, 2, 3, 64, 65, 66, 75, 78, 255 and an unknown one) becomes the right annotation and the same code, without asking for `status`; a short, uppercase, empty, padded or two-line commit, an empty secret, a target that isn't plain `user@host` and a `known_hosts` with a wildcard, a negation, a marker or no line for the target's host are rejected before any connection; a server that runs the commit without marking it proven, a failing `status` and a live commit that doesn't contain the requested one fail the run; a commit skipped as older only ends green when the hook said so and the live commit contains it; "Hook drift" shows up without failing the deploy; and the key is gone from disk in every case. The 13 tests of the `DeployWorkflowGuard` class in `tests/Scripts/ci-guards.test.py` loosen the real workflow one rule at a time and expect `scripts/cd-guard.py` to reject it. Each rule was also checked the other way around: with the script or the guard broken on purpose (skipping the proven check, accepting a new host key, keeping the key, not requiring the pinned host, letting a rollback end green, not checking the gate, the expressions or the concurrency), at least one scenario failed, and the file went back to the original byte for byte.

That proves the decision and the order of the steps, not the server. The test doesn't run an `sshd`, so the `restrict,command=` prefix is only proven by the negative test in the setup, and the hook has never been installed on the VPS. The `deploy` workflow has never run with `LAB_CD` on, the `production` environment and its secrets don't exist yet, and neither the hook, nor the rollback, nor `LAB_RESTORE_KEPT=1` has run against the VPS yet, and the recovery time of a real rollback still has to be measured with a real A to B to A run.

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
