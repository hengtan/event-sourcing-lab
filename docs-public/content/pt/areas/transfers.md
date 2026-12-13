---
title: Transferências
lead: Dinheiro entre duas contas, executado por uma saga orquestrada que sabe se corrigir.
sources:
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs-site/openapi-examples/transfers.json
  - src/Services/Transfers
---
## Fundamentos

Uma transferência é aceita com 202 e termina depois. Um executor de saga debita a origem, credita o destino e avisa. O estado é salvo no Postgres depois de cada passo, então um reinício continua de onde parou.

Cada chamada a Contas usa uma chave composta pelo id da saga e pelo passo, então repetir um passo não move o dinheiro duas vezes.

## Guia de implementação

Inicie uma transferência e leia-a até o status ficar final. A resposta traz um id de correlação que acompanha a saga entre os serviços.

@example transfers startTransfer

@operations

## Eventos

O histórico da saga lista cada passo com o seu resultado. Quando o crédito falha, a saga acrescenta a compensação: um estorno para a conta de origem. O extrato da origem mostra então a transferência e o estorno.

## Erros e solução de problemas

Uma recusa de negócio de Contas (422 ou 404) vira falha do passo e inicia a compensação. Um erro de infraestrutura (5xx) é repetido. Os códigos `transfer.invalid`, `transfer.forbidden` e `transfer.not_found` vêm da própria API de Transferências.

Um teto de transferências em andamento protege o executor: acima de 5.000 no total ou 2.000 por tenant (os padrões), uma transferência nova responde 503 `service_saturated` com `Retry-After`. Uma chave já aceita nunca recebe esse 503. Iniciar uma transferência também gasta da cota de escrita do tenant; quando ela acaba, a resposta é 429 `tenant_quota_exceeded` e nenhuma saga é criada.

## Escopo e limites

O executor de sagas foi medido uma vez, numa máquina, e as notas dessa execução dizem que não é uma afirmação de capacidade. O Checkout usa coreografia para comparação, não este executor.
