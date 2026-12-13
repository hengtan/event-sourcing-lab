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

Um job de conciliação compara os livros com os extratos do banco, e o balancete soma zero. Depósitos a prazo e pagamentos de cartão são máquinas de estado sobre os mesmos lançamentos.

## Guia de implementação

Toda partida precisa de uma `reference`, e a referência é a chave de idempotência do movimento de dinheiro. Um saque segue `Requested`, `Submitted` e depois `Settled` ou `Failed`. Pedir um saque segura o dinheiro primeiro e só então fala com o banco.

@operations

## Eventos

O razão publica seus eventos no Kafka ou no Service Bus simulado, atrás do mesmo contrato. Os webhooks do banco voltam assinados e são aplicados uma única vez, mesmo quando chegam duas vezes ou fora de ordem.

## Erros e solução de problemas

As recusas usam códigos como `ledger.unbalanced`, `ledger.reference_required`, `ledger.reference_reused`, `ledger.insufficient_funds`, `ledger.invalid_currency` (um código fora da tabela ISO 4217, cujo expoente não se conhece) e `payout.amount_mismatch`. Um webhook que contradiz um estado final não move dinheiro e fica para a conciliação.

## Escopo e limites

O razão guarda as chaves de idempotência em memória, então um reinício perde a marca de repetição, embora a referência continue protegendo o dinheiro. Um saque preso em `Requested` espera uma chamada `advance` ou a conciliação. Volumes de produção não estão provados.
