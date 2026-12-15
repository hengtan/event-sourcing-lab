<img src="../assets/icons/outbox.svg" width="56" align="right" alt="">

# Dual write e outbox

Esta página mostra onde o laboratório grava a mesma coisa em dois lugares, por que isso é perigoso e como cada caso foi resolvido no código, com os experimentos que provam a solução.

## O problema
Dual write é gravar em dois lugares (banco e broker, ou event store e banco de leitura) sem uma transação que cubra os dois. Se o processo cai entre as duas escritas, um dos lados fica sem o dado, e o sistema diverge sem que ninguém perceba.

```
1. grava o pedido no banco      ok
   (o processo cai aqui)
2. publica order created        nunca acontece
```

## Solução do slide: Transactional Outbox + CDC
1. O serviço grava o dado de negócio **e** uma linha na tabela `outbox`, na **mesma transação** do banco.
2. Um capturador de mudanças (CDC, Debezium) lê o log do banco e publica no Kafka.
3. A entrega passa a ser *at least once*, por isso o consumidor precisa ser idempotente.

No lugar do CDC também dá para usar um relay que faz polling na tabela `outbox` (linhas `PENDING`) e marca cada linha como enviada.

## Onde o dual write aparece neste laboratório

| # | Ponto | Risco | Solução |
|---|-------|-------|---------|
| 1 | Account Service grava no EventStore e publica no Kafka | Evento gravado e não publicado | Não publicar direto. O event store já é o outbox, então existe uma única escrita (o append), e quem reage assina o stream com subscription e checkpoint. |
| 2 | Projection grava no Mongo e guarda o checkpoint | Se cair no meio, duplica ou perde evento | Checkpoint no mesmo documento ou na mesma transação do Mongo (replica set), além de idempotência pela posição do evento. |
| 3 | Orquestrador grava o estado da saga e envia o próximo comando | O estado avançou e o comando se perdeu | Outbox clássico em Postgres: estado e mensagem na mesma transação, e um relay ou o Debezium publica. O consumidor faz dedupe por `eventId` (inbox). |

![Outbox e inbox na coreografia do checkout](imagens/diagramas/checkout-outbox.pt.png)

*Figura: a linha e o evento no mesmo commit, entrega ao menos uma vez e inbox idempotente.*

## Regras de ouro
- Uma única escrita por unidade de trabalho; o resto deriva dela.
- Consumidor sempre idempotente, porque at least once é o contrato.
- A ordem só é garantida dentro da mesma chave (stream, partição).

## Como cada ponto está resolvido no código

| # | Onde | Peças |
|---|------|-------|
| 1 | Accounts para Kafka | `AccountsIntegrationPublisher` roda como projeção no `ProjectionHost`. Ele publica a mensagem e só depois move o checkpoint (`ICheckpointStore`, no Mongo). O id da mensagem é o `EventId` do domínio, que se mantém estável nas reentregas, e o contrato público (`AccountIntegrationEvent`) escolhe os campos em vez de vazar o evento interno. |
| 2 | Projection e checkpoint | `MongoReadModelStore.ApplyAsync` grava o modelo e o checkpoint na mesma transação do Mongo. |
| 3 | Estado e próxima mensagem | `PostgresUnitOfWork` abre a transação e o `PostgresOutboxStore` entra nela; depois o relay (`OutboxRelayService`) ou o Debezium publica. Escrever no outbox fora de uma transação lança exceção, porque isso seria justamente um dual write. |

No consumidor, o `InboxMessageHandler` deduplica pelo id da mensagem. Para Postgres existe a versão segura, `PostgresInbox.ProcessOnceAsync`, em que a linha do inbox e o efeito de negócio entram na mesma transação.

## Experimentos da Fase 3

Todos rodam contra Postgres e Kafka reais (`make up-all`). Sem a infra de pé, os testes são pulados.

| Experimento | Teste | Resultado |
|-------------|-------|-----------|
| Cai entre o INSERT e o publish | `Dual_write_bug_...` | A linha existe, mas a mensagem se perdeu. |
| Publica antes e o INSERT falha | `Dual_write_phantom_...` | O broker recebeu um fato que nunca existiu. |
| Mesma coisa com outbox, caindo antes do relay | `Outbox_saves_the_row_and_the_message_...` | Linha e mensagem estão lá, e o relay entrega depois. |
| Falha de negócio depois de gravar o outbox | `Outbox_rolls_the_message_back_...` | O rollback desfaz as duas, sem mensagem fantasma. |
| Cai entre publicar e marcar como enviada | `A_crash_between_publish_and_mark_...` | A mensagem chega 2 vezes, mas o efeito acontece 1. |
| O efeito falha dentro do inbox | `Inbox_registration_and_effect_commit_together_...` | Nada fica registrado, e a reentrega é processada. |
| Mensagem entregue 2 vezes ao consumidor Kafka | `A_message_delivered_twice_...` | O efeito acontece 1 vez. |
| Mensagem envenenada | `A_poison_message_goes_to_the_dead_letter_...` | Vai para `tópico.dlq` e a próxima mensagem segue. |
| Accounts publica sem tabela de outbox | `The_event_store_is_the_outbox_...` | Os eventos chegam no Kafka e a publicação retoma depois de um restart. |

## Armadilhas que o laboratório pegou
- Um inbox que registra a mensagem antes de fazer o trabalho a descarta quando o trabalho falha e ela é reentregue. Por isso existe o `IInbox.ForgetAsync` e, no Postgres, o registro entra de forma atômica com o efeito.
- O relay por polling entrega *at least once*, ou seja, uma queda entre publicar e marcar reenvia a mensagem. Com mais de uma instância do relay seria preciso `FOR UPDATE SKIP LOCKED`, mas hoje é uma instância por serviço.
- No Debezium, usar `created_at` como timestamp do evento falha: o `timestamptz` chega como string e o EventRouter derruba a task. Por isso o conector não mapeia esse campo.
- A imagem `debezium/connect:2.7` não existe mais no Docker Hub. O lab usa `quay.io/debezium/connect:2.7.3.Final`, que tem build arm64.

## CDC com Debezium
Este caminho agora tem teste automatizado. O `DebeziumOutboxTests`, em `tests/Integration/Lab.Messaging.IntegrationTests`, sobe com Testcontainers um Postgres com `wal_level=logical`, um Kafka de um nó e o Kafka Connect com o conector Postgres do Debezium (`quay.io/debezium/connect:2.7.3.Final`), todos numa rede Docker privada, e registra o conector lido do próprio `infra/debezium/outbox-connector.json`. Assim o teste confere o arquivo que o lab entrega, não uma cópia dele. A linha entra pelo caminho de produção, ou seja, `PostgresUnitOfWork` com `PostgresOutboxStore`, e nenhum relay roda.

Os três testes provam o seguinte. Uma linha confirmada chega em `outbox.<type>` com a chave da coluna `key`, o payload JSON puro e os headers `message-id`, `type`, `correlation-id` e `traceparent`, que é o mesmo formato consumido pelo `KafkaConsumerHost`, e a linha continua com `published_at` nulo, porque o CDC lê o log e nunca marca nada. Cinco linhas com a mesma chave, numa transação só, chegam uma vez cada, na ordem do commit e na mesma partição, embora o tópico tenha três partições, o que mostra que é a chave que decide para onde a mensagem vai. Por fim, uma linha gravada com o Kafka Connect parado é entregue quando ele volta, já que o slot de replicação segurou o WAL e o offset ficou guardado no Kafka.

Para rodar só esses testes, use `make test-cdc`. Quando o Docker não responde ou alguma das três imagens não está na máquina, os testes aparecem como pulados com o motivo e o comando `docker pull` sugerido, nunca como aprovados. A entrega continua *at least once*: depois de uma queda, o Debezium pode reenviar o que já tinha publicado, e é o inbox do consumidor que absorve a repetição. O teste de reinício só exige que as duas mensagens cheguem na ordem, sem proibir duplicata. Para usar CDC, basta o serviço não registrar `AddOutboxRelay`.
