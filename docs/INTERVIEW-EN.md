# Interview guide

How to talk about this repository for a Senior .NET backend role on an event-sourced, multi-tenant fintech platform. Every claim maps to something you can open and run.

## The honest framing

Open with this. It builds more trust than a polished story.

> "I built a lab to practise the parts of this job I had not shipped in production. Event sourcing, sagas and the outbox are proven against real EventStoreDB, MongoDB, Postgres and Kafka. The banking side is simulated: a fake core bank, a fake card network, a fake service bus. I can tell you exactly where each simulation stops being true."

## Job spec to evidence

| The role asks for | What exists | Where to look |
|---|---|---|
| Event sourcing, CQRS, sagas | Accounts on EventStoreDB with snapshot, projection, replay and upcasting. Transfers as an orchestrated saga with compensation and a pivot. Checkout as a six-service choreography | `docs/CONCEITOS.md`, `docs/ORQUESTRACAO-VS-COREOGRAFIA.md` |
| At-least-once messaging | Outbox, inbox, dead letter, correlation id. A broker port with Kafka and a Service Bus simulator behind one contract suite | `docs/MENSAGERIA.md`, `docs/DUAL-WRITE.md` |
| Double-entry ledger | Append-only, balanced journals in Postgres, a trial balance that must sum to zero | `docs/LEDGER.md`, `docs/RAZAO.md` |
| Payment state machines | Term deposit, card payment (authorize, capture, settle, reverse, refund) and payout, each an explicit state machine | `docs/LEDGER.md`, `docs/CARTOES-REDE.md` |
| Reconciliation | Bank lines against book lines, divergences become ops items with an owner and an SLA | `docs/BANCO-SIMULADO.md`, `docs/OPERACOES.md` |
| BaaS and webhooks, idempotency | A fake core bank with programmable faults, signed webhooks, idempotency keys end to end | `docs/BANCO-SIMULADO.md`, `docs/PROVEDORES.md` |
| Provider neutrality | Ports for bank, KYC, open banking and PSP, with simulated adapters and sandbox adapters that only run with your keys | `docs/PROVEDORES.md` |
| Multi-tenancy, RBAC, Keycloak | Tenant in the token, tenant-scoped commands, events and data, per-tenant currency and time zone, roles, Keycloak realm | `docs/MULTITENANCY.md`, `docs/AUTENTICACAO.md` |
| Observability, CI/CD | Traces across services, metrics, SLOs with burn-rate alerts, Alertmanager, CI on every push | `docs/OBSERVABILIDADE.md`, `docs/SLO.md`, `docs/ENTREGA.md` |
| Agentic engineering practices | `AGENTS.md`, review rules, secret scan in a pre-commit hook and in CI | `docs/AGENTES.md`, `docs/REVIEW-RULES.md` |
| Tools for AI agents with scoped permissions and audit | A read-only MCP server, scoped agent tokens, a hash-chained audit log | `docs/AGENTES.md` |
| Azure | A Bicep design and a Service Bus simulator. Not deployed | `deploy/azure/main.bicep`, `docs/ENTREGA.md` |

## Questions you should be ready for

**Why is the ledger the source of truth and not the account aggregate?**
The aggregate answers "may this happen". The ledger answers "where is the money". They can disagree after a bug, and the reconciliation job exists to detect that. I kept both on purpose so the disagreement is observable.

**How do you avoid double-spending under concurrency?**
Expected revision on the append, with retry on conflict. The proof is a test: four simultaneous withdrawals on an account holding 100, exactly three succeed, against the real event store.

**What happens if the process dies between writing state and publishing the event?**
That is the dual write problem. State and the outgoing message are written in one transaction (outbox) and a relay publishes later. Delivery is at least once, so every consumer dedupes by event id.

**How do you compensate a saga when a step cannot be undone?**
You do not delete the event. The saga records a reversing entry. Steps after the pivot are retried, never compensated. I can show the transfer that debits the source, fails to credit the destination and refunds.

**How do you keep one tenant out of another's data?**
The tenant comes from the token and is applied at the command, the stream name and the query. It never comes from a request argument. A test pins it: `The_tenant_always_comes_from_the_token_whatever_the_arguments_say`.

**How do you give an AI agent access to financial data safely?**
Read-only tools, a token with explicit scopes and a short life, the tenant fixed by the token, and a hash-chained audit log of every call including the refused ones. The ledger reader is physically unable to send anything but GET.

**What would you do first with the real core bank?**
Run the same contract suite that the simulator passes against its sandbox, then turn on the fault scenarios the simulator already models: duplicates, reordering, delays and 5xx.

## What not to claim

- That anything ran against a real bank, card network, KYC provider, Plaid or Stripe. It did not.
- That the Azure design was deployed. It was never compiled.
- Performance numbers. None were measured.
- Compliance. The lab shows the shape of the controls, not a certification.

## Ten-minute path

Follow `docs/DEMO-EN.md`. Start with `make demo-product`, then the failure section, then the agent section, and finish on the proof matrix in the README.
