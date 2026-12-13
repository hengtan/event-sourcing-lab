---
title: Scope and limits
short: Scope and limits
lead: What is proven by tests or a live run, what is simulated, and what is not proven.
icon: logs
sources:
  - README.md
  - docs/ROADMAP-PRODUTO.md
  - docs/AGENTES.md
  - docs/BANCO-SIMULADO.md
  - docs/en/MULTITENANCY.md
links:
  - Decisions | decisions
  - Updates | updates
---
Nothing on this page is a claim about a production system. The columns show what a test or a live run checks, what is replaced by a simulator, and what has never been checked.

<div class="limits">
<section><h3>Proven</h3><ul><li>Append with expected revision, snapshots, replay and projections rebuilt from the stream, against real EventStoreDB and MongoDB.</li><li>Orchestrated transfer with compensation, and a restart mid-saga without a double debit.</li><li>Outbox, inbox, dead letter and trace propagation against real Postgres and Kafka.</li><li>Balanced journals, a trial balance that sums to zero, and reconciliation against bank statements.</li><li>Tenant isolation tests, and SLO alerts that reached Alertmanager and resolved.</li></ul></section>
<section><h3>Simulated</h3><ul><li>The core bank: FakeBank, with timeouts, duplicate and reordered webhooks.</li><li>The card network and the KYC provider. The identity issuer is the lab's own.</li><li>Azure Service Bus: an in-process simulator behind the same contract tests.</li><li>Open banking and payment adapters, built against documented contracts. Their sandbox tests never ran.</li></ul></section>
<section><h3>Not proven</h3><ul><li>A real bank, real settlement times and cut-off windows.</li><li>Regulatory approval, strong customer authentication and card scheme certification.</li><li>Capacity: one local load run, one node of each thing.</li><li>The Azure design was never deployed. It compiles and passes the linter in CI; without a subscription there is no what-if.</li><li>An MCP client from a third party, and token revocation for agents.</li></ul></section>
</div>

The last full test run passed about 600 tests, with 17 skipped because Keycloak, provider sandboxes or specific brokers were not available.
