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
| Web session security | A BFF keeps the access and refresh tokens server side, encrypted at rest, and the browser holds only an HttpOnly cookie. CSRF is a custom header plus an Origin check. Silent refresh is single-flight, with a Redis lock across replicas | `docs/BFF.md`, `docs/SEGURANCA-WEB.md` |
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

**Where does the browser keep the token?**
Nowhere. The console talks to a BFF on its own origin, and the session is an opaque id in an HttpOnly, SameSite=Strict cookie. The BFF holds the tokens encrypted in Redis, adds the bearer when it proxies to a service, and refreshes it before it expires. An XSS can still make requests as the user while the page is open, because it runs in the origin, but it cannot carry a token away. I can show the Playwright spec that checks `document.cookie`, storage, and that no request carries an Authorization header.

**Why SameSite=Strict, and how do you stop CSRF?**
The console is one origin with its own login form, so no flow needs the cookie on a cross-site navigation. On top of that, every unsafe request needs an `X-Lab-Csrf` header and an allowed Origin, otherwise 403. A cross-site page cannot send the header without a preflight and CORS is off.

**What happens if two replicas refresh the same session at once?**
The identity provider treats a reused refresh token as theft and revokes the whole family, so a naive double refresh logs the user out. The BFF takes a Redis lock, re-reads the session after getting it, and only the winner refreshes. If the process dies between the refresh and the write, the user signs in again; I list that as a known limit.

**What would you do first with the real core bank?**
Run the same contract suite that the simulator passes against its sandbox, then turn on the fault scenarios the simulator already models: duplicates, reordering, delays and 5xx.

## What not to claim

- That anything ran against a real bank, card network, KYC provider, Plaid or Stripe. It did not.
- That the Azure design was deployed. It was never compiled.
- Capacity or production performance. There is one local load run in [CARGA.md](CARGA.md) (Portuguese): on one Apple M2 machine, one node, Docker, 10 second steps, one execution per mode, relaxed limits, reads reached about 5,000 per second, deposits saturated near 575 per second, and `POST /transfers` accepted about 758 per second. After a fix (parallel executor, admission control that answers 503) the saga executor completed about 130 per second end to end in a small step. This is not a capacity claim: the load generator shared the machine, and multi-node and production load were not measured.
- Compliance. The lab shows the shape of the controls, not a certification.
- That the BFF makes XSS harmless. It removes token theft, not actions taken from the open page. It also was not run behind real TLS with the `__Host-` cookie in a browser, and the nginx file was not syntax checked.

## Ten-minute path

Follow `docs/DEMO-EN.md`. Start with `make demo-product`, then the failure section, then the agent section, and finish on the proof matrix in the README.
