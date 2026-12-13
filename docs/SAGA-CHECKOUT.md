<img src="../assets/icons/choreography.svg" width="56" align="right" alt="">

# Saga do checkout (coreografia)

Aqui você acompanha o checkout de ponta a ponta: quem emite cada evento, o que acontece quando um passo falha e quem desfaz o quê. São seis serviços e nenhum orquestrador. Cada um escuta eventos, faz a sua parte na própria transação e emite o próximo evento, por isso o fluxo não aparece escrito em lugar nenhum do código. Este documento é o lugar onde ele fica escrito.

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

Nenhuma seta é uma chamada HTTP: todas são eventos em tópicos do Kafka, publicados pelo outbox do serviço que os emite.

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
| Sem estoque | Inventory | emite `stock.rejected` | Orders cancela. Como nada foi cobrado, não há o que desfazer. |
| Pagamento recusado | Payments | emite `payment.declined` | Orders cancela **e** Inventory devolve a reserva (`stock.released`). |
| Emissor de nota fora do ar | Invoices | a transação desfaz, o consumer tenta de novo (3 vezes, com espera) | Nenhuma, porque um pedido pago nunca é cancelado por causa da nota. Esgotadas as tentativas, a mensagem vai para `payments.events.dlq` (o tópico de onde veio, mais `.dlq`) e uma pessoa resolve. |
| Mensagem entregue duas vezes | inbox de cada serviço | ignorada | Nenhuma necessária. |

## Classificação dos passos

| Passo | Serviço | Tipo | Por quê |
|-------|---------|------|---------|
| Criar o pedido | Orders | compensável | Pode ser cancelado. |
| Reservar estoque | Inventory | compensável | `payment.declined` devolve as unidades. |
| Cobrar | Payments | **pivot** | Depois de aprovado, o fluxo só vai para frente. |
| Emitir nota | Invoices | retryable | Tenta até conseguir e nunca desfaz o pagamento. |
| Notificar | Notifications | retryable | Ninguém depende dele. |
| Pontuar fraude | Antifraud | observador | Não bloqueia o fluxo. |

## O que cada serviço garante sozinho

- Cada serviço tem o **banco próprio**: `orders`, `inventory`, `payments`, `invoices`, `notifications` e `antifraud`. Eles ficam no mesmo Postgres por conveniência, mas nenhum consulta o banco de outro.
- Cada mensagem é tratada numa **transação única**: a linha do inbox, o efeito no banco e os eventos que saem entram no mesmo commit. Se o serviço cai no meio, é como se nada tivesse acontecido, e a mensagem volta.
- Os **eventos são gordos**. O `stock.reserved` leva o total e o cliente, então o Payments nunca precisa perguntar nada ao Orders.
- A **idempotência começa na borda**. O `Idempotency-Key` do `POST /orders` é o id do pedido, ou seja, repetir a requisição devolve o mesmo pedido e não reserva estoque de novo.
- O **último item** não sai duas vezes. Quando duas ordens disputam a última unidade, o `SELECT ... FOR UPDATE` do Inventory as serializa: uma completa e a outra cancela.

## O custo da coreografia, sem maquiagem

| Ganho | Preço |
|-------|-------|
| Sem ponto único de falha e sem serviço-deus | O fluxo é implícito: para saber onde um pedido parou, é preciso olhar o estado em vários serviços. Este diagrama e os testes são a única fonte da verdade. |
| Acoplamento baixo: o Antifraude entrou sem mexer em ninguém | O acoplamento passa a ser pelo contrato do evento, e mudar um evento quebra todos os consumidores. Por isso o projeto `Lab.Checkout.Contracts` é versionado (`.v1`) e é a única coisa compartilhada. |
| Cada serviço escala sozinho | Depurar sai caro, e é por isso que a Fase 6 adiciona um `correlation-id` que atravessa HTTP, outbox e Kafka. |

## Como provar

```bash
make up-checkout     # Mongo (lista de revogação), Postgres, Kafka e os 6 serviços (portas 5081 a 5086)
make test            # inclui 7 cenários que sobem os 6 serviços em processo
```

Os cenários ficam em `tests/Integration/Lab.Checkout.IntegrationTests`. Um deles sobe o checkout **sem** o Antifraude, completa um pedido e só então liga o Antifraude, que reprocessa o histórico do tópico e marca o pedido antigo. Assim fica demonstrado que um serviço novo entra sem alterar nenhum outro.

## Eventos de tópicos diferentes chegam fora de ordem

O teste `Two_orders_racing_for_the_last_unit_complete_exactly_one` falhou 2 de 2 vezes no CI (`The read model did not converge in time`, 45 s) e 1 de 9 vezes localmente. O defeito foi reproduzido localmente (1 de 24 execuções, com 4 testes em paralelo e 4 laços de CPU), com o estado capturado no momento da falha: um pedido `Cancelled` (`out_of_stock:sku-f`, o que está correto) e o outro preso em `Paid`, com pagamento `Approved` **e a nota já emitida**. Ou seja, o `invoice.issued` chegou ao Orders antes do `payment.approved`.

A causa está na ordem entre tópicos. O Orders assina `payments.events` e `invoices.events`, mas a ordem por chave só vale dentro de uma partição de um tópico. Entre tópicos (e, com 6 partições, entre partições) não existe ordem nenhuma: o Invoices emite `invoice.issued` depois de consumir `payment.approved`, só que o Orders pode ler o tópico de notas antes do de pagamentos.

O `CompleteOrderOnInvoiceIssued` só aceitava ir de `Paid` para `Completed`. Com o pedido ainda em `Pending`, a transição falhava, e o evento era marcado como processado no inbox e descartado. Depois o `payment.approved` levava o pedido para `Paid`, e nada mais o tiraria de lá. Também não havia reentrega, já que para o broker e para o inbox a mensagem tinha sido tratada com sucesso.

A correção parte de um fato simples: o `invoice.issued` só existe se o pagamento foi aprovado, então ele mesmo prova o pagamento. Por isso o handler agora completa o pedido a partir de `Paid` **ou** de `Pending`. O `payment.approved` que chega atrasado depois disso não faz nada (`Pending` para `Paid` falha, porque o pedido já está `Completed`), e o `order.completed` sai uma única vez. Um pedido `Cancelled` nunca é completado. A ordem por chave dentro de cada tópico, descrita em `docs/MENSAGERIA.md`, continua como estava. O teste unitário é o `OrderSagaOrderingTests`, cujo primeiro cenário falha sem a correção.

Daí sai uma regra para novos consumidores: um handler que reage a eventos de mais de um tópico não pode supor a ordem entre eles. Se um evento posterior implica o anterior, o handler aceita o estado anterior ao esperado em vez de descartar o evento.

## Subir antes do Kafka

Numa pilha nova (volumes vazios), o Kafka leva dezenas de segundos para formatar o armazenamento e aceitar conexões, e os seis serviços sobem junto com ele.

Antes da correção, cada serviço criava os tópicos dentro do `StartAsync` de um serviço hospedado, com 6 tentativas (cerca de 20 s de espera no total, mais o tempo de cada tentativa). Esgotadas as tentativas, a exceção saía sem tratamento, o processo caía no meio da subida e nenhum consumidor chegava a existir, de modo que a saga nunca completava até alguém reiniciar o contêiner (`docker restart`). Com o Kafka parado, o defeito se reproduzia: o serviço ficava preso na subida, sem abrir a porta HTTP, e no fim terminava com `KafkaException: Failed while waiting for controller: Local: Timed out`. O inicializador de tópicos dos consumidores diretos (`KafkaTopicInitializer`) tinha o mesmo desenho, já que tentava uma vez e só registrava um aviso.

A correção tem três partes:

- O `Lab.Messaging/BrokerEnsure.UntilAsync` repete a criação de tópicos com espera crescente (1 s, 2 s, 4 s, no máximo 5 s) até funcionar ou até o host parar. Ele nunca desiste e nunca derruba o processo.
- O serviço coreografado cria o banco e o esquema no Postgres na subida (isso continua obrigatório) e faz a parte do broker **em segundo plano**, então a porta HTTP e o `/health` abrem mesmo sem Kafka. O consumidor do Kafka (librdkafka) reconecta sozinho e, com `AllowAutoCreateTopics`, o broker cria o tópico que faltar quando volta.
- No Compose, o Kafka tem healthcheck (`kafka-broker-api-versions.sh`), e os serviços do checkout e o Connect passam a esperar `service_healthy` em vez de `service_started`. Isso reduz a corrida, mas não é o que garante a recuperação: quem garante é o laço acima, que também vale fora do Compose.

Um `compose up` limpo revelou uma segunda causa. Mesmo com a criação de tópicos repetida, um consumidor que assina um tópico que **ainda não existe** (o Orders assina `invoices.events`, que o Invoices só cria ao subir) recebe "Subscribed topic not available", e o librdkafka só olha de novo depois de `topic.metadata.refresh.interval.ms` (5 min). Enquanto isso, o grupo ficava sem partições daquele tópico e o pedido nunca chegava a Concluído. A correção foi feita na raiz, em `KafkaConsumerHost`: antes de assinar, o consumidor garante **todos** os tópicos que assina (não só os do próprio serviço) com o mesmo `BrokerEnsure`, e o intervalo de atualização de metadados caiu para 10 s como rede de segurança.

Para provar, o `scripts/proof-late-kafka.sh` para o Kafka, recria os seis serviços **sem** o Kafka, espera 60 s (mais do que a janela antiga), confirma que os seis seguem rodando, sobe o Kafka e roda o `make smoke`, sem reiniciar serviço nenhum. No resultado registrado, os seis ficaram em execução sem Kafka, o Kafka ficou saudável e o smoke passou na segunda tentativa, 45 s depois de o Kafka ficar saudável. A primeira tentativa esgotou os 30 s de espera do pedido, porque o grupo de consumo precisa entrar e o coordenador de offsets de um Kafka novo demora. O teste unitário é o `BrokerEnsureTests`.

O `compose up` limpo também foi provado: depois de `down -v --remove-orphans` seguido de `up -d --build` com todos os perfis, sem reiniciar nada, o `make smoke` passou 59 de 59 na primeira tentativa, duas vezes seguidas.

Isto não prova o comportamento de um Kafka que fica fora por muito mais tempo com mensagens no outbox (o relay do outbox já repete), nem a perda de dados de um Kafka sem volume (o contêiner do Compose não persiste os tópicos).
