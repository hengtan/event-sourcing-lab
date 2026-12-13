# Ledger (Razão): double-entry journal, term deposit and card (Phase 14)

Portuguese original: [../LEDGER.md](../LEDGER.md)

> **In plain words**
>
> - The Ledger (Razão) service is where the money lives. A person's balance is never a number someone edits: it is the sum of the entries that touch their account.
> - Every entry (Lançamento, a "journal") is a group of signed lines that adds up to zero, and entries can only be added, never edited or deleted. A mistake is fixed by a new entry that compensates.
> - On top of that sit two products: a term deposit (money locked for a period, with a reward) and card payments (authorize, capture, settle).
> - The document ends with what is proven by tests and, just as important, what is not proven.

## Which ledger document is which

There are two ledger documents in this repository, and they describe different things.

- `docs/RAZAO.md` ([Portuguese](../RAZAO.md)) describes an **older accounts-journal projection** of the account events in Mongo. It is a derived view that predates the Phase 14 service. It can be deleted and rebuilt by replay. Summarized in the last section of this file.
- `docs/LEDGER.md` ([Portuguese](../LEDGER.md), translated below) describes the **Postgres `Lab.Ledger` service**. That service is the **source of truth for money**.

## Ledger, term deposit and card (Phase 14)

The `Lab.Ledger` service holds the money. A person's balance is never a field that someone updates: it is the sum of the entries that touch their account.

### Model

- **Amounts in minor units** (`long`: pence, cents, centavos). No `decimal`, no hidden rounding. The currency must be in the ISO 4217 table of `Lab.SharedKernel.Currency`, which gives the exponent, and basis point arithmetic goes through `Money.ApplyBasisPoints`, with no overflow. See [MONEY.md](MONEY.md).
- **Entry (journal)** is a group of signed lines that sums to zero. Positive increases the account, negative decreases it.
- **Account** is named `tenant:type:owner:currency`. The tenant and the currency are in the name, so one bank never touches another bank's account, and a line in the wrong currency is refused before anything is written.
- **Types:** `wallet`, `hold` (card, payout and fund holds), `deposit` (locked principal), `merchant`, `reward` (who pays the reward), `clearing` (the bank's counterpart). The first four never go negative.
- **Unique reference per tenant.** Posting the same reference with the same lines is a no-op (`Duplicate`); with different lines it is a conflict (`ledger.reference_reused`). This is what makes any retry safe.

### Who guarantees what

| Guarantee | Where it lives | How it is proven |
|---|---|---|
| An entry sums to zero | Domain (`Journal.Create`) and a deferred trigger in Postgres | unit test, and a test that bypasses the service and tries to commit a loose line |
| The book only grows | `BEFORE UPDATE OR DELETE` trigger on both tables | test that tries `UPDATE` and `DELETE` directly on the database |
| Balance never negative | Check at posting time and a `CHECK` on the balances table | 20 concurrent spends of 30 against 100 let exactly 3 through, on real Postgres |
| Balance = sum of the entries | `BalancesFromPostingsAsync` | test compares the stored balance with the recomputed one |
| Retry does not duplicate | Deterministic reference per step | repeating `open`, `authorize`, `fund` and the transitions does not move money twice |

### Term deposit (the product)

`Opened → Funded → Active → (Matured) → Redeemed`, or `Cancelled`.

1. Opening locks the principal: `wallet -P`, `deposit +P`.
2. Activating pays the reward **up front**, funded by the merchant: `reward -R`, `wallet +R`, with `R = P × base-points / 10,000`.
3. Redemption at maturity returns the principal, and the reward stays with the customer.
4. **Early** redemption returns the principal minus the reward, which goes back to the merchant.
5. If there is no balance to lock the principal, the deposit is cancelled and nothing moves.

### Card

`Authorized → Captured → Settled`, with `Reversed` (before capture) and `Refunded` (after).

- Authorizing reserves the amount (`wallet → hold`) without spending it.
- Capturing moves only the captured amount to the merchant and returns the remainder to the customer (partial capture).
- Settling moves the merchant's balance to the bank's `clearing`.
- Capturing, settling and refunding after capture belong to the bank or the card network (role `service`, `operator` or `admin`). The customer can only authorize and cancel their own reservation.

### Fund holds with an expiry

A fund hold (`FundHold`) sets wallet money aside until a deadline, like the authorization of a hotel or a fuel pump: `Active → Captured | Released | Expired`, and each hold ends exactly once.

#### Where it lives and why

In the ledger, not in Accounts. The ledger already owns the available balance: the `wallet` account is what the customer can spend and the `hold` account is what is set aside. Placing a hold is the journal `wallet −A, hold +A`, so "available = balance minus active holds" is not a sum computed at read time: it is the wallet balance itself, and the `CHECK` that forbids a negative wallet guarantees that a hold never takes the available balance below zero. `GET /wallets/{customer}/{currency}` returns `balanceMinor` (available) and `heldMinor` (held). Accounts has `CardPurchaseAuthorized`, which debits directly and has no hold; putting holds there would create a second owner of the available balance.

#### Journals

| Step | Reference | Lines |
|---|---|---|
| Place | `fund-hold:{id}:place` | `wallet −A`, `hold +A` |
| Capture C (C ≤ A) | `fund-hold:{id}:close` | `hold −A`, `merchant +C`, `wallet +(A − C)` |
| Release or expire | `fund-hold:{id}:close` | `hold −A`, `wallet +A` |

#### Exactly one winner

Capture, release and expiry post under the same close reference. The book's `(tenant, reference)` uniqueness takes the first and refuses other lines with `ledger.reference_reused`, so only one close moves money. Release and expiry have the same lines: the second is a `Duplicate`, and the stream's expected revision decides which event stays; the money comes back once either way. Without this, the journal-before-event order would let two different transitions each post their own journal before one of them lost on the stream.

#### Durable expiry

The due time lives in the Postgres table `ledger_fund_hold_due`, written **before** any money moves, with everything the placement knew. `FundHoldExpiryWorker` runs in every process, reads that table every `Holds:ExpiryPollSeconds` (5 by default) and takes due rows with `FOR UPDATE SKIP LOCKED` and a 30 second lease, so two replicas rarely take the same row. When they do, the book still lets only one close it. There is no in-memory timer and no Redis TTL: holds do not use Redis, not even as a hint. `Holds:ExpiryWorker = false` turns the worker off in a process.

#### Order of a placement and what each crash leaves

Schedule row, then journal, then event.

- Crash after the row: the worker finds no journal, closes the row as `never_placed` and reads the book again. A placement that was only slow posts its journal and then reopens the row, so either the worker sees the journal or the placement sees the closed row.
- Crash after the journal: the worker rebuilds the hold from the row (same id, same deadline) and expires it.
- A capture that won the book and died before its event: the worker reads the close journal, sees the merchant line and records the capture, not an expiry.

#### Deadline

`expiresInSeconds` from 1 second to 30 days. Capturing at the expiry or after it is 422 `fund_hold.expired`, even if the worker has not run yet. The deadline is checked on the clock of the process that decides, at the moment it decides.

#### Idempotency

The hold id comes from the tenant and the `Idempotency-Key` (SHA-256), so repeating a placement after a restart, with an empty idempotency cache, lands on the same hold and the same references; the same key with another body is 422 `idempotency.key_reuse`. For the steps, a repeat in the same process returns the stored answer; after a restart the reference stops the money from moving again, but the answer may be 409 instead of the original one.

#### Errors

400 `fund_hold.invalid`, `fund_hold.invalid_amount`, `fund_hold.invalid_expiry`; 422 `ledger.insufficient_funds`, `fund_hold.capture_too_large`, `fund_hold.expired`; 409 `fund_hold.wrong_state`, `fund_hold.already_closed`. Capturing belongs to the bank or the acquirer (`service`, `operator`, `admin`); the customer places and releases their own.

#### Tests

`tests/Unit/Lab.Ledger.Tests/FundHoldTests.cs` (30 cases: the state machine, stream replay, a hold larger than the available balance, 20 concurrent holds of 30 against 100 letting exactly 3 through, partial capture, the three recoveries above, 300 capture against expiry races and 200 release against expiry races, each with exactly one winner and the money moved once). `tests/Integration/Lab.Ledger.IntegrationTests/FundHoldTests.cs` (7 tests: 3 through the API and 4 against real EventStoreDB and Postgres: expiry after the process that placed the hold is discarded, with stream replay and a repeat that changes nothing; two instances expiring 20 holds together, each closed once; 40 capture against expiry races; a partial capture checked against the balances recomputed from the postings).

### Order of writes, without a distributed transaction

The entry is posted **before** the aggregate's event, with the same reference on every attempt. If the process dies between the two, the retry posts again (a no-op) and the event is written. The opposite order would leave an event with no money behind it, which is the worst defect.

### API

`POST /wallets/fund` (bank only), `GET /wallets/{customer}/{currency}` and `/statement`, `POST /deposits` and `/{id}/advance|redeem|cancel`, `POST /card-payments` and `/{id}/capture|settle|reverse|refund`, `POST /fund-holds`, `GET /fund-holds/{id}` and `/{id}/capture|release`, `POST /payouts` and `/{id}/advance`, `GET /ledger/trial-balance` (staff only) and the bank webhook (see [The simulated bank](PROVIDERS.md#the-simulated-bank)). Every write requires `Idempotency-Key` and answers `Idempotency-Replayed: true` when it is a repeat. Contract in `contracts/openapi/ledger.json`, typed client in `clients/typescript`.

### Tenant and catalog

The ledger only runs for a tenant that the catalog (`Lab.Tenancy`) knows and keeps on ([MULTITENANCY.md](MULTITENANCY.md)):

- Every route admits the token's tenant before it runs. Unknown: 403 `tenant.unknown`. Disabled: 403 `tenant.disabled`. This holds for reads and writes.
- Funding a wallet, opening a deposit, authorizing a card and requesting a payout also check the currency: outside the tenant's `AllowedCurrencies` it is 422 `tenant.currency_not_allowed`, before any journal. A tenant without a list has no currency restriction.
- The later steps (advance, redeem, capture, settle, reverse, refund) act on an aggregate that was already admitted when it was created, in its own currency.
- A tenant never reads another tenant's wallet, statement, deposit, card, payout or trial balance: the account has the tenant in its name, and a resource read by id answers 404 `aggregate.not_found`.

The ledger does not yet apply the catalog's `MaxOperation` or `KycRequired`.

### Cells: one journal store per group of tenants

With `Ledger:Cells` configured, each tenant lives in a cell (`Tenants:{id}:Settings:Cell`, default `shared`), and each cell is its own Postgres (database or schema), with its own pool and its own write bulkhead. The full design, the migration and what is missing are in [MULTITENANCY.md](MULTITENANCY.md). What changes in the ledger:

- **Domain and handlers unchanged.** `CellRoutedJournalStore` implements `IJournalStore` and sends every call to the tenant's cell. The guarantees in the table above (sums to zero, append-only, balance never negative) hold inside each cell, because each one has the same tables and triggers. The trigger test with two schemas confirms the trigger is created in each schema.
- **Tenant fence.** Every post takes a shared advisory lock of the tenant and reads `ledger_tenant_fences` inside its transaction. A `frozen` fence (migration in progress) or a `moved` fence (the tenant lives in another cell) makes the post book nothing and answer 503 `ledger.tenant_migrating` with `Retry-After`. The same idempotency key is retried later.
- **Migration proven by the sum.** `cells move TENANT CELL` freezes, copies with the same ids, compares both cells by a checksum (journals, lines, sum per account and currency, balances, trial balance per currency and a SHA-256) and only then flips the placement. Any difference aborts and the tenant stays on the source.
- **Metrics per cell.** `lab.ledger.journal.duration` (histogram in seconds, with `cell`, `operation` = `post` or `read`, and `outcome` = `posted`, `duplicate`, `refused`, `frozen`, `saturated` or `error`) and `lab.ledger.journal.errors` (with `cell`, `operation` and `reason` = `timeout`, `lock`, `database`, `canceled`, `saturated` or `exception`).

Real output of the migration in the test `Moving_a_tenant_copies_every_journal_and_both_cells_add_up_to_the_same_money` (the digest changes every run, because the ids change):

```text
$ cells move grow whale-1  (exit 0)
placement of grow: shared -> whale-1, state migrating
writes frozen in shared and whale-1 (in-flight writes drained)
shared: journals=7 lines=14 accounts=8 trial balance GBP=0 digest=06224eec238f68de
copied 7 of 7 journals into whale-1 (0 were already there)
whale-1: journals=7 lines=14 accounts=8 trial balance GBP=0 digest=06224eec238f68de
checksums match: same journals, lines, sums per account and currency, balances and trial balance
placement flipped: grow lives in whale-1, writes open there; shared keeps a fence that refuses the tenant
outcome: moved
```

### What is proven

- 45 unit tests, including 5 random sequences of 300 steps (fixed seeds) that check, at every step, zero balance and no protected account negative.
- 19 integration tests: 8 against real Postgres and 11 through the API with token, tenant, role and idempotency.
- Tenant catalog in the ledger: `LedgerTenantCatalogTests` (integration, 5 tests, 2 of them with two cases), `TenantCatalogTests` (unit, 4 tests, one with three cases) and `One_tenant_cannot_read_or_advance_another_tenants_payout` in `TenantBankTests`.
- 4 architecture rules (pure domain, application without infrastructure, contracts without our own dependencies, no reference to another service).
- All 46 API operations go through the TypeScript client, 15 of them from the Ledger.
- Cells: `LedgerCellTests` (integration, 13 tests against real Postgres, one database per cell) and `CellPlacementTests` (unit, 16 cases). What each one proves is in [MULTITENANCY.md](MULTITENANCY.md).

### What is not proven

- **Orphan entry:** if the process dies after posting and before the event, and nobody retries, an entry is left without an event. The Phase 16 reconciliation is what will find this.
- **In-memory idempotency:** the service's idempotency key is lost if it restarts (the entry itself is safe, because the reference is in Postgres).
- **A single Postgres server**, no replica, no tested backup, no load test. Cells were tested as databases (and schemas) of the same server; the demo and the containers run without cells.
- **Cells only for journals.** The aggregate streams, the ops queue and idempotency stay shared. The migration freezes the tenant for the whole copy and was not measured with a large volume.
- **Card capture against reverse race (known defect):** The card posts capture and reverse under different references (`card:{id}:capture` and `card:{id}:reverse`). If both race on the same payment and the customer has another hold on the same `hold` account, both journals land before one of them loses on the stream, and the other hold's money goes to the wallet. A local run outside the suite, with 300 races and a second authorization of 40, saw this in 9 of them. Fund holds do not have this defect because they use one close reference; the card is not fixed yet.
- **Fund holds:** The two instances in the test are two service containers in the same process, not replicas on different machines. Clocks of different replicas were not measured: a replica that runs behind may accept a capture up to its lag after the deadline. Not measured under load nor with many holds due at once. Without Postgres the schedule is in memory and does not survive a restart. Not deployed on the public demo.
- **No interest, IOF (Brazilian financial transactions tax), FX or fees.** A tenant may allow more than one currency, but there is no conversion between them. The reward is a fixed value set at opening.
- **The merchant is only a name on an account.** Who actually pays the reward and when the money arrives is a matter for the simulated bank (Phase 15) and the card network (Phase 19).

## The older derived journal (RAZAO)

This section is the content of `docs/RAZAO.md`, the double-entry ledger (Razão em partidas dobradas) built as a projection. It is a derived view, not the source of truth.

Each account event that moves money becomes a balanced entry: the sum of the debits equals the sum of the credits. The `accounts-journal` projection writes these entries to Mongo, and like the other projections it can be deleted and rebuilt by replay.

### Chart of accounts

| Code | Account | Nature | Movement |
|---|---|---|---|
| 1010 | Cash and settlement | asset | deposit comes in, withdrawal goes out |
| 2010 | Customer deposits | liability | each customer's balance, one line per account |
| 2020 | Card network payable | liability | card purchase |
| 2040 | Transfer clearing | liability | money between the debit and the credit of a transfer |

### Entries

| Event | Debit | Credit |
|---|---|---|
| Deposit | 1010 Cash | 2010 customer |
| Deposit by transfer (`:credit`, `:refund`) | 2040 Clearing | 2010 customer |
| Withdrawal | 2010 customer | 1010 Cash |
| Card purchase | 2010 customer | 2020 Card network |
| Transfer sent | 2010 customer | 2040 Clearing |

### Reconciliation

`GET /admin/reconciliation` (with `X-Admin-Key`) proves two independent things:

1. **Trial balance:** total debits equal total credits.
2. **Balance per customer:** what the ledger says each customer has equals the aggregate's balance.

An account whose projection has not yet caught up with the events is counted as `lagging`, never as a divergence. The `inTransit` value is the balance of account 2040: money that left one account and has not yet entered the other. Zero means no transfer is halfway.

Each run adds to `lab.reconciliation.runs{outcome}` and, when there is a divergence, to `lab.reconciliation.divergences`.

`GET /accounts/{id}/journal` returns the entries of one account, with the name of each ledger account.
