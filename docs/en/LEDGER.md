# Ledger (Razão): double-entry journal, term deposit and card (Phase 14)

Portuguese original: [../LEDGER.md](../LEDGER.md)

> **In plain words**
>
> - The Ledger (Razão) service is where the money lives. Nobody edits a balance: your balance is the sum of the entries that touch your account.
> - Every entry (Lançamento, a "journal") is a group of signed lines that adds up to zero. You can add entries but never edit or delete them, so a mistake gets fixed with a new entry that compensates for it.
> - Two products sit on top: a term deposit (money locked for a period, with a reward) and card payments (authorize, capture, settle).
> - The document closes with what the tests prove and, just as important, what they don't.

## Which ledger document is which

This repository has two ledger documents, and they describe different things.

- `docs/RAZAO.md` ([Portuguese](../RAZAO.md)) covers an **older accounts-journal projection** of the account events in Mongo. It's a derived view that predates the Phase 14 service, and because you can delete it and rebuild it by replay, it's summarized in the last section of this file.
- `docs/LEDGER.md` ([Portuguese](../LEDGER.md), translated below) covers the **Postgres `Lab.Ledger` service**, which is the **source of truth for money**.

## Ledger, term deposit and card (Phase 14)

This section shows how `Lab.Ledger` holds money, which guarantees it makes and how each one is proven. The core idea is simple: a balance is never a field that someone updates, it's the sum of the entries that touch the account.

### Model

- **Amounts in minor units** (`long`: pence, cents, centavos), with no `decimal` and no hidden rounding. The currency has to be in the ISO 4217 table of `Lab.SharedKernel.Currency`, which supplies the exponent, and basis point arithmetic goes through `Money.ApplyBasisPoints`, which can't overflow. See [MONEY.md](MONEY.md) for the details.
- **Entry (journal)** is a group of signed lines that sums to zero: a positive amount increases the account and a negative one decreases it.
- **Account** names follow `tenant:type:owner:currency`. Because the tenant and the currency are part of the name, one bank can never touch another bank's account, and a line in the wrong currency is refused before anything is written.
- **Types** of account: `wallet`, `hold` (card, payout and fund holds), `deposit` (locked principal), `merchant`, `reward` (who pays the reward), `clearing` (the bank's counterpart) and `suspense` (where an incident correction parks an amount the book showed without a source, see [Closing an incident](#closing-an-incident)). The first four never go negative.
- **Unique reference per tenant**: posting the same reference with the same lines is a no-op (`Duplicate`), while posting it with different lines is a conflict (`ledger.reference_reused`). That's what makes any retry safe.

### Who guarantees what

| Guarantee | Where it lives | How it is proven |
|---|---|---|
| An entry sums to zero | Domain (`Journal.Create`) and a deferred trigger in Postgres | a unit test, and a test that bypasses the service and tries to commit a loose line |
| The book only grows | A `BEFORE UPDATE OR DELETE` trigger on journals and postings, a `BEFORE TRUNCATE` trigger on all three book tables, and a service role (`ledger_app`) that can't touch any of them | a test that runs `UPDATE` and `DELETE` directly against the database, and `LeastPrivilegeTests`, which tries to change, erase, truncate and unprotect the book as `ledger_app` and checks the SQLSTATE of every refusal |
| Balance never negative | Check at posting time and a `CHECK` on the balances table | 20 concurrent spends of 30 against 100 let exactly 3 through, on real Postgres |
| Balance = sum of the entries | `BalancesFromPostingsAsync`, plus the daily book check, which opens an ops item for every account that drifted | a test compares the stored balance with the recomputed one, and tests that edit the book as a superuser and watch the check point at the account and the journal |
| Retry does not duplicate | Deterministic reference per step | repeating `open`, `authorize`, `fund` and the transitions never moves money twice |
| No concurrent write is lost | `SELECT ... FOR UPDATE` on the balance rows, in a fixed account order, under Read Committed | 60 simultaneous fundings of one wallet add up to exactly 60, and 60 transfers in opposite directions finish without a deadlock ([ISOLATION-LEVELS.md](ISOLATION-LEVELS.md)) |
| A tenant never reads or writes another tenant's money | A tenant filter on every query and, in the containers, forced row level security on journals, postings, balances and the ops queue, with the tenant declared per transaction in `lab.tenant` | `RowLevelSecurityTests`, which reads with no filter and tries to write for another tenant as `ledger_app`, and checks that Postgres returns only the declared tenant and refuses the write with 42501 |

### Term deposit (the product)

A deposit moves through `Opened → Funded → Active → (Matured) → Redeemed`, or ends in `Cancelled`.

1. Opening locks the principal: `wallet -P`, `deposit +P`.
2. Activating pays the reward **up front**, funded by the merchant: `reward -R`, `wallet +R`, with `R = P × base-points / 10,000`.
3. Redeeming at maturity returns the principal, and the customer keeps the reward.
4. Redeeming **early** returns the principal minus the reward, which goes back to the merchant.
5. If there isn't enough balance to lock the principal, the deposit is cancelled and nothing moves. Repeating the opening with the same key answers 422 `deposit.cancelled`, and another try needs a new key.

### Card

A card payment moves through `Authorized → Captured → Settled`, with `Reversed` for a cancellation before capture and `Refunded` for a return after it.

- Authorizing reserves the amount (`wallet → hold`) without spending it.
- Capturing moves only the captured amount to the merchant and returns the rest to the customer, so partial capture works.
- Settling moves the merchant's balance to the bank's `clearing`.
- Capturing, settling and refunding after capture belong to the bank or the card network (role `service`, `operator` or `admin`). A customer can only authorize and cancel their own reservation.

Capture and reverse both close the authorization, so they post under the same reference, `card:{id}:close`, just like fund holds do. The book's `(tenant, reference)` uniqueness takes the first close and refuses the other with `ledger.reference_reused`, which means only one of them moves money, even when another authorization of the same customer keeps the `hold` account above zero and the balance `CHECK` has nothing to stop the second one. Before this change each step had its own reference (`card:{id}:capture` and `card:{id}:reverse`), both journals landed, and the other authorization's money ended up in the wallet.

The request that loses in the book gets a 409 `card.already_closed`. Before answering, it appends the event the book already describes (a capture when the journal has a merchant line, a reversal when it doesn't) at the revision it read, because the winner may have died between its journal and its event. If the winner is still on its way when that happens, its append loses on concurrency, it reloads, finds the payment closed exactly the way it asked, and answers success, since its money is the money that moved.

The events didn't change, so streams that were already captured or reversed replay as before. A payment left with only a journal under an old reference and no event is handled before any new close: the event is recorded from that journal and nothing is posted again under `card:{id}:close`. The card has no multi-step partial capture. There's a single capture, and it's still bounded by `MaxCapture` (the authorization plus the network tolerance).

### Fund holds with an expiry

A fund hold (`FundHold`) sets wallet money aside until a deadline, like the authorization of a hotel or a fuel pump: `Active → Captured | Released | Expired`, and each hold ends exactly once.

#### Where it lives and why

Holds live in the ledger, not in Accounts, because the ledger already owns the available balance: the `wallet` account is what the customer can spend and the `hold` account is what's set aside. Placing a hold is the journal `wallet −A, hold +A`, which means "available = balance minus active holds" isn't a sum computed at read time. It's the wallet balance itself, so the `CHECK` that forbids a negative wallet also guarantees that a hold never takes the available balance below zero. `GET /wallets/{customer}/{currency}` returns `balanceMinor` (available) and `heldMinor` (held).

Accounts has `CardPurchaseAuthorized`, which debits directly and has no hold. Putting holds there would create a second owner of the available balance.

#### Journals

| Step | Reference | Lines |
|---|---|---|
| Place | `fund-hold:{id}:place` | `wallet −A`, `hold +A` |
| Capture C (C ≤ A) | `fund-hold:{id}:close` | `hold −A`, `merchant +C`, `wallet +(A − C)` |
| Release or expire | `fund-hold:{id}:close` | `hold −A`, `wallet +A` |

#### Exactly one winner

Capture, release and expiry post under the same close reference. The book's `(tenant, reference)` uniqueness takes the first and refuses other lines with `ledger.reference_reused`, so only one close moves money. Release and expiry have the same lines, so the second one is a `Duplicate`, the stream's expected revision decides which event stays, and the money comes back once either way. Without that shared reference, because the journal comes before the event, two different transitions could each post their own journal before one of them lost on the stream.

#### Durable expiry

The due time lives in the Postgres table `ledger_fund_hold_due`, written **before** any money moves, with everything the placement knew. `FundHoldExpiryWorker` runs in every process, reads that table every `Holds:ExpiryPollSeconds` (5 by default) and takes due rows with `FOR UPDATE SKIP LOCKED` and a 30 second lease, so two replicas rarely take the same row, and when they do, the book still lets only one of them close it. There's no in-memory timer and no Redis TTL, because holds don't use Redis, not even as a hint. To turn the worker off in a process, set `Holds:ExpiryWorker = false`.

#### Order of a placement and what each crash leaves

A placement writes the schedule row first, then the journal, then the event, and every crash along the way has a way out:

- If the process dies after the row, the worker finds no journal, closes the row as `never_placed` and reads the book again. A placement that was only slow posts its journal and then reopens the row, so either the worker sees the journal or the placement sees the closed row.
- If it dies after the journal, the worker rebuilds the hold from the row (same id, same deadline) and expires it.
- If a capture won the book and died before its event, the worker reads the close journal, sees the merchant line and records the capture, not an expiry.

#### Deadline

`expiresInSeconds` ranges from 1 second to 30 days. A capture at the expiry or after it gets 422 `fund_hold.expired`, even if the worker hasn't run yet, because the deadline is checked on the clock of the process that decides, at the moment it decides.

#### Idempotency

The hold id comes from the tenant and the `Idempotency-Key` (SHA-256), so repeating a placement after a restart, with an empty idempotency cache, lands on the same hold and the same references, and the same key with another body gets 422 `idempotency.key_reuse`. Card authorizations through the API, payout requests and term deposit openings follow the same rule, with the id taken from `DerivedId` ([GATEWAY.md](GATEWAY.md#the-same-hole-in-the-ledger)). For the steps, a repeat gets the stored answer back byte for byte, even after a restart, because the key lives in Postgres next to the book (see [Durable idempotency](#durable-idempotency)).

#### Errors

The errors are 400 `fund_hold.invalid`, `fund_hold.invalid_amount` and `fund_hold.invalid_expiry`; 422 `ledger.insufficient_funds`, `fund_hold.capture_too_large` and `fund_hold.expired`; and 409 `fund_hold.wrong_state` and `fund_hold.already_closed`. Capturing belongs to the bank or the acquirer (`service`, `operator`, `admin`), while customers place and release their own holds.

#### Tests

The unit suite, `tests/Unit/Lab.Ledger.Tests/FundHoldTests.cs`, has 30 cases. They cover the state machine, stream replay, a hold larger than the available balance, 20 concurrent holds of 30 against 100 (exactly 3 get through), partial capture and the three recoveries above, plus 300 capture against expiry races and 200 release against expiry races, each with exactly one winner and the money moved once.

The integration suite, `tests/Integration/Lab.Ledger.IntegrationTests/FundHoldTests.cs`, has 7 tests: 3 through the API and 4 against real EventStoreDB and Postgres. Those 4 prove expiry after the process that placed the hold is discarded, with stream replay and a repeat that changes nothing; two instances expiring 20 holds together, each closed once; 40 capture against expiry races; and a partial capture checked against the balances recomputed from the postings.

### Order of writes, without a distributed transaction

The entry is posted **before** the aggregate's event, with the same reference on every attempt. So if the process dies between the two, the retry posts again (a no-op) and the event gets written. The opposite order could leave an event with no money behind it, which is the worst defect there is.

### Durable idempotency

Every Ledger route that moves money (the 15 wallet, term deposit, card, hold and payout writes) goes through the `DurableIdempotency` filter, and the key is stored in the `ledger_idempotency` table, in the same database as the book. That means "same key, same answer?" has the same answer before and after a restart, and also when the retry lands on another replica.

Here's what happens to a write that carries a key:

1. **Reserve.** An `INSERT ... ON CONFLICT DO NOTHING` stores the key with the tenant, the caller, the route, the request hash (method, path and body) and a reservation token. Only one request wins the key, and while it runs a `LeaseHeartbeat` renews its lease every third of the lease, so a retry gets 409 for as long as the holder is alive.
2. **Post.** Every journal the route posts is added to the key's `journal_references` **inside that journal's own transaction** (`PostgresJournalStore` with `recordsIdempotency`), so the key and the money it moved are committed together or not at all. If the reservation no longer belongs to this request, because another one took it over after its lease ran out, the journal is rolled back. A journal whose reference is already in the book is a `Duplicate` before the fence is even checked, and that's safe: the request that took the key over kept its `journal_references`, and the reference itself stops the money from moving twice.
3. **Respond.** When the route succeeds (2xx), the status, `Location`, content type and the exact body bytes are stored on the key, and the response is written from those same bytes. Every repeat returns that body with `Idempotency-Replayed: true`, even if the resource has moved on since: repeating a capture after the payment settled returns the capture, not the current state. The response is only stored while the reservation is still this request's. A request that lost its key never answers with its own result, even a success: it answers with what the key holds now, the stored response of the request that took over, or 409 with that request's remaining lease while it still runs. So one key never answers two different successes.
4. **Fail.** A refusal (4xx or 5xx) or an exception gives the key back, so the same key works once the cause is fixed. The one exception is a key that already posted a journal. It stays in the table with its lease ended, so it never forgets the money it moved, and the next retry takes it over straight away.

When a request arrives with a key that already exists:

| Key state | Answer |
|---|---|
| Completed, same request | The original response, byte for byte, with `Idempotency-Replayed: true` |
| Any state, different request | 422 `idempotency.key_reuse` |
| Reserved, lease still running (30 s by default) | 409 `idempotency.in_progress` with `Retry-After` set to the time left |
| Reserved, lease expired (the holder stopped renewing it for a whole lease) | The request takes the reservation over, keeps the journals already posted and runs again; each journal's reference stops the money from moving twice |
| Completed and past its retention, or already swept | The route runs again, but the key is not a new operation, see below |

The lease only runs out when the holder stops renewing it: the process died, or it couldn't reach Postgres for a whole lease (30 s by default). A holder in that state may still be running when a retry takes the key over, so for a while two requests with the same key can run side by side. The fence covers journals and the stored response, but not EventStoreDB appends or calls to the bank, and those are kept single by what they're named after: the deterministic journal references (`Books.*`, `fund:{tenant}:{key}`), the ids taken from the key with `DerivedId`, the stream's expected revision and the transfer reference sent to the bank, which is the payout id.

Once a completed key is past its retention, the stored bytes stop answering, but the domain still remembers the key, because the references and ids above come from it. Repeating a wallet funding with the same key and the same body runs the route, finds the journal `fund:{tenant}:{key}` already in the book (`Duplicate`) and answers 201 with the wallet as it is today, without crediting it again. With another amount, the book answers 409 `ledger.reference_reused`. Card authorization, term deposit opening, fund hold placement and payout requests land on the aggregate the key created the first time, so they return it, or take it on from where it stopped, and a different body gets 422 `idempotency.key_reuse`; none of them creates a new one. In other words, reusing a key after its retention never moves money twice or creates a second resource; what's lost is only the byte-for-byte copy of the first answer.

A replay is answered before the route's own tenant and customer checks run. That's safe because the key belongs to the tenant, the caller and the route together, so no other caller can ever read a stored response.

Keys are kept for 30 days, set with `Ledger:Idempotency:RetentionDays`. The `LedgerIdempotencySweeper` runs every hour (`Ledger:Idempotency:SweepMinutes`) in batches of 500 (`Ledger:Idempotency:SweepBatch`) and deletes only completed keys past their retention. It never deletes a reservation in progress, not even one whose process died. The reservation lease is `Ledger:Idempotency:LeaseSeconds`, and `Ledger:Idempotency:Sweeper=false` turns the sweep off. Without Postgres, the same filter uses an in-memory record that reserves, renews, completes and sweeps the same way and that a restart wipes. The in-memory book doesn't record journals on the key, so there a failure always gives the key back.

The `IdempotentCommandHandler` with its in-memory record still sits under the filter. It serves callers that reach the handlers without HTTP, like the card network and the bank webhook, which rely on the journal reference and the bank's event id.

Accounts keeps its keys in Mongo (`MongoIdempotencyStore`) with the same retention: a stored result gets an `ExpiresAt` BSON date, and the `ttl_expires_at` TTL index removes it after 30 days (`Idempotency:RetentionDays`). A key in progress has no `ExpiresAt`, so the TTL monitor can never remove it. Documents written before this change don't have one either, and they stay until someone deletes them.

### Least privilege in Postgres and the book check

The triggers protect the book from a bug in the service, but only as long as the service can't turn them off. Until now the Ledger connected as `lab`, the superuser that owns the tables, and a superuser can drop a trigger, truncate a table or swap out the function that refuses the change. Access is now split between two roles:

| Role | Who uses it | What it can do |
|---|---|---|
| Migration owner (`lab` in the containers) | the `migrate` job, once per startup | create and alter tables, triggers and functions, and create the service role |
| `ledger_app` | the `Lab.Ledger` service | `SELECT` and `INSERT` on journals and postings; `SELECT`, `INSERT` and `UPDATE` of the `balance` column only on balances; read the tenant fences and the journals the owner accepted; read and write the ops queue, the fund hold schedule and the idempotency keys |

`ledger_app` has no `UPDATE` or `DELETE` on journals and postings, can't change the account or the tenant of a balance, can't truncate any Ledger table, can't create a trigger, owns nothing and can't create any object, not even a temporary table. It isn't a member of any other role either, because a membership hands over the other role's privileges through `SET ROLE` even when the role is `NOINHERIT`. On top of that, the three book tables (`ledger_journals`, `ledger_postings` and `ledger_balances`) now have a `BEFORE TRUNCATE ... FOR EACH STATEMENT` trigger that refuses the command even for the owner, because `TRUNCATE` doesn't fire row triggers.

Temporary tables matter because of the zero-sum check. The deferred trigger that refuses an unbalanced journal runs with the writer's privileges and reads `ledger_postings` by name, and Postgres looks a table up in `pg_temp` first. In the first version of this split, a review showed that `ledger_app` could create an empty temporary table called `ledger_postings` and commit a one-line journal: the check summed the empty table and let 1,000,000 land in a wallet. Both trigger functions now run with `search_path = pg_catalog, <schema>, pg_temp`, so `pg_temp` comes last, and the migration revokes `TEMPORARY` on the database from `PUBLIC` and from the role. Either measure closes the hole on its own, and the tests prove each one separately.

#### The migration job

`dotnet Lab.Ledger.Api.dll migrate` takes two connections: `Postgres:MigrationConnectionString` is the owner, and `Postgres:ConnectionString` is the service's own, whose user becomes the role and whose password that role gets. Everything runs in a single transaction, under the same advisory lock the service uses to create its schema:

1. It applies the same schema statements the service used to run at startup (`CREATE TABLE IF NOT EXISTS`, with functions and triggers created only when missing), so an existing book keeps every row.
2. It creates the role with `LOGIN` and nothing else, or takes away from an existing role what it shouldn't have (`CREATEDB`, `CREATEROLE`, `REPLICATION`, `BYPASSRLS`, `NOINHERIT`). It revokes every membership the role holds in another role, `GRANTED BY` whoever granted it, and sets the password from the configuration. Postgres only ever receives the SCRAM-SHA-256 verifier computed in the process, never the password, so even a server that logs every statement and its parameters never writes the password down. That's why the password has to be printable ASCII, like the ones the deploy generates.
3. On every table it revokes everything and grants exactly the list above again, plus `USAGE` on the journals sequence and on the schema, and it revokes `TEMPORARY` on the database from `PUBLIC` and from the role. That's why running it again converges to the same privileges, even if someone ran `GRANT ALL` by hand.
4. Before it commits, it reads from the catalog what the role can actually do (`LedgerPrivileges`) and rolls everything back if the role is a superuser, owns a table, is a member of another role, can create an object or a temporary table, or holds any privilege on a Ledger table outside the list, whoever granted it. The owner's `REVOKE ALL` only takes away what the owner granted, so a `GRANT` made by another role would otherwise survive in silence. This check makes the migration refuse instead.

The job refuses to run, touching nothing, when the service and the owner are the same user, when the two connections point at different databases, when the service connection has no password or one that isn't printable ASCII, when cells are configured, and when the role already exists as a superuser, because it never demotes a role it didn't create. This is the real output of two runs in a row against Postgres 16, the first on a new database and the second on top of it:

```text
$ dotnet Lab.Ledger.Api.dll migrate  (exit 0)
ledger migrate: database ledger, owner lab, application role ledger_app
schema applied as the owner: journals, postings, balances, fences, ops items, fund hold schedule, idempotency keys, accepted journals, the append-only and no-truncate triggers, and their functions with a pinned search_path
role ledger_app created: login only, no superuser, createdb, createrole, replication or bypassrls, member of no other role, password set from Postgres:ConnectionString as a SCRAM verifier
grant ledger_journals: SELECT, INSERT
grant ledger_postings: SELECT, INSERT
grant ledger_balances: SELECT, INSERT, UPDATE (balance)
grant ledger_tenant_fences: SELECT
grant ledger_ops_items: SELECT, INSERT, UPDATE
grant ledger_fund_hold_due: SELECT, INSERT, UPDATE
grant ledger_idempotency: SELECT, INSERT, UPDATE, DELETE
grant ledger_accepted_journals: SELECT
checked: ledger_app is no superuser, owns no ledger table, cannot UPDATE or DELETE a journal or a posting, holds no privilege beyond the grants above whoever granted it, is a member of no role, and cannot create objects, not even temporary tables
outcome: migrated
```

On the second run, the only line that changes is the role's, which then says `role ledger_app already there`.

#### The book check

The check recomputes, inside a `REPEATABLE READ READ ONLY` transaction, every account's balance from its postings and every journal's sum, across all tenants. A write that commits halfway through shows up whole or not at all, so it never turns into a false drift. The sums are compared as `numeric` inside Postgres and only clamped to 64 bits for the report, so an amount edited to overflow the sum still shows up. A posting whose journal is gone still counts against its account, under the tenant the account name carries, and a journal with no lines left shows up as unbalanced.

Two entry points share the same check:

- `BookIntegrityWorker` runs once a day at 03:00 UTC (`Ledger:Integrity:DailyAtUtc`, as HH:mm; an invalid value stops startup). It opens a `ledger.balance_drift` ops item for every account that drifted and a `ledger.unbalanced_journal` item for every journal that doesn't sum to zero, both with a 4 hour deadline. Running it again while the item is open doesn't open another one, and the item never closes on its own: a book changed from outside is an incident. A resolved item reopens for as long as the finding is still there, and the next section shows what makes it go away. `Ledger:Integrity:Worker=false` turns the worker off in a process, and the log carries counts only, never an account or an amount.
- `make ledger-verify` runs `verify` inside the Ledger container, with the service's own connection, and prints one line per tenant. It only reads and never opens an item. The exit code is 0 when everything matches, 2 when something drifted and 1 when the check couldn't run. The output shows the difference, never the balance.

This is the real output after booking three fundings as `ledger_app` and changing one line as a superuser, with `session_replication_role = replica` so that no trigger fires:

```text
$ dotnet Lab.Ledger.Api.dll verify  (exit 2)
tenant uk: 3 accounts, 2 journals, DRIFT
  account uk:wallet:bia:GBP: the stored balance is off by -10000 from the sum of its postings
  journal fund-bia (22222222222242228222222222222222): 2 lines that add up to +10000 instead of zero
tenant us: 2 accounts, 1 journal, clean
outcome: drift, 1 account whose balance does not match its postings and 1 journal that does not add up to zero
```

#### Closing an incident

Nothing the service books clears a finding. `PostgresJournalStore` writes a journal's lines and moves their balances in the same transaction, so a journal booked through it moves the stored balance and the sum of the lines by the same amount and leaves the difference exactly where it was. The service also never adds a line to a journal that already exists, and no route posts an arbitrary journal between two accounts. If someone resolves the item without fixing the book, the next 03:00 check reopens it with a fresh 4 hour deadline, every night. The owner is the one who closes the incident, with three commands of the same binary that run in the `ledger-migrate` job, the only one holding the owner's connection:

- `correct-journal <tenant> <reference> <account> <reason>` closes a journal whose lines were changed from outside. In one transaction, with the three book tables locked in `SHARE ROW EXCLUSIVE` mode, it books `correction:<reference>`, a balanced journal that takes the journal's whole difference off `<account>` and puts it on the tenant's suspense account, `<tenant>:suspense:incidents:<currency>`. It then sets the stored balance of both accounts to what their postings add up to, and accepts the journal with the reason and the correction's name. So when only the line was edited, the stored balance the service spends against was already right and doesn't move; when the balance was edited along with the line, it comes back. Either way the edit never turns into money a customer can spend, and the amount stays visible on the suspense account until someone decides where it goes. The account has to be one of the journal's own lines, and nothing changes when the journal is missing, already adds up to zero, has no lines, was already accepted with the lines it has now, or when either account has a line of another journal the book can't vouch for, or would end up negative or beyond 64 bits. It also refuses when another account of the journal drifts from its stored balance by exactly the journal's difference while the named one doesn't, because that's where the edited line is, and taking the amount off a customer who never received it would only move the damage.
- `repair-balances` rebuilds every drifted row of `ledger_balances` in the database from the account's lines, under the tenant of its journals, and adds any missing row whose lines don't add up to zero. The lines are the book and the balance is only their running total, so no journal and no line changes. Before it reads the sums, the command locks the three book tables in `SHARE` mode: a write in flight finishes first and the next one waits for the rebuild to commit, so it never writes over a balance a journal has just moved. Nothing changes when a drifted account has a line of a journal that doesn't add up to zero and was neither corrected nor accepted, or a line whose journal is gone. That refusal is what keeps the money right: a line edited to add 100.00 to a wallet leaves the stored balance correct and the lines wrong, and summing them would hand the customer the 100.00. It also refuses when an account's lines add up beyond 64 bits, belong to journals of more than one tenant, or would give a wallet, hold, deposit or merchant account a negative balance.
- `accept-journal <tenant> <reference> <reason>` records in `ledger_accepted_journals` that the owner knows about a journal that doesn't add up to zero and settled its money some other way. It books nothing and checks nothing about money: the reason is the owner's word, and from then on `repair-balances` trusts that journal's lines. For a line changed by an amount, `correct-journal` is the command, since it does the booking and the acceptance together. The record keeps a hash of the journal's lines at that moment, with each account's length in front of it so no separator inside an account name can make two sets of lines hash alike, and any later change to them brings the journal back. `ledger_app` can only read that table, so the service can't accept a journal. That doesn't make the nightly check independent of the service, because the check runs inside it and a compromised service could skip it or park its items; the independent signal is `verify`, run out of band.

All three print what they changed as a difference, never as a balance, and finish by running the same check as `verify`: the exit code is 0 when the book comes out clean, 2 when a finding is still there and 1 when the command refused and nothing changed. Then resolve the items: with the finding gone, the check won't reopen them.

For a line edited from outside, like the one in the example above, the runbook is short: find out how the edit happened and which line it touched, then run `correct-journal` on that line's account. `repair-balances` refuses to run first, on purpose. For a balance edited on its own, `repair-balances` is all you need, once you know the lines are right. For deleted lines, insert them back as the owner from a backup, since the book refuses changes and deletions but accepts additions, and the zero-sum trigger only lets the journal commit once it's whole again. This is the real output of that runbook on the example's book, from the Ledger binary against a scratch Postgres 16:

```text
$ dotnet Lab.Ledger.Api.dll repair-balances  (exit 1)
ledger repair-balances: database ledger, as the owner lab
refused: the postings of uk:wallet:bia:GBP include journal fund-bia of tenant uk, which does not add up to zero; correct it with correct-journal first
outcome: refused, the transaction was rolled back and no balance changed

$ dotnet Lab.Ledger.Api.dll correct-journal uk fund-bia uk:wallet:bia:GBP "Incident 7: line edited by +10000 outside the service"  (exit 0)
ledger correct-journal: database ledger, as the owner lab
booked correction:fund-bia: -10000 on uk:wallet:bia:GBP and +10000 on uk:suspense:incidents:GBP
  account uk:wallet:bia:GBP: the stored balance already matched its postings and did not move
  account uk:suspense:incidents:GBP: had no balance row, so one was added from its postings
accepted journal fund-bia (22222222222242228222222222222222) of tenant uk with 2 lines adding up to +10000, corrected by correction:fund-bia; a change to its lines reports it again
tenant uk: 4 accounts, 3 journals, clean
tenant us: 2 accounts, 1 journal, clean
outcome: clean, 2 tenants, every balance matches its postings and every journal adds up to zero

$ dotnet Lab.Ledger.Api.dll correct-journal uk fund-bia uk:wallet:bia:GBP "again"  (exit 1)
ledger correct-journal: database ledger, as the owner lab
refused: journal fund-bia of tenant uk was already accepted with the lines it has now
outcome: refused, the transaction was rolled back and nothing was booked
```

Bia's wallet stays at the 100.00 she was actually funded with, and the 100.00 the edit created sits on `uk:suspense:incidents:GBP`. In the containers, the same runbook runs with `make ledger-correct-journal TENANT=uk REF=fund-bia ACCOUNT=uk:wallet:bia:GBP REASON='...'`, `make ledger-repair-balances` and `make ledger-accept-journal TENANT=uk REF=fund-bia REASON='...'`, which use the `ledger-migrate` job. On the VPS, the commands are in the [deploy guide](../DEPLOY.md#papéis-do-razão-no-postgres-que-já-existe) (in Portuguese).

#### How it comes up

In Compose, `make up-ledger` runs `ledger-migrate` before the Ledger, and the Ledger only starts once the job has finished successfully (`service_completed_successfully`). The Ledger connects as `ledger_app` with `Postgres__ApplySchemaOnStartup=false`, and with that setting it checks its own role at startup and refuses to start if the role is a superuser or could change the book. The password comes from `LEDGER_APP_PASSWORD`, which `.env.example` sets to `ledger_app` and CI replaces with a random one. The Compose file holds no default password: with an older `.env` that lacks the line, `ledger-migrate` refuses and says what is missing, and the Ledger does not start. On the VPS, the deploy applies the same migration to the Postgres that already exists, without wiping a volume, as the [public demo page](../DEPLOY.md#papéis-do-razão-no-postgres-que-já-existe) (in Portuguese) explains.

Without `Postgres__ApplySchemaOnStartup=false`, the service keeps creating its own schema at startup, as before. That's how the integration tests that aren't about the role, Kubernetes, Bicep and cells run.

#### Tenant isolation in Postgres itself

Until now, what kept one tenant away from another in the Ledger was the `WHERE tenant_id = ...` on each query. A new query that forgot that filter, or a method that only takes an account and builds the wrong SQL, was all it took for the service to read or write another bank's money, and nothing in Postgres would stop it. Now the database refuses on its own, because the migration turns on row level security on the four tables that hold a tenant's money and work: `ledger_journals`, `ledger_postings`, `ledger_balances` and `ledger_ops_items`.

Each one gets `ENABLE` and `FORCE ROW LEVEL SECURITY` and a single policy, `ledger_tenant_isolation`, for every command and every role. A row is visible, and can be written, only when its tenant is the one the transaction declared in `lab.tenant`:

```sql
CREATE POLICY ledger_tenant_isolation ON ledger_balances
  USING (tenant_id = NULLIF(current_setting('lab.tenant', true), ''))
  WITH CHECK (tenant_id = NULLIF(current_setting('lab.tenant', true), ''));
```

A posting has no tenant column, so its tenant is the first segment of its account (`uk:wallet:...`), since every account name starts with the tenant. A new posting must also belong to a journal the tenant can see, and another tenant's journal is never visible, so you can't hang a line on your own account off someone else's journal. With `lab.tenant` unset or empty, the comparison is null and no row shows up.

`LedgerTenantSession` is what declares the tenant. Every store call opens its own transaction and runs `set_config('lab.tenant', tenant, true)` first, which is `SET LOCAL`: the value dies with the transaction, so a connection handed back to the pool never carries a tenant into the next request. The tenant comes from the call itself, which means the tenant argument, the journal's tenant or the first segment of the account, never from a value the request could pick for another tenant. The queries keep their tenant filter too, so the filter and the policy back each other up: if one slips, the other still holds.

The ops queue changed its contract as well. `IOpsStore.GetAsync` and the `OpsService` actions `AssignAsync` and `ResolveAsync` now take the tenant, and another tenant's item comes back as missing from the store itself, the in-memory one included, before the check the routes already made.

The daily book check has to read every tenant, and as `ledger_app` it now sees none without declaring one. That's why the Ledger keeps a registry, `ledger_tenants`, with no row level security and nothing but tenant names: each journal adds its tenant in the same transaction, and the migration fills the registry from the rows already there. The check opens one `REPEATABLE READ READ ONLY` snapshot, reads the registry and enters each tenant inside that same snapshot, so every query sees a single tenant and the whole book is still checked at one instant. An owner that bypasses row level security, like the superuser in the containers, also finds a tenant that only a row written behind the service's back names.

The migration applies all of this after the schema, in the same transaction. Before that, it lifts `FORCE` from the tables so an owner that isn't a superuser can fill the registry from every row, and turns it back on at the end. Running it again converges: the policy is dropped and created again, and the registry only gains what's missing, so a database with data loses nothing and never has to be recreated. The catalog check the service runs at startup (`LedgerPrivileges`) now also requires row level security on and forced on all four tables, with exactly one policy, `ledger_tenant_isolation`, for every command and every role, whose `USING` and `WITH CHECK` are exactly the ones the migration writes. The check reads them back with `pg_get_expr` and compares the whole text Postgres 16 prints, casts and parentheses included and only whitespace ignored, with the text kept in `LedgerRowSecurity`; it doesn't look for pieces of it. So a policy that still names the column, `lab.tenant` and `NULLIF` but compares with `<>` or `IS DISTINCT FROM`, which would show every other tenant's rows, fails, and so does a postings `WITH CHECK` that lost the `EXISTS` on the journal. A Postgres that printed the same policy differently would also fail, and the service would refuse to start rather than run unchecked. An extra policy, even a permissive one, makes both the startup and the migration refuse, because the migration never drops a policy it didn't create.

It's worth being clear about what this doesn't solve. `lab.tenant` is a session setting, and anyone running arbitrary SQL as `ledger_app` can declare whatever tenant they like. The policy protects against a query that forgot its filter and against a statement that, with one tenant declared, reaches for another tenant's rows; it doesn't protect against a Ledger process that's already compromised. A superuser also ignores row level security, with or without `FORCE`, and `FORCE` only binds an owner that isn't a superuser.

### API

`POST /wallets/fund` (bank only), `GET /wallets/{customer}/{currency}` and `/statement`, `POST /deposits` and `/{id}/advance|redeem|cancel`, `POST /card-payments` and `/{id}/capture|settle|reverse|refund`, `POST /fund-holds`, `GET /fund-holds/{id}` and `/{id}/capture|release`, `POST /payouts` and `/{id}/advance`, `GET /ledger/trial-balance` (staff only) and the bank webhook (see [The simulated bank](PROVIDERS.md#the-simulated-bank)). Every write requires `Idempotency-Key` and answers `Idempotency-Replayed: true` when it's a repeat. The contract lives in `contracts/openapi/ledger.json` and the typed client in `clients/typescript`.

To understand a reconciliation divergence, `GET /ops/divergence-evidence` (staff only, read-only) brings together the payout rebuilt from its own events as of an instant or a revision, its journals, the clearing balance at that instant and the bank line, with a cap on events and on the time window. It's what the `explain_divergence` agent tool reads ([EXPLAIN-DIVERGENCE.md](EXPLAIN-DIVERGENCE.md)).

### Tenant and catalog

The ledger only serves a tenant that the catalog (`Lab.Tenancy`) knows and keeps switched on ([MULTITENANCY.md](MULTITENANCY.md)):

- Every route admits the token's tenant before it runs, for reads and writes alike. An unknown tenant gets 403 `tenant.unknown`, and a disabled one gets 403 `tenant.disabled`.
- Funding a wallet, opening a deposit, authorizing a card and requesting a payout also check the currency: anything outside the tenant's `AllowedCurrencies` gets 422 `tenant.currency_not_allowed`, before any journal is posted. A tenant without a list has no currency restriction.
- The later steps (advance, redeem, capture, settle, reverse, refund) act on an aggregate that was already admitted when it was created, in its own currency.
- A tenant never reads another tenant's wallet, statement, deposit, card, payout or trial balance, because the account carries the tenant in its name and a resource read by id answers 404 `aggregate.not_found`.

The ledger doesn't apply the catalog's `MaxOperation` or `KycRequired` yet.

### Cells: one journal store per group of tenants

With `Ledger:Cells` configured, each tenant lives in a cell (`Tenants:{id}:Settings:Cell`, default `shared`), and each cell is its own Postgres (database or schema) with its own pool and write bulkhead. The full design, the migration and what's still missing are in [MULTITENANCY.md](MULTITENANCY.md). Here's what changes in the ledger:

- The domain and the handlers stay the same. `CellRoutedJournalStore` implements `IJournalStore` and routes every call to the tenant's cell. The guarantees in the table above (sums to zero, append-only, balance never negative) hold inside each cell because every cell has the same tables and triggers, and the trigger test with two schemas confirms that the trigger is created in each one.
- A fence guards the tenant. Every post takes a shared advisory lock on the tenant and reads `ledger_tenant_fences` inside its transaction. When the fence is `frozen` (migration in progress) or `moved` (the tenant lives in another cell), the post books nothing and answers 503 `ledger.tenant_migrating` with `Retry-After`, so the client retries later with the same idempotency key.
- The sum proves the migration. `cells move TENANT CELL` freezes the tenant, copies with the same ids, compares both cells by a checksum (journals, lines, sum per account and currency, balances, trial balance per currency and a SHA-256) and only then flips the placement. Any difference aborts the move, and the tenant stays on the source.
- Metrics come out per cell: `lab.ledger.journal.duration` (histogram in seconds, with `cell`, `operation` = `post` or `read`, and `outcome` = `posted`, `duplicate`, `refused`, `frozen`, `saturated` or `error`) and `lab.ledger.journal.errors` (with `cell`, `operation` and `reason` = `timeout`, `lock`, `database`, `canceled`, `saturated` or `exception`).

This is the real output of the migration in the test `Moving_a_tenant_copies_every_journal_and_both_cells_add_up_to_the_same_money` (the digest changes on every run, because the ids change):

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

### Property test against a reference model

`tests/Unit/Lab.Ledger.Tests/LedgerModelPropertyTests.cs` generates command sequences with [CsCheck](https://github.com/AnthonyLloyd/CsCheck) and runs each one, side by side, on the real Ledger and on a pure model (`Model/LedgerModel.cs`). The model only keeps what we expect: the balance of every wallet, `hold`, merchant, `clearing` and card receivable account per tenant and currency, the state of every card, hold and payout, and the answer each `Idempotency-Key` has already received. It never calls production code to decide anything; from the Ledger it only borrows the account names, the status enums and the way an id is derived from a key.

Each sequence has up to 80 steps across two tenants (`uk` and `ie`), two customers per tenant and two currencies (GBP and EUR). The steps are a wallet deposit; card authorization, capture (with and without the network tolerance), settlement, reversal and refund; fund holds with capture, release and expiry, with the clock moving and the expiry worker running; payouts with the bank's events (created, settled, failed and with the wrong amount); a repeat of a command already sent, with the same key; a process restart, which loses the in-memory idempotency cache and keeps the event store, the book and the hold schedule; and races. A race runs two commands on separate threads and holds each one's first journal until both have reached it, so they really fight over the book: capture against reversal of the same card, capture against release of the same hold, release against the expiry worker, and two spends from the same wallet. A race passes when the Ledger ends exactly where one of the two serial orders ends in the model.

After every step the test checks the answer (accepted or refused, and the id derived from the key), every balance of both tenants against the model, a trial balance of zero in each currency, no protected account below zero, the number of journals per tenant, no reference posted twice, and the state of every card, hold and payout as read from the event store. At the end the whole book is read back account by account: it sums to zero, every reference is unique, and every stored balance equals the sum of its postings.

The same class runs on both books. In memory it runs on the `InMemoryJournalStore`; on Postgres it runs on the `PostgresJournalStore` and the Postgres hold schedule, each sequence in a schema of its own that is dropped at the end.

| Profile | Where it runs | How much |
|---|---|---|
| Short | Every push: in memory in the unit test job, and on Postgres in the `accounts` integration job | 300 sequences in memory (about 10,000 steps, in 1 or 2 s) and 120 on Postgres (about 4,000 steps, in 30 to 40 s on a development machine) |
| Long | Every night, in `.github/workflows/ledger-model.yml`, with `LAB_MODEL_PROFILE=long` | 600 s per book. On a development machine, 10 s gave about 5,000 sequences in memory and 50 on Postgres |

Every sequence draws its own seed. When one fails, the message carries the seed of the smallest sequence CsCheck found, and `make ledger-model SEED=<seed>` (or `CsCheck_Seed=<seed>` on `dotnet test`) runs that sequence first. The nightly job writes to the run summary how many sequences and steps ran on each book, how many steps of each kind were accepted and refused and, when it fails, the seed.

#### Shrinking

CsCheck shrinks a failure by searching at random for smaller sequences that still fail. Because that search is random, `PropertyCheck` carries on deterministically over the five smallest failing sequences and keeps the smallest result. It drops each step and renumbers the slots of the steps after it, so they keep pointing at the same card, hold, payout or command; merges two deposits, payouts or holds on the same wallet into one; replaces a race with either of its sides and a repeat with the command it repeated; and lowers slots. A change stays only when the failure survives it, and the process stops when nothing changes. `The_minimizer_cuts_a_counterexample_down_to_the_steps_the_bug_needs` pins each of those rules with a sequence that, without the rule, stopped at 5 to 11 steps; removing any one of the rules makes at least one case fail.

#### The old bug, found again

To prove the property catches what it should, the old reference went back into production code in a local copy: in `Books.cs`, the capture posted under `card:{id}:capture` and the reversal under `card:{id}:reverse`. Both properties failed and shrank the failure to three steps. In memory (seed `bnL5EF3I4Sq7`, which replays the same failure):

```text
  1. fund uk/customer1/EUR 91.06
  2. race [authorize a card on uk/customer1/EUR for 15.79 at shop] against [authorize a card on uk/customer1/EUR for 17.60 at pump]
  3. race [capture card slot 0 at 53% of the authorization] against [reverse card slot 0]

After step 3 the Ledger and the model disagree:
  the race matches neither serial order.
  first then second: uk:hold:00000000000040008000000000000001:EUR is 1.81 in the book, 17.60 in the model; uk:wallet:00000000000040008000000000000001:EUR is 80.89 in the book, 65.10 in the model; uk has 5 journals in the book, the model expects 4
  second then first: the model answers refused / ok, the Ledger answered ok / refused (card.wrong_state)
```

The capture won and the reversal was refused, but the reversal's journal stayed: the wallet got back the 15.79 of an authorization the capture had already closed, and `hold` fell to 1.81, eating into the other authorization's 17.60. On Postgres (seed `5pfnZmVQrAB8`) the counterexample was three steps as well: a deposit of 77.63, two authorizations of 32.46 and 43.16 racing, and a 94% capture racing a reversal of the first card. There the reversal won, and the journal of the refused capture left 30.51 with the merchant that the model doesn't have. Those three steps are exactly what the bug needs: money in the wallet, the authorization being closed, another one on the same `hold` account so the book can pay both closes, and the race. With the fix back, both properties pass. On every push, `The_property_catches_and_shrinks_the_old_card_reference_bug` repeats the proof with a decorator that rewrites the reference in front of the book, and demands a counterexample of at most five steps that contains the capture and reversal race; across 40 runs in a row it stopped at three or four.

A second mutation removed `FOR UPDATE` from the balance read in `PostgresJournalStore`. The in-memory property passed, as it should, and the Postgres one failed and shrank to three steps: a deposit of 111.87, an authorization of 15.37 and two holds of 17.52 and 85.22 racing, which together exceed what was available. Without the lock both read the same balance and both were accepted, which the model accepts in neither order. That kind of defect only shows up on the real store.

### What is proven

- 45 unit tests, including 5 random sequences of 300 steps (fixed seeds) that check, at every step, that the books balance to zero and no protected account goes negative.
- `LedgerModelPropertyTests` compares the Ledger with a reference model over generated sequences of card, hold, payout, repeated key, restart and race steps, across two tenants and two currencies, on the in-memory book and on Postgres, and shrinks a failure to the steps that cause it. With the old card reference back, it found the leak on both books in three steps; without `FOR UPDATE`, it found an extra hold accepted on Postgres. What it covers and how to replay a failure are in the section above.
- 19 integration tests: 8 against real Postgres and 11 through the API, with token, tenant, role and idempotency.
- Durable idempotency is proven by `DurableIdempotencyTests` (integration, 27 cases against real EventStoreDB and Postgres). For each of the 14 money writes the API can reach, the test disposes the process, starts another, repeats the call and checks the same status, the same `Location` and the same bytes, with no 409, no new journal and every reference stored exactly once. Another case kills the process before and after the capture's journal commits: before, there's no completed key and no journal; after, the key in progress already points at the journal. Either way, the retry gets 409 while the lease runs and, once it expires, completes exactly once, with one journal and the stored response. The rest prove that a journal posted under a reservation another request took over is rolled back, that a failure gives back a key with no journal and keeps one that has a journal, and that the sweep deletes only expired completed keys, never a reservation in progress. Three cases go through the API with a book that stalls the post and then carries on normally. A slow request with a 3 s lease, held for 6 s, keeps its key and the retry from another process gets 409, not a second run. A request overtaken by a process whose clock is past the lease, which resumes after the other one answered and funded the wallet again, answers with the stored bytes of the request that took over, not with its own newer balance. And a wallet funding repeated with a key past its retention, both before and after the sweep, credits once with the same body and gets 409 `ledger.reference_reused` with another amount. Cancelling a term deposit isn't in the matrix, because, through the API, a deposit only stays in a state that can be cancelled when the process dies halfway through opening it.
- In memory, `LedgerApiTests` proves that repeating a capture after the payment settled returns the capture's bytes and that a refused write doesn't keep the key. In Accounts, `MongoIdempotencyRetentionTests` checks the TTL index, the `ExpiresAt` BSON date and that a key in progress has no expiry.
- The tenant catalog in the ledger is covered by `LedgerTenantCatalogTests` (integration, 5 tests, 2 of them with two cases), `TenantCatalogTests` (unit, 4 tests, one with three cases) and `One_tenant_cannot_read_or_advance_another_tenants_payout` in `TenantBankTests`.
- The race between capture and reverse of the same payment, with a second authorization of 40 on the same `hold` account, lives in `CardRaceTests`: 300 races in the unit suite and 300 in the integration suite, against real EventStoreDB and Postgres with each side in its own process. Every race checks that exactly one side won, that the other authorization still holds its 40, and that the wallet and `hold` balances match what the postings say. Before the fix, the unit test found the leak in 5 of 300 races and the integration test in 300 of 300; after it, in none. The same file proves the single reference, the adoption of an old journal with no event, and the replay of streams that were already closed.
- 4 architecture rules: a pure domain, an application layer without infrastructure, contracts without our own dependencies, and no reference to another service.
- All 46 API operations go through the TypeScript client, and 15 of them belong to the Ledger.
- Cells are covered by `LedgerCellTests` (integration, 13 tests against real Postgres, one database per cell) and `CellPlacementTests` (unit, 16 cases). [MULTITENANCY.md](MULTITENANCY.md) explains what each one proves.
- The least privilege role and the book check are covered by `LeastPrivilegeTests` (integration, 54 cases against real Postgres, with a database and a role of their own on every run). 25 commands run as `ledger_app` are refused with SQLSTATE 42501: `UPDATE` and `DELETE` on journals and postings, `TRUNCATE` on the three book tables, `DELETE` of a balance, changing the account or the tenant of a balance, `DROP` and `DISABLE` of a trigger, `DROP` of a constraint and of a table, `CREATE TABLE`, `CREATE TEMP TABLE ledger_postings`, replacing the trigger function, `SET session_replication_role`, `SET ROLE lab`, `DELETE` on the ops queue and the fund hold schedule, a write to the tenant fence and a write to `ledger_accepted_journals`. Even with `TEMPORARY` granted back to the role, a one-line journal written next to a temporary `ledger_postings` table is refused at commit with P0001. `TRUNCATE` is refused even for the owner, with P0001. The whole service runs as `ledger_app`: through the API (funding and a repeat with the same key) and in every Ledger store. The migration runs twice over a book with data and an unrelated table, keeps the rows, converges a role with `CREATEDB` and `GRANT ALL` to the exact list, rotates the password (the old one then fails with 28P01, and the catalog only holds the SCRAM verifier) and refuses the owner and an existing superuser. It also takes a `NOINHERIT` role's membership in `lab` away, which the catalog check had flagged before the run, restores `INHERIT`, and afterwards `SET ROLE lab` fails with 42501. It takes `TEMPORARY` away from `PUBLIC` when someone gave it back, and it refuses, rather than ignores, an `INSERT` and an `UPDATE` on the tenant fence granted by another role, which the owner's `REVOKE ALL` can't reach. Starting up as a superuser is refused. The drift tests edit the book as a superuser: a line, a balance, a deleted balance, a journal with no lines left and an amount that overflows 64 bits. Each edit shows up on the right account and journal, the ops item opens exactly once with a 4 hour deadline, and `verify` prints the account with the difference and exits with 2. One test resolves the item after a correcting journal and watches the next check reopen it. Then `repair-balances` fixes the edited balance and recreates a deleted balance row without touching a line, and the resolved item stays resolved. Another holds a half-written journal in an open transaction: the rebuild waits, sees the journal once it commits and never writes over the balance it moved. The rebuild refuses to give a wallet a negative balance and changes nothing when it does. With a wallet line edited by +7.00 and nothing corrected yet, the rebuild, and `repair-balances` from the command, refuse with exit 1 and the wallet stays at the 100.00 it was funded with; it also refuses an account whose lines lost their journal, and adds no balance row for an account whose lines add up to zero. `correct-journal` is refused to `ledger_app` with 42501. As the owner, it takes an edited +7.00 back into the suspense account while the wallet's stored balance never moves, leaves the clearing account untouched, accepts the journal and leaves the book clean, so the resolved items stay resolved, and refuses a second run. When the balance was edited along with the line by -3.00, it brings the wallet back to 100.00 and leaves -3.00 on the suspense account. It refuses an empty reason, a missing journal, a balanced one, an account that isn't on the journal, a correction that would leave a wallet negative and a wallet with a line of another edited journal, and none of those changes anything. `accept-journal` is refused to `ledger_app` with 42501, refuses an empty reason, a journal that adds up to zero and a reference that doesn't exist, silences the accepted journal and reports it again once one of its lines changes, even when the new lines would spell the same text as the old ones without the account's length in front.
- Tenant isolation in Postgres is covered by `RowLevelSecurityTests` (integration, 22 cases against real Postgres, with a database and a role of their own). As `ledger_app` with no tenant declared, an unfiltered `SELECT COUNT(*)` returns zero on all four tables while the owner sees the rows. With a tenant declared, the same unfiltered `SELECT` returns only that tenant across journals, postings, balances and the ops queue, and on the same connection, after the commit, it's back to zero. Six writes for another tenant are refused by Postgres with 42501 and the policy's message, even when the statement names the other tenant itself: a journal, a balance and an ops item of the other tenant, a posting on the other tenant's account, a posting of your own account on the other tenant's journal, and your own ops item handed to the other tenant. An `UPDATE` of a balance or an item aimed at the other tenant reaches no row. Every store the service uses works for three tenants and sees only the caller's tenant, the book check finds all three with no drift, and the API funds and reads a statement as `ledger_app` for `uk` and for `us`. The migration turns it all on over a book with data and no registry, fills the registry with the tenant of a journal and the tenant of an ops item, and runs twice without changing anything. Eight ways of weakening the protection show up in the catalog check: turning it off, lifting `FORCE`, replacing `USING` or `WITH CHECK` with `true`, an inverted comparison (`<>` and `IS DISTINCT FROM`), a postings `WITH CHECK` without the `EXISTS` on the journal, and an extra open policy. The migration fixes the first seven and refuses the last. Another test reads the four policies back from a migrated database and finds exactly the text the check expects, and `RowSecurityPolicyTests` (unit, 14 cases) compares that text with ten weakened versions as Postgres prints them. An owner that isn't a superuser, with `CREATEROLE` and the database as its own, migrates a new database, is itself kept out of the rows by `FORCE`, and on a second run fills the registry with the tenant of an ops item it wrote, which only lifting `FORCE` first lets it see. The three owner commands refuse to run as that owner, with exit 1, before reading anything. In `ReconciliationTests`, another tenant's item is missing from the in-memory queue too.
- `BookIntegrityTests` (unit, 38 cases) covers opening the items per account, per journal and per cell, reopening a resolved item, the check's schedule, the refusals of `migrate`, `repair-balances`, `correct-journal` and `accept-journal`, the item text that says a journal booked through the service won't clear a drift and names `correct-journal` before `repair-balances`, the SCRAM verifier, which matches byte for byte what Postgres 16 itself stores for the same password and salt, and the `verify` output, including the singular and a journal left with no lines. Every guarantee of the role and of the check was confirmed by breaking the code on purpose (without the `TRUNCATE` trigger, without `REVOKE ALL`, with `UPDATE` on the whole balances table, without the 64 bit clamp, without the startup guard, without the pinned `search_path`, without the `TEMPORARY` revoke and without its check, without the membership revoke and without its check, without `INHERIT`, without the comparison against the grant list, with the check ignoring the acceptance or ignoring the lines hash, with the rebuild skipping its `UPDATE`, without the `SHARE` lock and without the negative balance refusal, with the rebuild ignoring an uncorrected edited journal, with a zero balance row added again, with the correction keeping a stored balance edited along with its line, with the correction moving the stored balance by its own amount the way a service journal does, without the check that the account is on the journal, without the check for other edited journals, without the refusal of an already accepted journal, with the lines hash without the account's length, with a swapped verifier and with `INSERT` granted on the acceptance table, among others), and the matching test failed every time.
- In CI, the contracts job brings the Ledger up as `ledger_app`, runs the typed client smoke against it (funding, deposit, card and a repeat), runs the migration again over the book with data and requires a clean `make ledger-verify`.
- `PostgresJournalStore` and the fund hold schedule also run under races in `LabPathsUnderConcurrencyTests` (integration, 8 tests, each in its own schema). That is where a real defect showed up: when the same reference arrived many times at once, every repeat held one connection and asked the pool for another to read the journal that already existed, so 30 repeats against a pool of 20 exhausted it and failed after 15 seconds. The store now gives the connection back before that read, and the test checks that exactly one of the 30 posts and the other 29 come back as duplicates. [ISOLATION-LEVELS.md](ISOLATION-LEVELS.md) explains why each lock is there.

### What is not proven

- The role split hasn't run on the VPS yet. The deploy applies it on its next run, and since the VPS doesn't run the Ledger, the job only prepares the tables, the triggers and the role there.
- The Ledger's row level security hasn't run on the VPS, which doesn't run the Ledger anyway; the migrate job applies it on the next deploy, over the database with its data. It only covers the four money and queue tables: the fund hold schedule, the idempotency keys, the tenant fences and the accepted journals are still isolated only by each query's filter. Cells, Kubernetes and Bicep create the schema at startup and don't turn the policy on, and the read replica was never tested with it. The owner commands (`repair-balances`, `correct-journal` and `accept-journal`) need an owner that bypasses the policy, like the superuser in the containers: with an ordinary owner, `FORCE` would hide the rows and a rebuild would find nothing to do, so they refuse with exit 1 when the owner is neither a superuser nor `BYPASSRLS`. The cell move calls (export, import, the journal ids, the fence and the checksum's counts) don't declare a tenant, which is fine only because cells never turn the policy on. Once the migration runs, a Ledger that doesn't declare the tenant, such as an older image during a rolling deploy, gets 42501 on every write and empty reads: it fails closed and corrupts nothing, but only Compose's `depends_on` puts the migration after the new image, and Kubernetes and Bicep don't run this migration at all. The book check as `ledger_app` only visits tenants in the registry, so a tenant whose rows were all written behind the service's back only shows up when the owner runs `verify`. For the same reason, the check as `ledger_app` doesn't see a tenant's line that points at another tenant's journal, which only a write behind the service's back can create, since the policy refuses it to the service. Every call now spends one extra round trip declaring the tenant, and that cost wasn't measured.
- The other services (transfers, the Accounts statement search and checkout) still connect as `lab`, a superuser, to the same `ledger` database. A superuser bypasses every privilege and can turn the triggers off, and against that there's only the daily check, which detects but doesn't prevent.
- The migration revokes `TEMPORARY` on the whole database from `PUBLIC`. In the `ledger` database every other service connects as `lab`, a superuser that doesn't rely on it, but a new ordinary role in that database that needs temporary tables will need an explicit `GRANT TEMPORARY`.
- `repair-balances` locks the three book tables for the length of the rebuild, so no Ledger write moves in that window, and it has never run against a large volume. `correct-journal` takes the difference off the account the owner names. It refuses the wrong account when the edit left a trace, which means another account of the journal drifts by exactly the difference, but when the line and the balance were edited together no drift is left to point at the account, so it trusts the owner: if the owner names the wrong line, the money lands on the wrong account. The same goes for two edits that overlap on one account. `accept-journal` checks nothing about money, and the reason on it is free text that only the owner can write. Nothing yet decides what happens to an amount left on a suspense account.
- A consistent edit, one that changes the line and the balance together and keeps the journal summing to zero (swapping the destination account, for example), doesn't show up in the check. An edit that moves money between two lines of the same journal, keeping it at zero but leaving the balances as they were, does show up as drift, and `repair-balances` would then trust the lines, so for that case the runbook relies on the owner confirming the lines first; so does a journal deleted together with all its lines. That's phase 2 of this item, with a hash chain per tenant and a chained staff audit trail.
- Kubernetes, Bicep and cells still create the schema at startup, as the owner, and `migrate`, `repair-balances`, `correct-journal` and `accept-journal` refuse cells. An acceptance doesn't travel with a tenant that moves to another cell. The read replica (`Postgres:ReplicaConnectionString`) uses whatever user is configured.
- The daily check runs on every replica of the service. The item id prevents duplicates, but the work is repeated, and it has never been measured with a large volume: it reads every line in a single transaction.
- In the property test, events and idempotency keys stay in memory even in the Postgres profile, commands enter through the application layer rather than the API, and a restart happens between steps, never in the middle of a command. The model generates no term deposits, rewards, cells or catalog with a forbidden currency. Shrinking is greedy: the counterexample has no step to spare, but it may not be the smallest one that exists. The nightly schedule only takes effect after the merge; so far the workflow has run from the pull request, one minute per book.
- An orphan entry can be left behind: if the process dies after posting and before the event, and nobody retries, you end up with an entry that has no event. The Phase 16 reconciliation is what will find it.
- With cells, the `ledger_idempotency` table lives in the control database and the journal in another one, so the key and the journal aren't in the same transaction. Each cell's `PostgresJournalStore` doesn't record the reference on the key, and for cells the journal reference is what protects the money. The demo and the containers run without cells.
- The process death in the idempotency tests is simulated: the post stops at a chosen point and never returns, and the test starts another process. The overtaken holder is also simulated, by a second process whose clock runs past the lease, not by a real pause or a lost connection. No test repeats a bank webhook after a restart: the webhook still goes through the in-memory `IdempotentCommandHandler`, and only the bank's event id and the journal reference protect it, which the existing webhook tests cover in a single process. No test kills a real process in the middle of the transaction, and the sweep has never run against a large volume or over a real 30 days (the test moves the clock).
- There's a single Postgres server, with no replica, no tested backup and no load test. Cells were tested as databases (and schemas) on the same server, and the demo and the containers run without cells.
- Cells cover journals only. The aggregate streams, the ops queue and the idempotency table stay shared, and the migration freezes the tenant for the whole copy, which hasn't been measured with a large volume.
- The card's capture against reverse race runs 300 times in memory and 300 times against real EventStoreDB and Postgres, but the path where the loser records the winner's event before the winner does depends on scheduling, and no test forces it deterministically. Adopting a journal under an old reference is tested in memory only.
- For fund holds, the two instances in the test are two service containers in the same process, not replicas on different machines. Clocks across replicas weren't measured, and a replica that runs behind may accept a capture after the deadline, by up to its lag. Nothing was measured under load or with many holds coming due at once either. Without Postgres the schedule lives in memory and doesn't survive a restart, and none of this is deployed on the public demo.
- There's no interest, IOF (Brazilian financial transactions tax), FX or fees. A tenant may allow more than one currency, but nothing converts between them, and the reward is a fixed value set at opening.
- The merchant is just a name on an account. Who actually pays the reward and when the money arrives is up to the simulated bank (Phase 15) and the card network (Phase 19).

## The older derived journal (RAZAO)

This section carries the content of `docs/RAZAO.md`, the double-entry ledger (Razão em partidas dobradas) built as a projection. It's a derived view, not the source of truth.

Every account event that moves money becomes a balanced entry, where the debits add up to the same total as the credits. The `accounts-journal` projection writes these entries to Mongo, and like the other projections you can delete it and rebuild it by replay.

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

1. The trial balance holds: total debits equal total credits.
2. Each customer's balance matches: what the ledger says a customer has equals the aggregate's balance.

An account whose projection hasn't caught up with the events yet counts as `lagging`, never as a divergence. The `inTransit` value is the balance of account 2040, meaning money that left one account and hasn't reached the other yet, so zero tells you no transfer is halfway through.

Every run adds to `lab.reconciliation.runs{outcome}` and, when it finds a divergence, to `lab.reconciliation.divergences`.

`GET /accounts/{id}/journal` returns the entries of one account, along with the name of each ledger account.
