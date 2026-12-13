---
title: A transfer that fails halfway
short: Saga and compensation
lead: The transfer saga debits, credits and notifies, and it refunds the source when the credit cannot happen.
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
The API accepts a transfer and answers right away. A saga runner then performs the steps one by one and saves its state in Postgres after each of them.

Every call to Accounts carries a key built from the saga id and the step, so repeating a step after a restart can never debit twice. If the credit fails, the saga walks back and credits the source again, which is why the statement shows both the transfer and its refund.

Checkout applies the same idea through choreography across six services. Its pivot step is the payment: once the payment is approved, the flow can only move forward.
