---
title: Updates
lead: Notable changes by date and module, plus the known gaps nobody has started on yet.
sources:
  - docs/ROADMAP-PRODUTO.md
  - docs/ROADMAP.md
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
---
## 2026-12-16 | platform | The console's sign-in page downloads a third less JavaScript, and CI holds every screen to a byte budget

The console used to ship as one 762 KB JavaScript file, so opening the sign-in page also downloaded the charts, the animation library and the code of twelve screens behind sign-in. Now a visitor without a session downloads only the initial 503,288 bytes, 155,365 gzipped, 34% less, on any route, an account link included. Each screen behind sign-in has its own chunk, and on a signed-in page load the route's screen starts downloading once the BFF confirms the session, while the page waits on its boot indicator for 2 seconds at most, so the screen shows up ready. A signed-in first load saves less, and how much depends on the screen: 14.9% for the accounts list and 5.8% for an account's statement, which still needs `d3` and `motion`. Inside the console a screen's code starts downloading when the pointer or the keyboard reaches its menu link, and a fetch that fails there, say while offline, is forgotten, so the screen still opens once the connection is back. A new CI job fails when the initial JavaScript grows past 530,000 bytes or 165,000 gzipped, when what a screen adds goes past its own limit, or when a screen gets pulled back into the initial bundle, for both the default build and the one the VPS ships. It then runs the browser spec against that production build and checks that each visitor downloads exactly the files the report lists. A screen whose code fails to arrive while it renders, for example after a deploy replaced it, keeps its title, moves focus to it and offers a reload instead of a blank page. Because screens now arrive after boot, the edge had to change too: Caddy used to answer a removed chunk with `index.html` and a one year cache, which would have broken that screen for good after a rollback, so a missing file under `/assets/` now gets a 404 no cache keeps, and the VPS deploy keeps the previous release's chunks so a tab opened before it still finds its screens. Only bytes were measured: load and interaction times (LCP and INP) were not, a tab left open through a real deploy was simulated by aborting the request, and only Chrome was tested.

## 2026-12-16 | transfers | A parked transfer shows the money at risk, has an owner and is released exactly once

A transfer that ran out of retries used to sit in `NeedsAttention` with nobody assigned and no way to release it, and its alert cleared itself after five minutes. Worse, a step whose answer never came was treated as a failure: an unanswered credit refunded the source, which pays out twice if the credit had landed, and an unanswered debit ended as compensated with no refund. Now any step whose outcome stays unknown parks the saga without undoing anything, and every parked transfer becomes an attention item with the step, the reason, the amount at risk in minor units, an owner and a deadline. Staff of the same tenant take it, resume it or push a stuck refund on, each with an `Idempotency-Key`, every request is recorded, and a replay returns the first answer, so a late retry of an old assignment can't take the item back. A step whose outcome is unknown can only be resumed: forcing its compensation would keep a debit that landed or refund a credit that did, so it returns 409 `saga.outcome_unknown`. `GET /ops/transfers/in-transit` adds up the debits with neither a credit nor a refund by age, and two alerts stay on while a saga is parked or money has been in transit for over 5 minutes. Integration tests make the credit fail for good, watch the exact amount show up in the item and in the report, then resume and see the transfer finish once, the item close, the report return to zero and a second resume change nothing. The queue has no screen yet, and the alerts were tested with promtool rather than seen firing in a running Prometheus.

Read the [Transfers module](area:transfers).

## 2026-12-16 | platform | A green main can now deploy itself, once the owner turns it on

A new `deploy` workflow runs after a green push run on `main`, from a `production` environment that only `main` can use, and sends the server's hook nothing but `deploy <sha>` and then `status`, over a pinned host key. A CI guard holds it to its gate, read-only permissions, a concurrency group that never cancels a deploy and no expression inside its script, and its script passes 38 scenarios against a fake ssh. It stays inert until the owner finishes a one-time setup, so the automatic deploy is ready, not enabled, and the hook hasn't run on the server yet.

Read [From commit to production](delivery).

## 2026-12-16 | platform | Every image CI pushes is signed, carries its SBOM and is checked before promotion

Until now a digest proved the server ran what CI tested, but not who pushed it or what it contained. A new CI job, the only one with an OIDC token, now generates an SPDX SBOM for each of the 19 images and the release image, signs every digest keylessly with cosign and attaches the SBOM as a signed attestation, then verifies all of it in the same run. The promote step runs the same check against `ci.yml` on `main` and the pushed commit before it writes `release.json`, and the VPS deploy runs it too when your workstation has cosign, printing loudly when it had to skip. A weekly grouped Dependabot configuration now covers NuGet, npm, base images and actions, and a guard fails when a folder with a manifest isn't watched. Run 49870240253 verified all 20 digests on a pull request, and a hand run showed a signature for another branch or another commit failing the check. Promote's check hasn't run on `main` yet, no CVE scan reads the SBOMs, and Dependabot only starts once the file is on `main`.

## 2026-12-16 | ledger | Postgres itself keeps one tenant's money away from another

Until now the Ledger kept tenants apart with the `WHERE` on each query, so a query that forgot it could read or write another bank's money. The `migrate` job now turns on forced row level security on journals, postings, balances and the ops queue, with one policy that only shows, and only accepts, rows of the tenant a transaction declares in `lab.tenant`. Every store call declares its tenant with `SET LOCAL`, taken from the call itself, so it never outlives the transaction, and a transaction that declares none sees no rows. The daily book check walks a tenant registry inside one snapshot, entering each tenant in turn, and the service won't start if the protection is off, not forced, joined by another policy, or if its policy reads back as anything but the exact text the migration writes, so an inverted comparison is caught too. Tests running as `ledger_app` show an unfiltered `SELECT` returning only the declared tenant, six kinds of cross-tenant write rejected with 42501, every store and the API working for several tenants, and the migration converging twice over a book with data. Anyone who can run arbitrary SQL as the service can still declare another tenant, the other Ledger tables and the other services aren't covered, and it hasn't run on the public demo.

Read the [Ledger module](area:ledger).

## 2026-12-16 | ledger | The service can no longer change its own book, and a nightly check finds a balance edited behind its back

The Ledger used to connect to Postgres as the superuser that owns its tables, which can drop the append-only triggers, truncate a table or edit a balance. A one-off `migrate` job now applies the schema as the owner, in one transaction that keeps every existing row, and grants the service role `ledger_app` only what it uses: append and read journals and postings, and update just the `balance` column. The three book tables also reject `TRUNCATE`, even for the owner. Postgres rejects `ledger_app` with SQLSTATE 42501 on every change, delete, truncate, trigger and DDL the tests try, and a Ledger set up this way won't start as a superuser. Once a day, a check recomputes every balance from its postings in one read-only snapshot and opens an ops item for each account that drifted, and `make ledger-verify` prints the same check per tenant. Tests that edit a posting or a balance as a superuser see the check point at the right account. The role also can't create a temporary table, which could otherwise stand in for the postings in the zero-sum check, it holds no membership in another role, and Postgres only ever receives its password as a SCRAM verifier. A journal booked through the service can't clear a finding, so the owner closes it: `correct-journal` takes an edited line's difference into the tenant's suspense account and accepts the journal in one transaction, without ever moving the balance a customer spends against, and `repair-balances` rebuilds a drifted balance from its postings but won't run while an edited journal is left uncorrected. With an older local `.env`, add `LEDGER_APP_PASSWORD`: `make up-ledger` won't start the Ledger until you do. The other services still connect as a superuser, an edit that keeps a journal balanced isn't caught yet, and the split hasn't run on the public demo.

Read the [Ledger module](area:ledger).

## 2026-12-15 | ledger | A retry after a restart gets the original answer byte for byte, and the key is committed with the money it moved

The Ledger used to keep its `Idempotency-Key` records in memory, so after a restart a capture, settlement, release or refund could return 409 instead of the original response. Every route that moves money now reserves its key in Postgres with `INSERT ... ON CONFLICT`, records each journal on the key inside that journal's own transaction, and stores the full response, which every retry gets back byte for byte, even after the resource has moved on. A key whose process died returns 409 `idempotency.in_progress` with `Retry-After` until its lease runs out, and then the retry completes the work once. A slow request that is still alive renews its lease, and one that lost its key returns the stored response instead of its own. Keys are kept for 30 days and swept afterwards, never while in progress, and Accounts now gives its Mongo keys the same 30 days through a TTL index. Tests against real EventStoreDB and Postgres restart the service after each of the 14 money writes and stop a capture before and after its journal commits. The process death is simulated rather than a real kill, and with ledger cells the key and the journal sit in different databases.

Read the [Ledger module](area:ledger).

## 2026-12-15 | platform | Alerts reach a webhook already routed and grouped, and a request's log is found in Loki by its correlation id

Alertmanager now sits in the observability profile with a critical route and a default route, grouping by alert and job, two inhibition rules and resolved notices, all delivered to a local test webhook receiver that records which call brought each alert. Integration tests fire synthetic alerts into the running Alertmanager and check the route, the grouping, the inhibition and the resolved notice at the receiver. Every HTTP service now logs one line per request with the route template and the correlation id, and writes JSON with its logging scopes inside a container, so Grafana Alloy ships every container's output to Loki and a test finds a request by its id, by text and by field. Loki keeps 72 hours on local disk, nobody is actually paged, and the raw request path still appears in the JSON scope.

## 2026-12-15 | identity | A burst of sign-ins gets a quick 503 instead of starving the service

Argon2id is CPU and memory work, so awaiting it frees no thread, and an unbounded burst of sign-ins used to run every hash at once. Identity now caps how many hashes run together, by default the smaller of the core count and a 512 MiB budget divided by one hash's memory, lets a short queue wait up to 2 seconds, and responds to the rest with 503 `identity.hashing_saturated` and `Retry-After`. A rejected sign-in counts no failed attempt, so a burst can't lock anyone's account. Tests show that 32 calls through a 2-slot gate never run more than 2 at once and that 24 simultaneous sign-ins through a 1-slot gate get either 200 or 503, never 500. The cap is per process, and no test measures the latency of other requests during a burst.

Read the [Identity module](area:identity).

## 2026-12-15 | transfers | Quote an FX conversion from three desks at once

`GET /fx/quotes` asks three simulated FX desks at the same time, each with its own deadline, and returns the best rate, the converted amount in minor units and how each desk responded. A hung or failing desk shows as `timed_out` or `failed` without holding up the others, and when none responds in time the response is 503 `fx.no_quote` with `Retry-After`. Tests show that desks taking 200, 400 and 600 ms respond in under a second together, where awaiting them one by one takes at least 1.2 seconds. The desks are simulations with a fixed rate table, and no transfer uses the quote yet.

Read the [Transfers module](area:transfers).

## 2026-12-14 | agent-tools | An agent can ask why the book and the bank disagree, with the payout rebuilt as of the moment it happened

The new `explain_divergence` tool takes a reconciliation item, or a currency, a bank reference and a date, and responds with the payout rebuilt from its own events up to that instant or revision, the clearing balance on that date, the settlement journal or its absence, the bank line and a likely cause in plain language, such as a bank fee or a settlement webhook that never arrived. It reads through a new staff-only `GET /ops/divergence-evidence` on the Ledger, which never opens or closes a queue item. The tool caps events and the time window, rejects a tenant other than the token's, masks the customer, the destination and the transfer id, and logs every call in the existing audit chain. An architecture test reads the compiled IL and fails if the path reaches any write, and it caught both mutations it was tried against. The cause is a rule-based hypothesis, not a verified one, and the cases with a bank line were tested against a scripted bank, not a real one.

Read the [AgentTools module](area:agent-tools).

## 2026-12-14 | accounts | Idempotency keys belong to the tenant and the caller, and an account opening retried after a crash returns the same account

The same `Idempotency-Key` used to name one write per command across every tenant, so a second tenant or a second customer that picked the same key got 422 `idempotency.key_reuse` for a write it never made. Keys are now scoped by tenant and by caller, and a key stored before the change still serves the exact request it was stored for. Opening an account takes its id from the tenant, the customer and the key, so a retry after a crash returns the account the first attempt opened instead of a second, empty one. A credit retried on an instance that already knew the account was hot is no longer applied again, the 409 `idempotency.in_progress` now carries `Retry-After` in the response and in the contract, and a term deposit cancelled at opening responds to a retry with 422 `deposit.cancelled` instead of a success. Each case first got a test that failed on the old code. The tests inject the crash rather than kill a real process, and the scoping was proven against a real Mongo on one machine, not with two replicas.

## 2026-12-14 | accounts | A retry after a crash between the event and the key no longer applies a write twice

Accounts stores the event in EventStoreDB and the key's result in Mongo, and a process that died between the two left the key reserved. After 30 seconds the same key ran the command again, so a deposit, withdrawal or card purchase without a `reference` was applied twice, which tests reproduced both in memory and against a real EventStoreDB and Mongo before the fix. Every keyed write now stores its event under an id derived from the operation, the account and the key, and the account treats that id as already applied, so the retry returns success and the balance moves once. The check sits inside the account's decision, which also turns away a first attempt that was only slow and appends after the retry. The Ledger had the same hole after a restart, because it keeps keys in memory, and card authorizations, payouts and term deposits now take their id from the tenant and the key, the way fund holds already did. The key still returns 409 `idempotency.in_progress` for up to 30 seconds after a crash, opening an account again after a crash still creates a second empty account, and the tests inject the fault rather than kill a real process.

Read the [Accounts module](area:accounts).

## 2026-12-14 | identity | Passwords move to Argon2id with a rotatable pepper, and old hashes upgrade at sign-in

New passwords are hashed with Argon2id over an HMAC-SHA256 pepper, in a format that records the scheme version, the parameters and the pepper key id. The previous PBKDF2-SHA256 at 600,000 iterations already met the OWASP recommendation, so the point of the change is the migration path: after a good sign-in, a PBKDF2 hash or one with older parameters or another pepper key is redone with the current settings, and several pepper keys can verify at once while only the current one signs new hashes. Identity won't start outside Development without the pepper. Tests cover the upgrade, a parameter bump, a wrong pepper, a key rotation and 24 malformed hashes, and the sign-in timing tests pass with unchanged bands. Until an old account signs in again, a wrong password on it is cheaper than an unknown e-mail, and that gap has no test.

Read the [Identity module](area:identity).

## 2026-12-14 | accounts | A burst of reads for one account no longer turns into a burst of database reads

When many requests miss the balance cache for the same account at once, each instance now reads MongoDB once and hands the same result to all of them, and a failed read reaches every waiting request without being cached, so the next one simply tries again. Cache entries now live 5 seconds give or take 20%, so accounts cached together stop expiring in the same instant, which also means a cached balance that missed an update can now lag by up to 6 seconds instead of 5. The Ledger's tenant placement cache works the same way. In tests, 200 simultaneous misses made exactly one read. The sharing happens inside each instance, not across instances, and it hasn't been measured under real load. Reads with `X-Min-Revision` and debits still never use the cache.

Read the [Accounts module](area:accounts).

## 2026-12-14 | ledger | An answer from the bank that can't be read never settles or refunds anything

A timeout after a payout went out, a body that doesn't parse, an unknown status, a transfer that isn't the one we sent, and a signed webhook that can't be applied now each keep the money held, open an item in the ops queue and bump the `lab.external.outcome_unknown` metric. Before, some of these crashed with a 500, one read a redirect as a rejection and refunded the money, and an empty statement could close real reconciliation items. A journal that would take a balance past 64 bits is rejected whole before anything is written, which is checked against exact arithmetic by seeded property tests and once against Postgres. A card reversal that arrives before its authorization is parked instead of ignored, and Transfers no longer compensates a credit that Accounts is still running under the same key. The tests use hand-built responses, not a real bank.

Read the [Ledger module](area:ledger).

## 2026-12-14 | accounts | Old events are replayed against approved files in CI

A recorded corpus of 88 events and 29 journals, with transfers that fail and pay back, card captures and refunds, fund holds that expire, a hot account with shards and sweeps, two ledger cells and one account stored in the old v1 deposit format, now goes through every Accounts projector, the Accounts and Ledger aggregate folds and the upcaster chain on every build. Each result has to match an approved file, and any difference fails CI with a diff. Breaking the deposit upcaster or the monthly spending projector on purpose failed exactly the matching file. The corpus was recorded from in-memory scenarios that run the real handlers and sagas, not captured from a live event store, and it needs no infrastructure to run.

Read the [Accounts module](area:accounts).

## 2026-12-14 | checkout | Consumers scale on Kafka lag in the local cluster

On the local k3s, KEDA now watches the lag of the anti-fraud and invoice consumer groups and adds replicas as they fall behind, up to 6, the partition count of each topic, then removes them once the backlog is gone. In a live run with 150,000 orders, anti-fraud went from 1 to 6 replicas within 27 seconds, drained about twice as fast once all 6 were ready, was back to 1 replica 85 seconds after the backlog hit zero, and wrote exactly one fraud flag per order. CI validates every manifest against the Kubernetes and KEDA schemas and fails if a ceiling goes past the partition count. It was one node shared with other workloads, so it shows how the scaling behaves, not how much it can take, and the demo still runs one replica of each consumer.

Read the [Checkout module](area:checkout).

## 2026-12-13 | accounts | Export a statement as CSV

`POST /accounts/{id}/statement-exports` takes a date range and returns 202 with an export id, and a worker builds the CSV in the background and stores it in MinIO. `GET /statement-exports/{id}` tells you when it's ready and hands you a pre-signed URL that expires after 5 minutes, and the bucket deletes the file after 7 days. Amounts keep the currency's exact decimals and cells that would run as spreadsheet formulas are neutralised. Tests against real EventStoreDB, Mongo and MinIO download the file through the URL, watch the URL stop working once it expires, and finish a job that a worker abandoned halfway before a restart. The public demo has no object store yet, so it returns 503 there.

Read the [Accounts module](area:accounts).

## 2026-12-13 | accounts | A hot account takes almost every credit of a burst

A merchant account can now be split into sub-balances, so a burst of credits no longer fights over one stream. Each credit lands on a shard picked from its reference or idempotency key, and a sweep moves the money into the account in one append, exactly once, while payouts keep spending only the account itself and are never overdrawn. In a local run against a real EventStoreDB, 1000 simultaneous credits went from about 2% accepted to all of them with 16 shards in three of four runs (985 in the fourth, on an overloaded machine), though p95 latency did not improve, and a checker reconciling the account while credits, retries, payouts and sweeps raced never found money created or lost. Turning an account hot takes configuration; existing accounts are unchanged and replay as before.

Read the [Accounts module](area:accounts).

## 2026-12-13 | accounts | Read the balance you just wrote

Send the `version` a write returned in `X-Min-Revision` on the balance or the statement, and the read waits up to a second for the projection to reach it. If the projection is behind for longer, you get a 409 `projection.behind` with `Retry-After` instead of an old balance. Tests against real EventStoreDB and Mongo inject lag into the projection, see the new balance come back, and see a clean 409 when the projection is stopped.

Read the [Accounts module](area:accounts).

## 2026-12-13 | accounts | Fetch your tenant's events again

`GET /v1/events?after=<cursor>&limit=<n>` pages through every event of your tenant, oldest first, so an integrator can recover deliveries it missed. Each item is the same envelope Accounts publishes to Kafka, with a stable `eventId` for deduplication and a cursor that a token from another tenant can't use. Tests against real EventStoreDB and Mongo page through the feed while deposits keep landing in two tenants, and every event comes back once, in write order, and only to its own tenant.

Read the [Accounts module](area:accounts).

## 2026-12-13 | ledger | Card capture and reversal can no longer both move money

Capturing and reversing the same card payment at the same time used to post both journals when the customer had a second authorization on the same hold account, and that other authorization's money ended up in the wallet. Both steps now book under one close reference, so the book takes the first and rejects the second with 409 `card.already_closed`. In 300 races in memory and 300 against real EventStoreDB and Postgres, the old code leaked in 5 and in 300 of them, and the new code in none. Card events didn't change, so existing payments replay as before.

Read the [Ledger module](area:ledger).

## 2026-12-13 | ledger | Fund holds that expire on their own

A hold sets wallet money aside until a deadline and can be captured in full or in part before it, or released. After the deadline a worker returns the money from a schedule kept in Postgres, so the expiry survives a restart and is shared by replicas. Capture and expiry racing on the same hold have exactly one winner. This runs in the tests against real EventStoreDB and Postgres; it is not deployed on the demo.

Read the [Ledger module](area:ledger).

## 2026-12-13 | ledger | A cell of its own for a large tenant

You can now split the ledger journals into cells, each one its own Postgres database or schema with its own pool and write bulkhead, so tenants in other cells keep writing while one cell is locked. A tenant moves between cells only after both sides give the same checksum and a zero trial balance, and any mismatch aborts the move and leaves the tenant where it was. This runs in the tests against a real Postgres, while the demo keeps a single cell.

Read the [Ledger module](area:ledger).

## 2026-12-13 | platform | The Azure design compiles in CI

Every push now compiles the Bicep file and runs its linter, treating every rule as an error except the age of an API version. The very first compile found an error that would have stopped any deployment. The design is still not deployed, because without an Azure subscription there is no what-if run.

Read the [scope and limits](step:9).

## 2026-12-13 | fakebank | A bank provider per tenant

Each tenant can now be routed to its own bank, with its own client, timeout, retry, circuit breaker and bulkhead, and a tenant without a route is rejected before any money is held. A second wire protocol with its own adapter shows that adding a bank takes configuration plus one adapter. This runs in the tests, while the demo keeps a single bank.

Read the [FakeBank module](area:fakebank).

## 2026-12-11 | platform | Live demo and documentation online

The console, the services and this documentation now run on one server. The demo holds synthetic data and resets itself periodically.

:::note Demo data
Every account and movement on the demo is generated, so nothing there is real money or a real customer.
:::

Read the [scope and limits](step:9).

## 2026-12-11 | bff | Console sessions move to the BFF

The browser no longer holds a token. Tokens stay encrypted on the server and the browser keeps only an opaque cookie, while unsafe requests need a CSRF header and pass an origin check.

Read the [BFF module](area:bff).

## 2026-12-11 | identity | E-mail confirmation

Sign-up now needs a confirmation, which brought confirm and resend endpoints, queued delivery and new console screens. The token travels in the URL fragment.

Read the [Identity module](area:identity).

## 2026-12-10 | platform | Delivery and operations

SLO burn-rate alerts reach Alertmanager, and the stack runs on a local Kubernetes (k3s) with restricted pod security and network policies.

:::note Not deployed
An Azure design was written at this point, but it was never compiled or deployed.
:::

Read the [reliability step](step:6).

## 2026-12-10 | agent-tools | Rules and read-only tools for AI agents

This added `AGENTS.md`, the review rules and a secret scan, along with a read-only MCP server that uses scoped tokens and a hash-chained audit log.

Read the [AgentTools module](area:agent-tools).

## 2026-12-10 | ledger | Card network simulation

The simulation covers authorization, clearing, settlement and reversal, including over-capture and parked clearings, all checked against the ledger.

Read the [Ledger module](area:ledger).

## 2026-12-10 | fakebank | FakeBank with seeded chaos

A simulated bank arrived with fixed-seed faults, signed webhooks and payouts, and our side gained retry with backoff and a circuit breaker.

Read the [FakeBank module](area:fakebank).

## 2026-12-10 | ledger | Double-entry ledger in Postgres

The ledger arrived with balanced journals, term deposits and card payments as state machines, and reconciliation against bank statements.

Read the [money path](step:3).

## 2026-12-10 | identity | Multi-tenancy end to end

The tenant now travels from the token all the way to the ledger account, and Keycloak is accepted alongside the lab's own issuer.

Read the [tenants and bank port step](step:5).

## 2026-12-09 | accounts | The first phases

The first phases built accounts as event streams, orchestrated transfers, checkout by choreography, and the outbox and inbox between services.

Read the [system at a glance](step:2).

## planned | platform | Provider adapters against their sandboxes

The open banking and payment adapters were built against documented contracts, but running them against the sandboxes needs keys that have not been set up.

## planned | agent-tools | Revocation and rate limits for agents

Agent tokens last at most 60 minutes and cannot be revoked any earlier, and agents have no rate limit. Work on neither has started.

## planned | platform | Load on more than one node

The only load run was local and used one node of each service, so capacity across several nodes has not been measured.
