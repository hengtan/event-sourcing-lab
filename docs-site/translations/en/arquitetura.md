# Architecture

<img src="../assets/icons/eventstore.svg" width="56" align="right" alt="">

A **microservices** backend where each service owns its data and communicates through **events** (choreography). Orchestration exists as a reusable engine, used where a flow needs central control, and serves as a point of comparison. The React front end is a separate project and consumes the OpenAPI contracts.

## Principles

1. **Dependencies point inward.** Domain knows nothing. Application knows Domain. Infrastructure and Api know Application. The architecture tests enforce this.
2. **Building blocks know nothing about services.** Everything that repeats (event store, idempotency, outbox, saga, web) lives in `BuildingBlocks` and serves every service.
3. **Ports and adapters.** Event store, reads, messaging, and gateways are interfaces. InMemory for fast tests, EventStoreDB and Kafka for the real thing.
4. **One write per unit of work.** Everything else derives from it (see [Dual write](DUAL-WRITE.md)).
5. **Idempotency everywhere.** The `Idempotency-Key` header at the edge, `reference` inside the aggregate, `eventId` in the consumer.
6. **ACID where it matters.** Within a stream, the append is atomic with an expected revision. Across services, eventual consistency with compensation.
7. **Separate contracts.** Each service publishes a dependency-free `Contracts` project, which the front end and the other services consume.

![System overview](imagens/diagramas/system-overview.png)

*Figure: system overview. Source: diagramas/fontes/system-overview.json.*

## Structure

```
src/
  BuildingBlocks/            reutilizado por todos os serviços
    Lab.SharedKernel         Result, Error, Unit
    Lab.EventSourcing        agregado, event store (porta), repositório, executor com retry
    Lab.EventSourcing.EventStoreDb   adapter do EventStoreDB
    Lab.Application          comandos, handlers, idempotência (decorator)
    Lab.Messaging            outbox, inbox, relay (portas)
    Lab.Sagas                motor de saga (compensable, pivot, retryable)
    Lab.InMemory             adapters em memória para teste e dev
    Lab.Web                  ProblemDetails, CORS, correlation id, OpenAPI, Idempotency-Key
  Services/
    Accounts/                event-sourced
      Lab.Accounts.Domain
      Lab.Accounts.Application
      Lab.Accounts.Contracts        DTOs e eventos publicados, sem dependências
      Lab.Accounts.Infrastructure
      Lab.Accounts.Api
    Transfers/               saga orquestrada (comparação)
      Lab.Transfers.Application
    (Fase 4) Orders, Inventory, Payments, Invoices, Notifications
    Identity/                clientes, sessões e tokens (porta 5088)
    Bff/                     gateway do console (porta 5094): cookie HttpOnly, tokens no servidor, proxy /api (ver BFF.md)
      Lab.Bff                sessão, cifra, CSRF, renovação (sem ASP.NET)
      Lab.Bff.Contracts      DTOs da sessão
      Lab.Bff.Host           Redis, proxy, rotas
tests/
  Unit/                      building blocks, Accounts, Transfers
  Architecture/              regras de dependência
  Integration/               API ponta a ponta e adapter do EventStoreDB
```

## Event sourcing and CQRS

```mermaid
flowchart LR
    U[Usuario] -->|HTTP| A[Account Service]
    A -->|escrita: append| ES[(EventStoreDB)]
    ES -->|subscription| P[Projection]
    P -->|upsert + checkpoint| M[(MongoDB)]
    A -.->|leitura| M
    A -.->|valida regra: le stream| ES
```

Rule: displaying data reads from Mongo. Validating a business rule reads from EventStoreDB.

![Writing to an account with event sourcing](imagens/diagramas/account-write-path.png)

*Figure: the write path of a deposit, with optimistic concurrency and idempotency.*

![Reads, projections, and notifications](imagens/diagramas/account-read-path.png)

*Figure: from the event stream to the read model, the hot cache, SSE, and Kafka.*

## Checkout choreography (the system's default pattern)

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
    K --> F[Antifraude]
```

Each service writes its own data and the event in the same transaction (outbox) and reacts to the events of the others. No service calls another directly.

## Transfer saga (orchestrated, for comparison)

```mermaid
sequenceDiagram
    participant O as Orquestrador
    participant A as Conta A
    participant B as Conta B
    O->>A: DebitarConta (compensable)
    A-->>O: ContaDebitada
    O->>B: CreditarConta (pivot)
    alt credito ok
        B-->>O: ContaCreditada
    else falha antes do pivot
        O->>A: EstornarDebito (compensacao)
    end
```

The saga state is persisted at every step. If the orchestrator crashes, it resumes where it left off. The steps are idempotent because they carry the key `sagaId:step`.

![Transfer saga with compensation](imagens/diagramas/transfer-saga.png)

*Figure: debit, credit, and the refund when the credit fails.*

## Outbox with CDC

```mermaid
flowchart LR
    S[Servico] -->|1 transacao| DB[(Postgres)]
    DB --- T1[tabela de negocio]
    DB --- T2[tabela outbox]
    DB -->|CDC| D[Debezium]
    D --> K[[Kafka]]
    K --> C1[Consumidor A]
    K --> C2[Consumidor B]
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

## Stack
.NET 9, EventStoreDB, MongoDB (replica set), Postgres 16, Kafka (KRaft), Debezium, Docker Compose.
