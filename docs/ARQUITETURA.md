<img src="../assets/icons/eventstore.svg" width="56" align="right" alt="">

# Arquitetura

Esta página mostra como o backend está dividido, que regras sustentam esse desenho e por onde passam a escrita, a leitura e as mensagens. O backend é feito de **microsserviços**, cada um dono do próprio dado, que conversam por **eventos** (coreografia). A orquestração também existe, como um motor reutilizável: entra onde o fluxo precisa de controle central e serve de comparação com a coreografia. O front em React é outro projeto e consome os contratos OpenAPI.

## Princípios

1. A dependência **aponta para dentro**: Domain não conhece nada, Application conhece Domain, e Infrastructure e Api conhecem Application. Os testes de arquitetura garantem isso.
2. Os **building blocks não conhecem serviços**. Tudo o que se repete (event store, idempotência, outbox, saga, web) mora em `BuildingBlocks` e serve a todos os serviços.
3. Tudo o que é externo entra por **portas e adapters**: event store, leitura, mensageria e gateways são interfaces. O adapter InMemory serve para teste rápido, e EventStoreDB e Kafka são os de verdade.
4. Cada unidade de trabalho faz **um write só**, e o resto deriva dele (ver [Dual write](DUAL-WRITE.md)).
5. A **idempotência vale em todo lugar**: o header `Idempotency-Key` na borda, a `reference` dentro do agregado e o `eventId` no consumidor.
6. Há **ACID onde importa**. Dentro de um stream, o append é atômico com expected revision; entre serviços, a consistência é eventual, com compensação.
7. Os **contratos ficam separados**: cada serviço publica um projeto `Contracts` sem dependências, que o front e os outros serviços usam.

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
    Gateway/                 gateway L7 com YARP na frente das réplicas do Accounts (porta 5095, perfil gateway; ver GATEWAY.md)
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

A regra é simples: para exibir, lê-se o Mongo; para validar uma regra de negócio, lê-se o EventStoreDB.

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

Cada serviço grava o próprio dado e o evento na mesma transação (outbox) e reage aos eventos dos outros, sem nunca chamar outro serviço diretamente.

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

O estado da saga é persistido a cada passo, por isso, se o orquestrador cair, ele retoma de onde parou. E os passos são idempotentes, já que carregam a chave `sagaId:passo`.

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

A base é .NET 9, EventStoreDB, MongoDB (replica set), Postgres 16, Kafka (KRaft), Debezium, Docker Compose.
