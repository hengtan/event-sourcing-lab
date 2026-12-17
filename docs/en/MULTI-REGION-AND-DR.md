# Multi-region and disaster recovery

This page lays out a primary and a secondary region on top of the existing Bicep, how each store would be replicated, the ledger's RPO and RTO targets, the failover runbook, and why money writes are never accepted in both regions at once.

> Nothing here is **deployed or proven**. `deploy/azure/main.bicep` is compiled and linted in CI, but it has never been deployed, and it describes a single region. The RPO and RTO figures are **targets**, not measurements, and no step of the runbook has been rehearsed.

Portuguese original: [../MULTI-REGIAO-E-DR.md](../MULTI-REGIAO-E-DR.md)

## Where we start from

Today's Bicep creates, in one region (the `location` parameter), two Container Apps with internal ingress (Ledger and AgentTools), a Standard Service Bus with one topic per flow, a `Standard_B1ms` PostgreSQL Flexible Server with 14 days of backup, `geoRedundantBackup: 'Disabled'` and `highAvailability: { mode: 'Disabled' }`, plus Key Vault, a managed identity and Log Analytics ([ENTREGA.md](../ENTREGA.md)). There's no EventStoreDB, Mongo or Kafka on Azure: the design points the Ledger at Postgres and leaves the event store choice open.

In Compose every store runs as a single node (`EVENTSTORE_CLUSTER_SIZE: "1"`, one Postgres, a one-member Mongo replica set, Kafka with replication factor 1). In other words, there isn't even high availability inside one region yet.

## The design: primary and secondary

The same `main.bicep` would be deployed twice, once per region, with a new role parameter (`primary` or `secondary`). The primary takes all traffic. The secondary stays up with asynchronous replicas and services at minimum scale, ready to be promoted, and a global entry point (Front Door or Traffic Manager, outside the current Bicep) routes to the active region.

Before another region is worth discussing, the primary has to survive losing a zone. That means moving Postgres to a tier with high availability (Burstable doesn't offer it) and a synchronous standby in another zone, and running EventStoreDB as a three-node cluster across zones. Only then does the in-region RPO reach zero.

| Piece | Inside the primary | Toward the secondary | What a failover loses |
|---|---|---|---|
| Postgres (ledger, sagas, outbox, inbox, checkout) | High availability with a synchronous standby in another zone | Asynchronous cross-region read replica, promoted on failover; geo-redundant backup on | Transactions from the last few seconds that hadn't replicated yet |
| EventStoreDB (account streams and ledger aggregates) | Three-node cluster with quorum | Asynchronous copy: a read-only node in the secondary or a copy fed by a `$all` subscription | Events that hadn't replicated yet; promoting means starting a cluster from that copy, and that step needs a rehearsal |
| Mongo (projections, the feed, export jobs) | Three-member replica set | Optional: a priority 0 member in the secondary, only to shorten RTO | Projections rebuild from the streams (`POST /admin/projections/{name}/rebuild`); pending export jobs are lost and the customer asks again |
| Kafka or Service Bus | Replication factor 3 on Kafka | MirrorMaker 2 for Kafka; on Azure, Service Bus geo-recovery needs the Premium tier | Messages that weren't mirrored; the outbox in Postgres republishes them, and each consumer's inbox drops the duplicates |
| Redis (hot cache, per-tenant quota, BFF sessions) | One instance per region | Nothing: it starts cold | The cache refills from Mongo, the quota fails open, and BFF sessions are gone, so users sign in again |
| Object storage (exports) | One bucket | Bucket replication, or none, since the file can be built again | Pre-signed links that were still valid |

## Ledger RPO and RTO targets

| Scenario | RPO (target) | RTO (target) | Why |
|---|---|---|---|
| Losing a node or a zone | Zero | Up to 2 minutes | Synchronous standby in Postgres and quorum in EventStoreDB, with automatic failover |
| Losing the primary region | Up to 60 seconds | Up to 30 minutes | Asynchronous replication between regions and a manual runbook that checks the money before writes reopen |

The non-functional requirements ([requisitos.md](../../docs-site/translations/en/requisitos.md)) target zero RPO for the ledger and the events and an RTO under 1 hour. This design meets both when a node or a zone is lost, and it meets the RTO when the region is lost. Zero RPO across regions, on the other hand, would mean confirming every write in both regions before answering, which puts a cross-region round trip on every debit, so this design accepts up to 60 seconds in that scenario and records the exception here.

A cross-region RPO above zero means a posting the customer saw confirmed may not exist in the secondary. Reconciliation with the bank (`POST /ops/reconciliations`) and the unique reference per tenant are what let you find that posting later and put it back without duplicating it.

## The lab's own risk: two stores replicating at different speeds

The ledger posts the journal to Postgres before it appends the aggregate event to EventStoreDB, precisely so that a crash in between leaves money without an event, never an event without money ([LEDGER.md](LEDGER.md)). That order only holds inside one region, though. In the secondary each store gets as far as its own replica got, and if EventStoreDB is ahead of Postgres you can end up with an event whose journal never arrived, which is exactly the defect the order is there to prevent.

That's why the runbook compares the two before reopening writes, and the tool for it is the ledger's internal reconciliation (`make reconcile-internal`, described in [LEDGER.md](LEDGER.md#internal-reconciliation-between-the-book-and-the-streams)). It classifies each difference as `JournalWithoutEvent`, `EventWithoutJournal`, `AmountMismatch` or `StateMismatch`. A journal without its event whose step has an adoption rule is recorded from the book, while an event without its journal, which is exactly what an EventStoreDB running ahead leaves, is never put back automatically: it becomes an ops item for a person to decide, because inventing the journal from the event would move money nobody approved. The same care applies between the sagas in Postgres and the account streams, but the problem is smaller there: a resumed saga repeats its step with the same idempotency key, and Accounts never moves the money twice.

## Failover runbook

1. Declare the incident and freeze money writes at the global entry point, answering 503 with `Retry-After`. Clients retry later with the same `Idempotency-Key`.
2. Make sure the primary is really down, so two regions never accept writes at once. If in doubt, fence the primary (pull its route and revoke its access to the data) before going on.
3. Promote the Postgres replica in the secondary and start the EventStoreDB cluster from the replicated copy.
4. Run `make reconcile-internal` in the secondary and only go on once it exits with 0, or once every ops item it opened (above all the events without a journal) has an owner and a decision.
5. Check the money per cell: each currency's trial balance must come to zero, just as `cells checksum` already checks during a move between cells ([MULTITENANCY.md](MULTITENANCY.md)).
6. Rebuild the Mongo projections from the streams and wait for the lag to reach zero.
7. Start the outbox relay and the consumers in the secondary. Whatever had already been published goes out again and the inbox drops it.
8. Reopen writes, first for a test tenant and then for everyone, and run the bank reconciliation for the incident window.
9. Afterwards, rebuild the old primary as a secondary, and never reuse its data without comparing it first.

## Why not active-active for money

Active-active here means both regions accepting debits on the same account. The lab protects the balance with an expected revision on the stream and a balance check inside the ledger transaction, and both are a compare-and-set on a single leader. With one leader per region and asynchronous replication between them, each region would accept a withdrawal against the same balance, and the conflict would only show up once replication merged the two histories, with the account already negative and the money already gone.

Types that converge on their own (CRDTs) don't help, because "the balance never goes negative" depends on a global order between debits. That leaves two honest options:

- Consensus across regions, with a database that replicates synchronously across three regions. It works, but every write pays a cross-region round trip.
- Active-active by tenant: each tenant has a home region and only writes there, while the other region serves other tenants. The ledger already has the missing piece for this, the tenant to cell map in the catalog, which could gain a region. Both regions do real work, and every account still has exactly one writer.

## What this page doesn't prove

- Nothing has been deployed. The Bicep has no second region, no high availability, no replica and no geo-redundant backup.
- None of the targets were measured. No failover was rehearsed, and promoting EventStoreDB from a replica wasn't tested.
- The internal reconciliation exists and is proven against real EventStoreDB and Postgres in a single region, with an injected crash and a hand-made corpus ([LEDGER.md](LEDGER.md#what-is-proven)). It has never run after a real restore or failover, with Postgres behind EventStoreDB, and how long it takes over the whole history hasn't been measured, so it isn't part of the RTO yet.
