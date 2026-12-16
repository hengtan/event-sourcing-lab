---
title: Tenants and the bank port
short: Tenants and the bank port
lead: The tenant travels from the token all the way to the ledger account, and money leaves through a single port.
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
Each partner bank is a tenant with its own currency, time zone and language. The tenant is read from the token and then carried by every command, event, read model row and ledger account.

Asking for another tenant's data returns 404, exactly like asking for data that does not exist, so guessing an id confirms nothing. In the ledger that separation lives in the database too: with row level security, Postgres only returns the rows of the tenant the transaction declared and refuses a write for another tenant, so a query without a filter leaks nothing.

The tenant catalog works as a gate as well. The ledger refuses, on every route, a token whose tenant the catalog does not know or has switched off, and it only books a journal in a currency the tenant allows.

Money leaves through the `IBankingProvider` port. Configuration can route each tenant to its own bank provider, with its own client, timeout, retry, circuit breaker and bulkhead, so a failing bank for one tenant does not stop the others. A tenant without a route has no bank at all: its payout is refused before any money is held, and it is never sent to another tenant's bank. Two adapters with different wire protocols run against FakeBank, a simulator with programmable faults, although the demo still runs one bank for every tenant.

Storage can be split as well, at least for the ledger journals. Each tenant is placed in a cell, which is a Postgres database or schema with its own pool and write bulkhead, so a large tenant that locks its cell does not hold up tenants in other cells. A tenant moves to another cell only when both sides add up to the same money, and until then it stays where it was. Physical isolation for the rest of the data is not built yet: account streams, read models and the ops queue are still shared, and the demo runs a single cell.
