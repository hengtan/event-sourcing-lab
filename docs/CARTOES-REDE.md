# Rede de cartão: autorização, compensação e liquidação

Aqui você vê como o lab recebe as mensagens de uma rede de cartão e o que o Ledger faz com cada uma. Numa compra de cartão de verdade, o dinheiro não anda numa mensagem só: a rede manda quatro, em momentos diferentes e sem garantia de ordem, e o valor final pode ser diferente do autorizado (gorjeta, combustível, hotel). Por isso o lab trata cada uma como uma mensagem separada.

| Mensagem | O que a rede quer dizer | O que o Ledger faz |
|---|---|---|
| `NetworkAuthorization` | "reserve este valor neste cartão" | `AuthorizeCardCommand`: reserva o saldo numa conta de retenção |
| `NetworkClearing` | "o valor final é este" | `CaptureCardCommand`: converte a reserva e acerta a diferença |
| `NetworkSettlementBatch` | "o dinheiro foi liquidado, estas são as linhas" | `SettleCardCommand` por linha, conferindo o total do lote |
| `NetworkReversal` | "cancele a reserva" | `ReverseCardCommand`, só se o pagamento ainda estiver apenas autorizado |

## Quando o valor compensado difere do autorizado

- Se o valor é menor, a diferença volta para a carteira do cliente.
- Se é maior em até 20%, a diferença sai da carteira até onde ela cobrir. O que a carteira não cobre fica numa conta `receivable` (a receber), a única conta do razão que pode ficar negativa por esse motivo, e o lançamento continua somando zero.
- Se é maior que 20%, nenhum dinheiro se move. O caso vai para a fila de operações com o tipo `card.clearing_over_tolerance`, e a autorização continua de pé.

## Como a ordem e a repetição são tratadas

- A identidade do pagamento, o `PaymentId`, é um hash determinístico de `tenant|networkRef`. Assim, a mesma referência da rede sempre cai no mesmo agregado, sem precisar de tabela de correlação.
- A duplicata é decidida pelo estado do agregado: autorização repetida, compensação repetida e linha de liquidação repetida devolvem `Duplicate` e não mudam nada.
- Uma compensação que chega antes da autorização fica estacionada e abre um item `card.orphan_clearing`. Quando a autorização chega, a compensação é aplicada e o item fecha sozinho, mas, se a autorização nunca chega, o item continua na fila.
- Um estorno que chega depois da captura é ignorado, porque a captura venceu.
- Compensação em moeda diferente, segunda compensação com outro valor e compensação depois do estorno viram itens de operações (`card.conflicting_clearing`, `card.clearing_after_reversal`), sem tocar no dinheiro.
- Uma liquidação que não bate com o razão, ou um lote cujo total não fecha com as linhas, vira `card.settlement_mismatch` e `card.settlement_batch_total`.
- Um cartão desconhecido tem a autorização recusada, como a rede real faria.

## O que os testes provam

- São 13 cenários, um por teste, cobrindo cada linha das seções acima.
- Um teste com semente (5 sementes, 60 compras, 6 clientes) embaralha todas as mensagens, duplica 30% delas e confere, no fim, que o razão fecha e que nenhuma carteira ficou negativa.
- No teste de mutação, trocar o valor lançado na conta a receber derruba o teste correspondente. A mutação foi feita e revertida.

## O que não está provado

- Não há entrada por HTTP nem por fila. O processador é chamado em código, e ligá-lo a um endpoint ou a um consumidor é trabalho à parte.
- O diretório de cartões fica em memória, e as compensações estacionadas também, então um reinício perde as que esperavam a autorização. O item de operações permanece, mas a mensagem não.
- Cada autorização tem uma captura só, ou seja, não existe compensação parcial em várias parcelas.
- A rede é simulada. Os formatos de mensagem são neutros, não ISO 8583 nem os de uma bandeira, e prazos reais de liquidação, chargeback e disputa não existem.
