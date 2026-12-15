# Hot accounts: sub-balances for an account that takes thousands of credits

This page shows what happens when a merchant account receives hundreds of credits at once, how Accounts splits that account into sub-balances (shards) so the writes stop fighting over a single stream, and what the tests prove about the money on that path. The numbers come from one local machine, so read them as a before and after comparison, not as capacity.

Portuguese original: [../CONTA-QUENTE.md](../CONTA-QUENTE.md)

## The problem, measured first

Every write to an account goes through `AggregateExecutor`: it loads the stream, decides, and appends at the expected revision. If another writer got in first, the append throws `ConcurrencyException`, and the executor reloads and tries again, up to five times with no wait. That's plenty with a handful of writers. With hundreds of simultaneous credits on one stream, though, each round has one winner and everyone else loses, so most requests run out of attempts and get a 409 `aggregate.concurrency`.

`HotAccountContentionTests` measures this against a real EventStoreDB. It opens an account and fires N deposits of 1.00 at once through the in-process API (`WebApplicationFactory`), with the rate limiter and the write bulkhead lifted so that every request reaches the stream. What you see is the race for the revision, not admission control. For each run it records accepted credits, 409s, retries (`lab.aggregate.concurrency_retries`), accepted throughput and latency percentiles.

Before the change, in two local runs (ranges go from the lowest to the highest value):

| Account | N | Accepted | 409 | Retries | Accepted throughput | p50 | p95 |
|---|---|---|---|---|---|---|---|
| ordinary | 200 | 10 to 13 | 187 to 190 | 781 | 13.8 to 15.1/s | 0.66 to 0.81 s | 0.71 to 0.83 s |
| ordinary | 1000 | 23 to 30 | 970 to 977 | 3,949 to 3,964 | 8.1 to 10.3/s | 2.8 s | 2.8 to 2.9 s |

So out of 1000 simultaneous credits only 2% to 3% get in, and the client has to retry the rest. The balance, checked on the stream after each run, is exactly the number accepted, which means the problem is throughput, not money.

## The design

An account flagged as hot gets K sub-balance streams, `accountshard-{account}.{k}`, in a category of their own. The account's own stream, the primary, stays exactly as it was and keeps every debit.

### Credits

`DepositHandler` reads the primary once to learn whether it's hot, and `HotAccountDirectory` remembers the answer, because a hot account never turns ordinary again and K never changes. A credit to a hot account goes to a shard picked from the credit's token, which is the `reference` when there is one and the `Idempotency-Key` otherwise. The pick is SHA-256 of the token modulo K, which is stable across processes and restarts, so a retry lands on the same shard, and the shard remembers the tokens it has seen and turns the retry into a no-op. A `reference` the primary already received before it turned hot stays a no-op too.

Inside one process, credits for the same shard wait their turn behind a `SemaphoreSlim`, so they don't race each other; only writers in other processes can still collide. For those, a shard credit has its own retry policy (`ConcurrencyRetry`): up to 30 attempts with a random, growing wait capped at 50 ms. Retrying a credit longer is safe because no newer state can make a credit invalid. Debits keep the usual five immediate attempts.

The shard event, `AccountShardCredited`, carries the amount and the shard's running total after it. That means the newest event of a shard is enough to know what the shard holds, in a single read (`IEventStore.ReadLastAsync`), without loading the whole shard.

### Sweeps

A shard only receives money and never pays anything out. Money moves into the primary when the primary appends `ShardSwept(shard, shard revision, shard total, amount)`, and the primary keeps, per shard, the revision it has swept up to and how much. Because a shard only grows, its total at a given revision is a fact that never changes, which gives you three properties:

- a sweep at or behind the watermark is skipped, so repeating a sweep moves nothing;
- two concurrent sweeps race on the primary's expected revision, and the loser reloads, sees the new watermark and moves nothing;
- a shard that reports less than what was already swept is refused (`account.shard_went_backwards`).

A sweep is a single append to the primary with one event per shard, so it either happens whole or not at all. Money is never in transit between two streams.

`HotAccountSweeper` sweeps every hot account every `HotAccounts:SweepIntervalSeconds` (5 s by default, 0 turns it off), and debits also sweep on demand. With leader election on, the periodic sweep runs only on the replica that holds the `accounts/hot-account-sweeper` lease ([LEADER-ELECTION.md](LEADER-ELECTION.md)).

### Debits

A debit (withdrawal, transfer or card purchase) only spends the primary balance, under the same rule as always: `Balance < amount` is `account.insufficient_funds`, checked at the expected revision. When the primary falls short and the account is hot, the handler sweeps the shards once and, if the sweep found money pending, tries the debit again, which reloads the primary.

The alternative was a reservation spread across several shards. That needs one operation to coordinate many streams (reserve on each, then confirm or undo), which brings back money in transit and a saga for what should be a plain debit. A merchant account has many credits and few debits (payouts), so keeping every debit on one stream with a rule that's already proven is cheap: a payout can wait for a sweep, and the account can never be overdrawn, because the primary never spends money that hasn't been swept into it yet.

### Reported balance

The balance a hot account reports is the primary plus whatever the shards hold that hasn't been swept yet:

`balance = primary + sum over shards of (shard total - total already swept from it)`

The strongly consistent read (`GET /accounts/{id}/ledger` and the response of every write) reads the primary first and the shards after it. A shard only grows, so a total read later covers everything the primary had already swept, which means no credit is counted twice and none goes missing. `balance-at` runs the same sum over the events up to the instant you ask for.

The read model path (`GET /accounts/{id}`) adds the account projection, which now keeps the total swept per shard (`Swept`), to the `accounts-hot-shards` projection, which keeps each shard's total. The two projections move at their own pace, so for each shard the read takes the larger of the shard total and the swept total. As a result a lagging read can show less than the truth, never more. Hot accounts skip the hot read cache, because their balance depends on two projections.

The statement of a hot account shows `sweep` lines, each with the amount consolidated from one shard, and the accounting journal books each sweep as a deposit (cash against customer deposits). The individual credits live in the shard streams.

### Turning it on per account

No account is hot by default. `HotAccounts:Accounts` lists the accounts and their shard counts (`id=16;id=8`, from 2 to 64), and on startup the service appends `HotAccountEnabled` to the primary and opens any missing shards. From then on the flag lives in the stream, so routing doesn't depend on configuration: dropping the account from the list doesn't make it ordinary again, and changing K changes nothing. Existing accounts and streams are untouched, and an ordinary account replays exactly as before.

| Key | Default | Effect |
|---|---|---|
| `HotAccounts__Accounts` | empty | Hot accounts and their shards, `id=K;id=K` |
| `HotAccounts__SweepIntervalSeconds` | 5 | Background sweep interval; 0 turns it off |
| `HotAccounts__CreditMaxAttempts` | 30 | Attempts for a credit on a shard |
| `HotAccounts__CreditMaxBackoffMs` | 50 | Longest wait between credit attempts |
| `HotAccounts__QueuePerShard` | true | Queue per shard inside the process |

## Conservation: what gets checked

`HotAccounts.ReconcileAsync` recomputes a hot account straight from the raw events and reports a problem when any of these rules breaks:

1. The primary balance, adding each event in order, never goes negative and ends equal to the aggregate's.
2. For each shard, the `ShardSwept` events add up to the swept total the primary keeps, and that total never exceeds what the shard received.
3. The running total in each `AccountShardCredited` matches the sum of the credits up to it.
4. The reported balance equals every external credit and debit (on the primary and on the shards), leaving out sweeps, which only move money inside the account.

These tests prove it:

- `HotAccountTests` (unit, in memory): turning an account hot twice keeps the first K, a K outside 2 to 64 is refused, a repeated sweep moves nothing, a shard that goes backwards is refused, a repeated token is a no-op, the router is stable and covers all K shards, an account with history turns hot without changing its past, a debit larger than the primary sweeps first and never overdraws, and six concurrent sweeps move each credit once. Then the conservation test: 25 rounds, with and without the queue per shard, of 120 credits, each sent twice and some repeating a `reference`, 30 withdrawals and 10 sweeps all at once, while a checker reconciles nonstop. Half of the operations only start after the checker's first sample, so it always looks at the account at least once with work in flight, however fast the rest finishes. Every sample is healthy, the final balance is the opening deposit plus accepted credits minus accepted withdrawals, nothing is left pending after the last sweep, and without the queue the shards see real retries.
- `HotAccountContentionTests` (integration, real EventStoreDB): the before and after measurement, plus conservation with the same shape, 3 rounds with the queue and 3 without, each with 300 credit requests (150 keys sent twice), 20 withdrawals and the background sweep every second. Here too, half of the requests wait for the checker's first sample. At the end each account reconciles cleanly, `ledger` and the read model show the expected balance, and the journal's `/admin/reconciliation` is healthy and balanced.

## When the event store doesn't confirm a write

This section explains what happens when EventStoreDB writes an event but the answer doesn't reach the service in time, and what a client does when it gets `store.outcome_unknown` or `store.unavailable`.

### The CI incident of 2026-12-15

On that day, `HotAccountContentionTests.Money_is_conserved_on_a_hot_account_under_concurrent_credits_payouts_retries_and_sweeps` failed with a reported balance of 675.15 against an expected 668.32. The 6.83 gap is a single credit, index 105 of the `new Random(2)` sequence: it was committed to the shard stream, yet both copies of the request, sent with the same `Idempotency-Key`, got something other than a 200, one a 500 and the other a 409 `idempotency.in_progress`. Because the test only adds up what was accepted, a balance that was actually right looked higher than expected.

Here's the mechanism. With EventStoreDB saturated, the append does get committed on the server, but the gRPC client receives an `RpcException` with `DeadlineExceeded`, since the default deadline is 10 s. `EventStoreDbEventStore` only translated `WrongExpectedVersionException`, `AggregateExecutor` only retried `ConcurrencyException`, and `IdempotentCommandHandler` released the key and rethrew, which became a 500. Meanwhile the twin copy had already received a 409, because the key was still reserved. Withdrawals went down the same path, so a payout that was debited could also answer 500. Nothing was applied twice, because a shard ignores a repeated token and a keyed debit ignores the event id derived from its key.

The defect was reproduced locally with a throwaway EventStoreDB 24.10, configured like the one in `infra/docker-compose.yml` and capped at 0.25 CPU (`docker update --cpus 0.25`). The diagnostic test found committed but unconfirmed credits in both capped runs, and none in the uncapped ones.

### Reload and decide again

`EventStoreDbEventStore` now throws `AppendOutcomeUnknownException` when an append fails, the caller didn't cancel the request itself, and the gRPC failure is one of these: `DeadlineExceeded`, `Unavailable`, `Cancelled`, or `Internal` caused by a keepalive ping the server stopped answering (the detail mentions `KeepAlive` or "didn't respond to a ping") or by a connection that broke in the middle of the call (with an `HttpRequestException` or `IOException` underneath). In every one of them the request may already have reached the server, so the outcome is just as unknown as after a missed deadline. The keepalive `Internal` and the `Cancelled` case came out of the throttled EventStoreDB repro: when the store froze for minutes, the gRPC client failed that way rather than with `DeadlineExceeded`, and the request turned into a 500. Any other `Internal` is an error the server reported, not silence, so it keeps its original exception, and a call the caller cancelled itself stays a cancellation. The predicate lives in `StoreFaults.LeavesOutcomeUnknown`, and the test names in `StoreFaultsTests` spell out each case.

A read that fails the same way becomes `StoreUnavailableException`, with the code `store.unavailable`. It lives in `Lab.SharedKernel` next to `StoreOutcomeUnknownException`, so `Lab.Web` can recognize both without depending on event sourcing. A read changes nothing, which is why this exception says nothing about a write. The in-memory store has no such ambiguity, because its append runs under a lock and either completes or fails as a whole, so it throws neither.

`AggregateExecutor` takes an optional `UnknownOutcomeBudget` on `ConcurrencyRetry`, turned on with `Resolving(...)` or the `ConcurrencyRetry.Keyed` shortcut. With it, an unknown outcome makes the executor reload the aggregate, decide again and save, and the extra attempt is counted in `lab.aggregate.outcome_unknown_retries`. That gives you an exactly-once effect only when two conditions hold. First, the append used a concrete expected revision, which is always the case here: the executor only saves an aggregate it managed to load, so the revision is `At(n)` and at most one append of `n` gets in, whether it's the late original or the new attempt. Second, the decision finds its own committed effect and raises nothing. Without a budget, the default policy behaves as before and the exception reaches the caller.

### A budget of its own for unknown outcomes

Unknown outcomes don't spend the conflict attempts. The policy's `MaxAttempts` now counts revision conflicts only, so a shard credit keeps its 30 attempts for races, and unknown outcomes get a separate, small budget, because the store that just missed a deadline is already overloaded. These are the defaults in `UnknownOutcomeBudget.Default`:

| Field | Default | What it bounds |
|---|---|---|
| `MaxRedecides` | 2 | How many times one execution reloads and decides again after an unknown outcome |
| `MinBackoff` and `MaxBackoff` | 100 ms and 1,000 ms | A random wait before each new decision. It always applies, whatever the conflict policy's `MaxBackoff` says, which is zero in `ConcurrencyRetry.Default` |
| `ElapsedCap` | 8 s | No new decision starts after this much time, counted from the execution's first unknown outcome |

The cap counts from the first unknown outcome rather than from the start of the execution, because that outcome only arrives once the gRPC client deadline has already run out, 10 s by default. The first version of the budget counted from the start with a 5 s cap, and the throttled EventStoreDB repro showed what that does: no unknown outcome arrived before 6 s, so no new decision ever started, and credits that were already committed went back to being answered with 503. The test `An_unknown_outcome_that_arrives_after_a_full_client_deadline_is_still_redecided_once_and_succeeds` pins this down with a clock that moves 10 s during the append. The cap is there because of `MongoIdempotencyStore`, which hands the key to a twin request after 30 s (`StaleAfter`). In the common case the first unknown outcome arrives at about 10 s, the new decision starts within 1 s, and its reload and append finish well before 30 s. The cap is not an absolute bound on the request: a new decision whose reload and append also use up the deadline can go past 30 s, and a request that chains executions (the debit with its on-demand sweep, the hot deposit with its shard credit) adds up the time of each (INFERRED, not measured). If the twin takes over the key in that case, the money stays safe through the shard token, the ids derived from the key and the `At(n)` revision, and one of the two answers can be a 503. Once the budget is spent, the unknown outcome goes up and becomes a 503. Tests swap the budget through DI for one with no wait, and elapsed time comes from the budget's `Clock`, which tests replace with a clock that moves forward on its own, so nothing sleeps.

### After an unknown outcome, never a 409

Once any attempt of an execution ended with an unknown outcome, that execution never answers `aggregate.concurrency`. The dangerous case is the late landing: the next attempt reloads before the original shows up, decides again, and loses the race to its own original, which lands just before it. If that happens with conflict attempts left, the next reload finds the effect and the execution succeeds exactly once. If it happens on the last attempt, the executor rethrows the unknown outcome it kept, which becomes a 503 `store.outcome_unknown`, instead of a 409 that a client could read as "not applied" and retry with a new key. A reload the store doesn't answer after an unknown outcome also rethrows the write's unknown outcome rather than the read's `store.unavailable`, because the write may have landed. For the same reason, when the write finishes and the read that builds the response (`AccountEndpoints.RespondAsync`) goes unanswered, the request answers `store.outcome_unknown` rather than `store.unavailable`: the money is already in and the idempotency record is already kept, so the repeat with the same key replays the stored result. The throttled repro found this path during a freeze, with 10 `store.unavailable` answers for writes that had landed.

| Command | Budget | Why the decision never applies twice |
|---|---|---|
| Credit on a hot account shard | yes, always | `AccountShard.Credit` does nothing when the token is already on the shard |
| Keyed deposit on an ordinary account | yes | `Account.Deposit` does nothing for a repeated `reference` or for the event id derived from the key |
| Withdrawal, card purchase and transfer out | yes | `CheckDebit` recognizes the `reference` or the derived id before it looks at the balance, so the repeat goes through even if the balance has dropped since |
| Turning an account hot | yes | `EnableHot` on an account that's already hot does nothing |
| Sweep | yes | Each shard's watermark makes the second decision move nothing the first one already moved |

A shard credit resolves an unknown outcome whatever `HotAccounts:CreditMaxAttempts` is set to, because its token makes it safe under any policy.

### The on-demand sweep

The first version left the sweep out, because the new decision reports zero as the amount moved when the money already landed under a lost answer. `DebitAsync` only retried the debit when the amount moved was above zero, so it would have answered insufficient funds, and that business error would have been stored under the key. The repro showed what leaving it out cost: on the throttled store, a single `DeadlineExceeded` on the on-demand sweep turned a withdrawal into a 503 right away.

Now the sweep uses the same budget, and `DebitAsync` no longer trusts the amount moved. It retries the debit whenever the sweep found money pending and succeeded, and the second debit reloads the primary, so it only spends what is really there. `SweepAsync` still returns only what the call itself knows it moved, which keeps the sum in `A_sweep_repeated_or_raced_moves_each_credit_exactly_once` exact, and that test didn't change. After a lost answer that amount is zero, and the `lab.accounts.hot_sweeps` metric doesn't count that sweep.

### The 503 contract

Whatever still escapes, whether through a command without a budget, a budget that ran out or a read the store didn't answer, no longer turns into a 500. `StoreOutcomeUnknownHandler`, in `Lab.Web`, answers 503 with `Retry-After` and the same problem+json as the other 503s, with `retryAfterSeconds` in the body. The title tells you what happened:

| Title | When | What the client does |
|---|---|---|
| `store.outcome_unknown` | The event store didn't confirm a write in time, so it may or may not have landed | Repeat the same request, with the same `Idempotency-Key`, after `Retry-After`. Never switch keys, because a new key is a different operation and can move the money again |
| `store.unavailable` | The event store didn't answer a read in time and the request stopped before it finished | Try again after `Retry-After`, with the same `Idempotency-Key` if the request had one. The detail says nothing about a write |

Since `IdempotentCommandHandler` releases the key when the exception passes through it, the repeat runs again. The promise that it finds a write that landed, never applies it twice and answers with the result only shows up where the code and the tests back it: deposit, withdrawal and card purchase in Accounts, marked with `SettlesUnknownOutcomeOnRepeat()`. On those endpoints, both the problem detail and the OpenAPI description of the 503 say so. Other keyed writes, such as the ledger, orders and transfers, weren't checked this way, so their generic text says the write may or may not have landed and asks you to check the resource before you send a new request for the same intent.

These tests prove it:

- `AppendOutcomeUnknownTests` in `Lab.BuildingBlocks.Tests`: an append that was committed but never answered ends in success with the event there once; under the default policy the exception goes up; a late landing that uses up the last conflict attempt goes up as an unknown outcome with a single effect, and the repeat succeeds with no second effect; with attempts left, the next reload finds the effect; the budget stops after `MaxRedecides` and once `ElapsedCap` has passed; unknown outcomes leave the conflict attempts alone; an unanswered reload after an unknown outcome goes up as an unknown write; and the wait stays between 100 ms and 1,000 ms.
- `StoreFaultsTests` in `Lab.BuildingBlocks.Tests`: the predicate for each gRPC status, the keepalive `Internal` with both real messages from the repro, the broken-connection `Internal`, other `Internal` errors, `Cancelled` with and without a cancelled caller token, and a read that becomes `store.unavailable`.
- `AppendOutcomeUnknownTests` in `Lab.Accounts.Tests`: a 6.83 credit on a hot account, a keyed withdrawal and a keyed deposit on an ordinary account, each with its first append committed and unanswered, end in success, reconciliation stays healthy and the event exists once. A sweep whose answer is lost moves the money exactly once, and a withdrawal of 12 that needed that sweep debits once instead of answering insufficient funds.
- `StoreOutcomeUnknownHttpTests` in `Lab.Accounts.IntegrationTests`, in memory with no infrastructure: a deposit whose append lands but whose reload fails answers 503 `store.outcome_unknown` with the strong detail, and the repeat with the same key answers 200 with a single deposit; a deposit whose first read fails answers 503 `store.unavailable` with a detail that says nothing about a write; a deposit that lands but whose response read fails answers 503 `store.outcome_unknown`, and the repeat replays the stored result with a single deposit; and only the checked writes promise in the OpenAPI document that the repeat never applies twice.

## Before and after

The same test ran four times after the change, with K = 16, against the same EventStoreDB. The first run, with the machine least busy (load average around 25), looked like this:

| Mode | N | Accepted | 409 | Retries | Accepted throughput | p50 | p95 |
|---|---|---|---|---|---|---|---|
| ordinary | 200 | 10 | 190 | 778 | 11.4/s | 704 ms | 833 ms |
| ordinary | 1000 | 25 | 975 | 3,962 | 10.4/s | 2.3 s | 2.4 s |
| hot, shards only (5 attempts, no queue) | 200 | 147 | 53 | 545 | 210.6/s | 533 ms | 691 ms |
| hot, shards only (5 attempts, no queue) | 1000 | 271 | 729 | 3,520 | 85.0/s | 2.5 s | 3.2 s |
| hot, default (queue per shard, retry with backoff) | 200 | 200 | 0 | 0 | 282.3/s | 338 ms | 661 ms |
| hot, default (queue per shard, retry with backoff) | 1000 | 1000 | 0 | 0 | 266.0/s | 1.6 s | 3.6 s |

Across the four runs, with 1000 credits:

| Mode | Accepted | Accepted throughput | p95 |
|---|---|---|---|
| ordinary | 14 to 25 | 0.6 to 10.4/s | 2.4 to 23.3 s |
| hot, shards only | 151 to 321 | 7.9 to 85.0/s | 3.2 to 17.3 s |
| hot, default | 1000 in three runs, 985 in one | 35.4 to 266.0/s | 3.6 to 27.5 s |

How to read the numbers:

- Splitting into 16 shards on its own already gets 10 to 20 times more credits in on the client's first try, but with 1000 at once there are still about 60 per shard racing, and most of them run out of attempts.
- The queue per shard removes the race inside the process: no 409s and almost no retries. Within the same run, the hot account's accepted throughput was 25 to 64 times the ordinary account's.
- p95 did not get better. On the ordinary account it measures how long a client waits for its 409; on the hot one, how long it waits for the credit to land, and with 1000 at once that's queueing: every response reads the primary and the newest event of each of the 16 shards, so the read cost grows with K. In an earlier measurement, when each response loaded every shard in full, 64 shards were slower than 16.
- In the run where only 985 got in, the machine's load average was close to 60 and the other 15 responses were neither 200 nor 409. Every mode had responses like that in that run, and the cause wasn't investigated at the time. The balance and the reconciliation still matched what was accepted. The incident in "When the event store doesn't confirm a write" produces exactly that symptom, but nobody confirmed it was the cause in that run.

The machine was busy with other work the whole time (load average between 20 and 60), and the same run varied a lot from one execution to the next, so compare rows from the same run rather than across runs. By default the test only runs 200 credits to keep the suite light; for both sizes, run `HOT_ACCOUNT_CREDITS=200,1000 dotnet test tests/Integration/Lab.Accounts.IntegrationTests --filter HotAccountContention --logger "console;verbosity=detailed"`.

## What this doesn't prove

- The numbers come from one machine, one EventStoreDB node, and a client in the same process as the service, with no controlled repetition. They are not production capacity.
- The queue per shard works inside one process. With several replicas, credits from different replicas collide on a shard again. The test without the queue simulates that in one process, but no real replicas were run and nothing was measured with them.
- The contract didn't change: there's no endpoint to flag an account as hot, only configuration, and no endpoint for the hot account reconciliation, which exists only as an application service the tests call.
- The SSE stream of a hot account fires when the primary changes (a debit or a sweep), not on every shard credit.
- The journal and the statement record the sweep rather than each credit, so between two sweeps the journal trails the reported balance.
- A hot account never turns ordinary again, and K never changes once set.
- An older build can't read the new event types, so the services have to run this version before any account is turned hot; there is no way back to a build without these readers once hot events exist.
- How many shards are enough, and the right sweep interval, weren't studied beyond 16 and 64 shards.
- The repro against EventStoreDB capped at 0.25 CPU ran three times. With the first version (no cap), no committed credit went without a 200. With the second (a 5 s cap counted from the start), no new decision ever started and 52 committed credits came back as 503. With the third (an 8 s cap counted from the first unknown outcome, the current code), 56 new decisions ended in a save, no committed credit came back as `store.outcome_unknown` while the store was answering, and `HotAccountContentionTests` passed 5 of 5 in both runs without a freeze. The failures left came from freezes of the emulated store (Rosetta at 0.25 CPU), which stopped answering for minutes. With a 10 s deadline and an 8 s cap, a second append that also runs out of time is already past the cap, so in practice the `MaxRedecides` of 2 acts as 1 for outcomes that come from a missed deadline (INFERRED from the spans: every one recorded a single new decision). The unit tests simulate the lost answer and the late landing with in-memory stores. No test makes the gRPC client throw a real `RpcException`. The `StoreFaults` predicate is tested directly with the real messages from the repro, and its link to `AppendToStreamAsync` was checked by reading the code and the repro's stack trace.
- The 5 s budget stays under the 30 s `StaleAfter` with the gRPC client's default deadline of 10 s. A longer configured deadline can go past 30 s, and then the twin request takes over the key and runs alongside, which doesn't duplicate money (token, derived id and expected revision) but doubles the load.
- The request log (`LabLogging.Completed`) still records a 500 for a request that threw, even when the client gets a 503, because the logging middleware sits inside `UseExceptionHandler`.
- `Unavailable` counts as an unknown outcome even when the request never left the client. That only costs one extra reload, since the new decision writes the missing effect.
