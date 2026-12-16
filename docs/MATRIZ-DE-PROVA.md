# Matriz de prova: o que está provado, simulado e não provado

Aqui você vê, área por área, o que um teste ou uma execução real sustenta, o que um simulador substitui e o que nunca foi conferido. Nada nesta página é afirmação sobre um sistema em produção, e o [README](../README.pt-BR.md) traz só um resumo de três linhas da tabela abaixo.

Versão em inglês: [en/PROOF-MATRIX.md](en/PROOF-MATRIX.md).

## Como ler

Cada linha é uma área da plataforma, e as três células respondem a perguntas diferentes. "Provado" lista o que um teste deste repositório ou uma execução real confere, contra a dependência de verdade sempre que a célula cita uma. "Simulado" diz o que ocupa o lugar de um sistema externo atrás de uma porta. "Não provado" é o que ninguém conferiu ainda, e uma célula vazia ali quer dizer que nada foi listado para a área, não que ela esteja certificada.

## A matriz

| Área | Provado por teste ou execução real | Simulado | Não provado |
|---|---|---|---|
| Event sourcing e CQRS | Append com revisão esperada, snapshot, replay, upcasting e projeção reconstruída do stream, contra EventStoreDB e MongoDB reais | | |
| Sagas | Transferência orquestrada com compensação e pivot, reinício no meio sem débito duplo. Coreografia de 6 serviços sobre Kafka | | Comportamento sob carga contínua: medido uma vez, localmente; o executor de sagas conclui cerca de 30 por segundo enquanto o `POST /transfers` aceita cerca de 750, e ainda não há contrapressão ([CARGA.md](CARGA.md)) |
| Mensageria | Outbox, inbox, dead letter, correlation id e propagação de trace, contra Postgres e Kafka reais | Azure Service Bus (simulador em processo sob a mesma suíte de contrato) | O Service Bus real |
| Razão | Lançamentos balanceados, balancete soma zero, depósito a prazo e cartão como máquinas de estado. Chaves de idempotência guardadas no Postgres junto com os lançamentos que elas geraram, de modo que uma nova tentativa num processo novo recebe a resposta original, byte a byte, contra EventStoreDB e Postgres reais. Um teste de propriedade roda sequências geradas de cartão, reserva, payout, repetição, reinício e corrida contra um modelo de referência, em memória e no Postgres, a cada push e por 10 minutos por livro toda noite, e encolhe a falha aos poucos passos que a causam ([LEDGER.md](LEDGER.md)) | | Volumes de produção. Com células do razão, a chave e o lançamento não ficam na mesma transação. No teste de propriedade, eventos e chaves de idempotência ficam em memória, e nenhum processo morre no meio de um comando |
| Conciliação | Linhas do banco contra o razão, divergência vira item de operação, webhooks idempotentes | O banco (FakeBank, com falhas programáveis) | Um provedor BaaS real |
| Rede de cartão | Autorização, clearing, liquidação e estorno, clearing órfão e duplicado | A própria rede | Regras e prazos reais das bandeiras |
| Multi-tenant e acesso | Tenant vindo do token em todo comando, evento e consulta. Papéis. Testes de isolamento | Identidade (emissor interno) | Os testes de Keycloak precisam de um realm no ar e são pulados sem ele |
| Ferramentas para agentes | MCP sobre HTTP, tokens curtos com escopo, leitura somente GET, trilha com cadeia de hash, ao vivo em container | | Um cliente MCP de terceiros |
| Observabilidade | Traces em 6 serviços em containers, métricas, alertas de queima de SLO que chegaram ao Alertmanager e resolveram, testes de promtool. Rota, agrupamento, inibição e aviso de resolução testados contra o Alertmanager em execução, e uma requisição achada no Loki pelo correlation id | O plantão (um receptor de webhook de teste) | Paging real, retenção de logs além de 72 horas num disco local |
| Entrega | CI a cada push, varredura de segredo no hook e no CI, Kubernetes local (k3s) com segurança restrita e políticas de rede, Bicep do Azure compilado e verificado pelo linter no CI, cada imagem construída uma vez por commit e testada pelo digest nos pull requests ([pipeline de CI](PIPELINE-DE-CI.md)) | | O desenho Bicep do Azure nunca foi implantado (sem assinatura, então sem `what-if`). A promoção no `main`, a tag de versão, o caminho de pull request de fork e o deploy da VPS pelo digest estão escritos, mas ainda não rodaram |
| Open banking, PSP, KYC | A suíte de contrato roda contra os simuladores | Adaptadores no estilo Plaid, Stripe e KYC | Os adaptadores de sandbox nunca rodaram, precisam das suas chaves |
| Desempenho e escala | Script de carga reproduzível e uma execução local: leitura, depósito e transferência em degraus de concorrência, com e sem o limitador. Números, pontos de saturação e ressalvas em [CARGA.md](CARGA.md) | | Capacidade. É uma máquina, um nó, Docker, degraus de 10 s, uma execução por modo. Vários nós e carga de produção não foram medidos |
| Conformidade | | | O lab mostra a forma dos controles, não uma certificação |

## A última execução completa

Na última execução completa, cerca de 600 testes passaram e 17 foram pulados (Keycloak fora do ar, sandboxes sem chave, casos específicos de broker). Um teste de integração do Accounts falhou uma vez numa execução paralela e depois passou sozinho e na repetição. Ainda não sabemos a causa, e ele está listado aqui de propósito.

A matriz inteira foi conferida contra o código pela última vez em 11 de dezembro de 2026. Uma mudança que mexe numa linha atualiza esta página e a versão em inglês no mesmo pull request, e também [os requisitos](REQUISITOS.md) quando um requisito muda junto.
