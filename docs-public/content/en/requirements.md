---
title: Requirements
lead: What the platform does, how well it does it, and what it leaves out. Every number either has a source in the repository or is marked as a target.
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
Start here to see what the platform does, how well it does it, and what it leaves out. The full document covers 21 functional and 22 non-functional requirements, and each one links to the file that proves it and the backlog item that moves it forward. This page is the short version.

## Functional requirements

- **Customers** sign up with e-mail confirmation, sign in with a rotating refresh token and TOTP, open accounts in their tenant's currency, deposit, withdraw, transfer and follow the balance in real time.
- **Transfers** run as a saga: insufficient funds stop at the first step, a missing destination refunds the debit, and a restart mid-saga never debits twice.
- **The ledger** keeps double-entry journals for wallets, term deposits, card payments and payouts, and its trial balance always sums to zero.
- **Operators** reconcile with the bank and work a queue of items with an owner and a deadline.
- **AI agents** read balances and reconciliation over MCP with a scoped token. They never write, and every call they make lands in a hash-chained audit log.

## Non-functional requirements

:::note Today is measured, target is a goal
The measured numbers come from a single load run on one local machine, with one node of each thing in Docker, so they are not a capacity claim.
:::

| Quality | Today | Target or status |
| --- | --- | --- |
| Volume | `POST /transfers` accepts about 750 requests per second. The saga used to complete about 30 per second, and after the fix it completes about 130 per second at a small step. | Saga throughput at least equal to the sustained accept rate. |
| Latency | The lab objective is 95% of requests under 500 ms over 30 days. | p95 under 300 ms for reads and 500 ms for writes, per route. |
| Availability | A lab objective of 99.5%, with burn-rate alerts tested on synthetic series. | 99.9% on the money path. |
| Consistency | ACID inside a stream and inside a journal, eventual between services. | Read-your-writes on demand. |
| Overload | 429 with `Retry-After`, and a fast 503 when the write slots or the open transfers run out. | A virtual waiting room for planned peaks, which is design only. |
| Tenancy and region | Isolation is enforced in the application and the read model, with a per-tenant cap on open transfers and a per-tenant write quota in Redis. The quota is shared across replicas and was proven with two instances against one Redis. | Data residency and region rules, which are design only. |

## Scope

The platform covers accounts, transfers, the ledger, reconciliation, checkout, identity, multi-tenancy and read-only agent tools. It leaves out a real bank, a real card network, regulatory approval, high availability and more than one region, and everything external is simulated behind ports.

## Backlog

The backlog is ordered, and every item is marked as built, partially built or design only. At the top are the `Money` value object (built at the service edges, with the wire format still in `decimal`), a per-tenant quota in Redis (built for writes), a bank provider per tenant (partially: built and tested, not on the demo) and a ledger that follows the tenant catalog (partially: tenant and currency are enforced, the per-operation limit and KYC are not). Fund holds with a durable expiry are partially built too: they live in the ledger and its tests, not on the demo.
