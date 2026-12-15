# Isolation levels, proven on Postgres

This page shows you, against a real Postgres, the four races that most often break money and inventory systems: the lost update, write skew, the non-repeatable read and the last ticket sold twice. Each one first breaks under Read Committed, the Postgres default, and then sits next to the fix that resolves it, together with the ACID letter it violates. The same reasoning is then applied to the two lab paths that depend on it, `PostgresJournalStore` and the fund hold schedule, and to durability, without faking a power cut.

Portuguese original: [../NIVEIS-DE-ISOLAMENTO.md](../NIVEIS-DE-ISOLAMENTO.md)

## How the tests reproduce a race

A race that depends on the OS scheduler shows up in one run and disappears in the next, so the tests don't start two threads and hope. Each transaction is a `Tx` object with its own connection, and the test drives one step at a time: the first reads, the second reads, the first writes and commits, the second writes. That way the interleaving is exactly the one the text describes, every single time. When a step has to wait on a lock, the test checks that it stays blocked for 400 ms and only then lets the other transaction go on.

The files live in `tests/Integration/Lab.Ledger.IntegrationTests/Isolation`. Each class creates a throwaway schema in the lab's Postgres (`IsolatedSchema`), because other tests and other processes share that database, and the classes run one after another (`IsolationRaces`) so they stay under the server's limit of 100 connections. Without Postgres on `localhost:5432` the tests are skipped, which doesn't count as passing.

```bash
make up-infra   # starts Postgres along with the rest of the infrastructure
dotnet test tests/Integration/Lab.Ledger.IntegrationTests --filter "FullyQualifiedName~Isolation"
```

## The map

| Race | ACID letter | Breaks under | Fixes the tests prove |
|---|---|---|---|
| Lost update | I | Read Committed | Repeatable Read (40001 and a retry), `SELECT ... FOR UPDATE`, a relative update (`balance = balance - x`), Serializable with a retry |
| Non-repeatable read and phantom | I | Read Committed | Repeatable Read |
| Write skew | I, which lets C break | Read Committed **and** Repeatable Read | Serializable with a retry, locking the parent row before reading |
| Last ticket sold twice | C | Read Committed | `CHECK` with a relative decrement, `UNIQUE` per seat, `SELECT ... FOR UPDATE`, Serializable with a retry |
| Half a journal | A | never, as long as it is one transaction | the transaction itself: an error takes everything before it along |
| A commit that vanishes | D | `synchronous_commit = off` during a crash | `synchronous_commit = on` with `fsync = on`, the default |

I shows up in almost every row because it is the cause: each transaction behaved as if it were alone. C is the consequence the business actually sees, a rule that held before and no longer does. That's why write skew and the double-sold ticket are marked as consistency failures, even though they start as isolation problems.

## Lost update

Two transactions read a balance of 100.00. The first writes 70.00 (it spent 30) and commits, then the second writes 50.00 (it spent 50) and commits. The final balance is 50.00, and the first 30.00 is gone without a single error (`Under_read_committed_a_read_modify_write_loses_the_first_spend`). The problem is that the application computed the new value from a read that was already stale by the time the write arrived.

There are four ways out, and `LostUpdateTests` proves all of them. Under Repeatable Read the second write gets `40001` (`could not serialize access due to concurrent update`), and running the whole transaction again reads 70.00 and lands on 20.00. With `SELECT ... FOR UPDATE`, the second read waits for the first to commit and reads 70.00 straight away. With `UPDATE ... SET balance = balance - 50` there is no read in the application at all, because Postgres re-evaluates the row after the wait. Finally, 50 concurrent spends of 1.00 through Serializable with a retry leave exactly 50.00.

Repeatable Read and Serializable only work if the caller runs the transaction again from the start, reads included. The test helper `SerializableRetry` does that for `40001` and `40P01` (deadlock), with a short random pause between attempts.

## Non-repeatable read and phantom

Under Read Committed, every statement sees a fresh snapshot. A report that reads the balance, waits while another transaction spends 60.00 and reads again gets 100.00 and then 40.00, and its count of holds goes from 0 to 1 halfway through the same transaction. Under Repeatable Read the report keeps seeing 100.00 and no holds until it ends, even though the spend is already committed for every other reader (`ReadAnomalyTests`).

Two Postgres details are worth knowing. The Repeatable Read snapshot is taken at the first statement, not at `BEGIN`, and a test proves it by reading 40.00 in a transaction opened before the spend. Postgres's Repeatable Read also prevents phantoms, which is stronger than the SQL standard requires.

## Write skew

The rule "the holds on a wallet never add up to more than its balance" spans several rows. Two transactions each check that 100.00 is free, one inserts a hold of 70.00, the other one of 60.00, and both commit: 130.00 held against a balance of 100.00. Neither wrote a row the other wrote, so no row lock ever conflicted, which is why the test shows the same result under Read Committed **and** under Repeatable Read. Snapshot isolation does not fix write skew.

Serializable does. Postgres tracks what each transaction read, notices that no serial order explains the outcome and aborts the second one with `40001` at commit. When it runs again, it reads the 70.00 already held and refuses the 60.00, and the test checks that it took exactly two attempts, the first seeing 100.00 free and the second seeing 30.00. Thirty concurrent holds of 30.00 against 100.00 let exactly three through.

The other way out is to materialize the conflict by locking the wallet row before summing the holds. The tests show a real trap here. If the lock and the sum sit in the same statement (`SELECT balance - (SELECT SUM(...)) ... FOR UPDATE OF w`), the second transaction waits and re-fetches the wallet row, but the subquery keeps its old snapshot and still reports 100.00 free. It only works with the lock in one statement and the sum in the next, because under Read Committed the new statement takes a new snapshot (`Locking_the_parent_wallet_row_first_turns_the_skew_into_a_plain_conflict_under_read_committed`).

## The last ticket sold twice

Two buyers both see one free seat, both write `seats_left = 0` and a ticket, and both commit. You end up with two paid tickets for one seat while the counter shows a perfectly healthy 0, which is exactly why nobody notices (`Under_read_committed_check_then_act_sells_the_last_seat_twice`).

The strongest fixes move the rule into the database, where no interleaving in the application can get around it. A `CHECK (seats_left >= 0)` with a relative decrement makes the second buyer wait and then get `23514`. With numbered seats and `UNIQUE (show_id, seat)`, the second insert waits and gets `23505`. `SELECT ... FOR UPDATE` and Serializable work too, just as in the sections above. For each of the four strategies, 40 buyers racing for 5 seats end up with exactly 5 tickets.

## Atomicity

A transaction that inserts a valid payment and then tries one with a negative amount loses both: the `CHECK` refuses the second one, the `COMMIT` turns into a `ROLLBACK`, and the first payment doesn't stay either. The same holds when the session dies halfway: the test kills the server process with `pg_terminate_backend` before the commit, and nothing that was written shows up on a new connection.

## Durability, without faking a power cut

A real power cut doesn't fit in an honest automated test, so the tests measure what can be measured without one. First, a session killed **after** its commit takes nothing with it, and the payment is still there for a new connection. Second, the lab database runs with `fsync = on`, `full_page_writes = on` and `synchronous_commit = on`, and a test fails if anyone changes that. Third, with `synchronous_commit = on`, by the time the commit returns to the client, the WAL position already flushed to disk (`pg_current_wal_flush_lsn()`) has moved past the write, which is what a commit that waited for the log's `fsync` looks like. That comparison alone does not tell `on` from `off`, because other sessions and the WAL writer keep flushing the log all the time, so the configuration test is what pins the behavior.

With `SET LOCAL synchronous_commit = off`, the commit returns without waiting for the disk, as the Postgres documentation describes. The row is visible to everyone right away and the database stays consistent, but commits from the last moments (up to three times `wal_writer_delay`, 200 ms by default) can vanish if the server crashes before the WAL writer flushes them. The test shows that the setting lasts only for that transaction and that the flush catches up with the write shortly after, without claiming anything was lost, because nothing crashed. The lab never uses `synchronous_commit = off` for money.

## Where the lab already relies on this

`PostgresJournalStore` (`src/Services/Ledger/Lab.Ledger.Infrastructure/PostgresJournalStore.cs`) runs each journal in a Read Committed transaction. It inserts the journal with `ON CONFLICT (tenant_id, reference) DO NOTHING`, makes sure the balance rows exist, locks each one with `SELECT ... FOR UPDATE` in ordinal account order, checks the rule and only then writes. The unique reference is the uniqueness fix, the lock is the lost update fix, the fixed order prevents deadlocks, and the `ledger_balance_never_negative` CHECK plus the deferred zero-sum trigger hold C even if the service gets it wrong. The level comes from Npgsql: `BeginTransactionAsync()` without a level sends `READ COMMITTED` explicitly, and a test proves the store keeps working when the database default is `serializable`, a setting under which the `FOR UPDATE` lock would raise `40001` with no retry.

The fund hold schedule (`PostgresFundHoldSchedule`, in `FundHoldSchedules.cs`) claims due holds in a single statement with `FOR UPDATE SKIP LOCKED` and a lease. A row another replica is claiming gets skipped rather than waited on, and the book, not the schedule, still guarantees that each hold closes exactly once.

`LabPathsUnderConcurrencyTests` proves these paths with many connections at once, each test in its own schema:

- 60 simultaneous fundings of one wallet add up to 60.00, and the stored balance matches the one recomputed from the postings.
- 60 transfers of 1.00 in opposite directions between two wallets all finish, without a deadlock, and both wallets end back at 100.00.
- 40 spends of 7.00 against 50.00 let exactly 7 through, and the other 33 get `ledger.insufficient_funds`.
- The same reference sent 30 times at once, against a pool of 20 connections, posts once and returns 29 duplicates.
- Eight replicas claiming 40 due holds at once never claim the same hold twice, and together they claim them all.
- Without a lock, two replicas that read and then lease both end up owning the same hold, which is exactly what `SKIP LOCKED` prevents.

The repeated reference test found a real defect. When the `INSERT` inserted nothing, the store rolled back but kept its connection open while asking the pool for another one to read the existing journal. With 30 repeats and 20 connections, every call held one connection and waited for a second, the pool ran dry and all of them failed after 15 seconds. The store now closes the connection before that read, and the test fails if that line is removed.

## What is not proven yet

- Everything runs on a single local Postgres 16 with no replica. Nothing here says how a reader on an asynchronous replica behaves, or what happens during a failover.
- No real power or OS crash was tested. Durability with `synchronous_commit = on` is inferred from the flushed WAL position and from what Postgres documents about `fsync`; the loss with `synchronous_commit = off` is described, not reproduced. No test measures that a commit under `off` returns before the `fsync` either; the test only shows that the setting is scoped to its transaction and that the flush catches up with the write afterwards.
- The stress races (40 to 60 connections) show that the fixes hold under real concurrency, but they don't prove the absence of bugs across every possible interleaving. The exact interleavings live only in the step-by-step tests.
- `SerializableRetry` lives in the test project. No production path in the lab uses Serializable today, so there is no `40001` retry in production and no measurement of how many attempts it needs under load.
- The behavior relies on Npgsql sending `READ COMMITTED` when no level is requested. That was checked on version 9.0.5 and is pinned by a test, but a driver change would need to prove it again.
- Cells in separate databases and the tenant migration's `ImportAsync` were not exercised under races here; they have their own tests in `LedgerCellTests`.
