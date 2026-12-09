# Arquitetura

Três domínios de treino, na ordem em que entram no laboratório.

1. **Conta bancária** (Vídeo A): event sourcing, snapshot, projection, CQRS.
2. **Transferência entre contas**: saga orquestrada sobre contas event-sourced.
3. **Checkout** (Vídeo B): Order, Inventory, Payment, Invoice, Notification. Primeiro orquestrado, depois coreografado, para comparar.

## Event sourcing e CQRS

```mermaid
flowchart LR
    U[Usuario] -->|HTTP| A[Account Service]
    A -->|escrita: append| ES[(EventStoreDB)]
    ES -->|subscription| P[Projection]
    P -->|upsert + checkpoint| M[(MongoDB)]
    A -.->|leitura| M
    A -.->|valida regra: le stream| ES
```

Regra: exibir lê o Mongo. Validar regra lê o EventStoreDB.

## Saga de transferência (orquestrada)

```mermaid
sequenceDiagram
    participant O as Orquestrador
    participant A as Conta A
    participant B as Conta B
    O->>A: DebitarConta (compensable)
    A-->>O: ContaDebitada
    O->>B: CreditarConta (pivot, retry)
    alt credito ok
        B-->>O: ContaCreditada
        O->>O: Saga concluida
    else falha antes do pivot
        O->>A: EstornarDebito (compensacao)
    end
```

O estado da saga é persistido a cada passo. Se o orquestrador cair, retoma de onde parou.

## Outbox com CDC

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

## Coreografia do checkout

```mermaid
flowchart TB
    O[Order] --> K[[Kafka]]
    K --> I[Inventory]
    K --> N[Notification]
    I --> K
    K --> O
    K --> Pay[Payment]
    Pay --> K
    K --> Inv[Invoice]
```

## Orquestração vs coreografia

| | Orquestração | Coreografia |
|---|---|---|
| Controle | Centralizado | Distribuído |
| Visibilidade | Alta | Baixa (saga implícita) |
| Acoplamento | Alto | Baixo |
| Ponto único de falha | Sim | Não |
| Risco | God service | Dual write, debug difícil |
| Exige | Persistir estado da saga | Documentar a saga, outbox |

## Stack
.NET 9, EventStoreDB, MongoDB (replica set), Postgres 16, Kafka (KRaft), Debezium, Docker Compose. Saga: MassTransit state machine com outbox, ou Temporal .NET para comparar.
