<img src="../assets/icons/replay.svg" width="56" align="right" alt="">

# Hardening

Este documento cobre três problemas que só aparecem depois que o sistema funciona: o evento muda de forma, o dado pessoal precisa sumir de um log que não se apaga, e um bug precisa ser seguido por seis serviços. Para cada um você encontra o bloco reutilizável que o resolve e o teste que prova a solução.

## 1. Versionamento de evento (upcasting)

O stream é imutável, então um `MoneyDeposited` gravado em 2023 nunca vai ganhar o campo `channel` que o código de hoje espera.

Por isso os eventos antigos ficam como foram escritos, e a cada leitura um upcaster sobe o payload para a versão atual antes de ele virar objeto.

```
stream:   account.money-deposited.v1  {"amount": 250.5}
upcaster: v1 para v2  acrescenta "channel": "legacy"
código:   MoneyDeposited(Amount: 250.5, Channel: "legacy")
```

| Peça | Onde |
|---|---|
| `IEventUpcaster`, `UpcasterChain` | `Lab.EventSourcing/Upcasting.cs` |
| Eventos novos escritos como `v2` | `[EventType("account.money-deposited.v2")]` |
| Upcaster do Accounts | `AccountUpcasters.All` no Domain |

A cadeia recusa estes casos já ao subir o serviço, em vez de falhar numa leitura qualquer meses depois:
- um upcaster que parte de um tipo que ainda tem classe (ficaria ambíguo);
- dois upcasters partindo da mesma versão;
- uma cadeia que termina num tipo sem classe;
- um ciclo.

O contrato externo é outro assunto. O evento interno virou `v2`, mas o evento publicado no Kafka continua `account.money-deposited.v1`, porque quem consome do Kafka não precisa saber que o interno mudou. Um teste fixa isso.

A prova roda contra o EventStoreDB real: o teste grava um `v1` cru direto no stream, lê pelo adapter, recebe o `v2` e confere que os bytes guardados continuam intactos.

## 2. Crypto-shredding

O e-mail do cliente passa pela tabela de pedidos, pelo outbox, pelo tópico Kafka e pela tabela de notificações. Como o tópico é um log imutável, apagar o dado nas tabelas não adianta se ele continua legível no log.

A solução é nunca gravar o dado pessoal em claro. Ele é cifrado com uma chave por cliente, de modo que apagar o cliente é apagar a chave, e o texto cifrado, onde quer que esteja, vira lixo.

```mermaid
flowchart LR
    A[POST /orders] --> B[Orders cifra o e-mail<br/>com a chave do cliente]
    B --> C[(orders)]
    B --> D[outbox]
    D --> E{{Kafka orders.events}}
    E --> F[Notifications revela<br/>para enviar]
    F --> G[(notifications<br/>guarda cifrado)]
    H[DELETE /customers/id/personal-data] --> I[(subject_keys<br/>apaga a chave)]
    I -.->|tudo acima<br/>fica ilegível| C
    I -.-> E
    I -.-> G
```

| Decisão | Motivo |
|---|---|
| AES-256-GCM, nonce aleatório por valor | O mesmo e-mail cifrado duas vezes dá textos diferentes. |
| O id do cliente entra como dado autenticado | Um texto cifrado copiado para outro cliente não abre. |
| A chave do cliente fica **embrulhada** por uma chave mestra | Quem lê o banco de chaves não consegue usar as chaves. |
| Chave mestra obrigatória, sem valor padrão | O serviço se recusa a subir em vez de guardar chaves em claro. Gere com `make key`. |
| Banco `privacy` separado | Funciona como um pequeno KMS, deixando o que se apaga longe do que se replica. |
| Apagar é idempotente | Repetir o pedido devolve 204 do mesmo jeito. |

O teste fixa este comportamento:
- depois de apagar, a API devolve `[erased]` no lugar do e-mail e o pedido continua `Completed`;
- um evento que chega depois do apagamento não gera notificação;
- o tópico lido desde o início não contém o e-mail em lugar nenhum, só `pii:v1:...`;
- um cliente que volta depois de apagado ganha uma chave nova, e o que foi escrito antes continua ilegível.

Há coisas que isto não resolve:
- Um backup do banco `privacy` restaurado traz as chaves de volta, por isso a política de backup precisa levar o apagamento em conta.
- Não há rotação da chave mestra.
- O que não foi cifrado (por exemplo, um nome em log) continua lá. A lista do que é dado pessoal é uma decisão de projeto, não do código.
- Linhas antigas gravadas em claro, de antes desta fase, não abrem, e `make clean` recria os volumes.

## 3. Correlation id

Uma compra passa por Orders, Inventory, Payments, Invoices e Notifications, com um tópico Kafka entre cada um. Sem um id comum, descobrir o que aconteceu com um pedido significa cruzar seis logs à mão.

Por isso um id nasce na borda (ou chega no header `X-Correlation-Id`) e acompanha a chamada assíncrona sem que ninguém precise repassá-lo.

```mermaid
flowchart LR
    H[HTTP<br/>X-Correlation-Id] --> C[CorrelationContext<br/>AsyncLocal]
    C --> E[metadata do evento<br/>no EventStoreDB]
    C --> O[outbox.correlation_id]
    O -->|relay ou Debezium| K[header correlation-id<br/>no Kafka]
    K --> R[consumidor reabre o contexto]
    R --> O
    C --> S[saga persiste o id]
    S -->|retoma depois de queda| C
    C --> X[chamada HTTP seguinte<br/>repete o header]
```

| Salto | Como o id atravessa |
|---|---|
| HTTP para o código | O middleware abre o `CorrelationContext` e devolve o id na resposta. O id que chega só é aceito se tiver de 1 a 64 caracteres entre letras, dígitos e `. _ : -` (`CorrelationContext.Accept`), e qualquer outro valor é trocado por um id novo. Antes, um caractere de controle no header fazia o Kestrel recusar a escrita da resposta, o serviço devolvia 500, e o mesmo valor iria parar em log, evento e linha de outbox. |
| Código para o evento de domínio | O `AggregateExecutor` grava o id no `EventMetadata`. |
| Código para o outbox | O `EmitAsync` lê o contexto, e a coluna `correlation_id` guarda o id. |
| Outbox para o Kafka | O relay escreve o header. No caminho do Debezium, quem faz isso é o mapeamento `correlation_id:header:correlation-id`. |
| Kafka para o código | O consumidor lê o header e abre o contexto. Sem header, ele cria um novo. |
| Saga | O `SagaInstance` guarda o id, então quem retoma a saga depois de uma queda continua com o id original. |
| Serviço para serviço (HTTP) | O `CorrelationPropagationHandler` repete o header. |
| Dead letter | A mensagem que vai para o `.dlq` leva o id junto. |

Os testes reais provam que o mesmo id aparece no outbox de Orders, Inventory, Payments e Invoices, na linha da saga de Transfers, nos eventos das duas contas no EventStoreDB e no header de uma mensagem lida do Kafka. No caminho do Debezium, o `DebeziumOutboxTests` confere o header `correlation-id` numa mensagem publicada por um conector de verdade, rodando em contêineres.

Vale deixar claro o que isto não é: tracing distribuído. Não há spans, tempos nem `traceparent` do W3C. O próximo passo natural é trocar este contexto pelo OpenTelemetry, e a propagação por header já está nos mesmos pontos.

## Como rodar

```bash
make key                 # gera uma chave mestra; coloque em PRIVACY_MASTER_KEY no .env
make up-checkout         # sobe os 6 serviços do checkout
curl -X DELETE localhost:5081/customers/{customerId}/personal-data
```
