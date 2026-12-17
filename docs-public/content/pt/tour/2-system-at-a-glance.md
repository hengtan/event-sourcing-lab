---
title: O sistema num relance
short: Sistema num relance
lead: Serviços pequenos, cada um dono dos próprios dados, que conversam por eventos e ficam atrás de um único gateway para o navegador.
icon: service
diagram: system-overview
sources:
  - docs/ARQUITETURA.md
  - docs/diagramas/fontes/system-overview.json
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
links:
  - Contas | area:accounts
  - Decisão: por que Event Sourcing | decision:event-sourcing
---
As escritas vão para o EventStoreDB e as leituras saem de projeções no MongoDB, de modo que cada lado é otimizado para o próprio trabalho. O Postgres guarda o razão e o estado das sagas de longa duração, enquanto o Redis cuida do cache quente e das sessões do navegador.

Os serviços publicam eventos no Kafka, e um Service Bus simulado implementa o mesmo contrato. Por isso o código não fica preso a um único broker.

As dependências apontam para dentro, e os testes de arquitetura quebram o build se alguma camada depender do lado errado.
