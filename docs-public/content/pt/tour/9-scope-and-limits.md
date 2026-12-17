---
title: Escopo e limites
short: Escopo e limites
lead: O que testes ou uma execução real provam, o que é simulado e o que ainda não está provado.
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
  - Decisões | decisions
  - Novidades | updates
---
Nada nesta página afirma algo sobre um sistema em produção. As colunas mostram o que um teste ou uma execução real verifica, o que foi trocado por um simulador e o que nunca foi verificado, para você saber exatamente o que está vendo.

<div class="limits">
<section><h3>Provado</h3><ul><li>Append com revisão esperada, snapshots, replay e projeções reconstruídas a partir do stream, contra EventStoreDB e MongoDB reais.</li><li>Transferência orquestrada com compensação, reinício no meio da saga sem débito duplo, e transferência parada que a equipe libera sem o dinheiro andar duas vezes.</li><li>Outbox, inbox, dead letter e propagação de traces contra Postgres e Kafka reais.</li><li>Ordem por conta em 6 partições enquanto consumidores entram, saem de forma limpa e são mortos com SIGKILL, com cada efeito aplicado uma vez.</li><li>Lançamentos balanceados, balancete que soma zero e conciliação contra extratos do banco. No Compose, o razão roda com um papel do Postgres que não consegue alterar, apagar nem truncar o livro, e uma conferência diária acha um saldo editado por fora.</li><li>Testes de isolamento entre tenants, e alertas de SLO que chegaram ao Alertmanager e foram resolvidos.</li></ul></section>
<section><h3>Simulado</h3><ul><li>O core bancário: o FakeBank, com timeouts e webhooks duplicados e fora de ordem.</li><li>A rede de cartão e o provedor de KYC, com o emissor de identidade do próprio lab.</li><li>O Azure Service Bus: um simulador em processo atrás dos mesmos testes de contrato.</li><li>Adaptadores de open banking e de pagamento, feitos contra contratos documentados, mas sem nunca terem rodado os testes em sandbox.</li></ul></section>
<section><h3>Não provado</h3><ul><li>Um banco real, prazos reais de liquidação e janelas de corte.</li><li>Aprovação regulatória, autenticação forte de cliente e certificação com as bandeiras.</li><li>Capacidade: uma única execução de carga local, com um nó de cada coisa. A escala por KEDA pelo atraso do Kafka foi vista ao vivo num k3s local de um nó, o que prova o comportamento, não capacidade.</li><li>O desenho para Azure, que nunca foi implantado. Ele compila e passa no linter no CI, mas sem assinatura não há what-if.</li><li>Um cliente MCP de terceiros, e a revogação de tokens de agentes.</li></ul></section>
</div>

Na execução de referência, a execução 49742338893 do CI, de 16 de dezembro de 2026, 4.302 execuções de teste passaram, 334 foram puladas e nenhuma falhou, contando todas as etapas do CI que relatam testes um a um. O Schemathesis fica fora dessa conta, porque compara as classes de achado com uma linha de base; ele passou com todas as classes já conhecidas. A maioria dos pulos é de testes que precisam de infraestrutura e passam num job de integração da mesma execução, enquanto 20 testes .NET não rodaram em lugar nenhum porque faltavam as chaves ou a infraestrutura deles. A página de [requisitos](requirements) detalha a execução por etapa e rotula os 44 requisitos pela evidência: 23 provados, 5 simulados, 9 medidos e 7 não provados.
