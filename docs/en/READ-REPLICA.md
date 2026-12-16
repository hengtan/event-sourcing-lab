# Read replica and read-your-writes in the ledger

Portuguese original: [../REPLICA-DE-LEITURA.md](../REPLICA-DE-LEITURA.md)

This page shows you how the ledger sends wallet balance and statement reads to a Postgres replica without a client ever losing sight of its own write. You'll see how to turn the replica on, the token a write hands back, what happens when the replica is behind, how the lag is measured, and how all of it compares with the `X-Min-Revision` the lab already uses on the Mongo read model. It ends with the tests that prove each part and what is still unproven.

## The problem a replica brings

A streaming replica receives the primary's WAL and replays it a few milliseconds later, and sometimes much later. It takes read load off the primary, but it opens a window in which a client that just wrote reads from the replica and can't find its own write: the balance jumps back to the old value and the entry disappears from the statement. In a money app that is about the worst thing a user can see, because they assume the deposit failed and try again.

The lab closes that window with a position token. The write returns the WAL position the primary had reached after the commit, and a read that carries that token is served by the replica only once the replica has replayed that far. If the replica doesn't get there in time, the read goes to the primary instead.

## The path we picked

The replica serves exactly two Ledger routes, both reading the book in Postgres:

- `GET /wallets/{customer}/{currency}`, the wallet's available, held and deposited balances;
- `GET /wallets/{customer}/{currency}/statement`, the wallet statement with its journals and balance.

Everything else stays on the primary: every posting, the body of every write response, the trial balance (`GET /ledger/trial-balance`), the ops queue, and the deposit, card, payout and fund hold reads, which come from EventStoreDB anyway. The code lives in `src/Services/Ledger/Lab.Ledger.Application/ReplicaReads.cs` (the routing decision), `src/Services/Ledger/Lab.Ledger.Infrastructure/PostgresReplica.cs` (WAL positions and metrics) and `src/Services/Ledger/Lab.Ledger.Api/ReplicaReadEndpoints.cs` (the headers).

## Turning it on

In Compose the replica lives in the `replica` profile, and you start it with:

```bash
make up-ledger
make up-replica
```

`scripts/replica-up.sh` appends `host replication all all scram-sha-256` to the primary's `pg_hba.conf`, reloads the configuration and only then starts `postgres-replica`, which clones the primary with `pg_basebackup -R -X stream` and keeps following its WAL. The `pg_hba.conf` change is made on the existing volume, so your data and the rest of the stack stay as they were. The replica listens on `127.0.0.1:5433` (`POSTGRES_REPLICA_PORT`), and the script finishes by printing `pg_stat_replication`, which should show the `streaming` state and the lag in bytes.

The Ledger reads from the replica only when it gets the replica's connection string. In `.env`:

```bash
LEDGER_REPLICA_CONNECTION_STRING=Host=postgres-replica;Port=5432;Username=lab;Password=lab;Database=ledger
```

Without that variable nothing changes: reads stay on the primary and no new header shows up. The other settings have defaults you will rarely touch:

| Key | Default | What it does |
|---|---|---|
| `Postgres:ReplicaConnectionString` | empty | Turns the replica on |
| `Postgres:ReplicaMaxWaitMilliseconds` | 500 | How long a read with a token waits for the replica before it goes to the primary |
| `Postgres:ReplicaPollMilliseconds` | 10 | How often the replica's replay position is checked while waiting |
| `Postgres:ReplicaLagSampleSeconds` | 5 | How often the lag behind the metric is sampled |

The replica and cells (`Ledger:Cells`) don't work together yet. Each cell would need its own replica, so the service refuses to start with both configured rather than read a tenant from a replica that doesn't match its cell.

## The token

With the replica on, every successful write on the Ledger's wallet, deposit, card, payout, fund hold and ops routes answers with an `X-Commit-Position` header, such as `0/3000148`. The value comes from `pg_current_wal_lsn()` on the primary, read after the commit has already happened, so it sits at or past the commit record. In other words, a replica that has replayed up to that position already shows the write, and maybe a few later ones too, which does no harm. If reading the position fails, the write still stands, because it is already committed, and the response simply comes back without the header.

You send the token back in `X-Min-Position`, and the response tells you where it was served from in two headers:

```http
GET /wallets/{customer}/GBP/statement
X-Min-Position: 0/3000148

200 OK
X-Read-Source: replica
X-Read-Reason: caught_up
```

| `X-Read-Source` | `X-Read-Reason` | When |
|---|---|---|
| `replica` | `unpinned` | The read sent no token and accepts the replica's lag |
| `replica` | `caught_up` | The replica had already replayed up to the token, or got there within the wait |
| `primary` | `replica_behind` | The replica did not reach the token within `ReplicaMaxWaitMilliseconds`, including when it had already answered behind and the next check did not finish within what was left of the wait |
| `primary` | `replica_unavailable` | The replica failed to report its position, did not answer the first check within the wait, or failed during the read itself |
| `primary` | `replica_not_replaying` | The replica connection points at a database that is not in recovery, such as a promoted replica |

A replica that already answered behind and whose next check uses up the rest of the wait is still `replica_behind`. The last check only gets what is left of the wait, sometimes a few milliseconds, and on a slow runner it times out without the replica having gone away. That used to become `replica_unavailable`, and the main branch CI caught the difference in `ReadReplicaTests` on 2026-12-15. The test `A_replica_that_answered_behind_and_runs_out_the_wait_on_a_later_check_is_behind_not_unavailable` reproduces the case without depending on machine timing.

An `X-Min-Position` that isn't a WAL position, or that is sent more than once, gets a 400 `read.invalid_min_position`. A token for a position the primary hasn't even reached, whether made up or taken from another database, costs the full wait and ends on the primary, so it can never make a read lie.

Reads without a token use the replica too. A client that sends none accepts seeing the book a few milliseconds behind, which is fine for someone who opens the app without having just written anything. A client that just wrote sends the token.

## Why fall back to the primary, and how this compares with X-Min-Revision

The lab already had read-your-writes in the accounts service. There, `GET /accounts/{id}` and `GET /accounts/{id}/statement` accept `X-Min-Revision`, which is the revision of the account's stream in EventStoreDB. The read waits for the Mongo projection to reach that revision by listening to the change notification the projection already publishes, so nothing polls, for up to `ReadYourWrites:MaxWaitMilliseconds` (1 s). If the projection doesn't get there, the answer is a 409 `projection.behind` with `Retry-After`, and a client that needs the value right away reads `/accounts/{id}/ledger`, which folds the stream's events ([CONSISTENCY-PER-OPERATION.md](CONSISTENCY-PER-OPERATION.md)).

Both solve the same problem with the same idea, a causal token that the write hands out and the read demands, but they make three different choices.

The first is the token's scope. An Accounts revision belongs to a single stream, so it says "account X has reached version N" and knows nothing about any other account. A WAL position is global to the database: it covers every write committed before it, on any wallet. That means a client can keep just the last token it received and send it on any read, even for another wallet, because positions only ever grow.

The second is what to do when the copy is behind. In Accounts there is no "correct" Mongo to divert to, since the source of truth is a different structure, the event stream, and building the answer from it is a different piece of work. So the choice there was to refuse with a 409 and let the client decide. In the Ledger, the primary has exactly the same tables as the replica, and the same query runs on it unchanged. Falling back to the primary therefore costs only the read the replica should have absorbed, and the client always gets the right answer.

The third is how the wait follows the copy. The Accounts projection announces when it changes, and the wait reacts to that. A Postgres replica announces nothing, so the router checks `pg_last_wal_replay_lsn()` every `ReplicaPollMilliseconds` until it reaches the token or runs out of time.

The two tokens are independent. A Ledger `X-Commit-Position` says nothing about the Mongo projection, and an `X-Min-Revision` says nothing about the Postgres replica. A client that writes to both services keeps both.

Falling back to the primary has a cost worth spelling out: when the replica falls far behind, every read with a token heads back to the primary at once, which may be exactly when the primary is busiest. The `lab.ledger.replica.reads` counter with `reason=replica_behind` is there so you can see that happening.

## How lag is measured

`PostgresWalPositions.LagAsync` compares the primary's current position with the replica's replay position and returns the difference in WAL bytes, together with the time since the last replayed transaction (`pg_last_xact_replay_timestamp()`). That second number grows on its own whenever the primary is idle, because there is nothing new to replay, so bytes are the measure that counts. A background service takes this sample every `ReplicaLagSampleSeconds` and publishes it on the `Lab` meter:

| Metric | Kind | What it shows |
|---|---|---|
| `lab.ledger.replica.lag_bytes` | gauge | WAL bytes the replica has not replayed yet; -1 when the replica didn't answer |
| `lab.ledger.replica.reads` | counter | Reads by `source` and `reason` |
| `lab.ledger.replica.wait` | histogram, seconds | How long reads with a token waited before they were routed |

In one run of the integration tests on a laptop, with replay paused, 20 postings left the replica 32,648 bytes behind, and the lag went back to zero once replay resumed. With normal streaming, 30 reads carrying a token, each right after its write, were all served by the replica, with a median of 0.8 ms and a maximum of 1.8 ms to the answer. Those numbers come from a single run, with primary and replica on the same machine, so read them as an order of magnitude and not as a target.

## The tests

The unit tests in `tests/Unit/Lab.Ledger.Tests/ReplicaReadsTests.cs` cover reading and printing a position in Postgres's format and rejecting anything that isn't one. They also prove every routing decision: no token goes to the replica without asking it anything, a replica already past the token serves the read, a replica that catches up during the wait serves it too, a replica stuck behind sends the read to the primary after the bound, and a replica that is down or not in recovery sends it to the primary at once. A replica that hangs instead of refusing the connection can't hold the read past the bound either, because each position check only gets what is left of the wait. The router never gives up before the whole wait, either: a timer may fire a fraction of a millisecond before the clock says the time is up, which made the test of the replica answering behind fail now and then in CI with 149.6 ms against a 150 ms wait, so a timeout is only reported after waiting out what the clock still owes. `A_timer_that_fires_early_still_falls_back_only_after_the_whole_wait` proves it with timers that fire at nine tenths of their due time. Finally, they show that a replica failing during the read is replaced by the primary and that a programming error is not mistaken for an outage.

The integration tests in `tests/Integration/Lab.Ledger.IntegrationTests/ReadReplicaTests.cs` use Testcontainers to start a Postgres 16 primary and a real replica built with `pg_basebackup`, on their own Docker network and random ports (`PostgresReplicaFixture.cs`). To make lag a fact the test controls rather than a race it hopes to win, the test pauses replay on the replica with `pg_wal_replay_pause()`. With that, they prove that:

- without a token, a read right after a write comes from the replica and shows the old balance, while the primary already shows the new one;
- with the token, the read keeps waiting while replay is paused and, once it resumes, is served by the replica with the new balance;
- with the token and the replica stuck past the bound, the read comes from the primary with the new balance;
- with the token and the replica container frozen (`docker pause`), so it neither answers nor refuses, the read comes from the primary with `replica_unavailable` in under 2 s against a 300 ms wait; without the per-check bound, the same read sat for tens of seconds in the driver's timeouts;
- lag in bytes is above zero while replay is paused and drops once it resumes;
- with normal streaming, 30 reads with a token after 30 writes were all served by the replica with the right value;
- over the API, with the whole Ledger in `WebApplicationFactory`, `POST /wallets/fund` returns `X-Commit-Position`, the statement without a token comes from the replica with a zero balance, with the token it comes from the primary while the replica is paused and from the replica once it catches up, and an invalid token gets a 400.

These tests skip themselves when Docker isn't running, and a skipped test doesn't count as a pass.

## What is not proven yet

- Primary and replica only ever ran on the same machine, in the tests and in Compose. No lag was measured over a real network, under load or during a partition, and the numbers on this page come from a single run.
- The replica and cells don't work together, and the service refuses to start with both.
- There is no failover. If the primary goes down, nothing promotes the replica or swaps the connection strings, and a promoted replica is treated as `replica_not_replaying`, which sends reads with a token to the old primary's connection.
- The statement runs two queries, one for the journals and one for the balance, outside a single-snapshot transaction. On the replica, replay can move between them, so the balance may include a journal the list doesn't show yet. That was already true on the primary and is not fixed here.
- The token covers only the book in Postgres. Deposits, cards, payouts and fund holds read from EventStoreDB don't go through the replica and aren't affected by it.
- The OpenAPI contract and the TypeScript client don't advertise `X-Commit-Position`, `X-Min-Position` or the source headers, and neither the BFF nor the console stores or forwards the token. Only the tests call the Ledger with it.
- The replica isn't wired into the public demo or the deployment, and the lag metric has no dashboard or alert.
- The position handed out is the primary's position after the commit, not the commit's exact LSN. That is safe, because it is never before the commit, but it can make a read wait for other clients' writes that landed right after. The effect of that under load was not measured.
- Only the position check honours the bound. A read without a token, or a pinned read already cleared for the replica, runs its balance query straight on the replica, and if the replica hangs at that moment the read waits out Npgsql's timeouts before it falls back to the primary.
- A read without a token never asks whether the replica is still in recovery. If it gets promoted and starts to drift from the primary, those reads keep landing on it, further and further behind, until someone changes the configuration.
- The token assumes `synchronous_commit` is on, which is the default and what the lab runs. With it off, `pg_current_wal_lsn()` can sit before the commit record, and the token would no longer guarantee that you read your own write. That was not tested.
- Alternatives Postgres offers, such as `synchronous_commit = remote_apply` so a commit only returns once the replica has applied it, were not tested or compared.
