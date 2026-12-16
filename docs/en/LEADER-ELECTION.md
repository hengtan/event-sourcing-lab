# Leader election with a lease and a fencing token

This page shows how several Accounts replicas agree on who runs the projections, the hot account sweep and the export worker, and why a former leader that wakes up from a long pause cannot damage the new leader's work. It also covers how to turn election on, which tests prove each guarantee, and what is still unproven.

Portuguese version: [../ELEICAO-DE-LIDER.md](../ELEICAO-DE-LIDER.md).

## The problem

Until now only replica 1 projected, and replica 2 started with `Projections:Run=false` ([GATEWAY.md](GATEWAY.md)). That keeps two replicas from adding up the same monthly spending, but reads stall whenever replica 1 goes down, because nobody takes over. The hot account sweep and the export worker, on the other hand, ran on both replicas with no coordination at all.

A plain lock is not enough on its own. If the leader stalls on a GC pause, a frozen VM or a network that vanishes for a few seconds, its lease expires, another replica takes over, and the old leader wakes up still believing it is in charge. It finishes the write it was in the middle of and moves a checkpoint that already belongs to the new leader. That is why election comes with a fencing token: a number that only grows and that every checkpoint write carries, so storage can refuse anyone who shows up with a lower number than the one it has already seen.

## How it works

Each role has its own lease, stored as a row in the Postgres table `leader_leases`: `accounts/projections`, `accounts/hot-account-sweeper` and `accounts/statement-exports`. Roles can therefore lead from different replicas, so the load does not pile up on one of them.

1. Every replica campaigns for the role through `PostgresLeaseStore.TryAcquireAsync`. It is a single upsert that takes the row only when the current lease has expired and, in the same statement, adds 1 to the token. Because the change of owner and the increment happen together, the token never repeats and never goes back.
2. The winner runs the role's work and renews the lease every `Leadership:RenewSeconds`. A renewal only counts if the same holder still has the same token and the lease has not expired yet.
3. The leader steps down on its own before the lease ends, measured on its own clock from the moment it sent the request, minus a margin of one fifth of the TTL. If a renewal fails with a network error, it keeps going until that deadline and then stops; if the renewal says the lease is gone, it stops right away.
4. When it stops, `LeaderElector` cancels the work, waits for it to finish and releases the lease, so a normal shutdown hands leadership over quickly. Releasing only marks the lease as expired and keeps the token, which means the next term keeps counting from where the last one left off.
5. Lease validity is always judged by `clock_timestamp()` on Postgres, never by a replica's clock, so replicas whose clocks disagree still agree on who holds the lease.

`ProjectionHost` runs the projections inside `LeaderElection.RunAsLeaderAsync`. When it wins a term it keeps the token, starts every projection with that token set in `ProjectionFence` (an ambient value that flows with the async call chain), and when it loses the term it cancels them all and waits for them to stop. A projection whose write the fence refuses stops running on that replica, because that only happens once a newer leader has taken over.

## The fence on the checkpoint

Every checkpoint stores, next to its position, the highest token that ever wrote it. The rule holds in every checkpoint store in Accounts:

| Where | How the fence is checked |
|---|---|
| Mongo (`MongoReadModelStore`, `MongoCheckpointStore`, `MongoTenantEventFeedStore`) | `MongoFencedCheckpoints` runs an upsert filtered by `Fence <= token`. When the stored fence is higher, the upsert tries to insert a second document with the same id, the duplicate key refuses it, and since this happens inside the same transaction as the read-model change, the whole transaction is rolled back. |
| Postgres (`PostgresTenantAnalyticsStore`, `PostgresStatementSearchStore`) | `PostgresCheckpointFence.ClaimAsync` runs first in the transaction. It raises the fence to the token and locks the row, or returns no row because the fence is already higher, in which case the whole transaction is refused. |
| Memory (`InMemoryReadModelStore`, `InMemoryCheckpointStore`) | `InMemoryFences` applies the same rule, which lets you test the host without any infrastructure. |

One detail closes a gap. When the new leader reads the checkpoint to find out where to start, it already claims the fence with its own token. Without that, the old leader could still write between the new leader's read and its first write, and the new leader would apply an event twice even though it is not idempotent, such as the monthly spending sum. Because the claim happens on read, every later write from the old leader is refused.

The reset behind a rebuild goes through the fence as well. In Mongo it first claims the fence, then deletes the documents, and only at the end clears the position while keeping the fence, so an old leader is turned away before it deletes anything, and a failure halfway through never leaves the position cleared with the old documents still in place (which would make the rebuild add everything up again on top of them). A replica that does not run the projections answers `POST /admin/projections/{name}/rebuild` with 409 `projection.not_leader` instead of wiping a read model it would never rebuild, and a leader whose reset the fence refused, because another token already took the projection over, gets the same answer.

A write without a token, which is what you get with election turned off, neither checks nor moves the fence. Existing databases keep working, and a checkpoint written before fencing existed is read as usual and claimed by the first leader.

## Sweep and exports

`HotAccountSweeper` runs its periodic sweep only while it leads `accounts/hot-account-sweeper`. Enabling the hot accounts listed in configuration still runs on every replica, since it is idempotent and guarded by the stream's expected revision. A sweep from an old leader also runs into the expected revision in EventStoreDB, so this role does not need a fence of its own.

`StatementExportWorker` claims and processes jobs only while it leads `accounts/statement-exports`. Each job still has its own lease in Mongo, which already kept two workers from taking the same job at the same time.

## Why a Postgres lease, and not an advisory lock or Redis

A Postgres advisory lock belongs to a session. It has no TTL, it needs a connection pinned for the whole term (which fights with pooling and with PgBouncer in transaction mode), and it gives you no token. Worse, a paused process with its connection still open keeps the lock, so nobody ever takes over. A Redis lease with SET NX and a TTL does expire on its own, but the token would need a separate INCR that is not atomic with ownership, and a Redis that loses writes during a failover can move that counter backwards, which breaks the one guarantee that matters. Postgres is already in the stack, stores the token durably, and does ownership and increment in a single statement using the database's own clock.

## How to turn it on

| Key | Default | Effect |
|---|---|---|
| `Leadership:ConnectionString` | empty | Turns election on, backed by this Postgres. Empty leaves election off, and `Projections:Run` decides as before. |
| `Leadership:TtlSeconds` | 10 | Lease length. It is the worst-case time before a follower takes over after the leader dies without releasing. |
| `Leadership:RenewSeconds` | 3 | Renewal interval. It has to be shorter than the TTL minus the margin, or the service refuses to start. |
| `Leadership:RetrySeconds` | 2 | How often a replica that is not leading campaigns again. |

With election on, both replicas can start with `Projections:Run=true`. The local Compose stack does not do that yet: replica 2 still runs with `Projections:Run=false`, and neither replica gets `Leadership:ConnectionString`.

## What the tests prove

| Guarantee | Test |
|---|---|
| Only one of two candidates leads while the leader keeps renewing, across 16 renewal rounds on a clock that only the test moves, so a busy machine cannot let the lease lapse between two renewals | `Only_one_of_two_electors_leads_while_the_leader_keeps_renewing` (`Lab.BuildingBlocks.Tests`) |
| The token only grows, and an expired lease cannot be renewed | `Lease_store_hands_out_one_lease_at_a_time_and_a_growing_token` (`Lab.BuildingBlocks.Tests`), `Postgres_lease_token_only_grows_and_an_expired_holder_cannot_renew` (`Lab.Accounts.IntegrationTests`) |
| When the leader dies without releasing, it steps down by its own clock before the store can expire its lease, and the follower takes over with a higher token between the end of the lease and one retry later, without both leading at any step of the clock | `Follower_takes_over_within_the_lease_after_the_leader_dies_without_releasing` (memory) and `Follower_takes_the_postgres_lease_within_the_ttl_after_the_leader_dies` (real Postgres) |
| The host projects on the leader only, the follower refuses a rebuild and, once the leader dies, takes over within the same bound and resumes from the checkpoint without duplicating, without both hosts projecting at any step of the clock | `Projection_host_runs_on_the_leader_only_and_the_follower_resumes_after_the_leader_dies` (`Lab.BuildingBlocks.Tests`) |
| A leader paused mid-write loses the lease, the new one takes over, and the old leader's late write, carrying the stale token, is refused without touching the read model | `A_leader_paused_mid_write_loses_the_lease_and_its_late_write_is_fenced_off` (`Lab.BuildingBlocks.Tests`) |
| The fence refuses the old token on real Postgres, and the analytics read model keeps only what the new leader wrote | `A_paused_leader_wakes_up_after_losing_the_lease_and_postgres_refuses_its_analytics_write` (`Lab.Accounts.IntegrationTests`) |
| The fence refuses the old token on real Mongo on the write, the checkpoint, the read and the reset, and a reset under a token keeps the fence | `A_paused_leader_cannot_overwrite_the_new_leaders_mongo_checkpoint_or_its_read_model` (`Lab.Accounts.IntegrationTests`) |
| Just reading the checkpoint is enough for the new leader to turn the old one away, before the new one writes anything, in memory, in Postgres (analytics and statement search) and in Mongo | `A_new_leader_that_only_read_the_checkpoint_already_fences_off_the_old_leader` (`Lab.BuildingBlocks.Tests`), `A_new_leader_that_only_read_the_postgres_checkpoints_already_fences_off_the_old_leader` and `A_new_leader_that_only_read_the_mongo_checkpoint_already_fences_off_the_old_leader` (`Lab.Accounts.IntegrationTests`) |
| A leader whose reset the fence refuses answers as a non-leader and keeps the read model | `A_leader_whose_projection_a_newer_token_claimed_refuses_the_rebuild_and_keeps_the_read_model` (`Lab.BuildingBlocks.Tests`) |
| `Leadership:ConnectionString` turns on one lease per role under the `accounts` scope, and a renewal longer than the lease stops the service from starting | `Leadership_connection_string_turns_election_on_for_every_accounts_role_and_rejects_a_renewal_that_outlives_the_lease` (`Lab.Accounts.IntegrationTests`) |
| A checkpoint written before fencing existed is read and claimed | `Checkpoints_written_before_fencing_existed_are_read_and_claimed` (`Lab.Accounts.IntegrationTests`) |

The in-memory failover tests (`Follower_takes_over_within_the_lease_after_the_leader_dies_without_releasing`, `Projection_host_runs_on_the_leader_only_and_the_follower_resumes_after_the_leader_dies` and `A_leader_paused_mid_write_loses_the_lease_and_its_late_write_is_fenced_off`) run on a clock that only the test moves, shared by both candidates and the lease store. The test advances 10 ms at a time, or up to the next armed timer when that comes sooner, and waits for both candidates and their hosts to settle before it looks. At every step it checks that the two never lead or project at the same time and that whoever leads is still short of its last successful renewal plus the TTL minus the margin. That way a slow machine cannot wake the old leader's step-down timer too late, which is exactly what failed the host test on CI back when it ran on the system clock. Real time only shows up as a hang guard, never in a timing assertion.

The integration tests need Postgres on `localhost:5432`, and the Mongo ones also need a replica set on `localhost:27017`; without them they skip. A replica's "death" is simulated with an `ILeaseStore` that, once killed, can no longer reach the database and never releases the lease, which is exactly what a dead or partitioned process does.

## What is not proven yet

- No test starts two real Accounts processes with election on. Failover was proven with two candidates in the same process, against real Postgres and against the in-memory host, and death is simulated by cutting off access to the lease store rather than killing a process.
- The GC pause is simulated by a projection that stops right before writing and only resumes when the test says so. There was no real runtime pause and no frozen VM.
- The in-memory stores for statement search, the tenant feed and analytics are not fenced, because that state lives in each process and two replicas never share it. Only the Mongo and Postgres stores, plus the generic in-memory read models, check the token.
- The fence protects the checkpoint and the read model, not the side effects a projection fires before it writes. An old leader that wakes up can still publish a message to the broker through `AccountsIntegrationPublisher`, which publishes first and saves the checkpoint afterwards, before its checkpoint write is refused. The message has a stable id and the consumer dedupes it, but no test exercises that duplicate coming from an old leader.
- The Mongo reset is not a transaction. Its order (claim, delete documents, clear the position) avoids the doubled sum after a failure halfway through, but no test kills the process between those steps.
- The rebuild's OpenAPI does not list the 409 `projection.not_leader` on its own yet; it falls under the `default` problem response.
- `StatementExportWorker` does not carry the token down to the job. An old worker that wakes up can still complete a job whose job lease expired and that another worker picked up; the only protection there is still the job lease.
- The hot account sweep relies on EventStoreDB's expected revision to turn away an old leader, and that was not tested with two real leaders sweeping the same account.
- Neither the local Compose stack nor the public demo turns election on, so none of this runs outside the tests yet.
- The in-memory tests prove the failover bound in simulated time with a 0.8 s TTL, and the real Postgres test measures failover in wall-clock time with a 2 s TTL, all on a single machine. There is no measurement with the default 10 s TTL under load or with a distant Postgres.
- If the lease Postgres itself goes down, nobody can renew and every role stops at the end of its TTL. That failure mode is intentional, but there is no test for it.
