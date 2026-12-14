# Consistência por operação

Aqui você descobre, operação por operação, o que cada leitura e cada escrita promete: se a resposta é forte ou eventual, de qual armazenamento ela vem, quanto atraso o sistema aceita e de que lado do CAP e do PACELC ela fica. Cada linha aponta o código que a sustenta, então dá para conferir sem confiar no texto.

Versão em inglês: [en/CONSISTENCY-PER-OPERATION.md](en/CONSISTENCY-PER-OPERATION.md).

## Como ler a tabela

O CAP só fala do que acontece durante uma partição de rede: o sistema recusa (C) ou responde com o que tem (A). O PACELC completa a pergunta para o tempo normal, em que a troca é entre latência (L) e consistência (C). Por isso cada linha traz as duas leituras, por exemplo PC/EC para uma escrita que prefere falhar a divergir e EL para uma leitura que prefere responder rápido com um dado um pouco velho.

Vale um cuidado antes de tudo: o lab roda um nó de cada armazenamento (`EVENTSTORE_CLUSTER_SIZE: "1"`, um Postgres, um Mongo em replica set de um membro, Kafka com fator de replicação 1, no `infra/docker-compose.yml`). Nenhuma partição de rede foi testada, então a coluna CAP/PACELC descreve a escolha do desenho, isto é, o que cada caminho faz quando o seu armazenamento não responde, e não um comportamento medido em cluster.

## A tabela

| Operação | Endpoint | Modelo | Fonte lida | Atraso aceito | CAP / PACELC |
|---|---|---|---|---|---|
| Débito e crédito numa conta (saque, depósito, compra no cartão) | `POST /accounts/{id}/withdrawals`, `/deposits`, `/card-purchases`, `/transfers-out` | Forte por stream: carrega o agregado, decide e grava com revisão esperada; quem perde a corrida recebe 409 `aggregate.concurrency` | EventStoreDB, pelo `AggregateExecutor`; a resposta é relida do stream (`IAccountLedger`) | Zero | PC/EC: sem o EventStoreDB, a escrita falha |
| Transferência entre contas | `POST /transfers`, `GET /transfers/{id}` | Cada passo é forte no seu stream, mas a transferência inteira é eventual: entre o débito e o crédito o dinheiro está em trânsito, e uma falha no crédito vira um estorno | Estado da saga no Postgres (tabela `sagas`, versão otimista), passos contra o Accounts | O tempo da saga; não há prazo fixo, e uma saga presa fica em `NeedsAttention` | PC/EC por passo; o todo troca atomicidade por disponibilidade entre serviços |
| Lançamento no razão | `POST /wallets/fund`, `/card-payments`, `/fund-holds`, `/payouts` (Ledger) | ACID: uma transação Postgres que soma zero ou é recusada, com referência única por tenant | Postgres (`ledger_journals`, `ledger_postings`); o evento do agregado entra no EventStoreDB depois do lançamento, com a mesma referência | Zero | PC/EC |
| Exibir saldo | `GET /accounts/{id}` | Eventual, lido do read model através do cache quente | Redis ou memória (`IHotReadCache`), e o Mongo na falha, com uma leitura por conta e por processo quando várias falham juntas ([CACHE-STAMPEDE.md](CACHE-STAMPEDE.md)) | Milissegundos no caso comum; até `Cache:HotRead:TtlSeconds` mais o jitter de ±20% (no máximo 6 s com os padrões) se o cache perdeu uma escrita; sem teto se a projeção parar | PA/EL |
| Exibir saldo logo depois de escrever | `GET /accounts/{id}` com `X-Min-Revision` | Read-your-writes: espera a projeção chegar à revisão pedida | Mongo, sem passar pelo cache | Até `ReadYourWrites:MaxWaitMilliseconds` (1 s); depois, 409 `projection.behind` com `Retry-After` | PC/EC: prefere recusar a mostrar o saldo velho |
| Saldo forte | `GET /accounts/{id}/ledger`, `GET /accounts/{id}/balance-at` | Forte: dobra os eventos do stream (`balance-at` só até o instante pedido) | EventStoreDB | Zero | PC/EC |
| Saldo da carteira e extrato do razão | `GET /wallets/{cliente}/{moeda}`, `/statement`, `GET /ledger/trial-balance` | Forte: lido das tabelas que a própria transação de lançamento atualiza | Postgres | Zero | PC/EC |
| Extrato da conta | `GET /accounts/{id}/statement` | Eventual; aceita `X-Min-Revision` como o saldo | Mongo (`AccountReadModel`), sem cache | O atraso da projeção; com o cabeçalho, até 1 s e depois 409 | PA/EL sem o cabeçalho, PC/EC com ele |
| Diário da conta | `GET /accounts/{id}/journal` | Eventual | Mongo (`JournalProjection`) | O atraso da projeção | PA/EL |
| Busca no extrato | `GET /accounts/{id}/statement/search?q=` | Eventual: uma projeção própria indexa cada linha do extrato com busca textual do Postgres, no idioma do tenant; não aceita `X-Min-Revision` ([BUSCA-NO-EXTRATO.md](BUSCA-NO-EXTRATO.md)) | Postgres (`statement_search_lines`, `StatementSearchProjection`), com o dono e o tenant conferidos no stream | O atraso da projeção | PA/EL |
| Painel e análise | `GET /accounts/{id}/spending/{month}`, gráfico de entradas e saídas do console, `GET /tenant-admin/analytics`, `GET /ops/summary` | O gasto mensal é eventual e não aceita `X-Min-Revision`; o gráfico é calculado no navegador a partir do extrato e herda a defasagem dele; os analytics do tenant são eventuais, lidos de uma projeção semanal própria que soma em unidade menor por moeda e informa em `lastMovementAt` a movimentação mais nova já contada ([ANALYTICS-DO-TENANT.md](ANALYTICS-DO-TENANT.md)); o resumo de operações do razão é forte | Mongo (`MonthlySpendingProjection`), o extrato, o Postgres ou a memória (`analytics_weekly`, `AccountAnalyticsProjection` e `ShardAnalyticsProjection`) e o Postgres (`ledger_ops_items`) | O atraso da projeção; zero no resumo de operações | PA/EL para o que vem de projeção, PC/EC para o resumo |
| Feed de eventos do tenant | `GET /v1/events?after=cursor` | Eventual, pelo menos uma vez, em ordem de posição no stream; um cursor antigo repete os mesmos ids | Mongo, numa projeção própria com índice por tenant e posição | O atraso da projeção | PA/EL |
| Exportação de extrato | `POST /accounts/{id}/statement-exports`, `GET /statement-exports/{id}` | Retrato numa revisão: o pedido lê a revisão da conta no stream e fixa o fim do período; o worker só monta o arquivo quando a projeção chega àquela revisão | Revisão do EventStoreDB, linhas do Mongo, arquivo no MinIO | A projeção tem até 5 minutos (`ProjectionWait`) para chegar; depois o job falha com `projection.behind` | Escolhe C: o arquivo nunca sai com menos linhas que a revisão pedida, ao custo de esperar |
| Status do pedido no checkout | `GET /orders/{id}` | Eventual: o pedido muda de estado conforme os eventos dos outros serviços chegam pelo Kafka | Postgres do serviço de pedidos | O atraso dos consumidores | PA/EL entre serviços |

## Por que o saldo é cacheado, e por que isso não põe dinheiro em risco

Uma regra comum em sistemas financeiros é "nunca cachear saldo". O lab cacheia o saldo exibido de propósito, porque a regra faz sentido para a decisão e não para a tela. O que o cliente vê sai do read model, através do `IHotReadCache`, com uma escrita `SetIfNewer` que nunca deixa a revisão andar para trás e um TTL que só uma escrita aceita renova. Já a decisão de debitar nunca lê o cache nem o Mongo: o `AggregateExecutor` carrega o agregado do EventStoreDB, confere o saldo e grava com a revisão esperada, de modo que um saldo velho na tela não faz um saque passar.

O contrato está escrito no próprio código: `IAccountQueries` diz que suas leituras são eventuais e que nunca devem validar uma regra, enquanto `IAccountLedger` lê o stream e é a fonte da verdade. O detalhe da regra do cache e as medidas estão em [CACHE-QUENTE.md](CACHE-QUENTE.md).

Há duas exceções conscientes. A conta quente nunca é cacheada, porque o saldo dela soma a projeção principal e a dos shards, e a soma é montada de um jeito que uma leitura atrasada sai menor, nunca maior ([CONTA-QUENTE.md](CONTA-QUENTE.md)). E quem precisa ver a própria escrita usa `X-Min-Revision` ou `/ledger`, que pulam o cache.

## O que esta página não prova

- Nenhuma linha foi medida sob partição de rede nem com réplicas em máquinas diferentes. A espera do `X-Min-Revision` foi provada num processo só.
- Os atrasos de projeção não têm meta nem alerta. A métrica do cache (`lab_cache_reads_total`) existe sem painel, e não há métrica para os 409 `projection.behind`.
- A busca no extrato não foi medida em latência nem em volume, e não está ligada no Compose nem na demo pública; só os testes de integração a exercitam contra um Postgres real.
- Os analytics do tenant também não foram medidos em latência, volume nem atraso. No Compose a projeção roda em memória, porque `Analytics:ConnectionString` não está configurada lá, e só os testes de integração a exercitam contra um Postgres real.
