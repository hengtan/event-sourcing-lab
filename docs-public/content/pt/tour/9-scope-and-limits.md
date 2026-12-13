---
title: Escopo e limites
short: Escopo e limites
lead: O que é provado por testes ou por uma execução real, o que é simulado e o que não está provado.
icon: logs
sources:
  - README.md
  - docs/ROADMAP-PRODUTO.md
  - docs/AGENTES.md
  - docs/BANCO-SIMULADO.md
  - docs/en/MULTITENANCY.md
links:
  - Decisões | decisions
  - Novidades | updates
---
Nada nesta página é uma afirmação sobre um sistema em produção. As colunas mostram o que um teste ou uma execução real verifica, o que foi trocado por um simulador e o que nunca foi verificado.

<div class="limits">
<section><h3>Provado</h3><ul><li>Append com revisão esperada, snapshots, replay e projeções reconstruídas a partir do stream, contra EventStoreDB e MongoDB reais.</li><li>Transferência orquestrada com compensação, e reinício no meio da saga sem débito duplo.</li><li>Outbox, inbox, dead letter e propagação de traces contra Postgres e Kafka reais.</li><li>Lançamentos balanceados, balancete que soma zero e conciliação contra extratos do banco.</li><li>Testes de isolamento entre tenants, e alertas de SLO que chegaram ao Alertmanager e foram resolvidos.</li></ul></section>
<section><h3>Simulado</h3><ul><li>O banco central de contas: o FakeBank, com timeouts e webhooks duplicados e fora de ordem.</li><li>A rede de cartão e o provedor de KYC. O emissor de identidade é o próprio do lab.</li><li>O Azure Service Bus: um simulador em processo atrás dos mesmos testes de contrato.</li><li>Adaptadores de open banking e de pagamento, feitos contra contratos documentados. Os testes em sandbox nunca rodaram.</li></ul></section>
<section><h3>Não provado</h3><ul><li>Um banco real, prazos reais de liquidação e janelas de corte.</li><li>Aprovação regulatória, autenticação forte de cliente e certificação com as bandeiras.</li><li>Capacidade: uma única execução de carga local, com um nó de cada coisa.</li><li>O desenho para Azure nunca foi implantado. Ele compila e passa no linter no CI; sem assinatura, não há what-if.</li><li>Um cliente MCP de terceiros, e a revogação de tokens de agentes.</li></ul></section>
</div>

A última execução completa dos testes passou cerca de 600 testes, com 17 ignorados porque Keycloak, sandboxes de provedores ou brokers específicos não estavam disponíveis.
