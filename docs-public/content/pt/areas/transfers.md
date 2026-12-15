---
title: Transferências
lead: Dinheiro entre duas contas, movido por uma saga orquestrada que sabe se corrigir sozinha.
sources:
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/en/RECEIPT-CODES.md
  - docs-site/openapi-examples/transfers.json
  - src/Services/Transfers
  - docs/en/CONCURRENCY-AND-PARALLELISM.md
---
## Fundamentos

A API aceita a transferência com 202 e a conclui depois. Nesse meio-tempo, um executor de saga debita a origem, credita o destino e avisa, salvando o estado no Postgres depois de cada passo. Por isso, se o processo reiniciar, ele continua de onde parou.

Cada chamada a Contas usa uma chave formada pelo id da saga e pelo passo, de modo que repetir um passo não move o dinheiro duas vezes.

## Guia de implementação

Inicie uma transferência e consulte-a até o status ficar final. A resposta traz um id de correlação que acompanha a saga por todos os serviços.

Leia o id da transferência na resposta, e não na sua chave. Ele é derivado do seu tenant, da sua identidade e da `Idempotency-Key`, por isso o seu retry sempre cai na mesma transferência, enquanto outro tenant ou outro cliente que mande a mesma chave por acaso ganha uma transferência independente e nunca vê a sua. O `GET /transfers/{id}` e o stream respondem só para quem iniciou a transferência, para um serviço do mesmo tenant e para um serviço da plataforma; qualquer outro recebe `404 transfer.not_found`, a mesma resposta de um id que não existe.

A resposta também traz `receiptCode`, um código curto como `TRF-8kQ2xzAb` que você mostra no comprovante no lugar do GUID. Cada transferência recebe exatamente um, e um retry com a mesma `Idempotency-Key` recebe o mesmo. O código sai de um contador por tenant que passa por uma permutação com chave, por isso não parece sequencial e não revela o volume. O `GET /receipts/{code}` devolve o comprovante para o cliente que iniciou a transferência, dentro do tenant dele, e qualquer outra pessoa recebe `404 receipt.not_found`, a mesma resposta de um código que não existe.

Antes de uma transferência entre moedas, `GET /fx/quotes?from=USD&to=BRL&amountMinor=10000` pergunta a três mesas de câmbio simuladas ao mesmo tempo e devolve a melhor taxa, o valor convertido em unidade menor e como cada mesa respondeu. Cada mesa tem o próprio prazo, por isso a cotação leva mais ou menos o tempo da mesa mais lenta que responde, e uma mesa travada ou em falha aparece como `timed_out` ou `failed` sem segurar as outras. O prazo limita a própria espera, então nem uma mesa que ignora o cancelamento consegue esticar a cotação além dele. A taxa vem em `rateMicros`, um inteiro multiplicado por 1.000.000, de modo que nenhum valor passa por número de ponto flutuante.

@example transfers startTransfer

@operations

## Eventos

O histórico da saga lista cada passo com o resultado. Quando o crédito falha, a saga acrescenta a compensação, que é um estorno para a conta de origem, e o extrato da origem passa a mostrar a transferência e o estorno.

## Erros e solução de problemas

Uma recusa de negócio de Contas (422 ou 404) vira falha do passo e dispara a compensação, enquanto um erro de infraestrutura (5xx) é repetido. O mesmo vale para toda resposta que não diz com certeza o que aconteceu: um timeout depois do envio, um 1xx ou 3xx, ou 409 `idempotency.in_progress` porque Contas ainda está processando uma escrita com a mesma chave. A saga ainda não sabe se o dinheiro andou, por isso repete com a mesma referência e, quando as tentativas acabam, para em `NeedsAttention` em vez de compensar. Os códigos `transfer.invalid`, `transfer.forbidden`, `transfer.not_found` e `receipt.not_found` vêm da própria API de Transferências. A cotação de câmbio responde 400 `fx.invalid_pair` ou `fx.invalid_amount` para entrada inválida, e 503 `fx.no_quote` com `Retry-After` quando nenhuma mesa responde a tempo.

Um teto de transferências em andamento protege o executor. Acima de 5.000 no total ou de 2.000 por tenant (os valores padrão), uma transferência nova recebe 503 `service_saturated` com `Retry-After`, mas uma chave já aceita nunca recebe esse 503. Com a sala de espera ligada, como no Compose, esse 503 passa a ter o título `transfer_queued` e traz um `queueToken` assinado e a sua posição: consulte `GET /transfers/waiting-room` com o cabeçalho `Queue-Token` e, quando for liberado, envie o mesmo pedido com a mesma `Idempotency-Key` e esse cabeçalho. Um token falsificado ou emprestado recebe 403 `queue_token_invalid`, e um vencido recebe 410 `queue_token_expired`. A fila pode morar num processo só ou no Redis, e no Redis todas as réplicas dividem a mesma fila, então você consulta e envia por qualquer réplica com o mesmo token. Se o Redis não responder, essa consulta recebe 503 `service_saturated` com `Retry-After`, e uma transferência nova volta ao teto simples. Iniciar uma transferência também consome a cota de escrita do tenant, e quando ela acaba a resposta é 429 `tenant_quota_exceeded`, sem criar saga nenhuma.

## Escopo e limites

O executor de sagas foi medido uma única vez, numa máquina só, e as notas dessa execução deixam claro que o resultado não é uma afirmação de capacidade. Para efeito de comparação, o Checkout usa coreografia, e não este executor. As mesas de câmbio são simulações com uma tabela fixa de taxas, não uma fonte de mercado, e nenhuma transferência usa a cotação por enquanto.
