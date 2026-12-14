---
title: O caminho do dinheiro
short: Caminho do dinheiro
lead: Um comando vira um único append, e todo o resto deriva dele.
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
Um depósito chega à API de Contas com uma chave de idempotência. O agregado decide o que fazer, e o EventStoreDB só anexa o evento se o stream ainda estiver na revisão que o agregado leu. Se outra escrita chegou antes, quem ficou para trás recebe um conflito e tenta de novo.

As projeções transformam o stream em modelos de leitura no MongoDB e em lançamentos balanceados. Como tudo sai do stream, dá para apagar uma projeção e reconstruí-la reproduzindo os eventos.

Quando a informação precisa cruzar serviços, o serviço grava a própria linha e a linha do outbox na mesma transação do Postgres. Um relay publica pelo menos uma vez, e o consumidor descarta as duplicatas pela caixa de entrada (inbox). As mensagens de um agregado compartilham a chave, por isso mantêm a ordem entre as partições do Kafka, mesmo quando consumidores entram, saem ou são mortos no meio do fluxo.
