<img src="../assets/icons/eventstore.svg" width="56" align="right" alt="">

# Arquitetura

Backend em **microsserviços**, cada um dono do seu dado, conversando por **eventos** (coreografia). A orquestração existe como motor reutilizável, usada onde o fluxo precisa de controle central, e serve de comparação. O front em React é outro projeto e consome os contratos OpenAPI.

## Princípios

1. **Dependência aponta para dentro.** Domain não conhece nada. Application conhece Domain. Infrastructure e Api conhecem Application. Os testes de arquitetura garantem isso.
2. **Building blocks não conhecem serviços.** Tudo o que se repete (event store, idempotência, outbox, saga, web) mora em `BuildingBlocks` e serve a todos os serviços.
3. **Portas e adapters.** Event store, leitura, mensageria e gateways são interfaces. InMemory para teste rápido, EventStoreDB e Kafka para valer.
4. **Um write por unidade de trabalho.** O resto deriva dele (ver [Dual write](DUAL-WRITE.md)).
5. **Idempotência em todo lugar.** Header `Idempotency-Key` na borda, `reference` dentro do agregado, `eventId` no consumidor.
6. **ACID onde importa.** Dentro de um stream, o append é atômico com expected revision. Entre serviços, consistência eventual com compensação.
7. **Contratos separados.** Cada serviço publica um projeto `Contracts` sem dependências, que o front e os outros serviços usam.

![Visão geral do sistema](imagens/diagramas/system-overview.pt.png)

*Figura: visão geral. Fonte: diagramas/fontes/system-overview.json.*

## Estrutura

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

![Escrita de uma conta com event sourcing](imagens/diagramas/account-write-path.pt.png)

*Figura: o caminho de escrita de um depósito, com concorrência otimista e idempotência.*

![Leitura, projeções e notificações](imagens/diagramas/account-read-path.pt.png)

*Figura: do stream de eventos ao read model, ao cache quente, ao SSE e ao Kafka.*

## Coreografia do checkout (padrão do sistema)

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

Cada serviço grava o próprio dado e o evento na mesma transação (outbox) e reage aos eventos dos outros. Nenhum serviço chama outro diretamente.

## Saga de transferência (orquestrada, comparação)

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

O estado da saga é persistido a cada passo. Se o orquestrador cair, retoma de onde parou. Os passos são idempotentes porque carregam a chave `sagaId:passo`.

![Saga de transferência com compensação](imagens/diagramas/transfer-saga.pt.png)

*Figura: débito, crédito e o reembolso quando o crédito falha.*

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
.NET 9, EventStoreDB, MongoDB (replica set), Postgres 16, Kafka (KRaft), Debezium, Docker Compose.
