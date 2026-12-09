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
make up-checkout     # Postgres, Kafka e os 6 serviços (portas 5081 a 5086)
make test            # inclui 7 cenários que sobem os 6 serviços em processo
```

Os cenários estão em `tests/Integration/Lab.Checkout.IntegrationTests`. Um deles sobe o checkout **sem** o Antifraude, completa um pedido e só então liga o Antifraude, que reprocessa o histórico do tópico e marca o pedido antigo. É a demonstração de que um serviço novo entra sem alterar nenhum outro.
