---
title: Requirements
lead: What the platform does, how well it does it and what it leaves out, walked through in five steps from the problem to the roadmap. Every number has a source in the repository or is marked as a target.
sources:
  - docs/REQUISITOS.md
  - docs-site/translations/en/requisitos.md
  - docs/CARGA.md
  - docs/SLO.md
  - docs/LIMITES-E-DEGRADACAO.md
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
  - docs/diagramas/fontes/requirements-high-level.json
  - docs/diagramas/fontes/requirements-consistency.json
  - docs/diagramas/fontes/requirements-tenancy.json
  - docs/diagramas/fontes/requirements-roadmap.json
links:
  - Full document in English | repo:docs-site/translations/en/requisitos.md
  - Full document in Portuguese | repo:docs/REQUISITOS.md
  - Scope and limits | step:9
  - Decisions | decisions
---
Start here to see what the platform does, how well it does it and what it leaves out. The page follows the order of a system design conversation, and the full document covers 22 functional and 22 non-functional requirements, each one linked to the file that proves it and the backlog item that moves it forward.

## How the claims are labeled {#evidence}

Every one of the 44 requirements in the full document carries one of four labels, which say what kind of evidence backs what exists today. A label always follows the weakest part of what the requirement asks for, so you can see at a glance how much is built and proven and how much is still a target.

- **Proven**: a named test in the repository checks the claim, and CI runs it.
- **Simulated**: a test checks it, but against a simulator standing in for the outside party, such as FakeBank, the card network, the checkout payment gateway or the KYC provider.
- **Measured**: the number comes from one recorded run, such as the load test, the public demo or a live rehearsal, and CI doesn't repeat it.
- **Not proven**: it doesn't exist today, it exists only as a design, or a part the requirement itself asks for is missing, such as backups.

| Part | Requirements | Proven | Simulated | Measured | Not proven |
|---|---|---|---|---|---|
| Functional | 22 | 16 | 5 | 1 | 0 |
| Non-functional | 22 | 7 | 0 | 8 | 7 |
| Total | 44 | 23 | 5 | 9 | 7 |

### The reference run

The test numbers come from one named run, [CI run 49742338893](https://github.com/hengtan/event-sourcing-lab/actions/runs/49742338893), from 16 December 2026 on commit `5e6f895`, and they age as `main` moves on. The table counts the test executions of every step in the CI workflow that reports tests one by one, so a test that needs infrastructure shows up as skipped in the step without it and as passed in its integration job.

| CI step | Passed | Skipped | Failed |
|---|---|---|---|
| Replay of the recorded corpus | 21 | 1 | 0 |
| Whole solution without infrastructure | 2,197 | 311 | 0 |
| Timing parity, alone on the runner | 3 | 0 | 0 |
| Integration: accounts, ledger, identity and event store | 1,194 | 6 | 0 |
| Integration: checkout on Kafka and on the simulated Service Bus | 22 | 2 | 0 |
| Integration: messaging, transfers and BFF | 181 | 3 | 0 |
| Front: unit tests | 470 | 9 | 0 |
| Typed TypeScript client | 9 | 0 | 0 |
| Browser end to end with axe, in three shards | 153 | 2 | 0 |
| Browser end to end with short sessions | 2 | 0 | 0 |
| Repository checks: diagram and guide site tests | 29 | 0 | 0 |
| Published guide site image, in the browser with axe | 15 | 0 | 0 |
| Docs portal against the running services: contract, examples and Try it | 6 | 0 | 0 |
| Total | 4,302 | 334 | 0 |

No counted test failed. The docs portal's Schemathesis stage stays out of the table, because it compares classes of finding with a baseline instead of reporting tests: its log shows dozens of "failures", and the step passed because every class was already known. The Prometheus rule tests and the checks that aren't tests, such as the secret scan, stay out for the same reason. Even so, 20 .NET tests ran nowhere in that run: 10 contract tests against provider sandboxes that need keys, 6 alert and log tests and 3 Debezium outbox tests whose infrastructure the runner doesn't start, and the corpus recorder, which only runs by hand. The [failure matrix](failures) shows which failure each proven test covers.

## Step 1: understand the problem and set the requirements

The lab is an event-sourced, multi-tenant banking core. It exists to show, with tests, the hard parts of moving money: concurrent writes without losing an event, transfers without a double debit, books that always balance, reconciliation with a bank that fails and isolation between partner banks.

:::box Functional requirements
1. **Sign-up and sign-in:** Customers confirm their e-mail before signing in, use a rotating refresh token and can add TOTP.
2. **Accounts in the tenant's currency:** Customers open accounts, deposit, withdraw and follow the balance in real time.
3. **Transfers between accounts:** A transfer runs as a saga, insufficient funds stop at the first step, a restart never debits twice, and the receipt carries a short code that only its owner can look up.
4. **A double-entry ledger:** Wallets, term deposits, card payments and payouts post balanced journals, and the trial balance always sums to zero. A card capture and a reverse that race book under one close reference, so exactly one wins and the other gets 409 `card.already_closed`. The service writes through a Postgres role that can only append to the book, and a daily check opens an ops item for any balance that no longer matches its postings.
5. **Reconciliation:** Operators reconcile with the bank and work a queue of items with an owner and a deadline.
6. **Read-only AI agents:** Agents read balances and reconciliation over MCP with a scoped token, and every call lands in a hash-chained audit log.
:::

:::box Non-functional requirements
1. The system must serve reads at volume: today we measured **about 5,250 cached reads/s** on one local machine, and the target is **about 700 req/s** with p95 under 300 ms.
2. The saga must finish transfers as fast as they are accepted (**THROUGHPUT**): about 30 per second before the fix, **129.6 per second** after it at a small step, against about 750 accepts per second.
3. The money path must stay up: the lab objective is 99.5% over 30 days, and the target is **99.9% per month**, about 43 minutes of budget.
4. Money must never move twice (**CONSISTENCY**): ACID inside a stream and inside a journal, eventual between services, and **every money write takes an `Idempotency-Key`**.
5. One tenant must not slow down the others (**NOISY NEIGHBOR**): a **per-tenant write quota in Redis**, shared across replicas, and a per-tenant cap on open transfers.
6. Under overload the system rejects fast: **429 with `Retry-After`** and a fast 503, and above the transfer cap a **virtual waiting room** hands out a signed token and a position, then releases in batches that are fair across tenants. By default the line lives in one process, and with a Redis connection configured it moves to Redis so several Transfers replicas share one fair line, falling back to the plain cap if Redis goes down.
:::

:::note Today is measured, target is a goal
The measured numbers come from one load run on one local machine, one node, Docker. They are not a capacity claim.
:::

### In scope

- Accounts, transfers, the ledger, reconciliation, checkout, identity, multi-tenancy and read-only agent tools.

### Out of scope

- A real bank, a real card network, regulatory approval, high availability and more than one region. Everything external is simulated behind ports.

## Step 2: back-of-the-envelope estimates

The targets start from an order-of-magnitude calculation for a small partner bank. None of these assumptions was measured.

```text
Reads
  100,000 customers x 20 reads/day
  ≈ 23 req/s on average
  peak at 10x ≈ 230 req/s
  target, 3x peak ≈ 700 req/s

Writes
  100,000 customers x 3 writes/day
  ≈ 3.5 writes/s on average
  payroll day at 50x ≈ 175 writes/s
  target: 500 writes/s sustained

Availability
  99.9% of 43,200 min per month
  ≈ 43 min of error budget
```

## Step 3: high-level design

Customers and operators come in through the BFF with a cookie session, integrators use a Bearer token and AI agents use a read-only MCP server. Each service owns its data, and the bank sits behind a port, simulated by FakeBank.

@figure requirements-high-level

## Step 4: deep dive into the hard parts

### Consistency and concurrency

A transfer touches two accounts, so the guarantee comes from three pieces that work together: the idempotency key stops a retry from doing anything twice, the expected revision stops two writers from both winning, and the saga compensates a failure with a new event instead of editing history.

The edges fail closed. When a bank, a provider or Accounts responds with something that isn't a definite outcome, such as a timeout after sending, a body that doesn't parse or a status nobody knows, the money stays where it was and the case goes to a person through the ops queue or the saga's `NeedsAttention`. It never counts as a success or a rejection. A journal that would take a balance past 64 bits is rejected before anything is written.

@figure requirements-consistency

### Tenants and the noisy neighbor

The tenant comes from the token and every guard after it is per tenant: the write quota, the cap on sagas in flight, the ledger cell and the bank adapter. Most of it is built and tested but not turned on on the demo.

@figure requirements-tenancy

## Step 5: bottlenecks and evolution

The first real bottleneck was the saga runner, which finished far fewer transfers than the API accepted until it ran in parallel behind an admission cap. The backlog is ordered and every item is marked built, partly built or design only: the `Money` value object is built at the service edges with the wire format still in `decimal`, the per-tenant quota is built for writes, and the bank per tenant, the ledger that follows the tenant catalog and fund holds with a durable expiry are partly built, tested but not on the demo. Scaling the consumers on Kafka lag is partly built too: on the local k3s, KEDA took the anti-fraud consumer from 1 to 6 replicas, the partition count of its topic, under a backlog of 150,000 messages and back to 1 once it drained, but only on one node and not on the demo. Per-account ordering is built: a messaging test keeps each account's events in order from the outbox through a 6-partition topic while one consumer joins, another leaves and a third is killed with SIGKILL, and the inbox makes sure every effect lands exactly once. The money path also survives the broker itself: with Kafka killed for 60 seconds under a steady stream of orders, or with a Payments instance frozen mid-charge until it turns into a zombie, every order ends in one final state, charged exactly once, and every outbox drains. A three-broker cluster with replication is still out of scope, because it doesn't fit on the 8 GB machine next to everything else.

@figure requirements-roadmap
