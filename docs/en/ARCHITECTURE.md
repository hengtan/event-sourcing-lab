<img src="../../assets/icons/eventstore.svg" width="56" align="right" alt="">

# Architecture

Portuguese original: [../ARQUITETURA.md](../ARQUITETURA.md)

> **In plain words**
>
> - The backend is split into small services (microservices). Each service owns its own data and talks to the others by sending events (messages that say "this happened").
> - Money-related state is stored as a list of events (event sourcing), not as a number that gets overwritten. Reading and writing use different stores (CQRS).
> - Two ways to coordinate a multi-step process exist side by side: one central coordinator (orchestration) and services reacting to each other (choreography). The lab keeps both so they can be compared.
> - Dependencies between code layers are one-directional, and architecture tests enforce that.

Read on for how the backend is split up, which rules hold that design together, and where writes, reads and messages flow. The backend is made of **microservices**, each owning its own data and talking to the others through **events** (choreography). Orchestration exists too, as a reusable engine: you'll find it where a flow needs central control, and it doubles as a point of comparison. The React front end is a separate project that consumes the OpenAPI contracts.

## Principles

1. Dependencies **point inward**: Domain knows nothing, Application knows Domain, and Infrastructure and Api know Application. The architecture tests enforce this.
2. The **building blocks don't know about services**. Everything that repeats (event store, idempotency, outbox, saga, web) lives in `BuildingBlocks` and serves every service.
3. Everything external comes in through **ports and adapters**: the event store, reads, messaging and gateways are interfaces. The InMemory adapter is for fast tests, and EventStoreDB and Kafka are the real thing.
4. Each unit of work makes **one write**, and everything else derives from it (see [Dual write](../DUAL-WRITE.md), Portuguese).
5. **Idempotency applies everywhere**: the `Idempotency-Key` header at the edge, `reference` inside the aggregate and `eventId` in the consumer.
6. You get **ACID where it matters**. Inside one stream, the append is atomic with an expected revision; between services, consistency is eventual, with compensation.
7. **Contracts stay separate**: each service publishes a `Contracts` project with no dependencies, which the front end and the other services use.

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
    Gateway/                 L7 YARP gateway in front of the Accounts replicas (port 5095, gateway profile; see GATEWAY.md)
tests/
  Unit/                      building blocks, Accounts, Transfers
  Architecture/              dependency rules
  Integration/               end-to-end API and the EventStoreDB adapter
```

## Event sourcing and CQRS

Plain words first: instead of storing "the balance is 70", the system stores the list of things that happened ("deposited 100", "withdrew 30"), so it can replay them at any time. Writes go to that list, the EventStoreDB stream, and a separate, faster copy for reading (MongoDB) is built from the events.

```mermaid
flowchart LR
    U[User] -->|HTTP| A[Account Service]
    A -->|write: append| ES[(EventStoreDB)]
    ES -->|subscription| P[Projection]
    P -->|upsert + checkpoint| M[(MongoDB)]
    A -.->|read| M
    A -.->|validates rule: reads stream| ES
```

The rule is simple: to display data you read Mongo, and to validate a rule you read EventStoreDB.

![Writing to an account with event sourcing](../imagens/diagramas/account-write-path.png)

*Figure: the write path of a deposit, with optimistic concurrency and idempotency.*

![Reads, projections and notifications](../imagens/diagramas/account-read-path.png)

*Figure: from the event stream to the read model, the hot cache, SSE and Kafka.*

## Checkout choreography (the system's default pattern)

Plain words first: in choreography there's no boss. Each service listens for events, does its own part and emits the next event.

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

Each service writes its own data and the event in the same transaction (outbox) and reacts to the other services' events, so no service ever calls another directly.

## Transfer saga (orchestrated, comparison)

Plain words first: a saga is a multi-step process in which a compensating step can undo each step. Here a single orchestrator drives the steps in order.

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

The saga state is persisted at every step, so if the orchestrator goes down, it resumes where it stopped. The steps are idempotent too, because each one carries the key `sagaId:step`.

![Transfer saga with compensation](../imagens/diagramas/transfer-saga.png)

*Figure: debit, credit, and the refund when the credit fails.*

## Outbox with CDC

Plain words first: the service saves its business data and the "event to publish" in the same database transaction, and a separate tool (Debezium) then reads that outbox table and publishes the events to Kafka.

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

For the longer comparison, see [ORCHESTRATION-VS-CHOREOGRAPHY.md](ORCHESTRATION-VS-CHOREOGRAPHY.md).

## Stack

The stack is .NET 9, EventStoreDB, MongoDB (replica set), Postgres 16, Kafka (KRaft), Debezium, Docker Compose.
