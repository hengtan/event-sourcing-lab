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
| [Cronograma](docs/ROADMAP.md) | 8 fases com checklist |
| [Design](docs/DESIGN.md) | Princípios visuais, cores, tipografia, ícones |

## Estrutura

```
infra/      docker-compose e conector Debezium
src/        codigo .NET 9
tests/      testes
docs/       documentacao
assets/     icones, diagramas, prompts de imagem
```

## Status

Fase 0 em andamento. Veja o [cronograma](docs/ROADMAP.md).
