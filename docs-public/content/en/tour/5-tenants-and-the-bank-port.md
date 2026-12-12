---
title: Tenants and the bank port
short: Tenants and the bank port
lead: The tenant travels from the token to the ledger account, and money leaves through one port.
icon: bank
diagram: tenant-and-bank-port
sources:
  - docs/en/MULTITENANCY.md
  - docs/BANCO-SIMULADO.md
  - docs/diagramas/fontes/tenant-and-bank-port.json
links:
  - FakeBank | area:fakebank
  - Decision: a port for the bank | decision:bank-port
---
Each partner bank is a tenant with its own currency, time zone and language. The tenant is read from the token and carried by every command, event, read model row and ledger account.

Data of another tenant answers 404, identical to data that does not exist, so guessing an id confirms nothing.

Money leaves through the `IBankingProvider` port. Today an HTTP adapter talks to FakeBank, a simulator with programmable faults. Choosing the adapter per tenant is not built.
