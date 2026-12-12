---
title: O caminho do dinheiro
short: Caminho do dinheiro
lead: Um comando vira um único append, e todo o resto é derivado dele.
icon: outbox
diagram: account-write-path, checkout-outbox
sources:
  - docs/en/ARCHITECTURE.md
  - docs/DUAL-WRITE.md
  - docs/diagramas/fontes/account-write-path.json
  - docs/diagramas/fontes/checkout-outbox.json
  - docs/MENSAGERIA.md
links:
  - Razão | area:ledger
  - Decisão: outbox em vez de escrita dupla | decision:outbox
---
Um depósito chega à API de Contas com uma chave de idempotência. O agregado decide, e o EventStoreDB só anexa o evento se o stream ainda estiver na revisão que o agregado leu. Quem escreve ao mesmo tempo recebe um conflito e tenta de novo.

As projeções transformam o stream em modelos de leitura no MongoDB e em lançamentos balanceados. Elas podem ser apagadas e reconstruídas reproduzindo o stream.

Entre serviços, o serviço grava sua linha e a linha do outbox na mesma transação do Postgres. Um relay publica pelo menos uma vez, e o consumidor descarta duplicatas pela caixa de entrada (inbox).
