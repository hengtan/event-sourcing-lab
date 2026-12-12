---
title: O sistema num relance
short: Sistema num relance
lead: Serviços pequenos que são donos dos seus dados e conversam por eventos, atrás de um único gateway para o navegador.
icon: service
diagram: system-overview
sources:
  - docs/ARQUITETURA.md
  - docs/diagramas/fontes/system-overview.json
  - README.md
links:
  - Contas | area:accounts
  - Decisão: por que Event Sourcing | decision:event-sourcing
---
As escritas vão para o EventStoreDB e as leituras vêm de projeções no MongoDB, então cada lado é feito para o seu trabalho. O Postgres guarda o razão e o estado das sagas de longa duração. O Redis guarda o cache quente e as sessões do navegador.

Os serviços publicam eventos no Kafka. Um Service Bus simulado fica atrás do mesmo contrato, então o código não depende de um único broker.

As dependências apontam para dentro, e testes de arquitetura quebram o build se uma camada olhar para o lado errado.
