---
title: Razão
lead: Um razão em partidas dobradas no Postgres, onde todo lançamento soma zero.
sources:
  - docs/en/LEDGER.md
  - docs/RAZAO.md
  - docs/BANCO-SIMULADO.md
  - src/Services/Ledger
---
## Fundamentos

O dinheiro vive em lançamentos feitos de partidas. Débitos e créditos de cada lançamento são iguais, e as tabelas recusam UPDATE e DELETE. Uma correção é um lançamento novo, nunca uma edição.

Um job de conciliação compara os livros com os extratos do banco, e o balancete soma zero. Depósitos a prazo, pagamentos de cartão e reservas de fundos são máquinas de estado sobre os mesmos lançamentos.

## Guia de implementação

Toda partida precisa de uma `reference`, e a referência é a chave de idempotência do movimento de dinheiro. Um saque segue `Requested`, `Submitted` e depois `Settled` ou `Failed`. Pedir um saque segura o dinheiro primeiro e só então fala com o banco.

O razão só roda para um tenant que o catálogo de tenants conhece e mantém ligado. Toda rota confere o tenant do token antes de rodar, e financiar carteira, abrir depósito, autorizar cartão e pedir saque conferem também se a moeda é uma em que o tenant pode lançar. Um tenant nunca lê carteira, extrato, depósito, pagamento de cartão, saque nem balancete de outro.

Uma reserva de fundos separa dinheiro da carteira até um prazo, como uma autorização de cartão. O saldo da carteira é o saldo disponível e a conta `hold` é o que está reservado, então uma reserva nunca deixa o disponível abaixo de zero. Ela pode ser capturada toda ou em parte antes do prazo, com o resto voltando à carteira, ou liberada. Depois do prazo um worker devolve o dinheiro: a hora de vencimento é uma linha no Postgres gravada antes de qualquer dinheiro se mover, lida por toda réplica depois de todo reinício, nunca um timer em memória nem um TTL do Redis. Capturar, liberar e expirar lançam numa referência de fechamento só, então quando dois correm exatamente um move o dinheiro.

Os lançamentos podem ser divididos em células. Cada célula é um banco ou schema Postgres próprio, com pool e bulkhead de escrita próprios, e o catálogo de tenants põe cada tenant numa delas, `shared` por padrão. Quando uma célula trava, as escritas dela ocupam só as vagas dela e as seguintes recebem 503 `ledger.cell_saturated` na hora, enquanto os tenants das outras células continuam escrevendo. O comando `cells move TENANT CELULA` do binário do Ledger muda um tenant de célula: congela as escritas dele, copia os lançamentos e só vira a alocação quando as duas células dão o mesmo checksum, as mesmas somas por conta e moeda e balancete zero. A latência e os erros dos lançamentos saem por célula.

@operations

## Eventos

O razão publica seus eventos no Kafka ou no Service Bus simulado, atrás do mesmo contrato. Os webhooks do banco voltam assinados e são aplicados uma única vez, mesmo quando chegam duas vezes ou fora de ordem.

## Erros e solução de problemas

As recusas usam códigos como `ledger.unbalanced`, `ledger.reference_required`, `ledger.reference_reused`, `ledger.insufficient_funds`, `ledger.invalid_currency` (um código fora da tabela ISO 4217, cujo expoente não se conhece) e `payout.amount_mismatch`. Uma captura na hora do prazo ou depois é 422 `fund_hold.expired`, mesmo antes de o worker rodar, e uma reserva que outra requisição fechou antes é 409 `fund_hold.already_closed` ou `fund_hold.wrong_state`. Token de tenant desconhecido recebe 403 `tenant.unknown`, tenant desligado 403 `tenant.disabled`, e moeda fora da lista do tenant 422 `tenant.currency_not_allowed`, sempre em problem+json. Escrita de tenant que está mudando de célula recebe 503 `ledger.tenant_migrating` com `Retry-After`; nada foi lançado, então repetir a mesma `Idempotency-Key` é seguro. Uma célula mal configurada, ou um tenant alocado numa célula que não existe, impede o serviço de subir. Um webhook que contradiz um estado final não move dinheiro e fica para a conciliação.

## Escopo e limites

O razão guarda as chaves de idempotência em memória, então um reinício perde a marca de repetição, embora a referência continue protegendo o dinheiro. Um saque preso em `Requested` espera uma chamada `advance` ou a conciliação. O limite por operação e a exigência de KYC do catálogo ainda não são aplicados pelo razão. As células cobrem só os lançamentos, foram testadas como bancos de um mesmo servidor Postgres e não estão ligadas na demo; uma mudança de célula congela o tenant durante a cópia inteira e não foi medida com um tenant grande. A expiração das reservas foi testada com duas instâncias num mesmo processo contra EventStoreDB e Postgres reais, não com réplicas em máquinas diferentes, relógios atrasados nem carga. Uma corrida entre capturar e estornar o mesmo pagamento de cartão pode liberar outra reserva do mesmo cliente; as reservas de fundos evitam isso com uma referência de fechamento só, o cartão ainda não. Volumes de produção não estão provados.
