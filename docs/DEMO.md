<img src="../assets/icons/saga.svg" width="56" align="right" alt="">

# Roteiro de demo, 10 minutos

> O roteiro de referência agora é um só: [o roteiro de 12 minutos](../docs-public/content/pt/walkthrough.md), em cinco paradas pela demo ao vivo, em que cada afirmação cita o teste que a prova ou um número medido, e uma checagem no CI (`docs-public/tests/walkthrough.test.mjs`) falha quando um teste citado some. Este roteiro mais antigo, focado no checkout, continua aqui como material de estudo.

Com este roteiro você apresenta o lab em dez minutos, do event sourcing ao outbox, sabendo o que mostrar e o que dizer em cada momento. Tudo aqui foi executado de verdade, e a saída mostrada vem do `make demo`.

## Preparo, antes de começar

```bash
make bootstrap           # grava o .env com todos os segredos obrigatórios; rodar de novo não muda nada
make up-checkout up-transfers   # sobe também o BFF
make demo                # confirma que está tudo de pé; leva cerca de 9 segundos
```

O `make bootstrap` nunca troca um segredo que já está preenchido, por isso também serve para um `.env` antigo ao qual falta uma chave nova. Se o que você quer é o lab inteiro, com o console aberto e três bancos com dados, o `make lab` faz tudo num comando só, e o `make doctor` diz o que falta quando algo se recusa a subir.

Deixe abertos o EventStoreDB em http://localhost:2113 (aba Stream Browser) e, se você subiu `make up-all`, o Kafka UI em http://localhost:8080.

## Roteiro

| Tempo | Tema | O que mostrar | O que dizer |
|---|---|---|---|
| 0:00 | Abertura | O diagrama do README | "São três problemas: estado que muda, escrita em dois lugares e dado que não pode ser apagado." |
| 1:00 | Event sourcing | `make demo`, bloco 1. Depois, o stream `account-{id}` no EventStoreDB | "Não existe coluna de saldo, porque o saldo é a soma dos eventos. E repetir a mesma `Idempotency-Key` não debita de novo." |
| 3:00 | Saga orquestrada | Bloco 2: a transferência para uma conta inexistente | "O débito já aconteceu, e não dá para desfazer um evento. Por isso a saga grava um estorno. Repare no histórico: `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`." |
| 5:00 | Coreografia | Bloco 3: o segundo pedido, sem estoque | "São seis serviços e nenhum chama o outro. O Inventory publica `stock.rejected` e o Orders cancela sozinho, ou seja, quem manda é o evento." |
| 6:30 | Dual write | `docs/DUAL-WRITE.md` e o teste `DualWriteTests` | "Gravar no banco e publicar no Kafka são duas escritas, e se o processo cair no meio a mensagem se perde. O outbox grava as duas na mesma transação, e o teste derruba o processo entre elas para provar que nada se perde." |
| 8:00 | Hardening | Blocos 3 e 4 | "O mesmo `correlation id` aparece em Orders, Inventory, Payments e Invoices. E quando o cliente é apagado, o e-mail some da API, da tabela e do tópico, porque a chave foi embora." |
| 9:30 | Fecho | `make test` | "São 178 testes contra EventStoreDB, MongoDB, Postgres e Kafka reais. O que ficou de fora está listado no documento de hardening." |

## Quebrar de propósito

Estas demonstrações valem mais que o caminho feliz, porque mostram o sistema se recuperando:

1. Mate o orquestrador no meio da saga. O teste `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` faz isso de verdade e confere que o débito aconteceu uma vez só. Para mostrar ao vivo, rode `dotnet test --filter Killing_the_service`.
2. Mostre a concorrência com `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: são quatro saques simultâneos numa conta de 100, e exatamente três passam.
3. Para o dual write, rode `DualWriteTests` e abra o teste que reproduz a mensagem perdida antes de mostrar o outbox consertando.
4. Para o replay, apague o read model e reconstrua tudo a partir do event store: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.

## Se algo der errado ao vivo

| Sintoma | Causa provável | Saída |
|---|---|---|
| Serviço do checkout não sobe | `PRIVACY_MASTER_KEY` vazio | Rode `make key` e cole o valor no `.env` |
| `make demo` trava no bloco 3 | Kafka ainda subindo | Espere 20 segundos e rode de novo |
| EventStoreDB lento | Imagem amd64 emulada no Mac arm64 | É normal, só fica mais lento |
| Pedido preso em `Pending` | Consumidor reiniciando | Consulte de novo em alguns segundos |

## O que a demo não prova
- Latência e vazão não foram medidas. Quando está ocioso, o orquestrador consulta a cada 250 ms.
- O lab roda com um nó de cada coisa, de propósito, então nada aqui fala de vários nós.
- Os serviços da demo publicam o outbox pelo relay, não por CDC. O conector Debezium tem teste automatizado em contêineres próprios (`make test-cdc`), mas a demo não o registra sozinha.
