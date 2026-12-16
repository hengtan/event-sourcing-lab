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
- **Types** of account: `wallet`, `hold` (card, payout and fund holds), `deposit` (locked principal), `merchant`, `reward` (who pays the reward) and `clearing` (the bank's counterpart). The first four never go negative.
- **Unique reference per tenant**: posting the same reference with the same lines is a no-op (`Duplicate`), while posting it with different lines is a conflict (`ledger.reference_reused`). That's what makes any retry safe.

### Who guarantees what

| Guarantee | Where it lives | How it is proven |
|---|---|---|
| An entry sums to zero | Domain (`Journal.Create`) and a deferred trigger in Postgres | a unit test, and a test that bypasses the service and tries to commit a loose line |
| The book only grows | `BEFORE UPDATE OR DELETE` trigger on both tables | a test that runs `UPDATE` and `DELETE` directly against the database |
| Balance never negative | Check at posting time and a `CHECK` on the balances table | 20 concurrent spends of 30 against 100 let exactly 3 through, on real Postgres |
| Balance = sum of the entries | `BalancesFromPostingsAsync` | a test compares the stored balance with the recomputed one |
| Retry does not duplicate | Deterministic reference per step | repeating `open`, `authorize`, `fund` and the transitions never moves money twice |
| No concurrent write is lost | `SELECT ... FOR UPDATE` on the balance rows, in a fixed account order, under Read Committed | 60 simultaneous fundings of one wallet add up to exactly 60, and 60 transfers in opposite directions finish without a deadlock ([ISOLATION-LEVELS.md](ISOLATION-LEVELS.md)) |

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

#### Named fault points

To prove that order instead of just describing it, `LedgerExecutor` goes through three `IFaultPoint` calls: `AfterJournalPost`, right after the journal commits; `BeforeEventAppend`, once the decision is made and the event is still to be written; and `AfterEventAppend`, with the event in the stream and the command yet to answer. The fund hold expiry worker goes through a fourth one, `ExpiryBeforeClose`, after it finds a hold that is due and before it closes it. In production every point is answered by `NoFaultPoint`, which returns at once without allocating, and the `FaultPointRules` in `tests/Architecture` fail if any production assembly that can reach the interface, directly or through its project references, implements it with another type, or if the registrations of the Ledger's application and infrastructure layers resolve anything else. Those rules don't build `Program.cs`, so `LedgerApiTests` asks the real host the same question. So only a test can register a point that actually does something.

The `LedgerFaultPointTests` matrix uses that seam against real EventStoreDB and Postgres and calls the Ledger through its API, with a token, an `Idempotency-Key` and durable idempotency switched on, because the answer that matters is the one the caller gets. Each case stops one money command at one point, in one of two ways: a crash, where the request never comes back and the same call, with the same key, reaches a fresh process after the lease has run out, or a pause, where the request waits at the point while a rival runs to completion in another process and only then carries on. The rival always competes for the same money or the same step: capture against reverse, settle against refund, a hold capture against a release or against the expiry, two redeems, two cancels or two advances of the same deposit, an advance against a cancel of the same funded deposit in both directions, an opening against a cancel of the deposit it is still funding, two advances of the same payout, and two authorizations, two holds, two deposits or two payouts that don't fit in the wallet together. Each row states the exact sequence of answers on both sides, the status with either the resource's state or the error code, and the test compares them for equality, repeats included. The interrupted request has to end with the success the uninterrupted call would have returned when its effect happened, and with the refusal when it didn't, and the money has to move exactly once in both stores. So the test also checks that a key's first success isn't marked as a replay and that every later one carries the same status, the same `Location` and the same bytes with `Idempotency-Replayed: true`; that those bytes are the ones the key stores as completed and the ones a `GET` of the resource returns at the end of the case; that each journal of the key is in the book once; that the process that died never answers 2xx afterwards; that no stream holds the same event twice; that every event stands for exactly one journal with the same lines; that no journal of the customer is left without an event; and that every stored balance equals the sum of its postings. How a retry gets to that answer is in [The key's own effect](#the-keys-own-effect).

#### Internal reconciliation between the book and the streams

The order of writes means a crash in the middle leaves a journal without its event, never the reverse, but the event only lands if someone repeats the request. So you don't have to rely on that, `InternalReconciliationService` compares, tenant by tenant, the journals under the `card:`, `fund-hold:`, `payout:` and `deposit:` prefixes in Postgres with the aggregate streams in EventStoreDB. Each event says which journal the book must hold, with the step and the amount, and each journal says what happened, read from its own lines: the merchant line tells a capture from a reversal, and the reward line tells an activation from a refund. The legacy references (`card:{id}:capture`, `deposit:{id}:reward` and their siblings) count as the shared reference that replaced them, so a book written before that change reconciles without noise. To find a stream that no journal points at, the service reads EventStoreDB's `$all` filtered on the server by the stream prefix, which needs no projection, and decodes only the first event of each stream, because that is the event that says which tenant it belongs to.

Every divergence gets one of four names. `JournalWithoutEvent` is a journal no event explains, which is what a process that died between the post and the append leaves behind. `EventWithoutJournal` is an event that says money moved with no journal behind it. The write path never leaves one, so it points to a damaged book or to a restore where Postgres came back behind EventStoreDB. `AmountMismatch` is a step both sides have with different amounts, and `StateMismatch` is the same step recorded as different things, such as a capture in the stream and a reversal in the book.

What happens next follows one rule. An aggregate that moved inside the grace period (5 minutes by default, `Ledger:InternalReconciliation:GraceSeconds`) is left alone, because a command that is still running has already posted its journal and not yet appended its event, and that isn't a defect. Once the grace period is over, a `JournalWithoutEvent` whose step has an adoption rule is recorded from the book with the same code the handlers already use when they lose a race: a card close (`AdoptCloseAsync`), a fund hold close (`AdoptCloseFromBookAsync`) and a deposit outcome (`AdoptOutcomeAsync`). Everything else becomes an ops item (`ledger.journal_without_event`, `ledger.event_without_journal`, `ledger.amount_mismatch`, `ledger.state_mismatch`) with the stream and both amounts in its detail. An `EventWithoutJournal` is never fixed automatically, since inventing a journal from an event would move money nobody approved, and the book only grows. Running it again is safe: an adopted step is no longer a divergence, an ops item never opens twice, and an item whose divergence went away closes itself.

The service runs as a scheduled job in every Ledger replica when `Ledger:InternalReconciliation:IntervalSeconds` is set (compose uses 900 seconds), and on demand with `make reconcile-internal`, which runs the Ledger binary with the `reconcile-internal` argument inside the container. It prints one line per tenant with the count of each kind and what was adopted, opened and closed, then one line per divergence. The exit code is 0 when nothing is left for a person and 2 when an ops item or a divergence inside the grace period remains. Two replicas running at once do no more than one, because an adoption goes through the stream's expected revision and an ops item has a deterministic id. Each divergence found adds 1 to `lab.ledger.internal_divergences{tenant, kind, action}`, where `action` is `InGrace`, `Adopted` or `OpsItem`.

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
| Reserved, lease expired (the holder stopped renewing it for a whole lease) | The request takes the reservation over, keeps the journals already posted and runs again; each journal's reference stops the money from moving twice, and a step this same key already applied answers its success, not the state refusal ([see below](#the-keys-own-effect)) |
| Completed and past its retention, or already swept | The route runs again, but the key is not a new operation, see below |

The lease only runs out when the holder stops renewing it: the process died, or it couldn't reach Postgres for a whole lease (30 s by default). A holder in that state may still be running when a retry takes the key over, so for a while two requests with the same key can run side by side. The fence covers journals and the stored response, but not EventStoreDB appends or calls to the bank, and those are kept single by what they're named after: the deterministic journal references (`Books.*`, `fund:{tenant}:{key}`), the ids taken from the key with `DerivedId`, the stream's expected revision and the transfer reference sent to the bank, which is the payout id.

Once a completed key is past its retention, the stored bytes stop answering, but the domain still remembers the key, because the references and ids above come from it. Repeating a wallet funding with the same key and the same body runs the route, finds the journal `fund:{tenant}:{key}` already in the book (`Duplicate`) and answers 201 with the wallet as it is today, without crediting it again. With another amount, the book answers 409 `ledger.reference_reused`. Card authorization, term deposit opening, fund hold placement and payout requests land on the aggregate the key created the first time, so they return it, or take it on from where it stopped, and a different body gets 422 `idempotency.key_reuse`; none of them creates a new one. In other words, reusing a key after its retention never moves money twice or creates a second resource; what's lost is only the byte-for-byte copy of the first answer.

A replay is answered before the route's own tenant and customer checks run. That's safe because the key belongs to the tenant, the caller and the route together, so no other caller can ever read a stored response.

Keys are kept for 30 days, set with `Ledger:Idempotency:RetentionDays`. The `LedgerIdempotencySweeper` runs every hour (`Ledger:Idempotency:SweepMinutes`) in batches of 500 (`Ledger:Idempotency:SweepBatch`) and deletes only completed keys past their retention. It never deletes a reservation in progress, not even one whose process died. The reservation lease is `Ledger:Idempotency:LeaseSeconds`, and `Ledger:Idempotency:Sweeper=false` turns the sweep off. Without Postgres, the same filter uses an in-memory record that reserves, renews, completes and sweeps the same way and that a restart wipes. The in-memory book doesn't record journals on the key, so there a failure always gives the key back.

The `IdempotentCommandHandler` with its in-memory record still sits under the filter. It serves callers that reach the handlers without HTTP, like the card network and the bank webhook, which rely on the journal reference and the bank's event id.

Accounts keeps its keys in Mongo (`MongoIdempotencyStore`) with the same retention: a stored result gets an `ExpiresAt` BSON date, and the `ttl_expires_at` TTL index removes it after 30 days (`Idempotency:RetentionDays`). A key in progress has no `ExpiresAt`, so the TTL monitor can never remove it. Documents written before this change don't have one either, and they stay until someone deletes them.

#### The key's own effect

Storing the response doesn't help when the process dies after it moved the money and before it answered. The key stays in progress with no stored response, and the retry runs the route again on an aggregate that is already past that step. Left alone, it gets the aggregate's state refusal forever (409 `card.wrong_state`, `fund_hold.wrong_state` or `deposit.wrong_state`), even though the capture, reversal or redemption being refused is its own. That was the defect, and the fault point matrix reproduces it: with the recognition below switched off on purpose, 27 of the 108 cases the matrix had then fail.

So before it returns a state refusal, the handler asks `KeyedEffects` whether the stream already holds the effect this key asked for. The effect belongs to the key in two cases:

- **The event carries the key.** The event a keyed step writes takes the `Idempotency-Key` as the `CausationId` in its metadata, in the same append. Events written from the book by another request, by the expiry worker and by bank events carry no key.
- **The key posted the journal the event stands for.** When a request posts its journal and dies before the event, another one may write that event from the book: the card close that lost the race does, and so does the expiry worker over a hold's release. That event doesn't carry the key, but the journal's reference is in the key's `journal_references`, written in the journal's own transaction, and that list is what `ReservationJournals` reads.

Only then does the refusal become a success, and nothing is applied again, because the journal is already in the book and the event in the stream. Once that event is in the stream, any other key gets the refusal, and the same key with a different body never reaches the handler: the filter answers 422 `idempotency.key_reuse` from the request hash. For a capture, of a card or of a hold, the event's amount also has to be the amount asked for. A capture or reversal of a card and a capture of a hold also count the journal the book inserted in this very attempt, which covers a request that is still running when another one writes its event from the book. A `Duplicate` from the book doesn't count, because those lines may be another request's, so `LedgerExecutor` reports only an insert. Before this rule, a hold capture answered 200 to any key that asked for the amount the hold had been captured for; now only the key that captured it does.

A redemption decides from the clock whether it's early, and an early one takes the reward back. So a retry that came back after the term ended, while its first attempt's release was already in the book and its event wasn't, used to decide again, build the mature lines under the same reference and get `ledger.reference_reused` forever, with the book saying the principal had been released and the stream still saying `Active`. Now the redemption first reads the release already under `deposit:{id}:release` and, when there is one, rebuilds exactly those lines, at the time the book records and with or without the clawback the book shows, so the event it appends tells the same story as the book.

The answer is built the same way the first time and on a retry. The 14 card, hold, deposit and payout routes answer with the aggregate rebuilt from its stream up to the last event of that step, not with its current state, provided the key took part in the step by one of the two rules above. A capture that died after its event and is only retried after another request settled the payment answers `Captured`, the bytes the first answer would have been. Opening or advancing a deposit is a step of several events, and it ends at the last of them even when another request's `advance` completed it: an opening that died after its first event answers `Active`, as it would have on its own. For a payout, a settlement or a failure only counts when a request recorded it from the bank's answer to its own call; what the bank's webhook does later changes no request's answer. When the key took no part in the step, because it found the work already done by another one, the answer is the current state. The key is then completed with those bytes, and every later retry returns them with `Idempotency-Replayed: true`.

Refusals are still not stored, on purpose: a refused retry is judged against the state it finds. A success never turns into a refusal, but a refusal's code can change between the first answer and the ones after it, and the matrix pins each sequence for equality:

| Who is refused | First answer | Repeats |
|---|---|---|
| The card capture or reversal that lost the race to close | 409 `card.already_closed` | 409 `card.wrong_state` |
| The settlement or refund that lost the race | 422 `ledger.insufficient_funds` | 409 `card.wrong_state` |
| The hold capture or release that lost the race | 409 `fund_hold.already_closed` | 409 `fund_hold.wrong_state` |
| The capture of a hold the expiry closed | 409 `fund_hold.already_closed` | 422 `fund_hold.expired` |
| The opening of a deposit with no balance to lock the principal | 422 `ledger.insufficient_funds` | 422 `deposit.cancelled` |

In the first four rows, the first column holds while the book is what refuses, with the winner's journal posted and its event not yet in the stream; once the event is there, the answer is the second column from the first time on. The last row is the choice recorded in [GATEWAY.md](GATEWAY.md): both answers are refusals, no money moves in either, and the second one says to use a new key. It wasn't changed here.

There's one window where two requests with different keys both get 200 for a single movement of money. A request posted its journal and died, or is still paused, before its event, and another key asks for exactly the same lines under the same reference before anyone records that event. The book answers `Duplicate`, the second request appends the event under its own key and answers 200, and the money moves once. The first key's retry also answers 200 when the book is in Postgres without cells, because the journal is in its `journal_references`; in memory or with cells nothing proves the journal was its own, and its retry gets the state refusal. This is what each case proves:

| Case | The other key | The key whose journal it is | Proven by |
|---|---|---|---|
| Same lines while the journal waits for its event: card capture of the same amount, reversal, settlement, refund, hold capture of the same amount, hold release, redemption | 200, and it writes the event | In memory, the state refusal on its retry | `KeyedEffectTests`, 7 cases of `Another_key_asking_for_the_same_lines_while_a_dead_keys_journal_waits_for_its_event_gets_a_success_and_moves_nothing` |
| The same window against EventStoreDB and Postgres, for a redemption and for cancelling a deposit whose principal is locked | 200 | 200 on its retry, through `journal_references` | the `redeemDeposit` and `cancelDeposit` rows of the matrix, at `AfterJournalPost` and `BeforeEventAppend` |
| Two card captures of the same amount both pass the book, and the one whose lines the book inserted appends first | 409 `card.wrong_state` | 200 | `Of_two_captures_that_reach_the_book_the_one_that_only_got_a_duplicate_is_refused_when_the_other_appends_first` |
| Any of these steps once the event is in the stream | The state refusal | 200 | `A_step_applied_by_a_process_that_died_before_answering_is_a_success_for_its_own_key_and_a_refusal_for_any_other` (8 steps) and the matrix |

The Postgres retry of the key whose journal it is was not run for the card and hold steps in the first row; it goes through the same `journal_references` lookup as the second row, but no test proves it. Cancelling a deposit whose principal isn't locked posts no journal, so there only the first event wins and the other request gets the refusal.

#### How a deposit's outcome is decided

A funded deposit leaves `Funded` in exactly one way: activated, with the reward paid, or cancelled, with the principal refunded. Each of those used to book under its own reference, `deposit:{id}:reward` and `deposit:{id}:refund`, and the book took both. If a cancel died after posting its refund and an `advance` came next, the deposit ended up `Active` with the reward paid and no principal left to redeem, and the cancel's retry got 409 `deposit.wrong_state` forever. The other way round, the deposit ended up `Cancelled` with the reward paid and no event for it. Now both outcomes book under `deposit:{id}:outcome`, the way a card's capture and reversal share `card:{id}:close`, so the book takes the first one and refuses the other. Before it decides, whoever is about to move the deposit out of `Funded` looks in the book for an outcome other than the one it would post itself, and if it finds one, it writes the matching event from the book: activated at the time the reward was paid, or cancelled at the time of the refund. If the rival's outcome lands after that look, the book's refusal leads to the same path. So an `advance` that loses ends at `Cancelled` with a 200, like an `advance` sent after an uninterrupted cancel, and a cancel that loses gets 409 `deposit.wrong_state`, like a cancel of an active deposit. An outcome booked under one of the two old references before this change counts the same way and is never booked again under the new one, which means the existing databases need no migration.

A deposit with no reward has nothing to book on activation, so nothing in the book would stop a concurrent cancel. That's why it is funded and activated in the same append and never waits in `Funded`. The window stays open only for a deposit with no reward that an earlier version left in `Funded`: its activation checks the book before it appends, but a cancel that posts its refund after that check and before the event isn't stopped.

Leaving `Opened` has a side that moves no money: cancelling a deposit whose principal isn't locked yet posts nothing, so there's no reference the book could refuse to a lock that comes later. The rule here is a different one: a cancelled deposit holds no principal. Whoever finds a `Cancelled` deposit with the `deposit:{id}:fund` lock in the book and no outcome refunds the principal under `deposit:{id}:outcome`. The cancel does that check right after it writes its event, the opening and the `advance` do it at the end of each attempt, and so does an opening's retry that finds its deposit cancelled. The refund always has the same lines under the same reference, so several requests can try it and the money comes back once. An opening that finds its own deposit cancelled answers 422 `deposit.cancelled`, the same as every retry of it, instead of the 201 with `Opened` it used to give while the principal stayed locked. In the matrix, the `Cancelled` event of a deposit that never went through `Funded` stands for the lock and the refund when both are in the book, and for no journal when they aren't. A lock whose owner died and that no request ever touches again stays locked until someone comes back to the deposit, like any orphaned journal.

`DepositOutcomeTests` (unit, 14 cases) proves each race in memory: a cancel that died after its refund followed by an `advance`, an `advance` that died after the reward followed by a cancel, both paused before their events at once, the rival's outcome landing between the look at the book and the post, an opening cancelled between its lock and its event, a lock that lands after a cancel already decided (with the `advance` alive, and with it dead and retried), a deposit with no reward, and outcomes under the old references. Against EventStoreDB and Postgres, the `advanceVersusCancel`, `cancelVersusAdvance` and `openVersusCancel` rows of the matrix cover both directions at every point of the write path, with crash and with pause.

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

Each sequence has up to 80 steps across two tenants (`uk` and `ie`), two customers per tenant and two currencies (GBP and EUR). The steps are a wallet deposit; card authorization, capture (with and without the network tolerance), settlement, reversal and refund; fund holds with capture, release and expiry, with the clock moving and the expiry worker running; payouts with the bank's events (created, settled, failed and with the wrong amount); a repeat of a command already sent, with the same key; a process restart, which loses the in-memory idempotency cache and keeps the event store, the book and the hold schedule; and races. A race runs two commands on separate threads and holds each one's first journal until both have reached it, so they really fight over the book: capture against reversal of the same card, capture against release of the same hold, release against the expiry worker, and two spends from the same wallet. A race passes when the Ledger ends exactly where one of the two serial orders ends in the model. The model also remembers which key applied each card step and each hold release: after a restart, a repeat with that key gets its success again and moves nothing, and the same step under another key is still refused by the current state ([The key's own effect](#the-keys-own-effect)).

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
- Durable idempotency is proven by `DurableIdempotencyTests` (integration, 27 cases against real EventStoreDB and Postgres). For each of the 14 money writes the API can reach, the test disposes the process, starts another, repeats the call and checks the same status, the same `Location` and the same bytes, with no 409, no new journal and every reference stored exactly once. Another case kills the process before and after the capture's journal commits: before, there's no completed key and no journal; after, the key in progress already points at the journal. Either way, the retry gets 409 while the lease runs and, once it expires, completes exactly once, with one journal and the stored response. The rest prove that a journal posted under a reservation another request took over is rolled back, that a failure gives back a key with no journal and keeps one that has a journal, and that the sweep deletes only expired completed keys, never a reservation in progress. Three cases go through the API with a book that stalls the post and then carries on normally. A slow request with a 3 s lease, held for 6 s, keeps its key and the retry from another process gets 409, not a second run. A request overtaken by a process whose clock is past the lease, which resumes after the other one answered and funded the wallet again, answers with the stored bytes of the request that took over, not with its own newer balance. And a wallet funding repeated with a key past its retention, both before and after the sweep, credits once with the same body and gets 409 `ledger.reference_reused` with another amount. Cancelling a term deposit isn't in that matrix, because, through the API, a deposit only stays in a state that can be cancelled when the process dies halfway through opening it; the fault point matrix covers it by stopping an opening after its first or its second event.
- In memory, `LedgerApiTests` proves that repeating a capture after the payment settled returns the capture's bytes and that a refused write doesn't keep the key. In Accounts, `MongoIdempotencyRetentionTests` checks the TTL index, the `ExpiresAt` BSON date and that a key in progress has no expiry.
- The tenant catalog in the ledger is covered by `LedgerTenantCatalogTests` (integration, 5 tests, 2 of them with two cases), `TenantCatalogTests` (unit, 4 tests, one with three cases) and `One_tenant_cannot_read_or_advance_another_tenants_payout` in `TenantBankTests`.
- The race between capture and reverse of the same payment, with a second authorization of 40 on the same `hold` account, lives in `CardRaceTests`: 300 races in the unit suite and 300 in the integration suite, against real EventStoreDB and Postgres with each side in its own process. Every race checks that exactly one side won, that the other authorization still holds its 40, and that the wallet and `hold` balances match what the postings say. Before the fix, the unit test found the leak in 5 of 300 races and the integration test in 300 of 300; after it, in none. The same file proves the single reference, the adoption of an old journal with no event, and the replay of streams that were already closed.
- The fault points are proven in `LedgerFaultPointTests` (integration, 132 cases against real EventStoreDB and Postgres, through the API and with durable idempotency switched on). The `A_money_command_stopped_at_a_fault_point_while_a_rival_runs_answers_as_if_it_never_stopped_and_moves_the_money_once` theory crosses 16 commands (authorize, capture, settle, reverse and refund a card payment; place, capture, release and expire a fund hold; open, advance, redeem and cancel a term deposit, the cancel with and without the principal locked and a redemption of a one-day deposit also started before maturity and retried two days later, inside the key retention; request and advance a payout) with every point each one reaches and with both crash and pause, plus three races for a deposit's outcome: advance against cancel, cancel against advance, and opening against cancel. That makes 118 rows, which show up one by one in the test report, and each one compares the sequence of answers on both sides for equality. `A_close_that_died_after_its_journal_is_recorded_from_the_book_by_the_close_it_beat` (2 cases) proves the loser's path: the close that won the book dies after its journal and is never retried, and the one that lost gets 409 `card.already_closed` after writing the winner's event from the book. `A_capture_that_died_after_its_event_still_answers_with_the_capture_when_the_payment_settled_before_the_retry` and the 6 cases of `A_request_that_died_after_its_last_event_answers_with_the_resource_as_it_left_it_whatever_happened_since` (authorize, place a hold, open and advance a deposit, request and advance a payout) prove that the retry answers with the resource as the request left it, even after another request or the bank moved it on, and the first one also proves that the same key with a different amount gets 422 `idempotency.key_reuse`. The 2 cases of `A_request_that_died_after_its_first_event_and_was_finished_by_an_advance_answers_as_if_it_had_finished_itself` prove that an opening and a payout request finished by another request's `advance` answer `Active` and `Submitted`. `A_release_that_died_after_its_journal_and_was_recorded_as_an_expiry_by_the_worker_answers_its_retry_as_done` covers the release whose journal the worker recorded as an expiry. `A_network_capture_refused_by_the_book_after_passing_every_check_opens_card_unapplied` proves the `card.unapplied` item without relying on scheduling, and `A_close_under_the_legacy_capture_reference_is_adopted_from_the_real_book_before_anything_else_can_close_the_payment` proves the adoption of the old reference on the real stores. In the unit suite, `KeyedEffectTests` (26 cases) proves the same rule step by step: a step applied by a process that died is a success for its own key and a refusal for any other once its event is in, the same key with a different amount doesn't take the capture it left, an event another request wrote is the key's own only when the key posted the journal it stands for, the window in the table above, the capture that only got a `Duplicate`, and the redemption retried after maturity.
- Each proof above was checked by breaking the code on purpose, rebuilding and running the tests again. Switching off the recognition of the key's own effect broke 27 of the 108 cases the matrix had then. Ignoring the key stored on the event broke 5 integration cases and 13 of the 16 that `KeyedEffectTests` had then. Deciding the redemption from the clock again instead of reading the release in the book broke the unit test of the retry after maturity, and reading the clawback line backwards broke it and the redemption case of the window; the matrix row across maturity was not run against that change locally, only in CI with the fix in place. Counting a `Duplicate` as this attempt's own post broke the test of the two captures, and taking a hold capture as the key's own without checking the key broke the hold capture cases of the first theory and of the window. Removing the lookup in `journal_references` broke 13 cases. Removing the loser's write of the winner's event broke the 2 cases of the loser's path and no other, so nothing else pinned it. Answering with the current state instead of the state the step left broke 9 cases, and cutting the answer at the last event the key itself wrote, instead of the last event of the step, broke 4 integration cases and 2 unit ones. Going back to a separate capture reference broke 8 cases, swapping the order in `LedgerExecutor` (event before journal) broke 60, and removing the legacy adoption or the `card.unapplied` item broke the test for each. `FaultPointRules` (architecture, 4 tests) failed when a production type implemented `IFaultPoint`, and `A_project_that_reaches_the_ledger_only_through_another_project_still_counts_as_seeing_it` failed when the search stopped following indirect references. `The_real_ledger_host_answers_every_fault_point_with_the_no_op`, in `LedgerApiTests`, failed when `Program.cs` registered a second `IFaultPoint`, which the architecture rules let through. For a deposit's outcome, each mutation was run against `DepositOutcomeTests`: booking the reward under a reference of its own broke 2 cases, removing the refund of a lock behind a cancel broke 3, letting the opening answer success with its deposit cancelled broke 1, funding and activating a deposit with no reward in two appends broke 1, forgetting the old references broke 4, removing the cancel's look at the book broke 3 and the `advance`'s another 3, removing the write of the rival's outcome after the book's refusal broke 1 case on each side, and ignoring the journal the cancel inserted in its own attempt broke 1. The three new matrix rows run only in CI.
- The internal reconciliation is proven by `InternalReconciliationTests` at both levels. At the integration level (2 tests against real EventStoreDB and Postgres, each in a tenant of its own so that "exactly one divergence" holds for the whole tenant), a process dies at the `AfterJournalPost` point of a card capture. The first run sees exactly one `JournalWithoutEvent` and leaves it in the grace period, a run from a process whose clock is past the grace period adopts it once and the stream gains a `CardCaptured` for the journal's amount, and the third run comes back clean, with no adoption, no item, and the metric counting `InGrace` and `Adopted` once each. In the other test, a hand-made corpus (an authorization written only to the stream and a settlement written to the stream of a captured payment) becomes two open `ledger.event_without_journal` items, and not even a run 30 days later writes a journal or an event. The unit level (11 tests) covers the classification of the four kinds and of the legacy references, every product driven to its end with no divergence at all (three cards, two holds, two deposits and two payouts), the adoption of a hold close and of a deposit outcome through the existing rules, `AmountMismatch` and `StateMismatch` becoming items while neither side changes, the item that closes itself once the divergence is gone, and the scheduled job opening the item on its configured interval. Each one was checked by breaking the code and rebuilding: switching adoption off broke the 2 adoption tests, removing the grace period broke the grace test, reading every close as a capture broke `StateMismatch` and the end-to-end products test, forgetting `EventWithoutJournal` broke the classification and the event-without-journal test, not opening the item broke 4 tests, not converging broke the self-closing item test, and inverting the interval check broke the job test. The two integration tests run only in CI.
- 4 architecture rules: a pure domain, an application layer without infrastructure, contracts without our own dependencies, and no reference to another service.
- All 46 API operations go through the TypeScript client, and 15 of them belong to the Ledger.
- Cells are covered by `LedgerCellTests` (integration, 13 tests against real Postgres, one database per cell) and `CellPlacementTests` (unit, 16 cases). [MULTITENANCY.md](MULTITENANCY.md) explains what each one proves.
- `PostgresJournalStore` and the fund hold schedule also run under races in `LabPathsUnderConcurrencyTests` (integration, 8 tests, each in its own schema). That is where a real defect showed up: when the same reference arrived many times at once, every repeat held one connection and asked the pool for another to read the journal that already existed, so 30 repeats against a pool of 20 exhausted it and failed after 15 seconds. The store now gives the connection back before that read, and the test checks that exactly one of the 30 posts and the other 29 come back as duplicates. [ISOLATION-LEVELS.md](ISOLATION-LEVELS.md) explains why each lock is there.

### What is not proven

- In the property test, events and idempotency keys stay in memory even in the Postgres profile, commands enter through the application layer rather than the API, and a restart happens between steps, never in the middle of a command. The model generates no term deposits, rewards, cells or catalog with a forbidden currency. Shrinking is greedy: the counterexample has no step to spare, but it may not be the smallest one that exists. The nightly schedule only takes effect after the merge; so far the workflow has run from the pull request, one minute per book.
- The internal reconciliation reads the tenant's whole book and streams on every run, with no cursor or paging, plus all of EventStoreDB's `$all` filtered by prefix, so its cost grows with history and it hasn't been measured with a large volume. Only the three closes that have an adoption rule are adopted: a journal without its event for a card settlement or refund, a payout, a deposit lock or redemption, or an authorization with no stream at all, becomes an ops item and waits for a person or for the request to be repeated. No test runs the reconciliation with cells (`CellRoutedJournalStore` only hands the read to the tenant's cell), against a Postgres restored behind EventStoreDB, or on the VPS, which doesn't run the Ledger.
- With cells, the `ledger_idempotency` table lives in the control database and the journal in another one, so the key and the journal aren't in the same transaction. Each cell's `PostgresJournalStore` doesn't record the reference on the key, and for cells the journal reference is what protects the money. The demo and the containers run without cells.
- The process death in the idempotency tests is simulated: the post stops at a chosen point and never returns, and the test starts another process. The overtaken holder is also simulated, by a second process whose clock runs past the lease, not by a real pause or a lost connection. No test repeats a bank webhook after a restart: the webhook still goes through the in-memory `IdempotentCommandHandler`, and only the bank's event id and the journal reference protect it, which the existing webhook tests cover in a single process. No test kills a real process in the middle of the transaction, and the sweep has never run against a large volume or over a real 30 days (the test moves the clock).
- There's a single Postgres server, with no replica, no tested backup and no load test. Cells were tested as databases (and schemas) on the same server, and the demo and the containers run without cells.
- Cells cover journals only. The aggregate streams, the ops queue and the idempotency table stay shared, and the migration freezes the tenant for the whole copy, which hasn't been measured with a large volume.
- At the fault points, the crash is simulated: the request stops at the point and never comes back, but the process stays alive and no connection drops in the middle of a transaction. The matrix has one rival per command, not every pair of commands, and the rival runs to completion before the first command carries on, so finer interleavings inside Postgres or EventStoreDB still depend on scheduling. Funding a wallet goes through no named point and bank events (`ApplyBankEvent`) don't arrive with a caller's key, so both are outside the matrix. A crashed request is always retried, so an orphan journal that nobody retries is still the case in the first item of this list.
- Recognizing the key's own effect has known limits. The window in the table above gives two keys a success for one movement of money, and making the other key refuse would need to know whose `Duplicate` it is, which only the Postgres book without cells records. The proof by journal depends on `journal_references`, which only exist with the book in Postgres and without cells: with cells or in memory, and also once the key was swept after its retention, an event another request wrote from the book isn't recognized as the key's, and only the key stored on the event itself counts. That mark is the key's text, without the caller: two callers allowed on the same resource who send the same step with the same key are the same request as far as the stream goes, and the second one gets the first one's success instead of the state refusal, with nothing moving again. A hold release overtaken by the expiry worker answers 200 with the state `Expired`, not the `Released` the uninterrupted call would show, though the money goes back to the wallet once either way. And a payout whose `Submitted` was written by another request's `advance` that also got the settlement from the bank in the same call answers `Settled` to the original request, which on its own might have answered `Submitted`.
- Reading the code to build the matrix exposed a defect that is still open and that no test forces: a payout whose settlement journal was posted by a process that died before the event waits for the bank's webhook, because no call from the requester picks it up again. An opening that fails after locking the principal, which only an overflow in the reward calculation causes, used to be cancelled with no refund; it now goes through the refund described in [How a deposit's outcome is decided](#how-a-deposits-outcome-is-decided), but no test forces that failure.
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
