---
title: Ledger
lead: A double-entry ledger in Postgres where every journal sums to zero.
sources:
  - docs/en/LEDGER.md
  - docs/RAZAO.md
  - docs/BANCO-SIMULADO.md
  - src/Services/Ledger
---
## Fundamentals

Money lives in journals made of postings. Debits and credits of every journal are equal, and the tables refuse UPDATE and DELETE. A correction is a new journal, never an edit.

A reconciliation job compares the books with the bank's statements, and the trial balance sums to zero. Term deposits and card payments are state machines on top of the same journals.

## Implementation guide

Every posting needs a `reference`, and the reference is the idempotency key of the money movement. A payout follows `Requested`, `Submitted` and then `Settled` or `Failed`. Asking for a payout holds the money first, then talks to the bank.

The ledger only runs for a tenant the tenant catalog knows and keeps enabled. Every route checks the tenant in the token before it runs, and funding a wallet, opening a deposit, authorizing a card and requesting a payout also check that the currency is one the tenant may book in. One tenant never reads another tenant's wallets, statements, deposits, card payments, payouts or trial balance.

@operations

## Events

The ledger publishes its events to Kafka or to the simulated Service Bus, behind the same contract. Bank webhooks come back signed and are applied once, even when they arrive twice or out of order.

## Errors and troubleshooting

Refusals use codes such as `ledger.unbalanced`, `ledger.reference_required`, `ledger.reference_reused`, `ledger.insufficient_funds`, `ledger.invalid_currency` (a code outside the ISO 4217 table, whose exponent is unknown) and `payout.amount_mismatch`. A token of an unknown tenant gets 403 `tenant.unknown`, a disabled tenant 403 `tenant.disabled`, and a currency outside the tenant's list 422 `tenant.currency_not_allowed`, all as problem+json. A webhook that contradicts a final state moves no money and is left for reconciliation.

## Scope and limits

The ledger keeps idempotency keys in memory, so a restart loses the replay marker while the reference still protects the money. A payout stuck in `Requested` waits for an `advance` call or for reconciliation. The catalog's per-operation limit and KYC flag are not applied by the ledger yet. Production volumes are not proven.
