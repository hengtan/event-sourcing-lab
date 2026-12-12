<img src="../../assets/icons/eventstore.svg" width="56" align="right" alt="">

# Architecture

Portuguese original: [../ARQUITETURA.md](../ARQUITETURA.md)

> **In plain words**
>
> - The backend is split into small services (microservices). Each service owns its own data and talks to the others by sending events (messages that say "this happened").
> - Money-related state is stored as a list of events (event sourcing), not as a number that gets overwritten. Reading and writing use different stores (CQRS).
> - Two ways to coordinate a multi-step process exist side by side: one central coordinator (orchestration) and services reacting to each other (choreography). The lab keeps both so they can be compared.
> - Dependencies between code layers are one-directional, and architecture tests enforce that.

Backend in **microservices**, each one owning its own data, talking through **events** (choreography). Orchestration exists as a reusable engine, used where a flow needs central control, and serves as a comparison. The React front end is a separate project and consumes the OpenAPI contracts.

## Principles

1. **Dependencies point inward.** Domain knows nothing. Application knows Domain. Infrastructure and Api know Application. The architecture tests enforce this.
2. **Building blocks do not know services.** Everything that repeats (event store, idempotency, outbox, saga, web) lives in `BuildingBlocks` and serves every service.
3. **Ports and adapters.** Event store, reads, messaging and gateways are interfaces. InMemory for fast tests, EventStoreDB and Kafka for the real thing.
4. **One write per unit of work.** Everything else derives from it (see [Dual write](../DUAL-WRITE.md), Portuguese).
5. **Idempotency everywhere.** The `Idempotency-Key` header at the edge, `reference` inside the aggregate, `eventId` in the consumer.
6. **ACID where it matters.** Inside one stream, the append is atomic with an expected revision. Between services, eventual consistency with compensation.
7. **Separate contracts.** Each service publishes a `Contracts` project with no dependencies, which the front end and the other services use.

![System overview](../imagens/diagramas/system-overview.png)

*Figure: system overview. Source: diagramas/fontes/system-overview.json.*

## Structure

```
src/
  BuildingBlocks/            reused by every service
    Lab.SharedKernel         Result, Error, Unit
    Lab.EventSourcing        aggregate, event store (port), repository, executor with retry
    Lab.EventSourcing.EventStoreDb   EventStoreDB adapter
    Lab.Application          commands, handlers, idempotency (decorator)
    Lab.Messaging            outbox, inbox, relay (ports)
    Lab.Sagas                saga engine (compensable, pivot, retryable)
    Lab.InMemory             in-memory adapters for tests and dev
    Lab.Web                  ProblemDetails, CORS, correlation id, OpenAPI, Idempotency-Key
  Services/
    Accounts/                event-sourced
      Lab.Accounts.Domain
      Lab.Accounts.Application
      Lab.Accounts.Contracts        DTOs and published events, no dependencies
      Lab.Accounts.Infrastructure
      Lab.Accounts.Api
    Transfers/               orchestrated saga (comparison)
      Lab.Transfers.Application
    (Phase 4) Orders, Inventory, Payments, Invoices, Notifications
    Identity/                customers, sessions and tokens (port 5088)
    Bff/                     console gateway (port 5094): HttpOnly cookie, tokens kept on the server, /api proxy (see BFF.md)
      Lab.Bff                session, encryption, CSRF, renewal (no ASP.NET)
      Lab.Bff.Contracts      session DTOs
      Lab.Bff.Host           Redis, proxy, routes
tests/
  Unit/                      building blocks, Accounts, Transfers
  Architecture/              dependency rules
  Integration/               end-to-end API and the EventStoreDB adapter
```

## Event sourcing and CQRS

Plain words first: instead of storing "the balance is 70", the system stores the list of things that happened ("deposited 100", "withdrew 30") and can replay them. Writes go to that list (the EventStoreDB stream). A separate, faster copy for reading (MongoDB) is built from the events.

```mermaid
flowchart LR
    U[User] -->|HTTP| A[Account Service]
    A -->|write: append| ES[(EventStoreDB)]
    ES -->|subscription| P[Projection]
    P -->|upsert + checkpoint| M[(MongoDB)]
    A -.->|read| M
    A -.->|validates rule: reads stream| ES
```

Rule: displaying reads Mongo. Validating a rule reads EventStoreDB.

![Writing to an account with event sourcing](../imagens/diagramas/account-write-path.png)

*Figure: the write path of a deposit, with optimistic concurrency and idempotency.*

![Reads, projections and notifications](../imagens/diagramas/account-read-path.png)

*Figure: from the event stream to the read model, the hot cache, SSE and Kafka.*

## Checkout choreography (the system's default pattern)

Plain words first: in choreography there is no boss. Each service listens for events, does its own part, and emits the next event.

```mermaid
flowchart TB
    O[Orders] --> K[[Kafka]]
    K --> I[Inventory]
    K --> N[Notifications]
    I --> K
    K --> O
    K --> Pay[Payments]
    Pay --> K
    K --> Inv[Invoices]
    K --> F[Antifraud]
```

Each service writes its own data and the event in the same transaction (outbox) and reacts to the events of the others. No service calls another directly.

## Transfer saga (orchestrated, comparison)

Plain words first: a saga is a multi-step process where each step can be undone by a compensating step. Here one orchestrator drives the steps in order.

```mermaid
sequenceDiagram
    participant O as Orchestrator
    participant A as Account A
    participant B as Account B
    O->>A: DebitAccount (compensable)
    A-->>O: AccountDebited
    O->>B: CreditAccount (pivot)
    alt credit ok
        B-->>O: AccountCredited
    else failure before the pivot
        O->>A: RefundDebit (compensation)
    end
```

The saga state is persisted at every step. If the orchestrator goes down, it resumes where it stopped. The steps are idempotent because they carry the key `sagaId:step`.

![Transfer saga with compensation](../imagens/diagramas/transfer-saga.png)

*Figure: debit, credit, and the refund when the credit fails.*

## Outbox with CDC

Plain words first: the service saves its business data and the "event to publish" in the same database transaction. A separate tool (Debezium) then reads that outbox table and publishes the events to Kafka.

```mermaid
flowchart LR
    S[Service] -->|1 transaction| DB[(Postgres)]
    DB --- T1[business table]
    DB --- T2[outbox table]
    DB -->|CDC| D[Debezium]
    D --> K[[Kafka]]
    K --> C1[Consumer A]
    K --> C2[Consumer B]
```

## Orchestration vs choreography

| | Orchestration | Choreography |
|---|---|---|
| Control | Centralized | Distributed |
| Visibility | High | Low (implicit saga) |
| Coupling | High | Low |
| Single point of failure | Yes | No |
| Risk | God service | Dual write, hard to debug |
| Requires | Persisting the saga state | Documenting the saga, outbox |

See the longer comparison in [ORCHESTRATION-VS-CHOREOGRAPHY.md](ORCHESTRATION-VS-CHOREOGRAPHY.md).

## Stack

.NET 9, EventStoreDB, MongoDB (replica set), Postgres 16, Kafka (KRaft), Debezium, Docker Compose.
