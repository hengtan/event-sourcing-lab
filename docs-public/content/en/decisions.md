---
title: Decisions
lead: Review the trade-offs that shape the system, each with its context, the choice we made, the alternative we ruled out and what the choice costs.
sources:
  - docs/en/ARCHITECTURE.md
  - docs/DUAL-WRITE.md
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/BANCO-SIMULADO.md
  - docs/SLO.md
  - docs/BFF.md
  - docs/AGENTES.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/en/MONEY.md
  - docs/en/LEDGER.md
  - docs/CACHE-QUENTE.md
  - docs/en/STATEMENT-EXPORT.md
  - docs/en/HOT-ACCOUNT.md
  - docs/en/CONSISTENCY-PER-OPERATION.md
  - docs/en/MODULAR-MONOLITH.md
  - docs/en/MULTI-REGION-AND-DR.md
  - docs/en/SAGA-VS-TEMPORAL.md
  - docs/en/EVENT-REPLAY.md
  - docs/en/CI-PIPELINE.md
  - docs/en/DISTRIBUTED-RATE-LIMIT.md
---
Each decision below is short on purpose: what pushed us, what we chose and what we pay for it. The linked pages hold the detail and the tests that check it.

When the topic page names the alternative we turned down, the decision shows it under Ruled out. A decision that stops holding is never rewritten: it stays where it was, marked as superseded, and points to the decision that replaced it, so you can still read why the old choice made sense at the time.

## Event sourcing for accounts {#event-sourcing}

@ruled-out Storing the balance as a number that every change overwrites, which says what the balance is but not why it changed.

An account balance is money, so knowing what it is now is not enough. We also need to know why it changed.

That is why every change is stored as an event in an EventStoreDB stream and the balance is a fold over those events. Reads come from separate MongoDB projections.

The price is that projections lag behind the stream, so reconciliation counts a lagging account as lagging, never as a discrepancy. Event schemas also have to evolve through tolerant readers and upcasting.

## One central coordinator for transfers {#orchestration}

@ruled-out Choreography for transfers. Checkout uses it, and there a single order crosses six databases and six topics, which makes it harder to debug.

A transfer touches two accounts, and it has to be put right when the second step fails.

So transfers run as an orchestrated saga that keeps its state in Postgres and compensates the debit when needed. Checkout, which has more services and a payment pivot, is built by choreography instead, so the two styles can be compared side by side.

The price is a coordinator that knows every step and the protocol of the other side. Choreography has its own cost: it is harder to debug, because a single order spans six databases and six topics.

## Outbox instead of a dual write {#outbox}

@ruled-out Writing the row and publishing to Kafka as two separate steps, where a crash in between loses an event or invents one.

Writing to the database and publishing to Kafka are two separate writes, and a crash between them either loses an event or invents one.

So a service writes its row and an outbox row in a single Postgres transaction, a relay publishes at least once, and the consumer drops duplicates through its inbox, keyed by message id.

Because delivery is at least once, every consumer has to be idempotent, and the relay adds a little latency.

## Idempotency at every edge {#idempotency}

Networks time out, and clients retry money operations when they do.

So every edge has its own guard: an `Idempotency-Key` header at the API, a `reference` inside the aggregate and an event id in the consumer. A repeated call returns the result of the first one. The key also reaches the aggregate: an Accounts event is stored under an id derived from the key, and a Ledger payment, payout, deposit or hold takes its id from the tenant and the key. That way a retry still lands on the first attempt's effect when the process died after writing the money but before recording the key. The same goes for a write the event store commits but whose response times out: Accounts reloads the aggregate, finds its own event and responds once, and if it still can't tell what happened, it returns 503 `store.outcome_unknown` so the client repeats with the same key.

The keys have to be stored and expired. The Ledger keeps its keys in Postgres, in the same transaction as the journals they posted, with the full response for 30 days, and Accounts keeps its results in Mongo for 30 days under a TTL index. In Accounts, a key whose process died keeps returning 409 `idempotency.in_progress` for up to 30 seconds before a retry goes through, and the `Retry-After` header says how much of that wait is left. Keys are also scoped by tenant and by caller, so two clients that happen to pick the same key never share a result.

## A port for the bank {#bank-port}

There is no real bank to test against, and a real bank can time out, respond twice or report out of order.

So money leaves through `IBankingProvider`, and the adapter talks to FakeBank, which can fail on purpose. Our reference doubles as the provider's idempotency key.

The simulator invents settlement times and file formats. Configuration picks the adapter per tenant, and a tenant without a route fails closed, but that only runs in the tests: the demo still has a single bank.

## Tenant data returns 404 {#tenant-404}

@ruled-out Answering a request for another tenant's data differently from a request for data that doesn't exist, which would confirm that the id is there.

Several partner banks share one platform, and none of them may see another's data.

So the tenant comes from the token and is carried to every command, event, read model row and ledger account. Asking for another tenant's data returns 404, exactly like asking for data that does not exist.

The isolation lives at the application and read model level. There is no stream per tenant, so this is not physical isolation.

## SLO burn alerts, not error counts {#slo}

@ruled-out Paging on error counts, which wakes people up for noise.

Paging on every failed request wakes people up for noise.

So the platform targets 99.5% availability and 95% of requests under 500 ms over 30 days. Alerts compare a long window with a short one by burn rate, and slower alerts are suppressed while a faster one is firing.

The thresholds come from published practice and were tested with synthetic series. Nobody has tuned them on real traffic.

## A gateway so the browser holds no token {#bff}

@ruled-out Keeping the token in browser storage, where any script on the page can read it.

A token in browser storage can be read by any script running on the page.

So a BFF on the console's origin keeps the tokens encrypted on the server, and the browser gets an opaque `HttpOnly` cookie. Unsafe requests also need a custom header and an allowed origin.

That costs one more hop and a session store that has to be available, because the BFF fails closed when it is down. It also does not stop a script that runs while the page is open.

## Read-only tools for agents {#agent-tools}

@ruled-out Tools that write. One would only come in through an explicit decision by the owner, never for convenience.

An AI agent can help operate the platform, but it must never be able to move money.

So agents get an MCP server with five read-only tools, four `get_` reads plus `explain_divergence`, scoped tokens that last at most 60 minutes, the tenant taken from the token and a hash-chained audit log. An architecture test reads the compiled IL of the discrepancy path and fails if it reaches any write.

The chain detects edits but cannot prevent them. Tokens cannot be revoked before they expire, and agents have no rate limit.

## One money type, converted at the edges {#money}

@ruled-out Rewriting the stored `decimal` events in place, because a stored event is never edited.

Accounts kept amounts as `decimal` major units while the Ledger used `long` minor units, and nothing checked the currency exponent. As a result, a fraction of a cent could be stored, and a transfer moved 10 reais into a yen account as 10 yen.

So the shared kernel now has one `Money` type: minor units, an ISO 4217 currency with its exponent, checked arithmetic and a split that never loses a cent. Commands, ledger journals and the transfer debit all convert to it. Later, the Accounts money events got new versions with `amountMinor` and `currency`. The old `decimal` events are not rewritten: an upcaster takes the currency from the stream's opening event and converts each one on read, and an amount with no exact conversion makes the read fail instead of being rounded.

Accounts still speaks `decimal` on the wire, in the snapshot and in projections, and moving those to minor units needs a versioned API field. Failing closed has a cost too: a single old event with a fraction of a cent blocks the account and the projections that read it until someone writes a compensation, and there is no tool for that yet.

## A tenant quota that fails open {#tenant-quota}

@ruled-out Failing closed by default, which would turn a Redis outage into an outage of every money write.

A per-caller limit used to live inside each process, so N replicas allowed N times the limit, and many callers from one tenant can still take every write slot away from the others.

So each tenant gets a write quota in Redis: one token bucket per tenant, updated by a single Lua script, with the limit set in the tenant catalog. When Redis doesn't respond, money writes go ahead anyway. The quota protects fairness and capacity, while idempotency, the expected revision and the zero-sum ledger protect the money, and none of those needs Redis.

During a Redis outage a tenant can therefore exceed its quota, bounded only by the per-caller limits and the write slots of each replica. A service that would rather return 503 can be set to fail closed.

Later, in the local stack, the per-caller limit itself moved to Redis for Accounts and Transfers, in a GCRA script that counts once for every replica. When Redis goes down, each route chooses what to do: payments fall back to the replica's own limit and creating a statement export returns 503. The quota got the same middle ground, a bucket per replica, which stays off by default.

## A rate limit fallback split by a configured replica count {#rate-limit-share}

@ruled-out Counting the live replicas through heartbeats in Redis, which needs the very store that is down when the fallback runs.

With the per-caller limit in Redis, an outage sent every replica back to its own in-memory limiter with the whole rule, so N replicas let a caller through N times the limit exactly when the shared count was gone. Identity's login, sign-up and e-mail limits per address never reached Redis at all.

So the fallback now holds each replica to 1/N of every rule, where N is `RateLimit:Distributed:Replicas`, and Identity's per-address limits run through the same GCRA script as the per-caller one, which also moved to the BFF and Identity. Every answer Redis decided carries the IETF draft `RateLimit-Policy` and `RateLimit` headers.

N is configuration, so it is only right while whoever scales a service updates it too. With fewer replicas than configured the outage limit is tighter than it should be, and with more it is looser. The per-address check is a second Redis round trip, because its key is not on the same cluster slot as the caller's.

## A cell for the large tenant, moved only when the money matches {#ledger-cells}

@ruled-out Relying on the tenant quota alone, which does nothing against one slow query that locks a table or fills the pool.

Logical isolation leaves every tenant on the same Postgres. A single large tenant that locks a table or fills the pool slows down every other tenant, and a quota does nothing against one slow query.

So the ledger journals live in cells. Each cell is its own Postgres database or schema, with its own pool and its own write bulkhead, and the tenant catalog says which cell each tenant belongs to. The domain only sees the journal store port, and a router picks the cell on every call. To move a tenant, a tool freezes its writes (503 with Retry-After), copies its journals with the same ids and flips the placement only when both cells give the same checksum and a zero trial balance. Any other outcome aborts the move and leaves the tenant where it was.

The tenant cannot write while it is being copied, so a move needs a quiet moment. Only the journals are split: the aggregate streams, the ops queue and the placement directory stay shared, and the demo runs a single cell.

## One close reference decides a hold {#fund-holds}

@ruled-out An expiry timer inside one process, which dies on a restart and fires twice with two replicas.

A hold must end exactly once: captured before its deadline, released, or expired after it. Expiry cannot hang on a timer in one process, because that timer dies on a restart and runs twice with two replicas. On top of that, the ledger posts a journal before it appends the event, so two different closes could each post money before one of them loses on the stream.

So holds live in the ledger, where the wallet balance already is the available balance. The due time is a Postgres row written before any money moves, and a worker in every replica takes due rows with `FOR UPDATE SKIP LOCKED` and a lease. Capture, release and expiry post under the same close reference, which means the book's unique reference picks exactly one winner and the stream's expected revision settles the event.

The price is that expiry lags by up to one polling interval, and a replica whose clock runs behind can accept a capture that late. The schedule is also one more table to keep, and after a crash in the middle the worker must rebuild a hold, or record a capture, from the book.

## The tenant event feed reads its own projection {#tenant-feed}

@ruled-out Filtering the event store by tenant on every request, which makes a small tenant pay for the large tenants' traffic, and an outbox table that Accounts doesn't have and would have to keep in step.

An integrator that missed broker deliveries needs to fetch its tenant's events again, in order, without ever seeing another tenant's. Only the opening event names the tenant, so filtering the event store on every request would make a small tenant's page pay for every event the large tenants wrote before it.

So a projection copies each integration event into a Mongo collection keyed by tenant and stream position, with an index on both. A page is one range scan over the caller's tenant, the cursor is that position behind an opaque wrapper that rejects another tenant's cursor, and a rebuild writes the same entries with the same cursors.

The price is one more write per event and a copy of every event kept with no retention yet. The feed covers Accounts only.

## A read that arrives too early gets a 409 {#read-your-writes}

@ruled-out Reading the stream on every request, which gives up the cheap reads the projection exists for, and returning 425 or 503 instead of 409.

Right after a deposit, the balance read from the projection can still be the old one, and a client that shows it makes the customer think the money is gone. Reading the stream every time would fix that, but it would give up the cheap reads the projection exists for.

So a read can name the revision its write produced in `X-Min-Revision`. It waits for the change signal the projection already publishes, bounded at about a second and with no polling, and then responds with fresh data or a 409 `projection.behind` with `Retry-After`. We chose 409 because 425 is reserved for TLS early data and a 503 would count a healthy, early read as an outage.

The price is a stream read and a short wait on reads that ask for it, and a client that has to handle one more status. It was proven in one process; a projection on one replica and a read on another was not tested.

## Statement exports run as durable jobs {#statement-export}

@ruled-out Building the file while the request stays open, which ties up a connection and loses the work on a restart.

A long statement takes a while to build and has to land in an object store that might be down at that moment, so holding the request open for it would tie up a connection and lose the work on a restart. The customer also needs to download the file without the service streaming it.

So the request only stores a job in Mongo and returns 202, and a worker in every replica takes jobs with a lease through one atomic update. The object key comes from the job id and the end of the range is fixed when the job is created, which means a retry after a crash writes the same file over the same key. The customer downloads through a short-lived pre-signed URL, and a bucket lifecycle rule deletes the file once the retention ends.

The price is one more piece of infrastructure to run, a status to poll instead of a response, and a delay of up to one lease before a job held by a dead worker is picked up again. The file is built in memory, so it has a size cap.

## A hot account spreads its credits and keeps its debits in one place {#hot-account}

@ruled-out Spreading debits across the shards with a reservation on each, which brings back money in transit and a saga for a plain withdrawal.

A merchant account that takes hundreds of credits at once turns its own stream into a queue: each append waits on the revision of the one before it, and in a local run with 1000 simultaneous credits only about 2% got in before running out of attempts.

So a hot account sends each credit to one of K shard streams, picked from the credit's reference or idempotency key so a retry lands where the first try did, and sweeps the shards into the account's own stream with one append that carries a watermark per shard. Debits stay on the account's own stream and sweep first when they run short, because spreading a payout across shards would need a reservation on several streams and a saga for a plain withdrawal.

The price is a balance that is the sum of several streams, so reads cost one extra read per shard, and a statement and journal that show sweeps instead of individual credits. Under a burst p95 doesn't improve, because the time that went into a 409 turns into queueing. The flag is set through configuration, with no endpoint, and it can't be undone.

## Each read says how fresh it is, and the debit never trusts a cache {#consistency-per-operation}

A banking API mixes reads that must be exact with reads that only need to be fast, and treating them all the same either makes every screen slow or lets a stale number decide something.

So every operation has a stated model. Debits and credits load the aggregate from the event store and append at the expected revision, ledger postings are one Postgres transaction, and `/ledger`, `balance-at` and the wallet reads are strong. The exception is the ledger read replica, when it is on: a wallet read without a token is then eventual, and a client that sends its write's `X-Commit-Position` back in `X-Min-Position` reads its own write, from the replica or the primary. The balance on screen, the statement, its search, the journal, monthly spending and the tenant feed come from projections and are eventual, and a client that needs its own write back sends `X-Min-Revision`. The displayed balance is cached on purpose, because the screen can show a number a few seconds old while the decision to debit never reads the cache.

The price is lag nobody has a target for yet: projection lag has no alert, and every row was checked on single-node stores, never under a network partition.

## Distributed to study it, a modular monolith to start a product {#modular-monolith}

@ruled-out Microservices for a new product with a small team, which charge up front in networking, observability, contract versioning and eventual consistency.

Dual writes, compensating sagas, at-least-once delivery and lagging projections only show up once there are several processes and several databases, and those are the problems the lab exists to study.

So the lab stays split into services, each with its own database. A small team starting the same product would begin with a modular monolith instead: one process, one schema per module, boundaries locked by architecture tests and events leaving through an outbox. A module would only move out when a measured signal shows up, such as a different scale, a different release pace, failure isolation, a security boundary or a dedicated team.

The price of the lab's choice is more processes, contracts and failure points than the product needs on day one. The modular monolith is a recommendation and has not been built.

## One writer per account, even with two regions {#multi-region}

@ruled-out Active-active for money, where each region would approve a withdrawal against the same balance, and synchronous consensus across regions, which makes every write pay a cross-region round trip.

Losing a region must not lose money, but two regions that both accept debits on the same account would each approve a withdrawal against the same balance.

So the design is a primary and a secondary region with asynchronous replicas, a runbook that freezes writes, promotes the replicas and checks that every currency's trial balance comes to zero before reopening, and no active-active for money. Active-active only works per tenant, with each tenant writing in its home region.

None of this is deployed: the Bicep describes one region with no high availability, the RPO and RTO figures are targets, and no failover has been rehearsed.

## A small saga engine of our own, until a flow needs to wait {#saga-engine}

@ruled-out A durable workflow engine such as Temporal, which is one more cluster to run before any flow needs to wait.

A transfer needs state that survives a crash, a refund when the credit fails and steps that never run twice, and a full workflow platform is one more cluster to run.

So transfers run on an engine of about 300 lines that saves the saga after every step in Postgres with an optimistic version, resumes open sagas through the same loop that starts them, compensates in reverse and parks the saga for a person when compensation runs out or a step's outcome stays unknown. A parked transfer becomes an attention item with the amount at risk, and staff resume it, or push a stuck refund on, through audited endpoints.

The engine has no timeouts, no durable timers, no external signals and no workflow versioning, and its operator tooling stops at that queue: there's no way to skip a step, no search across sagas and no screen. Once a flow has to wait hours or days, or wait for an outside event, a durable workflow engine such as Temporal earns its cost.

## Old events are replayed against approved files on every build {#event-replay}

Stored events are never rewritten, so every future version of a projector or an upcaster reads the same events again, and a small change to a default or a fold can quietly change the balance or the journal of old accounts.

So a small recorded corpus, anonymized, with one account still in the v1 format and half of the money events still in `decimal`, goes through every projector, the aggregate folds and the upcaster chain in CI, and each result has to match an approved file byte for byte. A difference fails the build with a readable diff, and approving a new output is a deliberate step on a workstation that then goes through review. Breaking the deposit upcaster or the monthly spending projector on purpose failed exactly the file that depended on it.

The price is an approval step whenever a projection is meant to change, and coverage that stops where the corpus stops: it was recorded from in-memory scenarios, not captured from a real event store, and Mongo and Postgres mappings don't go through the replay.

## The server builds the images it runs {#build-on-server}

@superseded-by build-once

Before images were promoted by digest, the public demo, which runs on a single server, was deployed from its source code.

The deploy script synced the code to the server and built every image there, one at a time under `nice` and `ionice`. In CI, each job that started the full stack built the same images again on its own runner.

The price was an image in production that was never the one the tests had run against, a build that loaded the server, and one commit compiled several times in every run.

## Images are built once and promoted by digest {#build-once}

@supersedes build-on-server
@ruled-out Rebuilding the commit in every stack job and again on the server, which is the decision this one replaces, and trusting the `sha-<commit>` tag, which can move after the tests ran.

Several CI jobs and the server each compiled the same commit, so what reached production was never byte for byte what the tests had exercised.

So one job builds every image of the commit once with `docker buildx bake`, pushes it and publishes a map from each name to its digest. Every job that starts the stack pulls those digests, and it fails instead of building when the map is missing, except on a pull request from a fork, which has no registry to push to and builds on the runner. On `main`, a promote step that waits for every other job checks the release record and only then tags the tested digests, and the deploy script reads the digests from that record and pulls them, with nothing built on the server.

The price is a registry the server has to reach. The deploy by digest is written but hasn't run against the server yet, an emergency path can still build there, and the checkout integration group still builds its Service Bus simulator on its own runner. The full path is on [the CI pipeline page](repo:docs/en/CI-PIPELINE.md).

## The docs home shows captures drawn from fixtures, checked by fingerprint {#captures-from-fixtures}

@ruled-out Capturing the console against the running stack, which needs every service and a seeded user and draws different dates and ids on each run, and comparing the pictures pixel by pixel in CI, which breaks whenever a font renders differently on another machine.

A picture of a screen on the docs home goes stale the day someone changes that screen, and nothing in the build notices.

So `make screenshots` drives the console in a browser with the same fixed demo data and pinned clock the browser tests use, in both languages and both themes, and records two fingerprints next to the pictures: one for every file of the repo that the captured screens and the shell around them run, and one for each picture. The docs check recomputes them on every pull request and fails, naming the file, when a screen changed after its capture.

The price is that the pictures show the console drawing demo data, not the live services answering, and that any change to a captured screen, even one that moves nothing on it, asks for a new capture, while an upgrade of a third-party package, which the lockfile pins, does not. The details are on [the CI pipeline page](repo:docs/en/CI-PIPELINE.md).

## Images are signed keylessly and checked before promotion {#keyless-signing}

@ruled-out A long-lived cosign key kept as a repository secret, which has to be guarded and rotated and proves only who held the key, and the SBOM and provenance attestations buildx can add itself, which wrap every image in an index and change the digest the pipeline tests and promotes.

A digest proves the server runs what CI tested, but nothing proved who pushed that digest or what was inside it, so anyone with write access to the registry could have put an image there.

So a job of its own, the only one that gets an OIDC token, generates an SPDX SBOM for every pushed digest, signs it with cosign through a short-lived Sigstore certificate that records the workflow, the ref and the commit, and attaches the SBOM as a signed attestation. The promote step checks both against `ci.yml` on `main` and the pushed commit before it writes the release record, and the deploy runs the same check when the workstation has cosign.

The price is about eight minutes of runner time on every run, in parallel with the stack jobs, and a dependency on the public Sigstore services: if they're down, nothing is promoted. The images still carry no build provenance, and no CVE scan reads the SBOMs yet. The details are on [the CI pipeline page](repo:docs/en/CI-PIPELINE.md).

## A person ships each release from a workstation {#deploy-by-hand}

@superseded-by deploy-on-green

Even after images were promoted by digest, a release only reached the public demo when its owner ran the deploy script from a workstation, once `main` was green.

The workstation found the promoted release, and the server deployed it through a hook that runs the deploy from the exact commit. The connection used the owner's own key, which opens a shell on a server shared with other applications, and nothing in GitHub recorded which commit went live or when.

The price was a demo that fell behind `main` whenever nobody remembered to ship, a deploy that left no trace in the run history and a full shell key as the only way in.

## A green main deploys itself, through a key that can only deploy {#deploy-on-green}

@supersedes deploy-by-hand
@ruled-out A plain SSH key in Actions, which on a server where the deploy user runs Docker is effectively root on a machine shared with other applications; a pull agent on the server polling for green commits, which keeps every credential off GitHub but hides each deploy from the run history and adds a polling delay; and sending the release record over the connection, which the server would have to trust instead of fetching it from the commit.

A merge should reach production without anyone remembering to ship it, and every deploy should show up as a run with a commit, a log and a URL.

So the `deploy` workflow runs after `ci` succeeds on a push to `main`, in a `production` environment that only `main` can use, and sends the server nothing but `deploy <sha>` and then `status`. On the server, its key is installed with a forced command that reaches only the hook, which rejects any other request, a commit off `main`, one CI never promoted and one older than the live release, and fetches the promoted release by itself. A guard in CI holds the workflow to its gate, its environment, read-only permissions, a concurrency group that never cancels a deploy and no expression inside its script.

The price is that anyone who can merge to `main` can change what runs on the server, so the protection of `main` is the real boundary, and a leaked key can still redeploy any promoted commit newer than the live one. The workflow stays inert until the owner finishes the one-time setup and sets `LAB_CD`, so until its first real run the automatic deploy is ready, not enabled, and the hook itself hasn't run on the server yet. The path is on [the delivery page](delivery).

## Dependency review gates every pull request, and CodeQL reports on its own {#security-scanning}

@ruled-out Skipping the review job outside pull requests and teaching the aggregate check that a skipped job may count as green, and making the CodeQL check part of `ci-ok` before its first alerts were triaged.

A pull request could add a package with a known vulnerability, and nothing read the code for security flaws, although both checks cost nothing on a public repository.

So `ci.yml` gained a dependency review job that runs on every event and only reviews on pull requests, where it fails on a new or updated dependency with a known high or critical vulnerability. Because the job always runs, `ci-ok` keeps its rule that a skipped job is a failure. CodeQL runs in a workflow of its own over C#, JavaScript and TypeScript, Python and the workflows themselves, on every pull request, on every push to `main` and once a week, and its alerts land in code scanning, which reports its own check.

The price is a check that doesn't block a merge until the repository's rule asks for it, and a review that only sees what the dependency graph reads from the manifests. That graph is still turned off on the repository, so for now the review job fails closed on every pull request. The detail is on [the CI pipeline page](repo:docs/en/CI-PIPELINE.md).
