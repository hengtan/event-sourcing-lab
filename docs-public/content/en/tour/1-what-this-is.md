---
title: What this is
short: What this is
lead: A multi-tenant money platform on .NET 9 where every change is an event, with a double-entry ledger, a saga for transfers and a React console.
icon: aggregate
image: live-console
sources:
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
  - docs/ARQUITETURA.md
  - docs-site/content/manifest.json
  - docs/imagens/live-console-light.png
  - docs/DEPLOY.md
links:
  - Architecture overview | architecture
  - Scope and limits | step:9
---
Customers hold accounts, and every change to an account is stored as an event. The balance is simply the sum of those events, so nobody ever edits a balance column.

The money itself lives in a double-entry ledger in Postgres. Everything outside the platform, such as a core bank, a card network, KYC and a service bus, is simulated behind ports, and every page tells you where the simulation stops matching the real thing.

The platform is 11 services with OpenAPI contracts. The console you see here is the same React app that runs on the live demo, and from the API reference you can sign in to the demo and call the endpoints of the services it runs: Identity, Accounts and Transfers.
