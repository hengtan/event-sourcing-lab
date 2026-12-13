# Razão em partidas dobradas

> **Qual razão é este?** Existem dois e eles não competem. **Este documento** descreve o razão *derivado*: uma projeção dos eventos das contas (`accounts-journal`, no Mongo), que pode ser apagada e reconstruída pelo replay. Ele vem da fase 10, anterior ao serviço de razão. **A fonte da verdade do dinheiro** é o serviço `Lab.Ledger` em Postgres, descrito em [LEDGER.md](LEDGER.md) (fase 14), cujas tabelas recusam UPDATE e DELETE e cujo gatilho recusa lançamento que não soma zero. Quando os dois divergirem, vale o `LEDGER.md`. Versão em inglês dos dois: [en/LEDGER.md](en/LEDGER.md).
>
> Última verificação: a auditoria de 11 de dezembro de 2026 confirmou o `Lab.Ledger` no código. Este texto de projeção não foi reconferido linha a linha nessa data.

Os valores desta projeção estão em `decimal` de unidade maior, como nos eventos de conta. Desde a decisão em [DINHEIRO.md](DINHEIRO.md), só entra num evento novo um valor exato da moeda da conta, e uma transferência entre moedas diferentes é recusada antes do débito.

Cada evento de conta que move dinheiro vira um lançamento balanceado: a soma dos débitos é igual à soma dos créditos. A projeção `accounts-journal` grava esses lançamentos no Mongo, e como as outras projeções ela pode ser apagada e reconstruída pelo replay.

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

`GET /admin/reconciliation` (com `X-Admin-Key`) prova duas coisas independentes:

1. **Balancete:** o total de débitos é igual ao total de créditos.
2. **Saldo por cliente:** o que o razão diz que cada cliente tem é igual ao saldo do agregado.

Uma conta cuja projeção ainda não alcançou os eventos é contada como `lagging`, nunca como divergência. O valor `inTransit` é o saldo da conta 2040: dinheiro que saiu de uma conta e ainda não entrou na outra. Zero significa que nenhuma transferência está no meio do caminho.

Cada execução soma em `lab.reconciliation.runs{outcome}` e, quando há divergência, em `lab.reconciliation.divergences`.

`GET /accounts/{id}/journal` devolve os lançamentos de uma conta, com o nome de cada conta contábil.
