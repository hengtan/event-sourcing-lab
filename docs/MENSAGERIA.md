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

## O que não está provado

- **Azure de verdade.** Nada aqui falou com um Service Bus real. A semântica foi escrita a partir da documentação, e um desvio entre o simulador e o serviço real só aparece contra o serviço real.
- **AMQP.** O simulador fala HTTP, não o protocolo do Service Bus. O adaptador que trocaria o transporte por `Azure.Messaging.ServiceBus` não existe.
- **Emulador oficial da Microsoft.** Não há perfil dele no compose. Ele exige um SQL Server junto, e isso não cabe nos 8 GB da máquina com o resto da pilha. Fica como perfil opcional para quem tiver memória.
- **Sessões, regras de assinatura, filas ordenadas, transações entre entidades, cota e cobrança.** Não existem no simulador.
- **O observador de mensagens mortas do Ledger** (`AddDeadLetterWatcher`) ainda lê só do Kafka.
- **Os containers rodando em Service Bus.** O teste do checkout usa o simulador em container, mas os seis serviços em container ainda sobem com `BROKER_PROVIDER=Kafka`. Trocar a variável é possível, mas não foi exercitado.
- **Carga e latência.** Nada foi medido.
