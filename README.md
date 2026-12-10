<p align="center"><img src="assets/icon-app.svg" width="120" alt="Event Sourcing Lab"></p>

# Event Sourcing Lab

Laboratório de estudo de **Event Sourcing, CQRS, Saga e Outbox** em .NET 9, construído a partir de dois vídeos de Renato Augusto e do diagrama que acompanha cada um. Um nó de cada coisa, sem load balance. O foco é entender, quebrar e consertar, com testes contra EventStoreDB, MongoDB, Postgres e Kafka reais.

## Em uma imagem

```mermaid
flowchart LR
    FE[Front React<br/>via OpenAPI] --> ACC[Accounts API]
    FE --> TRF[Transfers<br/>saga orquestrada]
    FE --> ORD[Orders]

    ACC --> ES[(EventStoreDB)]
    ES -->|subscription + checkpoint| MG[(MongoDB<br/>read model)]
    ES -->|subscription| KA{{Kafka<br/>accounts.events}}
    TRF -->|HTTP| ACC
    TRF --> PGT[(Postgres<br/>saga + outbox)]

    ORD --> PGO[(Postgres + outbox)]
    PGO -->|relay ou Debezium| KO{{Kafka}}
    KO --> INV[Inventory]
    KO --> PAY[Payments]
    KO --> INF[Invoices]
    KO --> NOT[Notifications]
    KO --> ANT[Antifraud]
    INV & PAY & INF -->|eventos de volta| KO
    KO --> ORD
```

Três estilos no mesmo repositório, para comparar com evidência: **estado como fonte de eventos** no Accounts, **orquestração** na transferência e **coreografia** no checkout de seis serviços.

## Comece em quatro comandos

```bash
make key            # gera a chave mestra; cole em PRIVACY_MASTER_KEY no .env (sem ela o checkout nao sobe)
make up-checkout    # Postgres, Kafka e os 6 servicos do checkout em containers
make up-transfers   # Accounts, orquestrador de transferencias, EventStoreDB e Mongo
make demo           # percorre tudo em cerca de 9 segundos e mostra o resultado
make smoke          # chama as 22 operacoes da API pelo client TypeScript
```

`make test` roda **199 testes**. Os que dependem de infraestrutura real se pulam sozinhos quando EventStoreDB, MongoDB, Postgres ou Kafka não estão no ar.

## O que cada parte ensina

<table>
<tr>
<td align="center" width="140"><img src="assets/icons/stream.svg" width="44"><br><sub>Event sourcing</sub></td>
<td align="center" width="140"><img src="assets/icons/snapshot.svg" width="44"><br><sub>Snapshot</sub></td>
<td align="center" width="140"><img src="assets/icons/projection.svg" width="44"><br><sub>Projeção e CQRS</sub></td>
<td align="center" width="140"><img src="assets/icons/replay.svg" width="44"><br><sub>Replay</sub></td>
<td align="center" width="140"><img src="assets/icons/timetravel.svg" width="44"><br><sub>Consulta no tempo</sub></td>
</tr>
<tr>
<td align="center"><img src="assets/icons/orchestrator.svg" width="44"><br><sub>Orquestração</sub></td>
<td align="center"><img src="assets/icons/choreography.svg" width="44"><br><sub>Coreografia</sub></td>
<td align="center"><img src="assets/icons/compensation.svg" width="44"><br><sub>Compensação</sub></td>
<td align="center"><img src="assets/icons/outbox.svg" width="44"><br><sub>Outbox e CDC</sub></td>
<td align="center"><img src="assets/icons/eventual.svg" width="44"><br><sub>Consistência eventual</sub></td>
</tr>
</table>

| Domínio | Ensina |
|---------|--------|
| Conta bancária (Accounts) | Event sourcing, snapshot, projeção, CQRS, replay, upcasting |
| Transferência (Transfers) | Saga orquestrada: compensable, pivot, retryable, recuperação de queda |
| Checkout (6 serviços) | Coreografia por Kafka, dead letter, crypto-shredding de dado pessoal |
| Os três | Dual write, outbox, inbox, CDC, idempotência, correlation id |

## Documentação

| Documento | Para quê |
|-----------|----------|
| [Conceitos](docs/CONCEITOS.md) | Tudo o que os vídeos ensinam, com tempo, e o que eles não cobrem |
| [Arquitetura](docs/ARQUITETURA.md) | Diagramas e as regras de dependência |
| [Dual write](docs/DUAL-WRITE.md) | O problema, o outbox e os três pontos do laboratório |
| [Saga do checkout](docs/SAGA-CHECKOUT.md) | A coreografia entre 6 serviços e o custo real |
| [Orquestração vs coreografia](docs/ORQUESTRACAO-VS-COREOGRAFIA.md) | Os dois estilos lado a lado, com a evidência de cada teste |
| [Hardening](docs/HARDENING.md) | Versionamento de evento, crypto-shredding, correlation id |
| [Observabilidade](docs/OBSERVABILIDADE.md) | Traces, métricas, dashboard no Grafana e alertas do que falha em silêncio |
| [Front: o console do lab](docs/FRONT-DESIGN.md) | Telas, comportamento imposto pela API, sistema visual e [protótipo](docs/prototype/index.html) |
| [Contrato para o front](docs/FRONT-CONTRACT.md) | OpenAPI, client TypeScript, idempotência, erros e consistência eventual |
| [Roteiro de demo](docs/DEMO.md) | 10 minutos, minuto a minuto, com o que quebrar de propósito |
| [Perguntas de entrevista](docs/ENTREVISTA.md) | 21 perguntas respondidas com o que foi construído |
| [Cronograma](docs/ROADMAP.md) | As 8 fases e o que foi provado em cada uma |
| [Design](docs/DESIGN.md) | Princípios visuais, cores, tipografia e ícones |
| [Agentes de IA](docs/AGENTES.md) | Regras para agentes, varredura de segredos, servidor MCP somente leitura e auditoria |
| [Entrega e operação](docs/ENTREGA.md) | Imagens, cluster local, Alertmanager, SLOs e o desenho para o Azure |
| [SLOs](docs/SLO.md) | Metas, alertas de queima de orçamento e o que cada um prova |

## Serviços

| Serviço | Porta | Endpoints principais |
|---------|-------|----------------------|
| Accounts | 5080 | `POST /accounts`, `/{id}/deposits`, `/{id}/withdrawals`, `/{id}/card-purchases`, `GET /{id}/ledger`, `/statement`, `/spending/{month}`, `/balance-at` |
| Orders | 5081 | `POST /orders`, `GET /orders/{id}`, `DELETE /customers/{id}/personal-data` |
| Inventory | 5082 | `PUT /stock/{sku}`, `GET /stock/{sku}` |
| Payments | 5083 | `GET /payments/{orderId}` |
| Invoices | 5084 | `GET /invoices/{orderId}` |
| Notifications | 5085 | `GET /notifications/{orderId}` |
| Antifraud | 5086 | `GET /flags/{orderId}` |
| Transfers | 5087 | `POST /transfers`, `GET /transfers/{id}` |

Toda escrita exige o header `Idempotency-Key`. Todo serviço expõe `/health` e `/openapi/v1.json`. Os contratos versionados ficam em [`contracts/openapi/`](contracts/openapi), e `make openapi` os regenera.

| Infraestrutura | Endereço |
|----------------|----------|
| EventStoreDB | http://localhost:2113 |
| MongoDB | `mongodb://localhost:27017/?replicaSet=rs0` |
| Postgres | `localhost:5432` (usuário `lab`) |
| Kafka | `localhost:9092` |
| Kafka UI, Debezium Connect | http://localhost:8080, http://localhost:8083 (perfil `saga`, `make up-all`) |
| Jaeger (traces) | http://localhost:16687 (`make up-tracing`, veja [Observabilidade](docs/OBSERVABILIDADE.md)) |
| Grafana (dashboard) | http://localhost:3100 |
| Prometheus (métricas e alertas) | http://localhost:9091 |

## Estrutura

```
src/BuildingBlocks/    pecas reutilizaveis: event store, idempotencia, outbox, saga, privacidade, web
src/Services/Accounts  um servico em camadas: Domain, Application, Contracts, Infrastructure, Api
src/Services/Transfers orquestrador da transferencia: aplicacao (saga), contratos e host
src/Services/Checkout  seis servicos, cada um com biblioteca de dominio e host; so os contratos sao compartilhados
tests/                 Unit, Architecture, Integration, Support
contracts/openapi/     um documento OpenAPI por servico
clients/typescript/    client tipado para o React, gerado dos contratos
clients/web/           console React (Vite, TypeScript): tela Conta ao vivo, make web
infra/                 docker-compose e conector Debezium
scripts/               demo.sh e openapi.sh
docs/  assets/         documentacao, icones, diagramas e prompts de imagem
```

Regras de dependência travadas por 28 testes de arquitetura: o Domain não conhece infraestrutura, os building blocks não conhecem serviço e os contratos não dependem de nada nosso.

## Status

As 8 fases estão prontas e validadas contra EventStoreDB, MongoDB, Postgres e Kafka reais. O que ficou de fora, de propósito, está escrito no fim de cada documento: vários nós, medição de latência e rotação da chave mestra. Tracing, métricas e alertas com OpenTelemetry, Prometheus e Grafana estão em [Observabilidade](docs/OBSERVABILIDADE.md).

Engineering by MocktStudio.
