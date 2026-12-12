# Roteiro de entrevista: show-and-tell de 12 a 15 minutos

English: [en/WALKTHROUGH.md](en/WALKTHROUGH.md). Glossário PT/EN: [en/GLOSSARY.md](en/GLOSSARY.md). A fonte honesta de cada afirmação é o [JOB-FIT-EN.md](JOB-FIT-EN.md) ([VAGA-FINTECH.md](VAGA-FINTECH.md) em português), conferido contra o código em 11 de dezembro de 2026.

**Em palavras simples**

- Você mostra um repositório, não slides. Abra o código e o console, fale pouco e deixe a evidência trabalhar.
- A história tem três partes: dinheiro guardado como fatos (eventos e razão), coisas falham e os livros continuam fechando, e tudo que é externo é uma porta que se troca.
- Diga o que é simulado antes de perguntarem. Gera mais confiança do que uma história polida.
- Quando citar um número, diga "medido uma vez, localmente, não é afirmação de capacidade".

## 0. Antes da chamada (5 minutos)

```bash
make up-agents        # EventStoreDB, Postgres, FakeBank, Ledger, AgentTools
make up-checkout up-transfers   # Accounts, Transfers, Identity, BFF (precisa de BFF_SESSION_KEY)
make web              # o console em http://localhost:5173 (sempre por localhost)
make demo-product     # ensaio: carga, depósito a prazo, cartão, conciliação, leitura do agente
```

Abas abertas: o README (matriz e diagrama), `docs/imagens/diagramas/a-deposit-step-by-step.pt.png`, `docs/imagens/diagramas/a-transfer-and-what-happens-when-it-fails.pt.png`, o console e https://lab.mocktstudio.com como plano B. Se algo quebrar ao vivo, veja a tabela de sintomas no [DEMO-EN.md](DEMO-EN.md).

## 1. O roteiro, minuto a minuto

O que dizer está em inglês (é o que você fala na entrevista). A glosa em português vem logo abaixo da tabela.

| Minuto | Abrir | Dizer |
|---|---|---|
| 0:00 a 1:30 | README, matriz de prova | "I built a lab to practise the parts of this job I had not shipped in production. Event Sourcing, sagas and the outbox are proven against real EventStoreDB, MongoDB, Postgres and Kafka. The banking side is simulated. I can tell you exactly where each simulation stops being true." |
| 1:30 a 3:30 | Fluxo do depósito | "A deposit is a command. The account decides and writes an event. The balance is the sum of events, so there is no balance column to corrupt." |
| 3:30 a 5:30 | `make demo-product`, depois o razão | "Money lives in a double-entry ledger in Postgres. Every journal sums to zero, and the database refuses one that does not. The invariant lives in the database, not only in code." |
| 5:30 a 8:00 | Saga com falha | "If the credit fails I cannot delete the debit, so the saga writes a new fact that refunds it. Steps after the point of no return only retry." |
| 8:00 a 9:30 | Banco simulado e conciliação | "The bank is a fake with programmable faults. The books still close. A divergence becomes an ops item with an owner and an SLA." |
| 9:30 a 11:00 | Lab público | "Same code on a small VPS behind real TLS. Move money and watch the balance update by Server-Sent Events." |
| 11:00 a 12:00 | Agentes e processo de IA | "Read-only tools, scoped and short-lived tokens, a hash-chained audit log that records refused calls too." |
| 12:00 a 15:00 | Perguntas e fecho honesto | "Here is what I would build first for your platform: per-tenant provider selection, then per-tenant limits." |

Glosa: abertura honesta; depósito é comando e evento; razão no Postgres soma zero e o banco recusa o contrário; a compensação é um fato novo; o banco falso falha de propósito e os livros fecham; o lab público mostra o mesmo código; agentes só leem; no fim, diga o que construiria primeiro.

### Fluxo A: o depósito (cerca de 2 minutos)

1. Mostre o fluxograma `a-deposit-step-by-step.pt.png`: o cliente envia o depósito com `Idempotency-Key`, a conta confere as regras, o evento é gravado, o lançamento fica balanceado, o read model atualiza, a tela atualiza.
2. No console (ou `make demo-product`, passo 1), deposite uma vez. Repita a mesma requisição com a mesma chave e mostre que nada é creditado duas vezes.
3. Diga: "Retrying is safe because the key is part of the contract."

### Fluxo B: o razão (cerca de 2 minutos)

1. `make demo-product`, o passo que imprime `balanced True, sumMinor 0`.
2. Abra [LEDGER.md](LEDGER.md), a nota "Qual razão é este?". O `Lab.Ledger` em Postgres é a fonte da verdade do dinheiro. O razão derivado antigo ([RAZAO.md](RAZAO.md)) é uma projeção dos eventos de conta.
3. Valores são `long` em unidade menor, nunca `decimal` nem `double`.

### Fluxo C: a saga com falha (cerca de 2,5 minutos)

- **Local (`make up-transfers`):** `make demo`, bloco 2. Transferência para conta inexistente: `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`.
- **Lab público, sem preparo:** as transferências entre tenants semeadas (por exemplo `bruno@us.demo.test` para `ana@uk.demo.test`) terminam `Compensated`: o débito acontece, o destino "não foi encontrado" e a saga devolve o valor. Veja [DEPLOY.md](DEPLOY.md).
- **Falha do banco simulado (local, `make up-agents`):** o banco falso tem falhas programáveis e a conciliação e os repasses são testados contra elas (`BankChaosTests`). A prova ao vivo está em [SLO.md](SLO.md): FakeBank parado sob tráfego constante, 40% das conciliações devolveram 503, o alerta de queima rápida chegou ao receptor e resolveu depois do reinício. Seja preciso: a saga de transferência move dinheiro entre contas e não chama o banco. O banco é usado por repasses e conciliação.

Depois mostre `a-transfer-and-what-happens-when-it-fails.pt.png`.

### Fluxo D: o lab público (cerca de 1,5 minuto)

- URL: https://lab.mocktstudio.com. O cadastro aberto está fechado de propósito. Usuários semeados: `ana@uk.demo.test` e `diego@uk.demo.test` (tenant uk, GBP), `bruno@us.demo.test` (us, USD), `carla@br.demo.test` (br, BRL), cada um com conta corrente e poupança. A senha da demo é a variável `DEMO_PASSWORD` do servidor: deixe-a anotada à mão, não leia de arquivo na tela.
- Faça: entre como ana, deposite, transfira para diego e veja o saldo mudar sem recarregar.
- Esteja pronto para dizer: o lab público não tem Kafka, Ledger nem observabilidade. Mostra contas e transferências com Event Sourcing, num nó só e sem backup.

## 2. As 12 perguntas mais difíceis

Resposta em tópicos, em inglês simples, com a glosa em português.

**1. Why Event Sourcing here? (Por que Event Sourcing aqui?)**
Money is a history of facts. Events give audit trail, replay and balance at a past date. A projection rebuilt from the stream makes the read side disposable.
PT: dinheiro é história de fatos; evento dá auditoria, replay e saldo em data passada.

**2. What are the trade-offs? (Quais os custos?)**
Reads need a projection and it lags. Events must be versioned forever (the upcasting chain is validated at startup). Debugging is harder. The snapshot is a cache, never the truth. Not for simple CRUD.
PT: projeção atrasa; versão de evento para sempre; snapshot é cache; não serve para CRUD simples.

**3. What happens under failure? (O que acontece numa falha?)**
Outbox writes state and message in one transaction, consumers dedupe by event id. Compensation is a new event, steps after the pivot retry. Saga state is saved on every transition, so a restart does not debit twice. `BankChaosTests` cover duplicates, reordering and 5xx. Volunteer the weak point: the saga executor was slow under load and was fixed with parallelism and admission control (503 with Retry-After).
PT: outbox, compensação, retomada, caos no banco falso; admita que o executor era lento.

**4. How is financial consistency guaranteed? (Como se garante a consistência financeira?)**
`long` in minor units; `Journal.Create` refuses unbalanced; Postgres refuses UPDATE, DELETE and a journal that does not sum to zero; idempotency key and a unique reference per tenant; reconciliation against the bank. Caveat: Postgres tests skip without infrastructure.
PT: invariante no código e no banco, idempotência, conciliação; testes de Postgres pulam sem infraestrutura.

**5. How did you use AI and verify quality? (Como usou IA e verificou a qualidade?)**
`AGENTS.md`, architecture tests that break the build, warnings as errors, secret scan in the hook and in CI, review rules with commands. I break a rule on purpose to see the test fail. Limits: adherence was not measured, no record of which changes an agent wrote, model routing not built.
PT: regras escritas e testes que quebram o build; não medi aderência nem registrei autoria.

**6. How do you plan to scale the platform? (Como escalar?)**
Measured once, locally: reads about 5,000 per second, deposits saturate near 575 per second, transfers accepted about 758 per second at first, and about 130 per second end to end after the executor fix in a small step. Not a capacity claim: one node, one run per mode, the load generator shared the machine. Next: partition limits by tenant, then place a heavy tenant on its own data instance. Not built.
PT: números locais sem afirmar capacidade; próximo passo é por tenant.

**7. How do you isolate tenants? (Como isola tenants?)**
Tenant from the token, applied in command, event, read model and ledger account name. Never from an argument. Another tenant's account returns the same 404 as a missing one. Limit: logical isolation only, no stream or database per tenant, and the filter is a convention plus a review rule.
PT: tenant vem do token; isolamento lógico, não físico.

**8. Noisy neighbor? (Vizinho barulhento?)**
Exists: per-caller rate limit and a write bulkhead (128 concurrent, then 503). Missing: a per-tenant quota, because the key is the subject. Design: partition both by tenant.
PT: há limite por chamador e bulkhead por processo; falta cota por tenant.

**9. How would you add a new bank? (Como adicionar um banco novo?)**
A 3-method adapter behind `IBankingProvider`, map the webhook to `BankEvent`, pass the contract suite, configure. Missing: per-tenant selection (today one bank for all). I do not claim 45 days or any number.
PT: adaptador de 3 métodos e suíte de contrato; falta escolher por tenant; não prometa prazo.

**10. What is NOT done? (O que NÃO está feito?)**
Nothing ran against a real bank, card network, KYC, Plaid, Stripe or Service Bus. Bicep never compiled. No per-tenant provider or quota, no physical isolation. Merchant benefit is a cash reward with the merchant as a string. No production experience on this system, no compliance claim.
PT: diga antes que perguntem.

**11. Why two sources of truth? (Por que duas fontes?)**
The aggregate answers "may this happen", the ledger answers "where is the money". They can disagree after a bug and reconciliation makes it visible. It is deliberate, and the first choice I expect them to challenge.
PT: duas de propósito; a conciliação torna a divergência visível.

**12. Browser and agent safety? (Segurança do navegador e do agente?)**
No token in the browser: the BFF keeps tokens encrypted, the browser has an HttpOnly SameSite=Strict cookie, CSRF needs a header plus an Origin check. An XSS can still act as the user while the page is open. Agent tools are read-only, scoped, short-lived, tenant from the token, hash-chained audit log including refused calls.
PT: sem token no navegador; XSS ainda age com a página aberta; agente só lê e tudo é auditado.

## 3. Afirmações a evitar

Da seção 5 do [JOB-FIT-EN.md](JOB-FIT-EN.md):

- "Pronto para produção" ou qualquer número de capacidade (uma máquina, um nó, Docker, degraus de 10 s, uma execução por modo).
- "Multi-tenant com isolamento físico" (o isolamento é lógico).
- "Resolve o vizinho barulhento" (há limite por chamador e bulkhead por processo, nada por tenant).
- "Adicionar um banco leva N dias" (não há segundo provedor nem seleção por tenant).
- "Integrado com Griffin, Plaid, Stripe ou Service Bus" (nada rodou contra o real).
- "Implantado no Azure" (o Bicep nunca foi compilado).
- "O benefício do comerciante está modelado" (a recompensa em dinheiro está, com o comerciante como texto).
- "O token está seguro contra XSS" (o BFF impede roubo de token, não ações feitas pela página aberta).
- "Em conformidade" com FCA, PSD2 ou PCI (o lab mostra a forma dos controles).
- "Experiência em produção neste sistema" (é um laboratório de estudo).
- "Medi que o agente segue as regras" (as regras de revisão são texto, só as que têm comando são aplicadas).
- "Keycloak provado em todo lugar" (os testes precisam de um realm no ar).

## 4. Frases preferidas (inglês)

| Prefira | Evite |
|---|---|
| "transaction volume" | "assets per second" |
| "Event Sourcing" | "Event Source" |
| "your engineering team" | "your guys" |
| "how do you plan to scale the platform?" | "is it scalable?" |
| "measured once, locally, not a capacity claim" | "it handles N per second" |
| "simulated behind a port" | "integrated" |

## 5. O que não foi verificado

O roteiro foi escrito a partir dos documentos e da auditoria. Os comandos (`make demo-product`, `make demo`) não foram reexecutados nesta escrita e o lab público não foi aberto. Faça o ensaio da seção 0 na véspera.
