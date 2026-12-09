# Dual write e outbox

## O problema
Gravar em dois lugares (banco e broker, ou event store e banco de leitura) sem uma transação que cubra os dois. Se o processo cai entre as duas escritas, um lado fica sem o dado e o sistema diverge em silêncio.

```
1. grava o pedido no banco      ok
   (o processo cai aqui)
2. publica order created        nunca acontece
```

## Solução do slide: Transactional Outbox + CDC
1. O serviço grava o dado de negócio **e** uma linha na tabela `outbox`, na **mesma transação** do banco.
2. Um capturador de mudanças (CDC, Debezium) lê o log do banco e publica no Kafka.
3. Entrega *at least once*. O consumidor precisa ser idempotente.

Alternativa ao CDC: um relay que faz polling na tabela `outbox` (linhas `PENDING`) e marca como enviadas.

## Onde o dual write aparece neste laboratório

| # | Ponto | Risco | Solução |
|---|-------|-------|---------|
| 1 | Account Service grava no EventStore e publica no Kafka | Evento gravado e não publicado | Não publicar direto. O event store já é o outbox: uma única escrita (append). Quem reage assina o stream com subscription e checkpoint. |
| 2 | Projection grava no Mongo e guarda o checkpoint | Cai no meio: duplica ou perde evento | Checkpoint no mesmo documento ou na mesma transação do Mongo (replica set). Mais idempotência por posição do evento. |
| 3 | Orquestrador grava o estado da saga e envia o próximo comando | Estado avançou e o comando se perdeu | Outbox clássico em Postgres: estado e mensagem na mesma transação, relay ou Debezium publica. Consumidor faz dedupe por `eventId` (inbox). |

## Regras de ouro
- Um único write por unidade de trabalho. O resto deriva dele.
- Consumidor idempotente sempre: at least once é o contrato.
- Ordem só é garantida dentro da mesma chave (stream, partição).

## Experimentos da Fase 3
- [ ] Derrubar o processo entre o INSERT e o publish e provar a divergência (sem outbox).
- [ ] Repetir com outbox e provar que nada se perde.
- [ ] Reentregar a mesma mensagem 3 vezes e provar que o efeito acontece 1 vez.
