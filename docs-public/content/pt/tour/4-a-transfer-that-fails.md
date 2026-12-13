---
title: Uma transferência que falha no meio
short: Saga e compensação
lead: A saga da transferência debita, credita e avisa, e devolve o dinheiro para a origem quando o crédito não pode acontecer.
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
A API aceita a transferência e responde na hora. A partir daí, um executor de saga cuida dos passos e salva o estado no Postgres depois de cada um.

Cada chamada a Contas leva uma chave formada pelo id da saga e pelo passo, por isso repetir um passo depois de um reinício não debita duas vezes. Se o crédito falha, a saga volta atrás e credita a origem de novo, e o extrato mostra tanto a transferência quanto o estorno.

O Checkout aplica a mesma ideia, só que por coreografia entre seis serviços. Ali o passo pivô é o pagamento: depois que ele é aprovado, o fluxo só anda para a frente.
