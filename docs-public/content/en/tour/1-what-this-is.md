---
title: What this is
short: What this is
lead: A multi-tenant money platform where every change is an event, built on .NET 9 with a double-entry ledger, a saga for transfers and a React console.
icon: aggregate
image: live-console
sources:
  - README.md
  - docs/ARQUITETURA.md
  - docs-site/content/manifest.json
  - docs/imagens/live-console-light.png
  - docs/DEPLOY.md
links:
  - Architecture overview | architecture
  - Scope and limits | step:9
---
Customers hold accounts. Every change to an account is stored as an event, and the balance is the sum of those events, never an edited column.

Money lives in a double-entry ledger in Postgres. Everything external (a core bank, a card network, KYC, a service bus) is simulated behind ports, and every page says where the simulation stops being true.

The platform is 11 services with OpenAPI contracts. The console you see here is the same React app that runs on the live demo, and the API reference lets you sign in there and call the endpoints of the services the demo runs (Identity, Accounts and Transfers).
