---
title: Transfers
lead: Money between two accounts, run by an orchestrated saga that can put itself right.
sources:
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs-site/openapi-examples/transfers.json
  - src/Services/Transfers
---
## Fundamentals

A transfer is accepted with 202 and finishes later. A saga runner debits the source, credits the destination and notifies. Its state is saved in Postgres after every step, so a restart continues where it stopped.

Each call to Accounts uses a key made of the saga id and the step, so a repeated step cannot move money twice.

## Implementation guide

Start a transfer, then read it until its status is final. The response carries a correlation id that follows the saga across services.

@example transfers startTransfer

@operations

## Events

The saga history lists each step with its outcome. When the credit fails, the saga adds the compensation: a refund to the source account. The statement of the source then shows the transfer and the refund.

## Errors and troubleshooting

A business refusal from Accounts (422 or 404) becomes a failed step and starts compensation. An infrastructure error (5xx) is retried. The codes `transfer.invalid`, `transfer.forbidden` and `transfer.not_found` come from the Transfers API itself.

A cap on transfers in flight protects the runner: above 5,000 overall or 2,000 per tenant (the defaults), a new transfer answers 503 `service_saturated` with `Retry-After`. A key that was already accepted never gets that 503. Starting a transfer also draws from the tenant's write quota; when it is spent the answer is 429 `tenant_quota_exceeded` and no saga is created.

## Scope and limits

The saga executor was measured once, on one machine, and the notes on that run say it is not a capacity claim. Checkout uses choreography for comparison, not this runner.
