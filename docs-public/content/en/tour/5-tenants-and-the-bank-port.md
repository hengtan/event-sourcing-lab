---
title: Tenants and the bank port
short: Tenants and the bank port
lead: The tenant travels from the token to the ledger account, and money leaves through one port.
icon: bank
diagram: tenant-and-bank-port
sources:
  - docs/en/MULTITENANCY.md
  - docs/BANCO-SIMULADO.md
  - docs/PROVEDORES.md
  - docs/diagramas/fontes/tenant-and-bank-port.json
  - docs/en/LEDGER.md
links:
  - FakeBank | area:fakebank
  - Decision: a port for the bank | decision:bank-port
  - Decision: a cell for the large tenant | decision:ledger-cells
---
Each partner bank is a tenant with its own currency, time zone and language. The tenant is read from the token and carried by every command, event, read model row and ledger account.

Data of another tenant answers 404, identical to data that does not exist, so guessing an id confirms nothing.

The tenant catalog is also a gate. A token of a tenant the catalog does not know, or of a tenant switched off, is refused by the ledger on every route, and a journal is only booked in a currency the tenant allows.

Money leaves through the `IBankingProvider` port. Each tenant can be routed to its own bank provider by configuration, with its own client, timeout, retry, circuit breaker and bulkhead, so a failing bank for one tenant does not stop the others. A tenant without a route has no bank: the payout is refused before any money is held, never sent to another tenant's bank. Two adapters with different wire protocols run against FakeBank, a simulator with programmable faults. The demo still runs one bank for every tenant.

Storage can be split too, for the ledger journals. Each tenant is placed in a cell, a Postgres database or schema with its own pool and write bulkhead, so a large tenant that locks its cell does not hold up tenants of other cells. A tenant moves between cells only when both sides add up to the same money; until then it stays where it was. Physical isolation of the rest of the data is not built: account streams, read models and the ops queue are still shared, and the demo runs one cell.
