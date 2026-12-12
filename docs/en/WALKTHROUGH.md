# Interview walkthrough: a 12 to 15 minute show-and-tell

Portuguese version: [../ENTREVISTA-ROTEIRO.md](../ENTREVISTA-ROTEIRO.md). Terms in both languages: [GLOSSARY.md](GLOSSARY.md). The honest source for every claim below is [../JOB-FIT-EN.md](../JOB-FIT-EN.md), which was checked against the code on 11 December 2026.

**In plain words**

- You are showing one repository, not a slide deck. Open the code and the console, say little, and let the evidence talk.
- The story has three beats: money is stored as facts (events and a ledger), things fail and the books still close, and everything external is a port you can swap.
- Say what is simulated before they ask. It builds more trust than a polished story.
- Where a number appears, say "measured once, locally, not a capacity claim".

## 0. Before the call (5 minutes)

```bash
make up-agents        # EventStoreDB, Postgres, FakeBank, Ledger, AgentTools
make up-checkout up-transfers   # Accounts, Transfers, Identity, BFF (needs BFF_SESSION_KEY)
make web              # the console at http://localhost:5173 (always through localhost)
make demo-product     # dry run: fund, term deposit, card, reconcile, agent read
```

Open these tabs: the README (proof matrix and overview diagram), `docs/imagens/diagramas/a-deposit-step-by-step.png`, `docs/imagens/diagramas/a-transfer-and-what-happens-when-it-fails.png`, the console, and https://lab.mocktstudio.com as the fallback if your laptop misbehaves. If something breaks live, see "If something goes wrong live" in [DEMO.md](DEMO.md).

## 1. The script, minute by minute

| Minute | Open | Say (plain English) |
|---|---|---|
| 0:00 to 1:30 | README, proof matrix | "I built a lab to practise the parts of this job I had not shipped in production. Event Sourcing, sagas and the outbox are proven against real EventStoreDB, MongoDB, Postgres and Kafka. The banking side is simulated: a fake core bank, a fake card network, a fake service bus. I can tell you exactly where each simulation stops being true." |
| 1:30 to 3:30 | The deposit flow (below) | "A deposit is a command. The account decides, and writes an event. The balance is the sum of events, so there is no balance column to corrupt. A read model updates a moment later for fast reads." |
| 3:30 to 5:30 | `make demo-product`, then the ledger | "Money lives in a double-entry ledger in Postgres. Every journal sums to zero, and the database refuses a journal that does not, and refuses UPDATE and DELETE. The invariant lives in the database, not only in code." |
| 5:30 to 8:00 | Saga with failure (below) | "A transfer debits the source, then credits the destination. If the credit fails, I cannot delete the debit. The saga writes a new fact that refunds it. Steps after the point of no return only retry." |
| 8:00 to 9:30 | Simulated bank and reconciliation | "The core bank is a fake with programmable faults: duplicates, reordering, 5xx, timeouts. The books still close. A divergence becomes an ops item with an owner and an SLA, it is never fixed silently." |
| 9:30 to 11:00 | Public lab | "This is the same code on a small VPS behind real TLS. Sign in, move money, watch the balance update by Server-Sent Events." |
| 11:00 to 12:00 | Agents and AI process | "The agent tools are read-only, scoped, short-lived, and every call, including refused ones, lands in a hash-chained audit log." |
| 12:00 to 15:00 | Questions, then the honest close | "Here is what I would build first for your platform: per-tenant provider selection, then per-tenant limits." |

### Flow A: a deposit (about 2 minutes)

1. Show the beginner flowchart `a-deposit-step-by-step.png`: the client sends a deposit with an `Idempotency-Key`, the account checks the rules, an event is stored, a journal is balanced, the read model updates, the screen updates.
2. In the console (or `make demo-product`, step 1), deposit once. Repeat the same request with the same key and show that nothing is credited twice.
3. Say: "Retrying is safe because the key is part of the contract. That is true for every write that moves money."

### Flow B: the ledger (about 2 minutes)

1. `make demo-product`, the step that prints `balanced True, sumMinor 0`.
2. Open `docs/en/LEDGER.md`, "Which ledger document is which". Say: "The Postgres Lab.Ledger service is the source of truth for money. An older derived journal (RAZAO) exists as a projection of the account events."
3. Mention money is `long` in minor units, never `decimal` or `double`.

### Flow C: the saga with a failure (about 2.5 minutes)

Pick the variant that matches what you started:

- **Local, any machine with `make up-transfers`:** `make demo`, block 2. A transfer to a non-existent account shows `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`.
- **Public lab, no setup:** the seeded cross-tenant transfers (for example `bruno@us.demo.test` to `ana@uk.demo.test`) end `Compensated`: the debit happens, the destination is "not found", and the saga refunds. See [DEMO.md](DEMO.md), part C.
- **Simulated bank failure (local, `make up-agents`):** the fake bank has programmable faults and the reconciler and payouts are tested against them (`BankChaosTests`). The live proof is in [../SLO.md](../SLO.md) (Portuguese): FakeBank stopped under steady traffic, 40 percent of reconciliations returned 503, the fast-burn alert reached the alert sink and resolved after the restart. Be precise: the transfer saga moves money between accounts, it does not call the bank. The bank is used by payouts and reconciliation.

Then show `a-transfer-and-what-happens-when-it-fails.png`.

### Flow D: the public lab (about 1.5 minutes)

- URL: https://lab.mocktstudio.com. Open sign-up is closed on purpose. Users are seeded: `ana@uk.demo.test` and `diego@uk.demo.test` (tenant uk, GBP), `bruno@us.demo.test` (us, USD), `carla@br.demo.test` (br, BRL). Each has a current and a savings account. The demo password is in the server environment (`DEMO_PASSWORD`): have it ready, do not read it from a file on camera.
- Do: sign in as ana, deposit, transfer to diego, and watch the balance move without a reload.
- Be ready to say: the public lab has no Kafka, no Ledger service and no observability stack. It shows accounts and transfers with Event Sourcing, on a single node with no backup. See [DEMO.md](DEMO.md), part C.

## 2. The 12 hardest questions

Each answer is an outline: say it in your own words. The Portuguese gloss after "PT" is only there so you can check you understood the idea.

**1. Why Event Sourcing here?**
Money is a history of facts, and a regulator or a support agent asks "what happened", not only "what is the balance". Events give a full audit trail, replay, and balance at a past date for free. A projection rebuilt from the stream makes the read side disposable.
PT: dinheiro é uma história de fatos; o evento dá auditoria, replay e saldo em data passada.

**2. What are the trade-offs?**
Reads need a projection, and a projection lags (eventual consistency). Event shapes must be versioned forever (I validate the upcasting chain at startup). Debugging is harder than reading one row. The stream grows, so a snapshot is a cache, never the truth. I would not use it for a simple CRUD screen.
PT: leitura precisa de projeção e atrasa; eventos têm versão para sempre; o snapshot é cache.

**3. What happens under failure?**
Four cases, each with a test. The process dies between state and message: the outbox writes both in one transaction and consumers dedupe by event id. A step fails mid-saga: compensation is a new event, steps after the pivot retry. The orchestrator dies: the saga state is saved on every transition, so it resumes without a double debit. The bank misbehaves: duplicates, reordering and 5xx are in `BankChaosTests` and the books still close. Weak point I volunteer: under load the saga executor was slow, and I fixed it with parallelism and admission control (503 with Retry-After).
PT: outbox, compensação, retomada após queda, caos no banco falso.

**4. How is financial consistency guaranteed?**
Layers: money is `long` in minor units; `Journal.Create` refuses an unbalanced journal; Postgres tables refuse UPDATE and DELETE and a deferred trigger refuses a journal that does not sum to zero; every write needs an idempotency key and a unique reference per tenant; a reconciliation compares books with the bank. Honest caveat: the Postgres tests skip without infrastructure, and the two sources (EventStoreDB accounts and the Postgres ledger) are deliberate and reconciled, not one.
PT: invariante no banco, chave de idempotência, conciliação.

**5. How did you use AI, and how did you verify quality?**
Process: a written rule file (`AGENTS.md`), architecture tests that break the build if a layer rule is violated, warnings as errors, a secret scan in the pre-commit hook and in CI, and review rules where each has a command. I break a rule on purpose to see the test fail. Honest limits: I did not measure how well an agent follows the rules, and there is no record of which changes an agent wrote. Model routing for cost is not built. Idea if asked: cheap model for mechanical tasks, the strongest for ledger, security and migrations, decided by file path.
PT: regras escritas, testes que quebram o build, varredura de segredo; não medi aderência do agente.

**6. How do you plan to scale the platform? (and, from your side, "how would you scale this?")**
Say what was measured: one local run on one machine, reads about 5,000 per second, deposits saturate near 575 per second, transfers accepted about 758 per second at first. The slow part was a serial saga executor, now parallel (about 130 per second end to end in a small step) with admission control. Say clearly: this is not a capacity claim, it is one node, one run per mode, and the load generator shared the machine. Path forward: partition limits by tenant, then place a heavy tenant on its own data instance. Not built yet.
PT: números locais, sem afirmar capacidade; próximo passo é limite e dados por tenant.

**7. How do you isolate tenants?**
The tenant comes from the token and is applied in the command, the event, the read model and the ledger account name (`tenant:type:owner:currency`). It never comes from a request argument. Another tenant's account returns the same 404 as a missing one. Honest limit: isolation is logical, there is no stream or database per tenant, and the tenant filter is a convention plus a review rule, not an automatic scan. The Ledger does not yet read the `TenantCatalog`.
PT: tenant do token, isolamento lógico, não físico.

**8. What about a noisy neighbor?**
What exists: a per-caller rate limit (sliding window per signed-in subject or IP) and a write bulkhead (128 concurrent, then 503 with Retry-After). What does not exist: a per-tenant quota. The limit key is the subject, so one tenant with many customers can use more than its share. Design: partition both the limit and the bulkhead by tenant, then map tenant to a data instance.
PT: protege contra chamador abusivo, não um tenant contra o outro.

**9. How would you add a new bank?**
Write a 3-method adapter behind the `IBankingProvider` port, map the webhook to `BankEvent`, pass the same contract suite the simulators pass, then configure it. The missing piece is per-tenant selection: today one bank is registered for every tenant. That is what I would build first. I do not claim 45 days or any number, because real lead times (file formats, cut-off windows) cannot be learned from simulators.
PT: adaptador de 3 métodos e suíte de contrato; falta escolher o adaptador por tenant.

**10. What is NOT done?**
Say it before they find it: nothing ran against a real bank, card network, KYC provider, Plaid, Stripe or Service Bus. The Azure Bicep was never compiled or deployed. No per-tenant provider, no per-tenant quota, no physical isolation. The merchant benefit is modelled as a cash reward, the merchant is a string. No production experience on this system. Not a compliance claim.
PT: o que é simulado e o que nunca rodou.

**11. Why two sources of truth, the account events and the ledger?**
The aggregate answers "may this happen", the ledger answers "where is the money". They can disagree after a bug, and the reconciliation exists to make that visible. I kept both on purpose, and I can defend it, but it is the first design choice I would expect you to challenge.
PT: duas fontes de propósito, a conciliação detecta divergência.

**12. How do you keep the browser safe, and what does the agent endpoint expose?**
The browser holds no token: the BFF keeps tokens encrypted server side and the browser has an HttpOnly, SameSite=Strict cookie. CSRF needs a custom header plus an Origin check. Honest limit: an XSS can still act as the user while the page is open, it just cannot carry a token away. The agent tools are read-only (GET only), scoped, short-lived, tenant fixed by the token, with a hash-chained audit log that also records refused calls.
PT: sem token no navegador; XSS ainda age enquanto a página está aberta.

## 3. Claims to avoid

From section 5 of [../JOB-FIT-EN.md](../JOB-FIT-EN.md):

- "Production ready" or any capacity number. The load run was one machine, one node, Docker, 10 s steps, one execution per mode.
- "Multi-tenant with physical isolation". Isolation is logical.
- "Solves the noisy neighbor". There is a per-caller limit and a per-process bulkhead, nothing per tenant.
- "Adding a bank takes N days". There is no second provider and no per-tenant selection.
- "Integrated with the core provider, Plaid, Stripe or Service Bus". Nothing ran against the real thing.
- "Deployed on Azure". The Bicep was never compiled.
- "The merchant benefit is modelled". The cash reward is modelled, with the merchant as a string.
- "The token is safe against XSS". The BFF prevents token theft, not actions taken from the open page.
- "Compliant" (FCA, PSD2, PCI). The lab shows the shape of the controls.
- "Production experience on this system". It is a study lab.
- "I measured that the agent follows the rules". The review rules are text, only those with a command are enforced.
- "Keycloak is proven everywhere". The tests need a running realm.

## 4. Phrases to prefer

| Prefer | Avoid |
|---|---|
| "transaction volume" | "assets per second" |
| "Event Sourcing" | "Event Source" |
| "your engineering team" | "the dev team over there" |
| "how do you plan to scale the platform?" | "is it scalable?" |
| "measured once, locally, not a capacity claim" | "it handles N per second" |
| "simulated behind a port" | "integrated" |

## 5. Closing line

"What I proved, what I simulated, and what I cannot prove without the real provider are all in the README matrix. If you want to see any of them fail on purpose, pick one."

## 6. Not verified here

This script was written from the docs and the audit. The commands (`make demo-product`, `make demo`) were not re-run when it was written, and the public lab was not opened. Run the dry run in section 0 the day before.
