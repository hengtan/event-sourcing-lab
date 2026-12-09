<p align="center"><img src="assets/icon-app.svg" width="120" alt="Event Sourcing Lab"></p>

# Event Sourcing Lab

Laboratório de estudo de **Event Sourcing, CQRS, Saga e Outbox**, construído a partir de dois vídeos de Renato Augusto e do diagrama de arquitetura que acompanha cada um. Um nó de cada coisa, sem load balance. O foco é entender, quebrar e consertar.

## O que a gente constrói

| Domínio | Ensina |
|---------|--------|
| Conta bancária | Event sourcing, snapshot, projection, CQRS, replay |
| Transferência entre contas | Saga orquestrada, compensable, pivot, retryable |
| Checkout (Order, Inventory, Payment, Invoice) | Coreografia com Kafka, comparada com a orquestração |
| Os três acima | Dual write, outbox, CDC, idempotência |

## Começar

```bash
cp .env.example .env        # ja existe um .env local
make up                     # EventStoreDB + MongoDB
make up-all                 # + Postgres, Kafka, Debezium, Kafka UI
make ps
```

| Serviço | Endereço |
|---------|----------|
| EventStoreDB | http://localhost:2113 |
| MongoDB | `mongodb://localhost:27017/?replicaSet=rs0` |
| Postgres | `localhost:5432` (usuário `lab`) |
| Kafka | `localhost:9092` |
| Kafka UI | http://localhost:8080 |
| Debezium Connect | http://localhost:8083 |

## Documentação

| Documento | Conteúdo |
|-----------|----------|
| [Conceitos](docs/CONCEITOS.md) | Tudo o que os vídeos ensinam, com tempo, e o que eles não cobrem |
| [Arquitetura](docs/ARQUITETURA.md) | Diagramas e comparação orquestração vs coreografia |
| [Dual write](docs/DUAL-WRITE.md) | O problema, o outbox e os três pontos do laboratório |
| [Saga do checkout](docs/SAGA-CHECKOUT.md) | A coreografia entre 6 serviços, com diagramas e o custo real |
| [Orquestração vs coreografia](docs/ORQUESTRACAO-VS-COREOGRAFIA.md) | Os dois estilos lado a lado, com a evidência de cada teste |
| [Cronograma](docs/ROADMAP.md) | 8 fases com checklist |
| [Design](docs/DESIGN.md) | Princípios visuais, cores, tipografia, ícones |

## Backend .NET

```bash
dotnet build EventSourcingLab.sln
make test                                   # 178 testes (os de infra pulam se EventStoreDB, Mongo, Postgres ou Kafka nao estiverem no ar)
dotnet run --project src/Services/Accounts/Lab.Accounts.Api    # http://localhost:5080, em memoria
make up-services                            # API do Accounts + EventStoreDB + Mongo em containers
make key                                    # gera a chave mestra; cole em PRIVACY_MASTER_KEY no .env (sem ela o checkout nao sobe)
make up-checkout                            # Postgres, Kafka e os 6 servicos do checkout em containers
make up-transfers                           # orquestrador de transferencias + Accounts + EventStoreDB + Postgres
```

Transferencias orquestradas (porta 5087): `POST /transfers` com `Idempotency-Key` = id da transferencia, `GET /transfers/{id}` com status, motivo e historico dos passos.

Servicos do checkout (cada um com banco proprio, comunicando so por eventos no Kafka):

| Servico | Porta | Endpoints |
|---------|-------|-----------|
| Orders | 5081 | `POST /orders` (header `Idempotency-Key` = id do pedido), `GET /orders/{id}` |
| Inventory | 5082 | `PUT /stock/{sku}`, `GET /stock/{sku}` |
| Payments | 5083 | `GET /payments/{orderId}` |
| Invoices | 5084 | `GET /invoices/{orderId}` |
| Notifications | 5085 | `GET /notifications/{orderId}` |
| Antifraud | 5086 | `GET /flags/{orderId}` |

Endpoints do Accounts (toda escrita exige o header `Idempotency-Key`):

| Método | Rota |
|--------|------|
| POST | `/accounts` |
| GET | `/accounts/{id}` |
| POST | `/accounts/{id}/deposits` |
| POST | `/accounts/{id}/withdrawals` |
| GET | `/openapi/v1.json`, `/health` |

## Estrutura

```
src/BuildingBlocks/   pecas reutilizaveis (event store, idempotencia, outbox, saga, web)
src/Services/Accounts um servico em camadas: Domain, Application, Contracts, Infrastructure, Api
src/Services/Transfers orquestrador da transferencia: aplicacao (saga), contratos e host
src/Services/Checkout seis servicos, cada um com uma biblioteca de dominio e um host; so os contratos sao compartilhados
tests/                Unit, Architecture, Integration
infra/                docker-compose e conector Debezium
docs/                 documentacao
assets/               icones, diagramas, prompts de imagem
```

## Status

Fases 0 a 6 prontas e validadas contra EventStoreDB, MongoDB, Postgres e Kafka reais: event sourcing, snapshots, projeções com checkpoint atômico, outbox e inbox, dual write reproduzido e corrigido, Debezium CDC, o checkout coreografado entre 6 serviços e a transferência orquestrada, com a comparação entre os dois estilos. O hardening (versionamento de evento, crypto-shredding e correlation id) está em [HARDENING](docs/HARDENING.md). Falta o fechamento (Fase 7). Veja o [cronograma](docs/ROADMAP.md).
