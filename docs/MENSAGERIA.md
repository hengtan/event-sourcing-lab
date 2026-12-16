# Mensageria neutra e Service Bus simulado

Este documento mostra como os serviços publicam e consomem mensagens sem saber qual broker está por trás, o que o Service Bus simulado imita e como o Kafka divide o trabalho em partições. Os serviços falam só com `IMessageBroker` (em `Lab.Messaging`), e qual implementação entra é uma decisão de configuração.

```
Broker:Provider = Kafka                 (padrão)
Broker:Provider = ServiceBusSimulated   Broker:ServiceBus:BaseUrl = http://fakeservicebus:8080
```

## Peças

| Peça | O que faz |
|---|---|
| `Lab.Messaging/Broker.cs` | A interface: `EnsureAsync`, `PublishAsync`, `PublishAtAsync`, `CreateConsumer`, mais as capacidades que o broker declara |
| `Lab.Kafka/KafkaBroker.cs` | O adaptador do Kafka, que mantém o produtor idempotente, o grupo por consumidor e o tópico `.dlq` |
| `Lab.ServiceBus.Simulated` | O motor (`ServiceBusEngine`), o adaptador e os transportes (em processo e HTTP) |
| `Lab.FakeServiceBus.Api` | O simulador como serviço, na porta 5091, rodando em container |
| `Lab.Broker` | O seletor, que lê a configuração e devolve o adaptador. É o único projeto que conhece os dois |
| `Lab.Choreography` | Os seis serviços do checkout passam só por `Lab.Broker`, e um teste de arquitetura quebra o build se alguém importar Kafka direto |

## O que o simulador implementa

- No **peek-lock**, a mensagem recebida fica trancada: concluir remove, e devolver (`Abandon`) libera de novo.
- Na **contagem de entregas**, quem manda a mensagem para a fila de mortas ao chegar em `MaxDeliveryCount` é o broker, e não o consumidor.
- Com a **expiração do bloqueio**, se o consumidor some, o bloqueio vence e a mensagem volta com contagem maior. Um token vencido é recusado.
- A **fila de mortas** é `<tópico>.dlq`, com o motivo preservado.
- A **deduplicação** descarta o mesmo `MessageId` dentro de uma janela de 10 min.
- A **mensagem agendada** fica invisível até a hora marcada.
- No **fan-out**, cada assinatura recebe a sua cópia, e uma assinatura só vê o que foi publicado depois que ela passou a existir.

## O que Kafka e Service Bus fazem diferente (e os testes assumem)

| | Kafka | Service Bus simulado |
|---|---|---|
| Mensagem agendada | não tem, `PublishAtAsync` lança `NotSupportedException` | tem |
| Deduplicação no broker | não tem, quem garante é o inbox do consumidor | tem, por `MessageId` |
| Expiração de bloqueio | não existe | existe |
| Quem entra depois | lê o histórico desde o começo | só vê mensagens novas |
| Fila de mortas sem assinatura | a mensagem fica no tópico `.dlq` | a mensagem é descartada, como no Service Bus real |

A linha "quem entra depois" é a que mais pesa: o serviço Antifraud, que "entra tarde e reprocessa a história", só funciona no Kafka. No Service Bus, quem entra depois precisa ser alimentado pela fonte da verdade (reemitindo pelo outbox, por exemplo). Por isso são dois testes, cada um assumindo a semântica do seu broker.

## Como se prova

1. O **contrato** `BrokerContract` roda a mesma especificação em três adaptadores: Kafka, simulador em processo e simulador por HTTP. São 8 verificações: entrega com id, tipo, chave, payload e correlação; retentativa até dar certo; mensagem envenenada na fila de mortas depois de `MaxAttempts`; fan-out por grupo; ordem por chave; continuidade do trace; agendamento; e deduplicação. Onde os brokers diferem, o contrato confere a resposta que cada adaptador declara em `Capabilities`, em vez de esconder a diferença.
2. O **motor** tem 15 testes unitários com relógio manual (expiração de bloqueio, entrega máxima, janela de deduplicação e ordem).
3. Na **troca de broker**, os 11 testes do checkout rodam duas vezes, com `LAB_BROKER=servicebus` e sem ele, sem mudar uma linha de teste.
4. Na **arquitetura**, o serviço de coreografia só alcança um broker pelo seletor, o adaptador de Kafka não conhece o simulador e o simulador não conhece o Kafka.

```bash
make up-servicebus                                   # sobe o simulador na 5091
LAB_BROKER=servicebus dotnet test tests/Integration/Lab.Checkout.IntegrationTests
dotnet test tests/Integration/Lab.Messaging.IntegrationTests --filter BrokerContract
```

## Kafka: partições, chave e grupos

### Contagem de partições

Todo tópico que os serviços criam (`KafkaTopics.EnsureAsync`, o `KafkaBroker` e o inicializador de tópicos dos produtores e consumidores) nasce com `KAFKA_TOPIC_PARTITIONS` partições, 6 por padrão, e `Broker:Kafka:Partitions` também vale. O compose passa a mesma variável aos serviços e ao broker (`KAFKA_NUM_PARTITIONS`), então os tópicos que o broker cria sozinho (o do Accounts e os `outbox.*` do Debezium) seguem o mesmo número. O fator de replicação é 1.

Quando o tópico já existia com menos partições, o `EnsureAsync`, que é idempotente, sobe para o número pedido e registra um aviso (`Topic X raised from 1 to 6 partitions`). Ele nunca diminui, porque o Kafka não permite. Subir partições não move nada do que já foi gravado, mas muda para qual partição a chave vai nas mensagens novas.

### Metadados que ainda não convergiram

Logo depois de `CreateTopics` responder que o tópico existe, uma consulta de metadados pode devolver o tópico sem nenhuma partição, porque o cache de metadados do broker ainda não alcançou a criação. O código lia esse zero como "o tópico tem 0 partições", registrava `raised from 0 to 6`, e o teste de partições falhava na CI com `From = 0` no lugar de `From = 1`.

Como zero nunca é uma contagem real de um tópico que existe, o `KafkaTopics.PartitionCountAsync` agora espera por uma contagem positiva sem erro (`KafkaMetadataConvergence.UntilAsync`: lê a cada 100 ms, por no máximo 15 s, e estoura `TimeoutException` com o último valor em vez de seguir com um número falso). A asserção do teste não mudou. Ela só lê a contagem final com a mesma espera (`KafkaTopics.PartitionCountAsync(bootstrap, topic, esperado)`), porque o `CreatePartitions` também propaga de forma assíncrona. O teste também deixou de abrir um cliente admin cru para criar o tópico antigo, o que falhava de vez em quando com `Broker handle destroyed without termination` quando o broker aceitava a conexão antes de poder responder. Agora ele cria o tópico pelo mesmo caminho com nova tentativa que o código de produção usa.

### A chave é o id do agregado

| Produtor | Chave | Onde |
|---|---|---|
| Accounts (publicador sobre o event store) | id da conta | `AccountIntegrationMapper.Map` |
| Checkout (Orders, Inventory, Payments, Antifraud, Invoices, Notifications) | id do pedido | todo `outbox.EmitAsync(..., orderId.ToString())` |
| Dead letter de qualquer consumidor | a chave original da mensagem | `KafkaConsumerHost` |
| Debezium (`infra/debezium/outbox-connector.json`) | coluna `key` do outbox | `table.field.event.key` |
| Transfers e Ledger | não publicam no Kafka (o Ledger só consome `.dlq`) | n/a |

Nenhum produtor usava outra chave, então não houve nada a corrigir.

A ordem por agregado continua valendo no fluxo do outbox porque o relay lê o outbox por `created_at`, publica uma mensagem por vez esperando o ack (`acks=all`, produtor idempotente) e só então a marca como publicada. O Accounts faz o mesmo, na ordem de posição do event store. Mensagens da mesma chave vão para a mesma partição, e dentro de uma partição o Kafka preserva a ordem.

Algumas coisas não são garantidas: a ordem entre agregados diferentes, e a ordem de uma chave que tem histórico numa partição e mensagens novas em outra (logo depois de subir partições, até o consumidor esvaziar o atraso). Dois relays do mesmo serviço rodando ao mesmo tempo também podem inverter a ordem, e por isso o lab roda um por serviço.

### Grupos de consumidores

Existe um grupo por responsabilidade, com o nome do serviço. Instâncias do mesmo serviço dividem as partições, enquanto serviços diferentes recebem cada um a sua cópia.

| Grupo | Lê | Responsabilidade |
|---|---|---|
| `orders` | inventory, payments e invoices | cancelar ou concluir o pedido |
| `inventory` | orders e payments | reservar e liberar estoque |
| `payments` | inventory | cobrar |
| `invoices` | payments | emitir nota |
| `antifraud` | orders | pontuar o pedido |
| `notifications` | orders | avisar o cliente |
| `ledger-ops-watcher` | tópicos `.dlq` configurados | abrir item de operação por mensagem morta |

Com `Kafka:TopicPrefix`, o nome do grupo e dos tópicos ganha o prefixo. O grupo `lab-connect` é o do próprio Kafka Connect, não de um consumidor do lab.

### Offset só depois do sucesso

O `KafkaConsumerHost` desliga o auto commit e só chama `Commit` depois que `HandleWithRetryAsync` volta, ou seja, quando o handler passou ou quando a mensagem esgotou as tentativas e já foi para o `.dlq`. Um cancelamento no meio do handler sobe sem commit, e o `consumer.Close()` agora roda sempre (antes ele era pulado nesse caminho, e o grupo só se reorganizava depois do timeout de sessão). Um commit que perde a corrida com um rebalance só gera um aviso: a mensagem volta e o inbox a absorve.

### Provas

Os testes ficam em `tests/Integration/Lab.Messaging.IntegrationTests/KafkaPartitionTests.cs` e rodam contra o Kafka do compose:

| Teste | O que prova | Medido aqui |
|---|---|---|
| ordem por chave | 12 agregados x 20 eventos publicados intercalados, consumidos pelo `KafkaConsumerHost` real: cada chave chega na ordem, cada chave está em uma partição só | 240 de 240; 6 de 6 partições usadas em 3 execuções e 4 de 6 em uma |
| escala | dois consumidores no mesmo grupo dividem as 6 partições sem sobreposição; um para no meio da publicação e o outro assume as 6; efeito aplicado uma vez por mensagem e na ordem de cada chave | divisão 3 e 3 nas 4 execuções; 240 efeitos distintos, 240 entregas, 0 reentregas |
| commit | handler bloqueado e cancelado: a mensagem volta para o mesmo grupo; depois de processada, não volta | passa; trocar a ordem para commit antes do handler faz o teste falhar |
| partições | tópico novo nasce com o número pedido; um com 1 sobe para 6 uma vez; pedir menos não diminui | passa |

### Ordem por conta com rebalance

Os testes acima publicam direto no produtor. Para provar a ordem pelo caminho inteiro, `KafkaOrderingAndRebalanceTests.cs` grava os eventos no outbox do Postgres, em transações de 1 a 3 eventos da mesma conta (com `outbox.EmitAsync`, como os serviços fazem), deixa o `OutboxRelayService` publicar pelo `BrokerPublisher` num tópico de 6 partições e consome pelo `KafkaBroker.CreateConsumer` com o `TransactionalMessageHandler` e o `PostgresInbox`, ou seja, a mesma montagem do `AddChoreographyService`. Cada entrega e cada efeito ficam numa tabela com sequência, por isso a ordem conferida é a ordem em que o efeito foi gravado, e não a de uma lista na memória.

O primeiro teste, de ordem, usa 64 contas com 25 revisões cada (1.600 eventos) e dois consumidores que já dividiram as partições antes do relay começar. Cada conta precisa chegar e ter o efeito aplicado na ordem 1 a 25, sem entrega repetida, e uma leitura do tópico inteiro confere que cada conta caiu numa partição só.

O segundo teste, de rebalance, monta primeiro um backlog de 3.000 eventos (60 contas x 50 revisões) e só depois liga os consumidores, cada efeito levando 20 ms para que as mudanças de grupo caiam no meio do fluxo. O roteiro tem quatro passos:

1. A, B e K (K é um processo filho, `tests/Support/Lab.KafkaConsumerProcess`, rodando o mesmo `KafkaConsumerHost`) dividem as 6 partições.
2. C entra no grupo.
3. B sai de forma limpa (`StopAsync`, que cancela o efeito em andamento e fecha o consumidor).
4. K é armado para morrer logo depois de gravar um efeito e antes do commit do offset, e o teste mata o processo com SIGKILL. Nos 10 s seguintes, nenhuma partição de K pode ter dono, o que prova que K não saiu de forma limpa (a saída limpa de B é absorvida em poucos segundos), e A e C só assumem as partições dele quando a sessão expira (o padrão do librdkafka, 45 s).

No fim, o teste exige exatamente 3.000 efeitos, 3.000 ids distintos e 3.000 linhas no inbox, o efeito da mensagem em que K morreu gravado uma vez só e entregue de novo a outro membro, e as 50 revisões de cada conta na ordem em que os efeitos foram gravados.

A ordem continua valendo com a troca de dono porque cada membro trata uma partição em sequência e o efeito de uma mensagem só começa depois que o da anterior foi gravado ou recusado como duplicata. Um membro novo recomeça do último offset confirmado, então ele reprocessa o que o anterior já tinha aplicado sem confirmar, e o inbox, que grava a marca e o efeito na mesma transação, recusa essas repetições. Essa garantia é do `PostgresInbox.ProcessOnceAsync`. O `InboxMessageHandler` genérico registra a marca e só depois roda o efeito, em passos separados, então dois membros entregando a mesma mensagem ao mesmo tempo poderiam ver a marca antes de o efeito existir; esse caminho não foi testado aqui.

Escrever o teste mostrou duas armadilhas do cliente, nenhuma delas defeito do produto. `Dispose` no consumidor do Confluent.Kafka não é uma queda, já que ele sai do grupo de forma limpa, por isso a queda é simulada com um processo separado e SIGKILL. A prova de que a queda não foi limpa é a janela de 10 s sem dono para as partições de K, que não depende do `DescribeConsumerGroups` do cliente admin, uma chamada que não se mostrou confiável neste teste. Além disso, um commit de offset pode falhar no meio de um rebalance, e o `KafkaConsumerHost` já trata isso registrando um aviso e seguindo, ou seja, a mensagem é entregue de novo e o inbox a recusa. Nenhuma asserção precisou mudar e nenhum código de `src/` mudou.

| Teste | Execuções | Resultado |
|---|---|---|
| ordem por conta pelo outbox | 22 locais, 10 delas com os 8 núcleos ocupados por laços de CPU | 22 de 22 aprovadas; 1.600 de 1.600 na ordem, cada conta numa partição só, 6 de 6 partições usadas em todas |
| rebalance com entrada, saída limpa e SIGKILL | as mesmas 22 | 22 de 22 aprovadas; 3.000 efeitos uma vez e na ordem, de 1 a 2 reentregas por execução, todas recusadas pelo inbox; A e C assumiram as partições de K entre 44,8 s e 47,8 s depois do SIGKILL |

No ambiente vivo, quando os seis serviços do checkout subiram, os tópicos que estavam com 1 partição foram para 6 (`orders.events`, `payments.events`, `inventory.events`, `invoices.events`, `antifraud.events`, `notifications.events` e os `.dlq`), e cada grupo recebeu as 6 partições.

### Caos no broker no caminho do dinheiro

Os testes acima derrubam consumidores, mas o broker continua de pé o tempo todo. Esta seção mostra o que acontece com o dinheiro quando o próprio Kafka cai ou quando uma instância de Payments vira zumbi no meio de uma cobrança. `BrokerChaosTests.cs`, em `tests/Integration/Lab.Checkout.IntegrationTests`, sobe os serviços reais do checkout (Orders, Inventory, Payments, Invoices e Notifications) contra Postgres e Kafka de verdade, manda um pedido a cada 250 ms pela API e cobra o mesmo resultado nos dois ensaios:

- todo pedido termina `Completed`, num estado final só;
- todo pedido chega ao gateway de pagamento exatamente uma vez e tem um pagamento aprovado, uma nota e uma reserva, e o estoque cai exatamente o número de pedidos, ou seja, nada se perdeu e nada foi cobrado duas vezes;
- o outbox de todos os serviços volta a zero;
- o atraso do grupo `payments` no tópico `inventory.events` volta a zero.

#### Kafka fora do ar por 60 s

Com os pedidos chegando, o teste mata o contêiner do Kafka com `docker kill`, espera 60 s e sobe o contêiner de novo. Enquanto o broker está fora, a API continua respondendo 202, porque o pedido e o evento entram no Postgres na mesma transação, e quem acumula é o outbox do Orders. O relay fica parado na primeira linha até o produtor desistir (`MessageTimeoutMs` de 60 s) ou o broker voltar, e como a linha só é marcada depois do ack, nada é dado como publicado sem ter sido. Quando o broker volta, os consumidores retomam do último offset confirmado e o inbox de cada serviço absorve o que for entregue de novo.

#### Uma instância de Payments zumbi

Uma segunda instância de Payments roda num processo filho (`tests/Support/Lab.PaymentsProcess`), no mesmo grupo de consumidores e no mesmo banco que a instância do processo de teste. O gateway dela avisa cada cobrança pela saída padrão e segura a primeira, e o teste congela o processo com SIGSTOP nesse instante, quando a linha do inbox já foi gravada e a transação ainda está aberta. Como o processo inteiro para, o librdkafka deixa de mandar heartbeat e o grupo entrega as partições dela à instância saudável quando a sessão expira (45 s, o padrão).

A instância saudável recomeça do último offset confirmado, chega à mensagem que o zumbi estava cobrando e fica esperando o lock da linha do inbox, e o teste confere essa espera em `pg_stat_activity`. Em seguida o teste manda SIGCONT: o zumbi termina a cobrança e faz commit, a instância saudável encontra a linha pronta e pula a mensagem sem chamar o gateway. O commit de offset que o zumbi tenta em seguida já não vale, porque ele deixou de ser dono da partição, e o `KafkaConsumerHost` trata essa recusa com um aviso (o teste não lê os logs do zumbi, só o efeito). Como as duas instâncias também rodam o relay sobre o mesmo outbox, o zumbi é ao mesmo tempo um produtor zumbi: ao acordar ele pode publicar de novo linhas que a outra instância já publicou, e o inbox de Orders e de Invoices absorve a repetição.

Quem impede a cobrança dupla, portanto, não é o Kafka. O gateway é chamado dentro da transação do inbox, depois de a linha do inbox entrar, então uma segunda entrega da mesma mensagem ou espera a primeira terminar ou encontra a linha e não faz nada.

#### Medido na CI

Uma execução de cada ensaio, na perna "broker chaos on the money path" da CI (run 49797650162):

| Ensaio | Resultado |
|---|---|
| Kafka fora do ar | contêiner morto por 60,4 s, broker respondendo de novo 76,2 s depois do `kill`; 335 pedidos, 273 deles aceitos com 202 enquanto o broker não respondia; o outbox do Orders chegou a 210 linhas pendentes, a mais antiga com 60 s; todo pedido em estado final e todo outbox vazio 42,3 s depois de o broker voltar a responder, contando os 10 s em que a escrita ainda continuou |
| Payments zumbi | 220 pedidos, 19 cobrados pelo zumbi e 201 pela instância saudável, cada um uma vez; a instância saudável esperou o lock do inbox 46,1 s depois do SIGSTOP; o atraso do grupo `payments` chegou a 95 e voltou a 0 |

Os dois testes também passaram por prova de mutação na própria CI, com o código de produção quebrado de propósito num commit e restaurado no seguinte. Deixar o `PostgresInbox.ProcessOnceAsync` rodar o efeito quando a linha do inbox já existe derrubou só o ensaio do zumbi (run 49799992842): a instância saudável chamou o gateway para o pedido que o zumbi tinha cobrado, ou seja, uma cobrança dupla. Marcar a linha do outbox como publicada antes de publicar derrubou só o ensaio da queda (run 49801962115): os eventos que o broker recusou sumiram e 2 de 339 pedidos nunca chegaram a um estado final.

#### Os alertas

Durante a queda, o `KafkaLagMonitor` não consegue ler o atraso e retira a série, como já fazia, então o `KafkaConsumerLagHigh` não dispara enquanto o broker está fora. Os alertas do outbox continuam lendo o Postgres, mas foram feitos para uma queda que dura, não para um soluço. O `OutboxStuck` pede a linha mais antiga acima de 60 s por um minuto, ou seja, só dispara depois de uns 2 minutos de broker fora; o `OutboxBacklogGrowing` pede mais de 100 linhas por dois minutos, o que no ritmo do teste também passa de 2 minutos. Por isso a queda que o ensaio faz, com o broker respondendo de novo 76 s depois do `kill`, não levanta alerta nenhum: as duas condições chegam a valer, mas o relay esvazia o outbox antes do `for` vencer, e uma queda menor que uns 2 minutos passa em silêncio.

Dois testes de `promtool` travam esse comportamento. `infra/observability/tests/alerts_short_outage_test.yml` avalia as regras a cada 15 s, como o Prometheus do lab, com uma queda um pouco maior que a do ensaio (90 s, até 360 linhas, a mais antiga com 90 s) e prova que nenhum dos dois alertas dispara; encurtar o `for` do `OutboxStuck` para 15 s ou o do `OutboxBacklogGrowing` para 1 minuto faz esse teste falhar. Já `infra/observability/tests/alerts_test.yml`, com uma queda de vários minutos, prova que o `OutboxStuck` dispara quando a linha mais antiga passa de 60 s por um minuto, que o `OutboxBacklogGrowing` dispara com mais de 100 linhas por dois minutos e que os dois se resolvem quando o relay esvazia o outbox. O ensaio real não chegou a ver nenhum dos dois disparar, porque a queda dele é curta demais.

O alerta de atraso já tinha testes de disparo e de resolução, e o ensaio do zumbi mostra o sinal que ele lê subindo enquanto um membro segura partições e voltando a zero depois da troca de dono: o teste exige que o atraso passe de 40 mensagens, o equivalente a 10 s de pedidos sem consumo, bem acima do punhado que um grupo em dia acumula. Com o volume do teste, o atraso fica longe do limite de 1.000 mensagens por 5 minutos, por isso o disparo real desse alerta numa queda também não foi observado.

#### Como rodar

Os testes matam o contêiner compartilhado do Kafka, por isso só rodam com `LAB_BROKER_CHAOS=1` e se pulam no resto da suíte. O `scripts/ci-test-coverage.py` exige que alguma etapa da CI rode o projeto com essa variável e confira o resultado com `scripts/ci-trx-ran.py`. Essa conferência existe porque o `dotnet test` com filtro termina com código 0 quando o filtro não encontra teste nenhum ou quando todos se pulam, por exemplo com o Postgres ou o Kafka fora do ar; o script lê o arquivo TRX da execução e falha se nenhum teste rodou, se algum foi pulado ou se algum falhou.

```bash
make up-infra
LAB_BROKER_CHAOS=1 dotnet test tests/Integration/Lab.Checkout.IntegrationTests --filter "Category=BrokerChaos"
```

O contêiner padrão é `event-sourcing-lab-kafka-1`, e `LAB_CHAOS_KAFKA_CONTAINER` troca o nome. Não rode contra a demo.

#### O que ficou de fora

- O perfil com 3 brokers KRaft, fator de replicação 3 e `min.insync.replicas` 2 não foi feito, porque não cabe na máquina de 8 GB junto com o resto da pilha. Com um broker só, a queda prova que nada se perde no caminho do outbox, não que o cluster continua atendendo.
- A queda é um `kill` do processo. Uma partição de rede, em que o broker continua vivo e inalcançável, não foi ensaiada.
- O zumbi é acordado poucos segundos depois de a instância saudável começar a esperar. Se ele ficasse congelado mais que o timeout de comando do Npgsql (30 s) vezes as 3 tentativas do consumidor, a mensagem iria para o `.dlq` com o pedido parado, e o Postgres não encerra sozinho uma transação ociosa (`idle_in_transaction_session_timeout` está desligado). Esse caminho não foi exercitado.
- Enquanto espera o lock, a instância saudável para de consumir todas as partições, porque o laço trata uma mensagem por vez. O atraso cresce no grupo inteiro, não só nas partições herdadas.
- O número de mensagens duplicadas que o produtor zumbi publicou não foi contado, só o efeito, que foi aplicado uma vez.
- Cada ensaio rodou uma vez por execução da CI, e o tempo de drenagem foi medido, não fixado como alvo.
- Uma queda do broker menor que uns 2 minutos não levanta alerta nenhum, como descrito em "Os alertas". Encurtar os `for` faria a queda do ensaio disparar, mas também faria qualquer soluço do relay acordar alguém, e essa troca não foi feita.

### Limites

Há um broker só, com fator de replicação 1. Perder esse broker para tudo e pode perder dados, então as 6 partições provam divisão de trabalho e ordem por chave, não tolerância a falha. O teste de escala de `KafkaPartitionTests` para um consumidor de forma limpa e mediu 0 reentregas. A queda abrupta, com reentrega absorvida pelo inbox, é coberta pelo teste de rebalance acima, mas só com um membro morto por vez, uma queda por execução e um broker só. A queda do broker e o membro zumbi agora têm ensaio próprio na seção anterior, mas só no checkout, com um broker e um zumbi por execução. O rebalance cooperativo e a ordem com mais de um relay por serviço não foram exercitados. Não há medição de vazão, e o tempo de troca de dono depois do SIGKILL só foi observado, não medido como alvo. E numa das 4 execuções o teste de ordem por chave de `KafkaPartitionTests` usou 4 de 6 partições, porque com 12 chaves nem todas as partições são garantidas.

## O que não está provado

- Nada aqui falou com um **Azure de verdade**. A semântica foi escrita a partir da documentação, e um desvio entre o simulador e o serviço real só aparece contra o serviço real.
- O simulador fala HTTP, não **AMQP**, que é o protocolo do Service Bus. O adaptador que trocaria o transporte por `Azure.Messaging.ServiceBus` não existe.
- Não há perfil do **emulador oficial da Microsoft** no compose. Ele exige um SQL Server junto, e isso não cabe nos 8 GB da máquina com o resto da pilha, então fica como perfil opcional para quem tiver memória.
- **Sessões, regras de assinatura, filas ordenadas, transações entre entidades, cota e cobrança** não existem no simulador.
- O **observador de mensagens mortas do Ledger** (`AddDeadLetterWatcher`) ainda lê só do Kafka.
- Os **containers não rodam em Service Bus**. O teste do checkout usa o simulador em container, mas os seis serviços em container ainda sobem com `BROKER_PROVIDER=Kafka`. Trocar a variável é possível, mas não foi exercitado.
- **Carga e latência** não foram medidas.
