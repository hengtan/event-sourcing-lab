# Concepts

<img src="../assets/icons/event.svg" width="56" align="right" alt="">

This page collects everything Renato Augusto's two videos teach, organized for study, with the approximate timestamp of each part so you can jump back to the video. Whatever the videos do **not** cover is in the last section, so we don't pretend to know it.

- Video A: Event Sourcing, learn to build systems that go beyond CRUD (34 min)
- Video B: Orchestration and Choreography of microservices, complete guide (30 min)

## Part 1. Event Sourcing (Video A)

### Why it exists
- CRUD does an INSERT and then an UPDATE. Each update overwrites the previous state, so you only know the current state, never how it got there (4:28).
- The core idea: never overwrite, always append. "There is no balance, the balance is just the reflection of a timeline" (8:07).
- A history table with a FK works day to day, but under high read and write volume it turns into joins and aggregations, and the database becomes the bottleneck. Indexes, which would help reads, get in the way of writes (5:41 to 7:00).
- Use cases: bank statements, price history (a PS5 going from R$ 2,000 to R$ 4,000 in two years), order tracking.

### The 5 elements
1. Immutable events
2. Snapshots
3. Projections
4. CQRS
5. A dedicated database for events (event store)

### Event store
- Market options: EventStoreDB or Kafka (Kafka is not a database, but it persists). The video uses EventStoreDB (11:48).
- Events are JSON, with no tables, and they live in **streams**, one per entity.
- Naming convention: `entity-ID`, for example `account-123` (17:20).
- All of the account's events, even from different rules, live in the same stream: AccountOpened, deposit, withdrawal, Pix, debit card purchase.
- The account ID is a business decision, usually the account number itself.

### Rebuilding state
- To validate a rule (having enough balance before a withdrawal), the service queries the **event store**, which is the source of truth (25:56).
- Reading every event on each request is heavy, though, and that's where the snapshot comes in.

### Snapshot
- A snapshot is a point-in-time picture of the state up to event N, taken at a configurable frequency (every 10, 50, 100, 1000 events) (26:44).
- It stores the stream ID, the number of the last event accounted for and the balance, and nothing else is needed.
- Because events are immutable, the balance up to event 4 never changes.
- To read, you take the latest snapshot and apply the events after it. In the example that's the snapshot (5,650) plus event 5, which means only 2 items read.

### Projection and read model
- A projection is "nothing more than a consumer" (19:23): it listens to the event store and builds a view that's good for reading.
- Read database: MongoDB in the video, but it could be Postgres, MySQL, etc.
- The projection rule lives in the projection code: AccountOpened creates the account with balance 0 and the "account opening" line; each following event recalculates the balance and appends a line to the statement.
- The front end reads only from this database, with no joins or aggregations (22:49).
- There can be several projections over the same events.

### CQRS together with it
- Writes go to the event store (optimized for writing, immutable), and reads come from the read database (optimized for reading).
- "The most genuine implementation of CQRS" (23:56).
- A read to display goes to the read DB, while a read to validate a rule goes to the event store.

### Eventual consistency
- Because you write to one database and read from another, there's a delay between the event and the projection (24:32).
- The video's risk: you have R$ 1,000, make a R$ 1,000 Pix transfer, and the screen still shows the old balance before the projection updates.
- His answer is that the read model only displays, and the event store is what validates the rule.

### Event replay and time travel
- Go back to event zero and redo the timeline to fix a problem, apply a new rule, or create a new projection (30:18).
- For example, a year later the Central Bank prohibits a R$ 2.50 overdraft fee. You reprocess the timeline, find every charge and refund the amount.
- It also serves to fix a bug that produced a wrong withdrawal.

### Canonical example (stream account-123)
| # | Event | Amount | Balance |
|---|--------|-------|-------|
| 0 | AccountOpened | | 0 |
| 1 | MoneyDeposited | + 10,000 | 10,000 |
| 2 | MoneyWithdrawn | - 1,500 | 8,500 |
| 3 | MoneyTransferred (Pix) | - 2,000 | 6,500 |
| 4 | CardPurchaseAuthorized | - 850 | 5,650 |

These are the numbers from the diagram you sent. The video's automatic transcription swaps some values, so we stick with the diagram.

### Money in the code
- The example amounts are in reais. In the code, money is a `Money`: a `long` in minor units (cents) plus the ISO 4217 currency, which says how many places it has (BRL 2, JPY 0).
- Account events store the amount in minor units (`amountMinor`) together with the currency. The command still takes reais as a `decimal` and converts them to `Money`, refusing a fraction of a cent or a mix of currencies, and the old `decimal` events are converted on read by an upcaster. The decision is in [DINHEIRO.md](DINHEIRO.md) and the versioning in [VERSIONAMENTO-DE-EVENTOS.md](VERSIONAMENTO-DE-EVENTOS.md).

## Part 2. Saga (Video B)

### The problem
- In a monolith, checkout runs in a single ACID transaction, and if it fails you roll back. "Either everything happens or nothing happens" (3:24).
- With microservices, checkout touches several databases. If the payment fails, the order and the stock have already been committed, so there's no rollback and you need a **compensating action** (6:03).
- The API Gateway only routes and doesn't coordinate, so a brain is missing.
- Saga is the pattern that brings the system back to a consistent state.

### Compensable, pivot, and retryable (12:18 to 15:53)
| Type | Position | Rule | Example |
|------|---------|-------|---------|
| Compensable | before the pivot | can be undone | Order, Inventory |
| Pivot | the point of no return | once completed, the saga never goes back | Payment |
| Retryable | after the pivot | retries, escalates to manual handling, never undoes | Invoice, Notification |

The reasoning is that once the customer has paid, you don't lose the sale over an invoice or a notification. If the city tax authority is down, you issue the invoice by hand.

### Orchestration (8:08 and 24:49)
- An orchestrator drives the process and issues the compensations.
- Tools mentioned: Temporal (the most used), Cadence, Zeebe, Netflix Conductor, Kestra, AWS Step Functions, Azure Durable Functions, Google Workflows.
- What if the orchestrator goes down? It has its own database, records each completed step and resumes where it left off (16:15). It is a classic question about sagas.
- Advantages: traceability, visibility, complex flows centralized, testability, simpler debugging.
- Disadvantages: **SPOF**, **high coupling** (change a contract and you touch the orchestrator), risk of a **god service**.

### Choreography (17:27 to 29:29)
- There's no brain here: the services talk through a broker (Kafka, RabbitMQ, SQS) and each one knows what to do.
- "A choreographed saga is nothing more than an event-driven architecture" (18:19).
- In the video's flow, Order creates the order and publishes `order created`, which Inventory and Notification consume. Inventory reserves the stock and publishes `stock reserved`, or else `product out of stock`; in that case Order listens, cancels and publishes `order canceled`, and Notification informs the customer.
- Advantages: low technical coupling, low temporal coupling (Inventory offline, the queue accumulates), easy to grow (add antifraud without touching the others), independent teams.
- Disadvantages: the **dual write problem**, an **implicit saga** (requires documentation, a huge diagram), harder debugging and testing.

### Dual write and outbox
Video B only mentions the topic ("I'll talk about it at the end") and points to a separate video about Dual Write. Here the topic is covered in [DUAL-WRITE.md](DUAL-WRITE.md).

## What the videos do NOT cover

A real system needs these points, which came from other sources, so they're part of the lab on purpose.

- Expected revision (optimistic lock) when writing to the stream
- Event versioning and evolution (upcasting)
- Consumer and projection idempotency
- Checkpoint and subscription in the event store
- Projection failure and retry
- Message ordering
- Deleting data (LGPD) in an append-only stream
- Dead letter queue
- Saga timeout
- When NOT to use event sourcing, beyond "a common low-volume app does fine with CRUD"
