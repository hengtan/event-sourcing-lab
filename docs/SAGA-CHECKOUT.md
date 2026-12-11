<img src="../assets/icons/choreography.svg" width="56" align="right" alt="">

# Saga do checkout (coreografia)

Seis serviços, nenhum orquestrador. Cada um escuta eventos, faz a sua parte na sua transação e emite o próximo evento. O fluxo não está escrito em lugar nenhum do código. Este documento é onde ele está escrito.

## Quem fala com quem

```mermaid
flowchart LR
    API([POST /orders]) --> O[Orders]
    O -- order.created --> I[Inventory]
    O -- order.created --> A[Antifraud]
    I -- stock.reserved --> P[Payments]
    I -- stock.rejected --> O
    P -- payment.approved --> V[Invoices]
    P -- payment.approved --> O
    P -- payment.declined --> O
    P -- payment.declined --> I
    V -- invoice.issued --> O
    O -- order.completed --> N[Notifications]
    O -- order.cancelled --> N
    A -. fraud.suspected .-> X((ninguém reage))
```

Nenhuma seta é uma chamada HTTP. Todas são eventos em tópicos do Kafka, publicados pelo outbox do serviço que emite.

## Fluxo feliz

```mermaid
sequenceDiagram
    participant C as Cliente
    participant O as Orders
    participant I as Inventory
    participant P as Payments
    participant V as Invoices
    participant N as Notifications
    C->>O: POST /orders (Idempotency-Key = id do pedido)
    O-->>C: 202 Accepted, status Pending
    O->>I: order.created
    I->>P: stock.reserved
    P->>V: payment.approved
    P->>O: payment.approved (Pending vira Paid)
    V->>O: invoice.issued (Paid vira Completed)
    O->>N: order.completed
```

## Fluxos de falha

| Falha | Quem detecta | O que acontece | Compensação |
|-------|--------------|----------------|-------------|
| Sem estoque | Inventory | emite `stock.rejected` | Orders cancela. Nada foi cobrado, não há o que desfazer. |
| Pagamento recusado | Payments | emite `payment.declined` | Orders cancela **e** Inventory devolve a reserva (`stock.released`). |
| Emissor de nota fora do ar | Invoices | a transação desfaz, o consumer tenta de novo (3 vezes, com espera) | Nenhuma. O pedido pago nunca é cancelado por causa da nota. Esgotadas as tentativas, a mensagem vai para `payments.events.dlq` (o tópico de onde veio, mais `.dlq`) e um humano resolve. |
| Mensagem entregue duas vezes | inbox de cada serviço | ignorada | Nenhuma necessária. |

## Classificação dos passos

| Passo | Serviço | Tipo | Por quê |
|-------|---------|------|---------|
| Criar o pedido | Orders | compensável | Pode ser cancelado. |
| Reservar estoque | Inventory | compensável | `payment.declined` devolve as unidades. |
| Cobrar | Payments | **pivot** | Depois de aprovado, o fluxo só vai para frente. |
| Emitir nota | Invoices | retryable | Tenta até conseguir. Nunca desfaz o pagamento. |
| Notificar | Notifications | retryable | Ninguém depende dele. |
| Pontuar fraude | Antifraud | observador | Não bloqueia o fluxo. |

## O que cada serviço garante sozinho

- **Banco próprio.** `orders`, `inventory`, `payments`, `invoices`, `notifications`, `antifraud`, no mesmo Postgres por conveniência, mas sem nenhuma consulta entre eles.
- **Transação única por mensagem.** A linha do inbox, o efeito no banco e os eventos que saem entram no mesmo commit. Se o serviço cai no meio, nada aconteceu e a mensagem volta.
- **Eventos gordos.** `stock.reserved` leva o total e o cliente, então Payments nunca pergunta nada a Orders.
- **Idempotência na borda.** O `Idempotency-Key` do `POST /orders` é o id do pedido. Repetir o pedido devolve o mesmo pedido e não reserva estoque de novo.
- **Último item.** Duas ordens para a última unidade: o `SELECT ... FOR UPDATE` do Inventory serializa. Uma completa, a outra cancela.

## O custo da coreografia, sem maquiagem

| Ganho | Preço |
|-------|-------|
| Sem ponto único de falha e sem serviço-deus | O fluxo é implícito. Para saber onde um pedido parou é preciso olhar o estado em vários serviços. Este diagrama e os testes são a única fonte da verdade. |
| Acoplamento baixo: o Antifraude entrou sem mexer em ninguém | Acoplamento por contrato de evento. Mudar um evento quebra todos os consumidores. Por isso o projeto `Lab.Checkout.Contracts` é versionado (`.v1`) e é a única coisa compartilhada. |
| Cada serviço escala sozinho | Depurar é caro. A Fase 6 adiciona um `correlation-id` que atravessa HTTP, outbox e Kafka. |

## Como provar

```bash
make up-checkout     # Mongo (lista de revogação), Postgres, Kafka e os 6 serviços (portas 5081 a 5086)
make test            # inclui 7 cenários que sobem os 6 serviços em processo
```

Os cenários estão em `tests/Integration/Lab.Checkout.IntegrationTests`. Um deles sobe o checkout **sem** o Antifraude, completa um pedido e só então liga o Antifraude, que reprocessa o histórico do tópico e marca o pedido antigo. É a demonstração de que um serviço novo entra sem alterar nenhum outro.

## Eventos de tópicos diferentes chegam fora de ordem

**O defeito.** O teste `Two_orders_racing_for_the_last_unit_complete_exactly_one` falhou 2 de 2 vezes no CI (`The read model did not converge in time`, 45 s) e 1 de 9 vezes localmente. Reproduzido localmente (1 de 24 execuções com 4 testes em paralelo e 4 laços de CPU) com o estado capturado no momento da falha: um pedido `Cancelled` (`out_of_stock:sku-f`, correto) e o outro preso em `Paid`, com pagamento `Approved` **e a nota já emitida**. Ou seja, `invoice.issued` chegou ao Orders antes de `payment.approved`.

**Causa.** O Orders assina `payments.events` e `invoices.events`. A ordem por chave só vale dentro de uma partição de um tópico. Entre tópicos (e, com 6 partições, entre partições) não existe ordem: o Invoices emite `invoice.issued` depois de consumir `payment.approved`, mas o Orders pode ler o tópico de notas antes de ler o de pagamentos. `CompleteOrderOnInvoiceIssued` só aceitava `Paid` para `Completed`. Com o pedido ainda `Pending` a transição falhava, o evento era marcado como processado no inbox e descartado. Depois `payment.approved` movia o pedido para `Paid` e nada mais o tiraria de lá. Nenhuma reentrega acontece porque, para o broker e para o inbox, a mensagem foi tratada com sucesso.

**Correção.** `invoice.issued` só existe se o pagamento foi aprovado, então ele próprio prova o pagamento. O handler agora completa o pedido a partir de `Paid` **ou** `Pending`. O `payment.approved` atrasado depois disso não faz nada (`Pending` para `Paid` falha, o pedido já está `Completed`) e `order.completed` sai uma única vez. Um pedido `Cancelled` nunca é completado. A ordem por chave dentro de cada tópico, descrita em `docs/MENSAGERIA.md`, não foi tocada. Teste unitário: `OrderSagaOrderingTests`, o primeiro cenário falha sem a correção.

**Regra para novos consumidores.** Um handler que reage a eventos de mais de um tópico não pode supor a ordem entre eles. Se um evento posterior implica o anterior, o handler aceita o estado anterior ao esperado em vez de descartar.

## Subir antes do Kafka

Numa pilha nova (volumes vazios) o Kafka leva dezenas de segundos para formatar o armazenamento e aceitar conexões, e os seis serviços sobem juntos com ele.

**O defeito que existia.** Ao subir, cada serviço criava os tópicos dentro do `StartAsync` de um serviço hospedado, com 6 tentativas (cerca de 20 s de espera no total mais o tempo de cada tentativa). Esgotadas as tentativas a exceção saía sem tratamento, o processo caía no meio da subida e nenhum consumidor chegava a existir: a saga nunca completava até alguém reiniciar o contêiner (`docker restart`). Reproduzido com o Kafka parado: o serviço ficava preso na subida, sem abrir a porta HTTP, e no fim terminava com `KafkaException: Failed while waiting for controller: Local: Timed out`. O inicializador de tópicos dos consumidores diretos (`KafkaTopicInitializer`) tinha o mesmo desenho: tentava uma vez e só registrava um aviso.

**Correção.**

- `Lab.Messaging/BrokerEnsure.UntilAsync` repete a criação de tópicos com espera crescente (1 s, 2 s, 4 s, no máximo 5 s) até funcionar ou o host parar. Nunca desiste e nunca derruba o processo.
- O serviço coreografado cria o banco e o esquema no Postgres na subida (isso continua obrigatório) e faz a parte do broker **em segundo plano**, então a porta HTTP e `/health` abrem mesmo sem Kafka. O consumidor do Kafka (librdkafka) reconecta sozinho e, com `AllowAutoCreateTopics`, o broker cria o tópico que faltar quando volta.
- No Compose o Kafka tem healthcheck (`kafka-broker-api-versions.sh`) e os serviços do checkout e o Connect passam a esperar `service_healthy`, em vez de `service_started`. Isso reduz a corrida, mas não é o que garante a recuperação: quem garante é o laço acima, que também vale fora do Compose.

**Segunda causa, achada num `compose up` limpo.** Mesmo com a criação de tópicos repetida, um consumidor que assina um tópico que **ainda não existe** (o Orders assina `invoices.events`, que o Invoices só cria ao subir) recebe "Subscribed topic not available" e o librdkafka só olha de novo depois de `topic.metadata.refresh.interval.ms` (5 min). O grupo ficava sem partições daquele tópico e o pedido nunca chegava a Concluído. Correção na raiz, em `KafkaConsumerHost`: antes de assinar, o consumidor garante **todos** os tópicos que assina (não só os do próprio serviço) com o mesmo `BrokerEnsure`, e o intervalo de atualização de metadados caiu para 10 s como rede de segurança.

**Prova.** `scripts/proof-late-kafka.sh` para o Kafka, recria os seis serviços **sem** o Kafka, espera 60 s (mais do que a janela antiga), confirma que os seis seguem rodando, sobe o Kafka e roda o `make smoke`, sem reiniciar serviço nenhum. Resultado registrado: os seis em execução sem Kafka; Kafka saudável; o smoke passou na segunda tentativa, 45 s depois do Kafka ficar saudável (a primeira tentativa esgotou os 30 s de espera do pedido: o grupo de consumo precisa entrar e o coordenador de offsets de um Kafka novo demora). Teste unitário: `BrokerEnsureTests`.

**Prova do `compose up` limpo.** `down -v --remove-orphans` seguido de `up -d --build` com todos os perfis, sem reiniciar nada: `make smoke` passou 59 de 59 na primeira tentativa, duas vezes seguidas.

**O que isto não prova.** Um Kafka que fica fora por muito mais tempo com mensagens no outbox (o relay do outbox já repete) e a perda de dados de um Kafka sem volume (o contêiner do Compose não persiste os tópicos).
