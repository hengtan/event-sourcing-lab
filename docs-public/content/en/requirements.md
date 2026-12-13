---
title: Requirements
lead: What the platform does, at what quality, and what is left out. Every number has a source in the repository or is marked as a target.
sources:
  - docs/REQUISITOS.md
  - docs-site/translations/en/requisitos.md
  - docs/CARGA.md
  - docs/SLO.md
  - docs/LIMITES-E-DEGRADACAO.md
  - README.md
links:
  - Full document in English | repo:docs-site/translations/en/requisitos.md
  - Full document in Portuguese | repo:docs/REQUISITOS.md
  - Scope and limits | step:9
  - Decisions | decisions
---
This is the page a system design opens with. The full document lists 21 functional and 22 non-functional requirements, each with the file that proves it, and the backlog that moves them. Here is the short version.

## Functional requirements

- **Customers** sign up with e-mail confirmation, sign in with a rotating refresh token and TOTP, open accounts in their tenant's currency, deposit, withdraw, transfer and follow the balance in real time.
- **Transfers** run as a saga: insufficient funds stop at the first step, a missing destination refunds the debit, and a restart mid-saga never debits twice.
- **The ledger** keeps double-entry journals for wallets, term deposits, card payments and payouts. The trial balance always sums to zero.
- **Operators** reconcile with the bank and work a queue of items with an owner and a deadline.
- **AI agents** read balances and reconciliation over MCP with a scoped token, never write, and every call lands in a hash-chained audit log.

## Non-functional requirements

:::note Today is measured, target is a goal
The measured numbers come from one load run on one local machine, one node, Docker. They are not a capacity claim.
:::

- **Volume.** Today `POST /transfers` accepts about 750 requests per second while the saga used to complete about 30 per second; after the fix, about 130 per second at a small step. Target: a saga throughput at least equal to the sustained accept rate.
- **Latency.** Today the lab objective is 95% of requests under 500 ms over 30 days. Target: p95 under 300 ms for reads and 500 ms for writes, per route.
- **Availability.** Today a lab objective of 99.5% with burn-rate alerts tested on synthetic series. Target: 99.9% on the money path.
- **Consistency.** ACID inside a stream and inside a journal, eventual between services. Read-your-writes on demand is a target.
- **Overload.** 429 with `Retry-After`, a fast 503 when write slots or open transfers run out. A virtual waiting room for planned peaks is design only.
- **Tenancy and region.** Isolation is enforced in the application and the read model, with a per-tenant cap on open transfers and a per-tenant write quota in Redis, shared across replicas and proven with two instances against one Redis. Data residency and region rules are design only.

## Scope

In scope: accounts, transfers, the ledger, reconciliation, checkout, identity, multi-tenancy and read-only agent tools. Out of scope: a real bank, a real card network, regulatory approval, high availability and more than one region. Everything external is simulated behind ports.

## Backlog

The backlog is ordered and every item is marked built, partially or design only. First come the `Money` value object (built at the service edges, with the wire format still in `decimal`), a per-tenant quota in Redis (built for writes), a bank provider per tenant (partially: built and tested, not on the demo) and a ledger that follows the tenant catalog (partially: tenant and currency are enforced, the per-operation limit and KYC are not). Fund holds with a durable expiry are partially built: in the ledger and its tests, not on the demo.
