<img src="../assets/icons/saga.svg" width="56" align="right" alt="">

# Roteiro de demo, 10 minutos

Tudo aqui foi executado de verdade. A saída mostrada vem do `make demo`.

## Preparo, antes de começar

```bash
make key                 # cole o valor em PRIVACY_MASTER_KEY no .env, uma vez
make up-checkout up-transfers   # sobe também o BFF; precisa de BFF_SESSION_KEY no .env (openssl rand -base64 48)
make demo                # confirma que está tudo de pé; leva cerca de 9 segundos
```

Deixe abertos: EventStoreDB em http://localhost:2113 (aba Stream Browser) e, se subiu `make up-all`, o Kafka UI em http://localhost:8080.

## Roteiro

| Tempo | Tema | O que mostrar | O que dizer |
|---|---|---|---|
| 0:00 | Abertura | O diagrama do README | "Três problemas: estado que muda, escrita em dois lugares e dado que não pode ser apagado." |
| 1:00 | Event sourcing | `make demo`, bloco 1. Depois o stream `account-{id}` no EventStoreDB | "Não existe coluna de saldo. O saldo é a soma dos eventos. Repetir a mesma `Idempotency-Key` não debita de novo." |
| 3:00 | Saga orquestrada | Bloco 2: a transferência para conta inexistente | "O débito já aconteceu e não dá para desfazer um evento. Então a saga grava um estorno. Olhe o histórico: `debit-source:done`, `credit-destination:failed`, `debit-source:compensated`." |
| 5:00 | Coreografia | Bloco 3: segundo pedido sem estoque | "Seis serviços, nenhum chama o outro. O Inventory publica `stock.rejected` e o Orders cancela sozinho. Quem manda é o evento." |
| 6:30 | Dual write | `docs/DUAL-WRITE.md` e o teste `DualWriteTests` | "Gravar no banco e publicar no Kafka são duas escritas. Se cair no meio, perde mensagem. O outbox grava as duas na mesma transação. O teste derruba o processo entre elas e prova que nada se perde." |
| 8:00 | Hardening | Blocos 3 e 4 | "O mesmo `correlation id` aparece em Orders, Inventory, Payments e Invoices. E ao apagar o cliente, o e-mail some da API, da tabela e do tópico, porque a chave foi embora." |
| 9:30 | Fecho | `make test` | "178 testes contra EventStoreDB, MongoDB, Postgres e Kafka reais. E o que ficou de fora está listado no documento de hardening." |

## Quebrar de propósito

Estas demonstrações valem mais que o caminho feliz:

1. **Matar o orquestrador no meio da saga.** O teste `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` faz isso de verdade e confere que o débito aconteceu uma vez só. Para mostrar ao vivo: `dotnet test --filter Killing_the_service`.
2. **Concorrência.** `Concurrent_withdrawals_over_the_real_event_store_never_overdraw`: quatro saques simultâneos numa conta de 100, exatamente três passam.
3. **Dual write.** Rode `DualWriteTests` e abra o teste que reproduz a mensagem perdida antes de mostrar o outbox consertando.
4. **Replay.** Apague o read model e reconstrua pelo replay: `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store`.

## Se algo der errado ao vivo

| Sintoma | Causa provável | Saída |
|---|---|---|
| Serviço do checkout não sobe | `PRIVACY_MASTER_KEY` vazio | `make key` e cole no `.env` |
| `make demo` trava no bloco 3 | Kafka ainda subindo | Espere 20 segundos e rode de novo |
| EventStoreDB lento | Imagem amd64 emulada no Mac arm64 | Normal, só mais lento |
| Pedido preso em `Pending` | Consumidor reiniciando | Consulte de novo em alguns segundos |

## O que a demo não prova
- Latência e vazão: nada foi medido. O orquestrador consulta a cada 250 ms quando está ocioso.
- Vários nós: o lab roda com um nó de cada coisa, de propósito.
- O conector Debezium é validado à mão, não por teste automatizado.
