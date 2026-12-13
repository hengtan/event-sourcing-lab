# Demo guide: scripts, break-it-on-purpose and the public lab

Portuguese original: [DEMO.md](../DEMO.md) (checkout and saga script, in Portuguese) and [DEPLOY.md](../DEPLOY.md) (public demo). The existing English script [DEMO-EN.md](../DEMO-EN.md) is kept as it is; this file merges it with the Portuguese one.

> **In plain words**
> - There are two ten-minute scripts. Script A shows the money side (ledger, reconciliation, SLO alert, agent tools). Script B shows the checkout side (event sourcing, orchestrated saga, choreography, dual write).
> - Everything in the scripts was run for real. The output shown comes from `make demo-product` (script A) and `make demo` (script B).
> - Each script has a "break it on purpose" list. These are tests that kill, race or replay things and show the system stays correct.
> - A public version of the lab runs at https://lab.mocktstudio.com on one VPS. It has pre-created users because open sign-up is closed there.
> - The last section of each part says what the demo does NOT prove: real banks, latency, several nodes.

Which script to use: DEMO-EN.md is the more recent one, centered on the double-entry ledger, the simulated bank and the agent tools. The Portuguese DEMO.md is the older checkout walkthrough (saga, choreography, dual write, hardening). Both are translated below. A test count quoted in script B (178) belongs to that older script and may be out of date; this document does not re-verify it.

## Part A. Ten-minute demo, money lifecycle (from DEMO-EN.md)

Every command below was run against the stack in this repository. The output shown is from `make demo-product`.

### Before you start

```bash
cp .env.example .env
make key                 # paste the value into PRIVACY_MASTER_KEY in .env
openssl rand -base64 48  # paste into AUTH_SIGNING_KEY in .env
openssl rand -base64 48  # paste into BFF_SESSION_KEY in .env (the BFF refuses to start without it)
make up-agents           # EventStoreDB, Postgres, FakeBank, Ledger and AgentTools
make demo-product        # the money lifecycle in about 2 seconds
```

Keep open: the Jaeger UI at http://localhost:16687 (`make up-tracing`) and the console at http://localhost:5173 (`make web`, always through `localhost`).

### Script

| Time | Topic | Show | Say |
|---|---|---|---|
| 0:00 | Framing | The diagram in the README | "Event sourced core, a double-entry ledger as the source of truth for money, and everything external behind a port I can simulate and later swap." |
| 1:30 | Money lifecycle | `make demo-product`, steps 1 to 3 | "Fund, term deposit with the merchant reward paid upfront, card authorize, capture, settle. Each step is a command against an aggregate and a balanced journal entry." |
| 3:30 | The books balance | Step 5, `balanced True, sumMinor 0` | "A trial balance that does not sum to zero is a bug, so a test and an alert both watch it." |
| 4:30 | Reconciliation | Step 4, then `docs/BANCO-SIMULADO.md` | "The bank statement is compared with our books. Anything that does not match opens an ops item with an owner and an SLA instead of being fixed silently." |
| 6:00 | Failure on purpose | `docs/SLO.md`, the live proof section | "I stopped FakeBank under steady traffic. 40% of reconciliations returned 503 and the fast-burn page alert reached the alert sink about two minutes later. It resolved after I restarted the bank." |
| 7:30 | Agents | Step 6 | "The agent gets a token with one scope, the tenant comes from the token, and every call lands in a hash-chained audit log. A statement call without the scope is refused and still audited." |
| 9:00 | Close | The proof matrix in the README | "What I proved, what I simulated, and what I cannot prove without the real provider." |

### Break it on purpose

1. **Concurrency.** `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: four simultaneous withdrawals on an account holding 100, exactly three succeed.
2. **Replay.** Delete the read model and rebuild it from the event store: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.
3. **Duplicate and stale deliveries.** `The_same_event_applied_twice_changes_nothing`, and `A_replayed_webhook_is_refused_once_its_timestamp_is_too_old` for the webhook signature window.
4. **Kill the orchestrator mid-saga.** The transfer finishes after a restart without debiting twice.

### If something goes wrong live

| Symptom | Likely cause | Fix |
|---|---|---|
| `AUTH_SIGNING_KEY is not set` | `.env` missing the key | Generate one and rerun |
| 401 from the Ledger | Key differs between `.env` and the running containers | Recreate the containers after changing it |
| Step 6 fails | AgentTools is not up | `make up-agents` |
| Screen says the service is unreachable | Opened through `127.0.0.1` | Use `http://localhost:5173` |
| Console signs out right after sign in, or every call is 403 `csrf.rejected` | The page was opened from an origin that is not in `Bff:AllowedOrigins` (`FRONT_ORIGIN`) | Use `http://localhost:5173` or set `FRONT_ORIGIN` and recreate the BFF |
| `BFF_SESSION_KEY` error when the stack starts | The key is missing from `.env` | Generate one and run `make up-bff` |

### What this demo does not prove

- Real banks, real card networks and real KYC providers. Everything external is simulated.
- Latency and throughput. Nothing was measured.
- A real Azure deployment. `deploy/azure/main.bicep` compiles and passes the linter in CI, but it was never deployed.
- Several nodes. Every piece runs as a single instance.

## Part B. Ten-minute demo, checkout and saga (from the Portuguese DEMO.md)

Everything here was actually run. The output shown comes from `make demo`.

### Before you start

```bash
make key                 # paste the value into PRIVACY_MASTER_KEY in .env, once
make up-checkout up-transfers   # also starts the BFF; needs BFF_SESSION_KEY in .env (openssl rand -base64 48)
make demo                # confirms everything is up; takes about 9 seconds
```

Keep open: EventStoreDB at http://localhost:2113 (Stream Browser tab) and, if you ran `make up-all`, the Kafka UI at http://localhost:8080.

### Script

| Time | Topic | Show | Say |
|---|---|---|---|
| 0:00 | Opening | The diagram in the README | "Three problems: state that changes, writing in two places, and data that cannot be erased." |
| 1:00 | Event sourcing | `make demo`, block 1. Then the stream `account-{id}` in EventStoreDB | "There is no balance column. The balance is the sum of the events. Repeating the same `Idempotency-Key` does not debit again." |
| 3:00 | Orchestrated saga | Block 2: the transfer to a non-existent account | "The debit already happened and an event cannot be undone. So the saga records a refund. Look at the history: `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`." |
| 5:00 | Choreography | Block 3: a second order without stock | "Six services, none calls another. Inventory publishes `stock.rejected` and Orders cancels by itself. The event is in charge." |
| 6:30 | Dual write | `docs/DUAL-WRITE.md` and the test `DualWriteTests` (English: [DUAL-WRITE.md](DUAL-WRITE.md)) | "Writing to the database and publishing to Kafka are two writes. If it crashes in the middle, a message is lost. The outbox writes both in the same transaction. The test kills the process between them and proves nothing is lost." |
| 8:00 | Hardening | Blocks 3 and 4 | "The same `correlation id` appears in Orders, Inventory, Payments and Invoices. And when the customer is erased, the e-mail disappears from the API, the table and the topic, because the key is gone." |
| 9:30 | Close | `make test` | "178 tests against real EventStoreDB, MongoDB, Postgres and Kafka. And what was left out is listed in the hardening document." (The 178 figure is from the original script.) |

### Break it on purpose

These demonstrations are worth more than the happy path:

1. **Kill the orchestrator mid-saga.** The test `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` really does it and checks the debit happened only once. To show it live: `dotnet test --filter Killing_the_service`.
2. **Concurrency.** `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: four simultaneous withdrawals on an account of 100, exactly three go through.
3. **Dual write.** Run `DualWriteTests` and open the test that reproduces the lost message before showing the outbox fixing it.
4. **Replay.** Delete the read model and rebuild it by replay: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.

### If something goes wrong live

| Symptom | Likely cause | Fix |
|---|---|---|
| A checkout service does not start | `PRIVACY_MASTER_KEY` empty | `make key` and paste into `.env` |
| `make demo` hangs on block 3 | Kafka still starting | Wait 20 seconds and run again |
| EventStoreDB slow | amd64 image emulated on an arm64 Mac | Normal, just slower |
| Order stuck in `Pending` | Consumer restarting | Query again in a few seconds |

### What this demo does not prove

- Latency and throughput: nothing was measured. The orchestrator polls every 250 ms when idle.
- Several nodes: the lab runs one node of each thing, on purpose.
- The Debezium connector is validated by hand, not by an automated test.

## Part C. The public lab at https://lab.mocktstudio.com (from DEPLOY.md)

The console, the BFF and the account services run on a VPS of their own behind real TLS. This part says what comes up, how to bring it up, how to reset it and what the demo does not prove. Screenshots: [light theme](../imagens/live-console-light.png) and [dark theme](../imagens/live-console-dark.png).

### What runs

A Docker Compose stack in `/srv/lab` (project `lab`), taken from `deploy/vps/docker-compose.yml`:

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

The ceilings add up to about 2.8 GB. The consumption measured right after deploy and smoke was about 1 GB.

Not running: Kafka, Debezium, the six checkout services (orders, inventory, payments, invoices, notifications, antifraud), Ledger, FakeBank, AgentTools and observability. The orders screen, inventory and privacy depend on checkout, so the public console is built with `VITE_LAB_COMMERCE=off`, which removes those items from the menu. The operations screen (Ledger) only appears for staff and is not available. These services stay in the repository and in the local stack.

### Network and exposure

- The VPS proxy (`proxy-caddy`) terminates TLS (automatic Let's Encrypt) and forwards `lab.mocktstudio.com` to the `lab-edge` container over the `web` network. The Caddyfile block is added by the script between the markers `# >>> lab` and `# <<< lab`, after a backup, and is reloaded only if `caddy validate` passes. If it fails, the file goes back to the backup.
- No port is published on the host beyond ports 80 and 443 of the proxy that already existed. Everything else lives on the `lab_internal` network (`internal: true`, no route out, fixed subnet 10.77.77.0/24).
- Only `edge` touches both networks. Only the console and the `/bff/*` and `/api/*` routes of the BFF are reachable through the public domain. Kafka does not exist here; EventStoreDB, Mongo, Postgres, Redis, Identity, Accounts, Transfers and Mailpit have no path from outside.
- The visitor IP flows from `proxy-caddy` to `edge` (`X-Forwarded-For`), from `edge` to the BFF and from the BFF to Identity, so the per-IP limit applies per person. The BFF and Identity only trust that header coming from 10.77.77.0/24.

### Production configuration

- `ASPNETCORE_ENVIRONMENT=Production` on all .NET services. The `fake` e-mail provider and `/dev/outbox` refuse to start in Production and are not turned on (the endpoint answers 404 inside the network).
- `Bff:SecureCookies=true`: the cookie is `__Host-lab_session`, `HttpOnly`, `Secure`, `SameSite=Strict`, no `Domain`.
- HSTS, CSP and the other headers come from `deploy/vps/edge/Caddyfile` (the same as `clients/web/deploy/Caddyfile`).
- Secrets: `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY`, `ADMIN_API_KEY`, `POSTGRES_PASSWORD` and `DEMO_PASSWORD` are generated on the server at first run and kept in `/srv/lab/.env` (mode 600, owned by the deploy user). None of it goes to git.
- Limits turned on and tighter than on the laptop: login 6 per minute per IP, sign-up 2, Identity global 120, BFF global 600 and writes 60 per minute, write concurrency 32, at most 200 transfers in flight (100 per tenant), 3 SSE streams per customer, 3 e-mails per hour per address.

### E-mail and sign-up in the demo

Real e-mail delivery was not proven, and account confirmation requires opening the received link. So open sign-up is **closed** in the demo: `edge` answers 403 (`demo.registration_closed`) to any `/api/identity/customers*` route. Entry is through pre-registered users, created by the real flow (sign-up, reading the token from the Mailpit inbox, confirmation, login) by `scripts/seed-demo.py`. The password is the server's `DEMO_PASSWORD` value; whoever publishes the demo shares it together with the address. It is not written in the repository documents.

| User | Tenant and currency | What it has |
|---|---|---|
| `ana@uk.demo.test` | uk, GBP | current account and savings |
| `diego@uk.demo.test` | uk, GBP | current account and savings (the other user in the same tenant, for transfers between people) |
| `bruno@us.demo.test` | us, USD | current account and savings |
| `carla@br.demo.test` | br, BRL | current account and savings |
| `smoke@uk.demo.test` | uk, GBP | two empty accounts, used only by `smoke-public`, which deposits and transfers into them; do not use it to look at the demo |

Each of the first four gets two accounts and 60 days of simulated history (payroll or salary on its own cycle, rent, bills, subscriptions, groceries, eating out, transport, larger purchases, refunds, cash withdrawals, savings transfers and interest), with amounts and merchant names of their currency, plus the transfers below. How the history is timed and proved is in [Public demo](../DEPLOY.md) (`scripts/verify-seed-timeline.py`). "Savings" is just the customer's second account: the model has no account name or type, and the console shows both as a current account.

Transfers seeded through the saga: current to savings for each person (completed), ana to diego and diego to ana (completed, same tenant), one from ana's savings larger than the balance (ends `Compensated` with "Insufficient funds", without taking money), and bruno to ana and ana to bruno across tenants. The app does not let a transfer cross tenants: the debit happens, the destination account "was not found", and the saga compensates by returning the amount. This is the demonstration of a failed transfer with compensation. No transfer is left in flight: the saga finishes in milliseconds and cannot be held in the middle without touching storage, so that was not done.

Balances at the end of the history vary with the deploy date (for example ana ends between about 1,700 and 2,600 GBP on current, and about 606 GBP on savings). They change as people use the demo, until the next `reset-vps.sh`.

The seed is idempotent: if all users already have accounts it does nothing; if it finds a user with only one account (an interrupted seed) it refuses and asks for `reset-vps.sh`. A stray account cannot be deleted by the real flow (the event log only grows), so cleaning up junk is the reset.

Mailpit stays on the internal network only, with no port and no public route. Its interface is not exposed, not even behind a password.

### Deploy and update

```bash
scripts/deploy-vps.sh
```

Idempotent. In order: checks available memory (stops if there is less than 7 GB of headroom and the stack does not exist yet), builds the console, syncs the code with `rsync`, generates the missing secrets, builds the images one at a time with `nice` and `ionice` (so as not to compete with the other apps), brings the stack up, waits for the health checks, seeds the users (once), adds the proxy block and runs `scripts/smoke-public.sh` against the public address. Variables: `LAB_SSH` (default `darktube`), `LAB_HOST`, `LAB_DIR`.

### Reset and remove

```bash
scripts/reset-vps.sh            # deletes the lab volumes, seeds again
scripts/teardown-vps.sh --yes   # removes the proxy block, the stack, the images and /srv/lab
```

Both only touch the `lab` project, the marked Caddyfile block and `/srv/lab`.

### Verification

`scripts/smoke-public.sh` (variable `DEMO_PASSWORD`, optional `LAB_URL`) checks over HTTPS: valid certificate, HSTS and CSP, redirect from 80 to 443, `/dev/outbox` down, sign-up closed, login without the CSRF header refused, login through the BFF, the `__Host-` cookie with `HttpOnly`/`Secure`/`SameSite=Strict`/no `Domain`, a login body with no token, a deposit, a balance event arriving over unbuffered SSE, a completed transfer, a write without CSRF refused, logout and a refused replay of the cookie.

Playwright against the public URL: `cd clients/web && DEMO_PASSWORD=... npx playwright test -c playwright.public.config.ts --output=/tmp/pw-public`.

### Limits, stated plainly

- It is a single node, with no high availability. If the VPS goes down, the demo goes down. The other applications on the VPS share CPU and disk with it.
- The data is demonstration data and can be wiped at any time (`reset-vps.sh`). There is no backup.
- Anyone with the demo password logs in as the demo users and changes the same balances. This is on purpose, and the ceilings above limit the damage. (The Portuguese document says "the three users" in this sentence, while its table lists four plus the smoke user.)
- E-mail delivery to real providers was not exercised; only SMTP to Mailpit.
- No Kafka, checkout, Ledger or observability on the VPS. What the demo shows is the accounts and transfers part with event sourcing.
- The VPS proxy has no Cloudflare in front of this host (direct DNS). If the Cloudflare proxy is turned on, the client IP rule changes (see `Cf-Connecting-Ip`).
- No load test and no offensive security test was run against the public URL.
