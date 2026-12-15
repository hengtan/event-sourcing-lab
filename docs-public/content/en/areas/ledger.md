---
title: Ledger
lead: A double-entry ledger in Postgres where every journal sums to zero.
sources:
  - docs/en/LEDGER.md
  - docs/RAZAO.md
  - docs/BANCO-SIMULADO.md
  - src/Services/Ledger
  - docs/en/FAIL-CLOSED.md
  - docs/en/CACHE-STAMPEDE.md
  - docs/en/READ-REPLICA.md
---
## Fundamentals

Money lives in journals made of postings. In every journal the debits equal the credits, and the tables refuse UPDATE and DELETE, so fixing a mistake always means booking a new journal, never editing an old one.

A reconciliation job compares the books with the bank's statements, and the trial balance always sums to zero. To understand one divergence, staff can read `GET /ops/divergence-evidence`, which rebuilds the payout from its events as of an instant or a revision and never opens or closes a queue item. Term deposits, card payments and fund holds are state machines built on top of the same journals.

## Implementation guide

Every posting needs a `reference`, which doubles as the idempotency key of the money movement. The store locks the balance rows it changes with `SELECT ... FOR UPDATE`, always in the same account order, so concurrent postings don't lose updates and two transfers in opposite directions don't deadlock each other, and a burst of retries with the same reference books it once without holding two pool connections per retry. A payout goes through `Requested` and `Submitted` and ends as `Settled` or `Failed`. When you ask for a payout, the ledger holds the money first and only then talks to the bank.

The ledger only serves a tenant that the tenant catalog knows and keeps enabled. Every route checks the tenant in the token before it runs, and funding a wallet, opening a deposit, authorizing a card and requesting a payout also check that the tenant may book in that currency. No tenant can ever read another tenant's wallets, statements, deposits, card payments, payouts or trial balance.

A fund hold sets wallet money aside until a deadline, much like a card authorization. The wallet balance is the available balance and the `hold` account holds what is set aside, so a hold can never take the available balance below zero. Before the deadline you can capture it in full or in part, with the rest going back to the wallet, or release it. After the deadline a worker returns the money. The due time is a row in Postgres written before any money moves and read by every replica after every restart, never a timer in memory or a Redis TTL. Capture, release and expiry all book under one close reference, so when two of them race, exactly one moves the money. Card payments close the same way: capture and reverse share the reference `card:{id}:close`, so a capture racing a reversal can't release another authorization that the same customer has on the `hold` account.

You can also split the journals into cells. Each cell is its own Postgres database or schema with its own pool and write bulkhead, and the tenant catalog places each tenant in one of them, `shared` by default. Each instance caches where a tenant lives for a couple of seconds, and concurrent lookups for the same tenant share one read of the placement directory. When a cell is locked, its writes use up only that cell's slots and the next ones get 503 `ledger.cell_saturated` right away, while tenants in other cells keep writing. To move a tenant, run the `cells move TENANT CELL` command of the Ledger binary. It freezes the tenant's writes, copies its journals and flips the placement only when both cells give the same checksum, the same sums per account and currency and a zero trial balance. Journal latency and errors are reported per cell.

For the long tail of small tenants there is also a consistent hash ring router, with 160 virtual nodes per shard and a SHA-256 hash, that places each tenant on a shard with no manual choice. A versioned directory keeps the exceptions, such as a large tenant pinned to a dedicated shard outside the ring, and every change to it applies only from the version the writer read. The online shard move keeps the tenant writing on the source during the snapshot and the catch-up rounds, freezes only at the end to copy the tail and any journals that committed late, and switches shards once both sides give the same checksum.

Wallet balance and statement reads can also come from a Postgres streaming replica, turned on with `Postgres:ReplicaConnectionString`. With it on, every successful write answers with `X-Commit-Position`, the primary's WAL position after the commit. A read without a token comes from the replica and accepts its lag, while a read that sends the position back in `X-Min-Position` waits up to 500 ms for the replica to replay that far and falls back to the primary if it doesn't get there, fails or isn't in recovery. The `X-Read-Source` and `X-Read-Reason` headers tell you where the answer came from, and the replica's lag in WAL bytes is published as the `lab.ledger.replica.lag_bytes` metric.

@operations

## Events

The ledger publishes its events to Kafka or to the simulated Service Bus, both behind the same contract. Bank webhooks come back signed and are applied exactly once, even when they arrive twice or out of order.

## Errors and troubleshooting

Refusals use codes such as `ledger.unbalanced`, `ledger.reference_required`, `ledger.reference_reused`, `ledger.insufficient_funds`, `ledger.invalid_currency` (a code outside the ISO 4217 table, whose exponent is unknown) and `payout.amount_mismatch`. A capture at or after the deadline gets 422 `fund_hold.expired`, even before the worker runs, and a hold that another request closed first gets 409 `fund_hold.already_closed` or `fund_hold.wrong_state`. A card capture or reversal that loses to the other one gets 409 `card.already_closed`. A token from an unknown tenant gets 403 `tenant.unknown`, a disabled tenant gets 403 `tenant.disabled`, and a currency outside the tenant's list gets 422 `tenant.currency_not_allowed`, all as problem+json. A write from a tenant that is moving between cells gets 503 `ledger.tenant_migrating` with `Retry-After`. Nothing was booked in that case, so retrying with the same `Idempotency-Key` is safe. A misconfigured cell, or a tenant placed in a cell that does not exist, stops the service at startup. Finally, a signed webhook that contradicts a final state, reports another amount or has a type the ledger doesn't know moves no money and opens a `bank.event_unapplied` item in the ops queue.

When the bank answers with something that can't be read as a definite outcome, such as a timeout after the request went out, a body that doesn't parse, an unknown status or a transfer that isn't the one we sent, the payout stays `Requested` with the money held and a `bank.outcome_unknown` item opens, then closes itself once the bank gives a definite answer. An `advance` in that state gets 409 `payout.bank_outcome_unknown`, and a statement that can't be read stops reconciliation with 502 `bank.statement_unreadable` before it compares or closes anything. A journal that would push a balance past what 64 bits can hold is refused whole with `ledger.amount_overflow`, before anything is written.

## Scope and limits

The ledger keeps idempotency keys in memory, so a restart loses the replay marker, although the reference still protects the money. A card authorization, payout, term deposit or fund hold takes its id from the tenant and the key, so the same request after a restart returns the same id instead of holding the money a second time, and the same key with a different body gets 422 `idempotency.key_reuse`. A term deposit that could not lock the principal is cancelled, and repeating its opening with the same key answers 422 `deposit.cancelled`, because the first attempt failed too; open it again with a new key. A payout stuck in `Requested` waits for an `advance` call or for reconciliation. The ledger does not apply the catalog's per-operation limit or its KYC flag yet. Cells cover only the journals, were tested as databases on a single Postgres server and are not turned on in the demo. A move also freezes the tenant for the whole copy, and nobody has measured it with a large tenant. The ring router and the online move exist as a library tested against two shard databases on one server, are not wired into the service or the `cells` command yet, and their freeze was measured only with up to 2,100 journals. The read replica was tested with primary and replica on the same machine, doesn't work together with cells, has no failover and isn't turned on in the demo, and the OpenAPI contract doesn't advertise the token headers yet. Fund hold expiry was tested with two instances in one process against real EventStoreDB and Postgres, not with replicas on different machines, lagging clocks or load. The card's capture against reversal race ran 300 times in memory and 300 times against real EventStoreDB and Postgres without a leak, but no test forces the path where the loser records the winner's event first. Production volumes are not proven.
