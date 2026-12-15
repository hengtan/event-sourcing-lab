# Razão em partidas dobradas

> Existem dois razões no repositório, e eles não competem. Este documento descreve o razão *derivado*, uma projeção dos eventos das contas (`accounts-journal`, no Mongo) que pode ser apagada e reconstruída pelo replay. Ele vem da fase 10, anterior ao serviço de razão. A fonte da verdade do dinheiro é o serviço `Lab.Ledger` em Postgres, descrito em [LEDGER.md](LEDGER.md) (fase 14), cujas tabelas recusam UPDATE e DELETE e cujo gatilho recusa lançamento que não soma zero. Por isso, quando os dois divergirem, vale o `LEDGER.md`. A versão em inglês dos dois está em [en/LEDGER.md](en/LEDGER.md).
>
> Última verificação: a auditoria de 11 de dezembro de 2026 confirmou o `Lab.Ledger` no código, mas este texto da projeção não foi reconferido linha a linha nessa data.

Os valores desta projeção estão em `decimal` de unidade maior, derivados de forma exata da unidade menor que os eventos de conta guardam ([VERSIONAMENTO-DE-EVENTOS.md](VERSIONAMENTO-DE-EVENTOS.md)). Desde a decisão registrada em [DINHEIRO.md](DINHEIRO.md), só entra num evento novo um valor exato na moeda da conta, e uma transferência entre moedas diferentes é recusada antes do débito.

Cada evento de conta que move dinheiro vira um lançamento balanceado, ou seja, a soma dos débitos é igual à soma dos créditos. A projeção `accounts-journal` grava esses lançamentos no Mongo e, como as outras projeções, pode ser apagada e reconstruída pelo replay.

## Plano de contas

| Código | Conta | Natureza | Movimento |
|---|---|---|---|
| 1010 | Caixa e liquidação | ativo | depósito entra, saque sai |
| 2010 | Depósitos de clientes | passivo | o saldo de cada cliente, uma linha por conta |
| 2020 | Rede do cartão a pagar | passivo | compra no cartão |
| 2040 | Compensação de transferências | passivo | dinheiro entre o débito e o crédito de uma transferência |

## Lançamentos

| Evento | Débito | Crédito |
|---|---|---|
| Depósito | 1010 Caixa | 2010 cliente |
| Depósito por transferência (`:credit`, `:refund`) | 2040 Compensação | 2010 cliente |
| Saque | 2010 cliente | 1010 Caixa |
| Compra no cartão | 2010 cliente | 2020 Rede do cartão |
| Transferência enviada | 2010 cliente | 2040 Compensação |

## Conciliação

O `GET /admin/reconciliation` (com `X-Admin-Key`) prova duas coisas independentes:

1. No balancete, o total de débitos é igual ao total de créditos.
2. No saldo por cliente, o que o razão diz que cada cliente tem é igual ao saldo do agregado.

Uma conta cuja projeção ainda não alcançou os eventos entra como `lagging`, nunca como divergência. Já o valor `inTransit` é o saldo da conta 2040, isto é, o dinheiro que saiu de uma conta e ainda não entrou na outra. Zero significa que nenhuma transferência está no meio do caminho.

Cada execução soma em `lab.reconciliation.runs{outcome}` e, quando há divergência, também em `lab.reconciliation.divergences`.

Para ver os lançamentos de uma conta, com o nome de cada conta contábil, use `GET /accounts/{id}/journal`.
