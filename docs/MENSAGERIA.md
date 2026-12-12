# Mensageria neutra e Service Bus simulado

Os serviços não conhecem o broker. Eles falam com `IMessageBroker` (em `Lab.Messaging`), e qual implementação entra é decisão de configuração.

```
Broker:Provider = Kafka                 (padrão)
Broker:Provider = ServiceBusSimulated   Broker:ServiceBus:BaseUrl = http://fakeservicebus:8080
```

## Peças

| Peça | O que faz |
|---|---|
| `Lab.Messaging/Broker.cs` | A interface: `EnsureAsync`, `PublishAsync`, `PublishAtAsync`, `CreateConsumer`, mais as capacidades que o broker declara |
| `Lab.Kafka/KafkaBroker.cs` | O adaptador do Kafka. Mantém o produtor idempotente, o grupo por consumidor e o tópico `.dlq` |
| `Lab.ServiceBus.Simulated` | O motor (`ServiceBusEngine`), o adaptador e os transportes (em processo e HTTP) |
| `Lab.FakeServiceBus.Api` | O simulador como serviço, porta 5091. Roda em container |
| `Lab.Broker` | O seletor: lê a configuração e devolve o adaptador. É o único projeto que conhece os dois |
| `Lab.Choreography` | Os seis serviços do checkout passam só por `Lab.Broker`. Um teste de arquitetura quebra o build se alguém importar Kafka direto |

## O que o simulador implementa

- **Peek-lock:** a mensagem recebida fica trancada. Concluir remove, devolver (`Abandon`) libera de novo.
- **Contagem de entregas:** ao chegar em `MaxDeliveryCount` o broker, e não o consumidor, manda para a fila de mortas.
- **Expiração do bloqueio:** se o consumidor some, o bloqueio vence e a mensagem volta com contagem maior. Um token vencido é recusado.
- **Fila de mortas:** `<tópico>.dlq`, com o motivo preservado.
- **Deduplicação:** o mesmo `MessageId` dentro de uma janela (10 min) é descartado.
- **Mensagem agendada:** invisível até a hora.
- **Fan-out:** cada assinatura recebe a sua cópia, e uma assinatura só vê o que foi publicado depois que ela existe.

## O que Kafka e Service Bus fazem diferente (e os testes assumem)

| | Kafka | Service Bus simulado |
|---|---|---|
| Mensagem agendada | não tem, `PublishAtAsync` lança `NotSupportedException` | tem |
| Deduplicação no broker | não tem, o inbox do consumidor é que garante | tem, por `MessageId` |
| Expiração de bloqueio | não existe | existe |
| Quem entra depois | lê o histórico desde o começo | só vê mensagens novas |
| Fila de mortas sem assinatura | a mensagem fica no tópico `.dlq` | a mensagem é descartada, como no Service Bus real |

A última linha da primeira metade importa: o serviço Antifraud que "entra tarde e reprocessa a história" só funciona no Kafka. No Service Bus, quem entra depois precisa ser alimentado pela fonte da verdade (reemitir pelo outbox, por exemplo). Por isso são dois testes, cada um assumindo a semântica do seu broker.

## Como se prova

1. **Contrato:** `BrokerContract` roda a mesma especificação em três adaptadores: Kafka, simulador em processo e simulador por HTTP. São 8 verificações: entrega com id, tipo, chave, payload e correlação; retentativa até dar certo; mensagem envenenada na fila de mortas depois de `MaxAttempts`; fan-out por grupo; ordem por chave; continuidade do trace; agendamento; deduplicação. Onde os brokers diferem, o contrato confere a resposta que cada adaptador declara em `Capabilities`, em vez de esconder a diferença.
2. **Motor:** 15 testes unitários com relógio manual (expiração de bloqueio, entrega máxima, janela de deduplicação, ordem).
3. **Troca de broker:** os 11 testes do checkout rodam duas vezes, com `LAB_BROKER=servicebus` e sem ele, sem mudar uma linha de teste.
4. **Arquitetura:** o serviço de coreografia só alcança um broker pelo seletor, o adaptador de Kafka não conhece o simulador e o simulador não conhece o Kafka.

```bash
make up-servicebus                                   # sobe o simulador na 5091
LAB_BROKER=servicebus dotnet test tests/Integration/Lab.Checkout.IntegrationTests
dotnet test tests/Integration/Lab.Messaging.IntegrationTests --filter BrokerContract
```

## Kafka: partições, chave e grupos

**Contagem.** Todo tópico que os serviços criam (`KafkaTopics.EnsureAsync`, o `KafkaBroker` e o inicializador de tópicos dos produtores e consumidores) nasce com `KAFKA_TOPIC_PARTITIONS` partições, padrão 6. Também vale `Broker:Kafka:Partitions`. O compose passa a mesma variável aos serviços e ao broker (`KAFKA_NUM_PARTITIONS`), então os tópicos que o broker cria sozinho (o do Accounts, os `outbox.*` do Debezium) seguem o mesmo número. Fator de replicação 1.

**Tópico que já existia com menos partições.** `EnsureAsync` é idempotente: se o tópico existe com menos partições, sobe para o número pedido e registra um aviso (`Topic X raised from 1 to 6 partitions`). Nunca diminui, porque o Kafka não permite. Subir partições não move nada do que já foi gravado, mas muda para qual partição a chave vai nas mensagens novas.

**Metadados que ainda não convergiram.** Logo depois de `CreateTopics` responder que o tópico existe, uma consulta de metadados pode devolver o tópico sem nenhuma partição, porque o cache de metadados do broker ainda não alcançou a criação. O código lia esse zero como "o tópico tem 0 partições", registrava `raised from 0 to 6` e o teste de partições falhava na CI com `From = 0` no lugar de `From = 1`. Zero nunca é uma contagem real de um tópico que existe, então `KafkaTopics.PartitionCountAsync` espera por uma contagem positiva sem erro (`KafkaMetadataConvergence.UntilAsync`: leitura a cada 100 ms, no máximo 15 s, e estoura `TimeoutException` com o último valor em vez de seguir com um número falso). A asserção do teste não mudou: ela só lê a contagem final com a mesma espera (`KafkaTopics.PartitionCountAsync(bootstrap, topic, esperado)`), porque `CreatePartitions` também propaga de forma assíncrona. O teste também deixou de abrir um cliente admin cru para criar o tópico antigo, que falhava de vez em quando com `Broker handle destroyed without termination` quando o broker aceita a conexão antes de poder responder, e passou a criá-lo pelo mesmo caminho com nova tentativa que o código de produção usa.

**A chave é o id do agregado.**

| Produtor | Chave | Onde |
|---|---|---|
| Accounts (publicador sobre o event store) | id da conta | `AccountIntegrationMapper.Map` |
| Checkout (Orders, Inventory, Payments, Antifraud, Invoices, Notifications) | id do pedido | todo `outbox.EmitAsync(..., orderId.ToString())` |
| Dead letter de qualquer consumidor | a chave original da mensagem | `KafkaConsumerHost` |
| Debezium (`infra/debezium/outbox-connector.json`) | coluna `key` do outbox | `table.field.event.key` |
| Transfers e Ledger | não publicam no Kafka (o Ledger só consome `.dlq`) | n/a |

Nenhum produtor usava outra chave, então nada foi corrigido.

**Por que a ordem por agregado continua valendo no fluxo do outbox.** O relay lê o outbox por `created_at`, publica uma mensagem por vez esperando o ack (`acks=all`, produtor idempotente) e só então marca como publicada. O Accounts faz o mesmo, em ordem de posição do event store. Mensagens da mesma chave vão para a mesma partição, e dentro de uma partição o Kafka preserva a ordem. O que não é garantido: ordem entre agregados diferentes, e a ordem de uma chave que tem histórico numa partição e mensagens novas em outra (logo depois de subir partições, até o consumidor esvaziar o atraso). Dois relays do mesmo serviço rodando ao mesmo tempo também podem inverter a ordem, e o lab roda um por serviço.

**Grupos de consumidores.** Um grupo por responsabilidade, nomeado pelo serviço. Instâncias do mesmo serviço dividem as partições; serviços diferentes recebem cada um a sua cópia.

| Grupo | Lê | Responsabilidade |
|---|---|---|
| `orders` | inventory, payments e invoices | cancelar ou concluir o pedido |
| `inventory` | orders e payments | reservar e liberar estoque |
| `payments` | inventory | cobrar |
| `invoices` | payments | emitir nota |
| `antifraud` | orders | pontuar o pedido |
| `notifications` | orders | avisar o cliente |
| `ledger-ops-watcher` | tópicos `.dlq` configurados | abrir item de operação por mensagem morta |

(com `Kafka:TopicPrefix` o nome do grupo e dos tópicos ganha o prefixo.) O grupo `lab-connect` é o do próprio Kafka Connect, não de um consumidor do lab.

**Offset só depois do sucesso.** `KafkaConsumerHost` desliga o auto commit e só chama `Commit` depois que `HandleWithRetryAsync` volta: ou o handler passou, ou a mensagem esgotou as tentativas e já foi para o `.dlq`. Um cancelamento no meio do handler sobe sem commit, e o `consumer.Close()` agora roda sempre (antes era pulado nesse caminho, e o grupo só se reorganizava depois do timeout de sessão). Um commit que perde a corrida com um rebalance só gera um aviso: a mensagem volta e o inbox a absorve.

**Provas** (`tests/Integration/Lab.Messaging.IntegrationTests/KafkaPartitionTests.cs`, contra o Kafka do compose):

| Teste | O que prova | Medido aqui |
|---|---|---|
| ordem por chave | 12 agregados x 20 eventos publicados intercalados, consumidos pelo `KafkaConsumerHost` real: cada chave chega na ordem, cada chave está em uma partição só | 240 de 240; 6 de 6 partições usadas em 3 execuções e 4 de 6 em uma |
| escala | dois consumidores no mesmo grupo dividem as 6 partições sem sobreposição; um para no meio da publicação e o outro assume as 6; efeito aplicado uma vez por mensagem e na ordem de cada chave | divisão 3 e 3 nas 4 execuções; 240 efeitos distintos, 240 entregas, 0 reentregas |
| commit | handler bloqueado e cancelado: a mensagem volta para o mesmo grupo; depois de processada, não volta | passa; trocar a ordem para commit antes do handler faz o teste falhar |
| partições | tópico novo nasce com o número pedido; um com 1 sobe para 6 uma vez; pedir menos não diminui | passa |

No ambiente vivo, ao subir os seis serviços do checkout os tópicos que estavam com 1 partição foram para 6 (`orders.events`, `payments.events`, `inventory.events`, `invoices.events`, `antifraud.events`, `notifications.events` e os `.dlq`) e cada grupo recebeu as 6 partições.

**Limites.** Um broker só e fator de replicação 1: perder o broker para tudo e pode perder dados, e as 6 partições provam divisão de trabalho e ordem por chave, não tolerância a falha. Os testes param um consumidor de forma limpa (`Close`), então o caminho de reentrega depois de queda abrupta, onde o inbox deduplica, não foi exercitado nesta medição (0 reentregas). Não há medição de vazão nem de tempo de rebalance. Numa das 4 execuções o teste de ordem usou 4 de 6 partições: com 12 chaves, nem todas as partições são garantidas.

## O que não está provado

- **Azure de verdade.** Nada aqui falou com um Service Bus real. A semântica foi escrita a partir da documentação, e um desvio entre o simulador e o serviço real só aparece contra o serviço real.
- **AMQP.** O simulador fala HTTP, não o protocolo do Service Bus. O adaptador que trocaria o transporte por `Azure.Messaging.ServiceBus` não existe.
- **Emulador oficial da Microsoft.** Não há perfil dele no compose. Ele exige um SQL Server junto, e isso não cabe nos 8 GB da máquina com o resto da pilha. Fica como perfil opcional para quem tiver memória.
- **Sessões, regras de assinatura, filas ordenadas, transações entre entidades, cota e cobrança.** Não existem no simulador.
- **O observador de mensagens mortas do Ledger** (`AddDeadLetterWatcher`) ainda lê só do Kafka.
- **Os containers rodando em Service Bus.** O teste do checkout usa o simulador em container, mas os seis serviços em container ainda sobem com `BROKER_PROVIDER=Kafka`. Trocar a variável é possível, mas não foi exercitado.
- **Carga e latência.** Nada foi medido.
