# Rede de cartão: autorização, compensação e liquidação

Numa compra de cartão de verdade, o dinheiro não anda numa mensagem só. A rede manda quatro, em momentos diferentes e sem garantia de ordem, e o valor final pode ser diferente do que foi autorizado (gorjeta, combustível, hotel). O lab trata cada uma como uma mensagem separada.

| Mensagem | O que a rede quer dizer | O que o Ledger faz |
|---|---|---|
| `NetworkAuthorization` | "reserve este valor neste cartão" | `AuthorizeCardCommand`: reserva o saldo numa conta de retenção |
| `NetworkClearing` | "o valor final é este" | `CaptureCardCommand`: converte a reserva e acerta a diferença |
| `NetworkSettlementBatch` | "o dinheiro foi liquidado, estas são as linhas" | `SettleCardCommand` por linha, e confere o total do lote |
| `NetworkReversal` | "cancele a reserva" | `ReverseCardCommand`, só se ainda estiver só autorizada |

## Quando o valor compensado difere do autorizado

- **Menor:** a diferença volta para a carteira do cliente.
- **Maior, até 20%:** a diferença sai da carteira, até onde ela cobrir. O que a carteira não cobre fica numa conta `receivable` (a receber), que é a única conta do razão que pode ficar negativa por esse motivo. O lançamento continua somando zero.
- **Maior que 20%:** não move dinheiro. Vai para a fila de operações com o tipo `card.clearing_over_tolerance`, e a autorização continua de pé.

## Como a ordem e a repetição são tratadas

- **Identidade:** o `PaymentId` é um hash determinístico de `tenant|networkRef`. A mesma referência da rede sempre cai no mesmo agregado, sem tabela de correlação.
- **Duplicata:** decidida pelo estado do agregado. Autorização repetida, compensação repetida e linha de liquidação repetida devolvem `Duplicate` e não mudam nada.
- **Compensação antes da autorização:** fica estacionada e abre um item `card.orphan_clearing`. Quando a autorização chega, a compensação é aplicada e o item fecha sozinho. Se a autorização nunca chega, o item continua na fila.
- **Estorno depois da captura:** ignorado. A captura venceu.
- **Compensação em moeda diferente, segunda compensação com outro valor, compensação depois do estorno:** viram itens de operações (`card.conflicting_clearing`, `card.clearing_after_reversal`), sem tocar no dinheiro.
- **Liquidação que não bate com o razão, ou lote cujo total não fecha com as linhas:** `card.settlement_mismatch` e `card.settlement_batch_total`.
- **Cartão desconhecido:** a autorização é recusada, como a rede real faria.

## O que os testes provam

- 13 cenários, um por teste, cobrindo cada linha das seções acima.
- Um teste com semente (5 sementes, 60 compras, 6 clientes) embaralha todas as mensagens, duplica 30% delas e confere, no fim, que o razão fecha e que nenhuma carteira ficou negativa.
- Mutação: trocar o valor lançado na conta a receber derruba o teste correspondente. Foi feito e revertido.

## O que não está provado

- **Não há entrada por HTTP nem por fila.** O processador é chamado em código. Ligar a um endpoint ou a um consumidor é trabalho à parte.
- **O diretório de cartões é em memória**, e as compensações estacionadas também: um reinício perde as que esperavam a autorização. O item de operações permanece, mas a mensagem não.
- **Uma captura por autorização.** Não há compensação parcial em várias parcelas.
- **A rede é simulada.** Os formatos de mensagem são neutros, não ISO 8583 nem os de uma bandeira. Prazos reais de liquidação, chargeback e disputa não existem.
