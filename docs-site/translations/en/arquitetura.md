# Architecture

<img src="../assets/icons/eventstore.svg" width="56" align="right" alt="">

This page shows how the backend is split up, which rules hold that design together, and where writes, reads and messages flow. The backend is made of **microservices**, each owning its own data and talking to the others through **events** (choreography). Orchestration exists too, as a reusable engine: you'll find it where a flow needs central control, and it doubles as a point of comparison with choreography. The React front end is a separate project that consumes the OpenAPI contracts.

## Principles

1. Dependencies **point inward**: Domain knows nothing, Application knows Domain, and Infrastructure and Api know Application. The architecture tests enforce this.
2. The **building blocks know nothing about services**. Everything that repeats (event store, idempotency, outbox, saga, web) lives in `BuildingBlocks` and serves every service.
3. Everything external comes in through **ports and adapters**: the event store, reads, messaging and gateways are interfaces. The InMemory adapter is for fast tests, and EventStoreDB and Kafka are the real thing.
4. Each unit of work makes **one write**, and everything else derives from it (see [Dual write](DUAL-WRITE.md)).
5. **Idempotency applies everywhere**: the `Idempotency-Key` header at the edge, `reference` inside the aggregate and `eventId` in the consumer.
6. You get **ACID where it matters**. Within a stream, the append is atomic with an expected revision; across services, consistency is eventual, with compensation.
7. **Contracts stay separate**: each service publishes a dependency-free `Contracts` project, which the front end and the other services consume.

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
    Gateway/                 gateway L7 com YARP na frente das réplicas do Accounts (porta 5095, perfil gateway; ver GATEWAY.md)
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

The rule is simple: to display data you read from Mongo, and to validate a business rule you read from EventStoreDB.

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

Each service writes its own data and the event in the same transaction (outbox) and reacts to the other services' events, so no service ever calls another directly.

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

The saga state is persisted at every step, so if the orchestrator crashes, it resumes where it left off. The steps are idempotent too, because each one carries the key `sagaId:step`.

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

The stack is .NET 9, EventStoreDB, MongoDB (replica set), Postgres 16, Kafka (KRaft), Debezium, Docker Compose.
