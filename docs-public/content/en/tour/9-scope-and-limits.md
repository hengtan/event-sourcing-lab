---
title: Scope and limits
short: Scope and limits
lead: What tests or a live run prove, what is simulated, and what is not proven.
icon: logs
sources:
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
  - docs/ROADMAP-PRODUTO.md
  - docs/AGENTES.md
  - docs/BANCO-SIMULADO.md
  - docs/en/MULTITENANCY.md
  - docs/en/KEDA-SCALING.md
links:
  - Decisions | decisions
  - Updates | updates
---
Nothing on this page is a claim about a production system. The three columns show what a test or a live run checks, what a simulator stands in for, and what has never been checked at all.

<div class="limits">
<section><h3>Proven</h3><ul><li>Append with expected revision, snapshots, replay and projections rebuilt from the stream, against real EventStoreDB and MongoDB.</li><li>Orchestrated transfer with compensation, a restart mid-saga without a double debit, and a parked transfer that staff release without the money moving twice.</li><li>Outbox, inbox, dead letter and trace propagation against real Postgres and Kafka.</li><li>Per-account order across 6 partitions while consumers join, leave cleanly and are killed with SIGKILL, with every effect applied once.</li><li>Balanced journals, a trial balance that sums to zero, and reconciliation against bank statements. In Compose the ledger runs as a Postgres role that can't change, delete or truncate the book, and a daily check finds a balance edited behind its back.</li><li>Tenant isolation tests, and SLO alerts that reached Alertmanager and resolved.</li></ul></section>
<section><h3>Simulated</h3><ul><li>The core bank: FakeBank, with timeouts, duplicate and reordered webhooks.</li><li>The card network and the KYC provider, while the identity issuer is the lab's own.</li><li>Azure Service Bus: an in-process simulator behind the same contract tests.</li><li>Open banking and payment adapters, built against documented contracts, whose sandbox tests never ran.</li></ul></section>
<section><h3>Not proven</h3><ul><li>A real bank, real settlement times and cut-off windows.</li><li>Regulatory approval, strong customer authentication and card scheme certification.</li><li>Capacity: one local load run, one node of each thing. KEDA scaling on Kafka lag was watched live on a single-node local k3s, which proves the behavior, not capacity.</li><li>The Azure design, which was never deployed. It compiles and passes the linter in CI, but without a subscription there is no what-if run.</li><li>An MCP client from a third party, and token revocation for agents.</li></ul></section>
</div>

In the reference run, CI run 49742338893 from 16 December 2026, 4,302 test executions passed, 334 were skipped and none failed, counting every CI step that reports tests one by one. The Schemathesis stage isn't in that count, because it compares classes of finding with a baseline; it passed with every class already known. Most of the skips are tests that need infrastructure and pass in an integration job of the same run, while 20 .NET tests ran nowhere because their keys or their infrastructure weren't there. The [requirements](requirements) page breaks the run down by step and labels the 44 requirements by evidence: 23 proven, 5 simulated, 9 measured and 7 not proven.
