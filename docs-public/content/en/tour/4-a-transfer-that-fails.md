---
title: A transfer that fails halfway
short: Saga and compensation
lead: The transfer saga debits, credits and notifies, and refunds the source when the credit cannot happen.
icon: saga
diagram: transfer-saga
sources:
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/en/SAGA-CHECKOUT.md
  - docs/diagramas/fontes/transfer-saga.json
links:
  - Transfers | area:transfers
  - Decision: orchestration or choreography | decision:orchestration
---
The API accepts a transfer and answers right away. A saga runner then performs the steps and saves its state in Postgres after each one.

Each call to Accounts carries a key made of the saga id and the step, so repeating a step after a restart cannot debit twice. If the credit fails, the saga walks back and credits the source again. The statement then shows the transfer and its refund.

Checkout runs the same idea by choreography across six services, and the pivot step is the payment: once approved, the flow only goes forward.
