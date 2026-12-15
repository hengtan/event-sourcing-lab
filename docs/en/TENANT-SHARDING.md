# Tenant sharding in the ledger

This page shows you how the ledger can spread tenants across several Postgres databases without anyone picking a home for each one by hand, how a large tenant gets a shard of its own, and how a tenant moves to another shard while it keeps writing. At the end you'll find the tests that prove each part and, just as plainly, what is not proven yet.

Portuguese version: [../SHARDING-POR-TENANT.md](../SHARDING-POR-TENANT.md).

## Sharding is not partitioning

The two words often show up together, but they solve different problems. Partitioning splits a table into pieces inside one database, like Postgres `PARTITION BY`: the planner skips partitions a query doesn't touch, vacuum gets lighter, and dropping old data becomes a partition `DROP`. Everything still shares the same CPU, disk, WAL and connection pool, though, so partitioning doesn't raise how much the database can write.

Sharding splits the data across different databases, each with its own resources. Capacity grows by adding databases, and a failure or a heavy lock in one shard doesn't stall the others. The price is that nothing crosses shards for free: there is no transaction, foreign key or `JOIN` between two databases, so the shard key has to be something almost every operation already carries. In the ledger that key is the tenant, because every account has the tenant in its name (`tenant:kind:owner:currency`) and every journal belongs to exactly one tenant.

The ledger already had cells ([LEDGER.md](LEDGER.md)), where the tenant catalog says explicitly which database each tenant lives in. That works well for a few large tenants, but it doesn't scale to thousands of small ones, since someone would have to pick a database for each. Sharding adds an automatic rule for the long tail and keeps the explicit choice for the tenants that need one.

## From tenant to shard

`TenantShardRouter` (`src/Services/Ledger/Lab.Ledger.Infrastructure/TenantShards.cs`) answers, on every call, where a tenant lives right now. It checks the override directory first, and when the tenant has no entry there, the answer comes from the consistent hash ring.

### The consistent hash ring

`ConsistentHashRing` (`src/BuildingBlocks/Lab.Tenancy/ConsistentHashRing.cs`) puts each shard at 160 points on a 64-bit circle, its virtual nodes, and a tenant belongs to the first point at or after its own hash, wrapping around at the end. The hash is the first eight bytes of SHA-256 over the lower-cased tenant id, never `string.GetHashCode()`, which .NET randomizes per process. That's why two replicas, or one replica after a restart, always place a tenant on the same shard.

Virtual nodes are there because a single point per shard leaves arcs of wildly different sizes. In the test with 100,000 tenants and four shards, one point per shard put the worst shard 113.6% away from its fair share, while 160 points per shard kept the worst one within 6.3%.

The win over `hash % n` shows when a shard joins. On the ring, the new shard only takes the tenants on the arcs its points land on, and in the test a fifth shard moved 18.9% of the tenants, all of them to the new shard. With `hash % n`, going from 4 to 5 would change the shard of 80.1% of the tenants, and each of those is a data migration. When a shard leaves the ring, only its own tenants move.

### The override directory

`ITenantShardDirectory` keeps one entry for each tenant that doesn't follow the ring, in the `ledger_shard_directory` table of the control database. An entry holds the shard, the state (`active`, `copying` or `frozen`), the target during a move, and a version. Every change is a compare and set on the version the writer read, which means `UPDATE ... WHERE version = @read`, and the first entry requires that none exists yet. Each accepted change is also appended to `ledger_shard_directory_history`, which is never edited. So two operators, or two migrations, that read the same version can never both win: in the test, out of 20 concurrent writes from the same version, exactly one gets in.

An `active` entry pins a tenant to a shard. That's how a large tenant moves to a dedicated shard that isn't on the ring, so no other tenant lands there by accident, and it's also how a tenant stays put while the ring changes.

### How the router answers

The router implements `ITenantCellResolver`, the same interface cells use, so `CellRoutedJournalStore` is still the only place that talks to the shards. You get the per-shard write bulkhead, per-shard metrics, the fence that refuses a frozen tenant's writes and the retry right after a tenant moves, all without new code.

| Directory entry | Reads go to | Writes |
|---|---|---|
| none | the ring's shard | accepted on the ring's shard |
| `active` | the entry's shard | accepted on the entry's shard |
| `copying` | the source | accepted on the source |
| `frozen` | the source | refused with 503 `ledger.tenant_migrating` |

The router caches nothing: it reads the directory on every call, a primary key lookup in the control database. That costs one extra round trip per operation, but it guarantees a read never lands on a shard the tenant has already left. Cells cache placements for a couple of seconds and live with that staleness because, for writes, the old shard's fence already refuses anything that arrives late. Reads have no fence, so a cache would bring back the chance of reading an old balance.

## Moving a tenant without stopping its writes

The cell migration freezes a tenant for the whole copy. `OnlineTenantMigration` (`src/Services/Ledger/Lab.Ledger.Infrastructure/OnlineTenantMigration.cs`) freezes only at the end, and only for as long as it takes to copy what's left and check the result. Here are the steps:

1. The entry moves to `copying` from the version it read. The tenant keeps reading and writing on the source, and the target gets a fence so nothing writes there from the side.
2. A snapshot copies the tenant's journals in batches, ordered by `seq`, and remembers the highest sequence read. The import keeps each journal's id and skips any journal already there with the same lines, so repeating a batch never duplicates anything.
3. Catch-up rounds copy whatever was booked after the last sequence read, much like following a change stream. They stop once a round copies only a few journals (50 by default) or the round limit runs out.
4. The entry moves to `frozen`, again from the version it read, and the source fence goes up. Raising the fence waits for writes already in flight, because every write holds a shared advisory lock for the tenant and the fence asks for the same lock in exclusive mode.
5. Under the freeze, the tail after the last sequence is copied and then the ids on both sides are compared. A journal on the target that the source lacks aborts the move, and one on the source that the target lacks gets copied.
6. Both shards must produce the same checksum, meaning the same journal and line counts, the same sums per account and currency, balances that match the lines and a zero trial balance. Any difference aborts the move.
7. The switch unfreezes the target, puts a permanent "moved" fence on the source and flips the entry to `active` on the target, once more only from the version it read.

### Why ids are compared under the freeze

The `seq` column is a `bigserial`, and Postgres hands out the number at insert time, not at commit. A transaction that took sequence 10 and committed late can show up after the copy has already read 11, and then no round that asks for "after 11" will ever see it. Comparing ids under the freeze closes that gap, and it isn't a theoretical case: across three runs of the test with four concurrent writers, it recovered 6, 18 and 11 journals that had committed below a sequence already read. A dedicated test holds a transaction open on purpose during the snapshot and checks that its journal still reaches the target.

### Reads during the move

While the entry is `copying` or `frozen`, every read goes to the source, which has everything that was acknowledged. After the switch, every read goes to the target, which already has everything the source had. The order of the switch matters here: the target only accepts writes once the entry has flipped, so no read that starts after a write was acknowledged on the target can still go to the source. The concurrent test checks, on every one of thousands of reads, that the trial balance is zero, that the sum of the wallets never goes down, and that it includes everything acknowledged before the read started.

### How long the tenant stays frozen

On a local Postgres, with about 600 to 2,100 journals and four writers, the freeze lasted between 150 and 180 ms across three runs, and 110 to 165 write attempts got `ledger.tenant_migrating` during that window, all of which succeeded when retried right after. That time includes the id comparison and both checksums, which scan the whole tenant. So the copy under the freeze is small, but the check grows with the size of the tenant.

### When something fails

Any failure before the switch lowers the source fence and puts the entry back to `active` on the source, so the tenant writes where it was before. Copies left on the target stay fenced and unused, and a later attempt reuses them because the import skips what's already there. If the directory entry changed during the copy, the migration stops before freezing anything. If the process dies mid-way, running the migration again picks up from the recorded state: from `copying` it redoes the copy, and from `frozen` it goes straight to the check. Until someone runs it again, a tenant left in `frozen` keeps getting its writes refused.

Resuming from `frozen` also goes through a compare and set: it writes the entry as `frozen` again, from the version it read, before it touches any fence. So if the first run is still alive when a second one resumes, only one of them owns the entry. The run that lost never undoes the other's work: an abort lowers the source fence only after it has put the entry back to `active` on the source from the version that run wrote itself, and a switch that loses its compare and set reads the directory again and sets the fences to match what it says now. When the other run has already moved the tenant to the target, the losing run leaves the fences alone, instead of freezing the shard the tenant now lives on or lifting the fence of the shard it left.

## Hot tenants

A tenant too large to share a shard is what the directory is for: it moves online to a dedicated shard outside the ring, and the other tenants don't notice, because the ring doesn't change. That handles a tenant that weighs on a whole shard, but not a single account hit by a burst of credits. For that case there are hot accounts with sub-balances ([HOT-ACCOUNT.md](HOT-ACCOUNT.md)), since tenant sharding never splits one tenant across two databases.

## Changing the ring

Adding a shard to the ring changes the home of roughly 1/n of the tenants, while their data is still on the old shard. That's why a new ring never goes live directly. `TenantShardRouter.Rebalance` lists the tenants without an override that the new ring would send elsewhere. Each of them first gets an `active` entry on its current shard, then the new ring goes live without moving anyone, and finally each listed tenant migrates online, one at a time. Today only the plan is code; running that sequence is a manual job.

## Cross-shard queries

Every ledger route already receives the tenant, so every query hits a single shard. A platform-wide view, such as the trial balance of every tenant, would have to ask each shard and merge the answers in the application, and each answer would reflect a different instant. For analytics, the way forward is a projection fed by events, like [tenant analytics](TENANT-ANALYTICS.md), not a `JOIN` across databases. The ledger has no cross-shard query yet.

## Why the saga already handles transfers across shards

A transfer is an orchestrated saga ([ARCHITECTURE.md](ARCHITECTURE.md)): debit account A, credit account B and, if the credit fails before the pivot, refund the debit. Each step is a local write to a single aggregate with the idempotency key `sagaId:step`, and the saga state is saved at every step so it can resume where it stopped. The two accounts never take part in the same transaction. So it makes no difference whether A and B live in the same database or in different ones, because the saga trades the atomicity of a distributed transaction for steps that can repeat without a double effect plus an explicit compensation. In the ledger, a journal belongs to one tenant and each tenant lives on one shard, so no journal ever crosses shards.

## What the tests prove

- `tests/Unit/Lab.BuildingBlocks.Tests/ConsistentHashRingTests.cs`:
  - with 160 virtual nodes, none of four shards is more than 10% away from its fair share of 100,000 tenants, and one point per shard is at least three times worse;
  - a fifth shard moves between 15% and 25% of the tenants, all to the new shard, while `hash % n` would move more than 75%;
  - removing a shard moves only its own tenants;
  - placement doesn't depend on shard order or letter case, and the hash of `acme` is pinned to catch any change of algorithm.
- `tests/Unit/Lab.Ledger.Tests/TenantShardRouterTests.cs`: routing by the ring, the override that sends a large tenant to a shard outside the ring, writes accepted on the source while `copying` and refused while `frozen`, the compare and set that refuses a stale version, the rebalance plan, and a router that refuses to start when a ring shard has no database.
- `tests/Integration/Lab.Ledger.IntegrationTests/LedgerShardingTests.cs`, against a real Postgres with two shard databases and one control database:
  - the online move under four concurrent writers and a reader finishes without losing or duplicating a journal, with the set of references on the target equal to the set acknowledged, no write on the source after the freeze, writes going straight to the target after the switch, and every read correct;
  - a journal that commits late, below a sequence already copied, is found by comparing ids;
  - a directory change during the copy stops the move before anything is frozen, and the tenant keeps writing;
  - a target holding a journal the source lacks aborts the move, and the tenant writes on the source again;
  - a large tenant moves to a dedicated shard while everyone else stays on the ring;
  - a move that dies after a copy round, or under the freeze, finishes when it runs again;
  - when a second run resumes and finishes a move while the first is still under the freeze, the first neither freezes the target nor lifts the source fence, both when it finds nothing new and when it aborts because it sees on the target a write made after the switch;
  - out of 20 concurrent directory writes from the same version, only one wins.

## What is not proven yet

- The ring router is not wired into the service configuration or into the `cells` command of the ledger binary. It exists as a library exercised by the tests, and the service still uses the catalog's cells.
- Sharding covers the ledger book, meaning journals, lines, balances and fences, which live together in the shard database. The ops queue, fund hold schedules and the service's event streams stay where they were.
- The shards were tested as databases on one local Postgres server, with no network between them, no replicas and no production load.
- The freeze was measured with up to 2,100 journals. The id comparison and the checksums scan the whole tenant, so the freeze grows with millions of rows, and that has not been measured.
- The router reads the directory on every call. The cost of that extra read per operation has not been measured, and the control directory is a single point with no replica or cache yet.
- Changing the ring is a plan in code, but the sequence of pinning, switching the ring and migrating each tenant is neither automated nor tested end to end.
- A tenant left in `frozen` keeps its writes refused until someone runs the migration again. Nothing raises an alert or resumes it automatically.
- The fences in the shard database do not carry the version of the directory entry. Two simultaneous runs of the same move are covered in the orders the tests set up, but a run that had already read the entry and raises its fence right after the other run finished the switch can still freeze the target, and nothing undoes that on its own.
- There is no cross-shard query, and the claim about the saga rests on its design, since no test runs the transfer saga with accounts in different databases.
