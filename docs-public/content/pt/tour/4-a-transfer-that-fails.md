---
title: Uma transferência que falha no meio
short: Saga e compensação
lead: A saga da transferência debita, credita e avisa, e devolve o dinheiro à origem quando o crédito não pode acontecer.
icon: saga
diagram: transfer-saga
sources:
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/en/SAGA-CHECKOUT.md
  - docs/diagramas/fontes/transfer-saga.json
links:
  - Transferências | area:transfers
  - Decisão: orquestração ou coreografia | decision:orchestration
---
A API aceita a transferência e responde na hora. Um executor de saga faz os passos e salva seu estado no Postgres depois de cada um.

Cada chamada a Contas leva uma chave composta pelo id da saga e pelo passo, então repetir um passo depois de um reinício não debita duas vezes. Se o crédito falha, a saga volta atrás e credita a origem de novo. O extrato mostra a transferência e o estorno.

O Checkout usa a mesma ideia por coreografia entre seis serviços, e o passo pivô é o pagamento: depois de aprovado, o fluxo só segue para a frente.
