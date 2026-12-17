# Falha fechada: resposta incerta nunca vira sucesso

Aqui você vê, ponto por ponto, o que o lab faz quando um banco, um provedor ou a rede responde algo que não dá para ler como resultado definitivo, e como a soma de dinheiro no razão se protege contra estouro de 64 bits. A regra é uma só: resposta incerta deixa o dinheiro onde estava, abre um item na fila de operações e conta numa métrica. Ela nunca liquida, nunca devolve e nunca some em silêncio.

Versão em inglês: [en/FAIL-CLOSED.md](en/FAIL-CLOSED.md).

## A regra e por que ela existe

Um timeout depois do envio, um corpo que não é JSON ou um status que o código não conhece têm uma coisa em comum: o dinheiro pode ter saído ou não. Tratar isso como sucesso paga duas vezes quando o cliente tenta de novo; tratar como falha devolve um dinheiro que talvez já tenha ido. Por isso o lab separa três respostas e não mistura nenhuma delas:

- Recusa definitiva (um 4xx do banco, um cartão recusado): o pagamento falha e o dinheiro volta.
- Indisponível (sem conexão, timeout, 5xx, 408, 429): o pedido pode ter sido processado, então ele fica pendente e só pode ser repetido com a mesma referência.
- Resultado desconhecido (o provedor respondeu, mas não com algo confiável): o dinheiro fica retido e uma pessoa decide.

A visibilidade reaproveita o que já existia. No razão, o item vai para a mesma fila de operações da conciliação (`OpsService.DetectAsync`, com dono, prazo e histórico), e fecha sozinho quando chega o resultado definitivo. Na transferência entre contas, a incerteza vira exceção, a saga repete com a mesma referência e, quando as tentativas acabam, para em `NeedsAttention`. A métrica nova é `lab.external.outcome_unknown`, com as etiquetas `source` (bank, bank_webhook, bank_statement, card_network, stripe, stripe_webhook, plaid, verification_webhook, accounts) e `reason` (unavailable, unreadable_body, unknown_status, mismatched_body, unexpected_http, unknown_event, unapplied).

## Os pontos auditados

| Ponto | Arquivo | Antes | Agora | Teste |
|---|---|---|---|---|
| Envio do payout com timeout depois do envio | `Lab.Ledger.Application/PayoutHandlers.cs` | Payout ficava pedido e o dinheiro retido, mas nada aparecia para operação | Continua pedido e retido, abre `bank.outcome_unknown` e conta na métrica; o item fecha sozinho quando o banco responde | `FailClosedPayoutTests` |
| Corpo 2xx ilegível ou vazio do banco | `Lab.Ledger.Infrastructure/BankHttp.cs`, `HttpBankingProvider.cs`, `PaymentsV2BankingProvider.cs` | `JsonException` ou `NullReferenceException` estourava como erro 500 | `BankOutcomeUnknownException`; o payout responde `payout.bank_outcome_unknown` e abre item | `FailClosedBankAdapterTests`, `FailClosedPayoutTests` |
| Status de transferência desconhecido | `PayoutHandlers.cs`, `PaymentsV2BankingProvider.cs` | No protocolo v1, um número fora do enum passava e o payout ficava como enviado sem ninguém saber; no v2 virava indisponível | Resultado desconhecido, payout continua pedido, item aberto | `FailClosedPayoutTests`, `FailClosedBankAdapterTests` |
| 2xx com transferência de outra referência, valor ou moeda | `PayoutHandlers.cs` | O payout era marcado como enviado, ou liquidado, com o que o banco dissesse | Resultado desconhecido, nada liquida, item aberto | `FailClosedPayoutTests` |
| Status HTTP 1xx ou 3xx do banco | `BankHttp.cs` | Era lido como recusa e devolvia o dinheiro | Resultado desconhecido | `FailClosedBankAdapterTests` |
| 4xx com corpo ilegível | `HttpBankingProvider.cs` | `JsonException` no lugar da recusa | Continua recusa, com o código `bank.http_4xx` | `FailClosedBankAdapterTests` |
| Extrato do banco sem corpo | `HttpBankingProvider.cs`, `PaymentsV2BankingProvider.cs`, `ReconciliationService.cs` | Virava extrato vazio, e a conciliação fechava divergências reais como resolvidas | Resultado desconhecido, nada é comparado nem fechado, abre item `statement:{moeda}` e o endpoint responde 502 | `FailClosedReconciliationTests`, `FailClosedBankAdapterTests` |
| Webhook assinado de tipo desconhecido | `PayoutHandlers.cs` | Respondia sucesso e o evento sumia | Nada se move, abre `bank.event_unapplied` | `FailClosedPayoutTests` |
| Webhook com outro valor, que contradiz o livro ou do banco errado | `PayoutHandlers.cs` | Respondia 200 com `applied=false` e só a conciliação de liquidados poderia pegar | Mesma resposta ao banco, mais o item `bank.event_unapplied` | `FailClosedPayoutTests` |
| Estorno de cartão que chega antes da autorização | `CardNetworkProcessor.cs` | Ignorado; quando a autorização chegava, o dinheiro ficava retido para sempre | Fica estacionado com o item `card.orphan_reversal` e é aplicado quando a autorização chega | `FailClosedCardNetworkTests` |
| Captura, liquidação ou estorno de cartão que o razão recusa | `CardNetworkProcessor.cs` | Devolvia `Flagged` ou `Ignored` sem item | Abre `card.unapplied` | `A_network_capture_refused_by_the_book_after_passing_every_check_opens_card_unapplied` em `LedgerFaultPointTests` |
| Stripe: status de intent desconhecido | `Lab.Providers/Payments/StripePaymentProcessor.cs` | Qualquer status desconhecido virava `Failed`, inclusive `processing` | `processing` vira `Processing`; o resto desconhecido vira `ProviderOutcomeUnknownException` | `StripeFailClosedTests` |
| Stripe: corpo ilegível, sem id, sem valor ou com outro valor | `StripePaymentProcessor.cs` | Valor ausente assumia o valor pedido; id ausente estourava | Resultado desconhecido | `StripeFailClosedTests` |
| Stripe e Plaid: timeout depois do envio | `StripePaymentProcessor.cs`, `PlaidAggregator.cs` | `TaskCanceledException` crua | `ProviderUnavailableException`, para repetir com a mesma referência | `StripeFailClosedTests`, `PlaidFailClosedTests` |
| Plaid: saldo atual ausente ou campo ilegível | `Lab.Providers/Aggregation/PlaidAggregator.cs` | Saldo ausente virava zero; campo faltando estourava | Resultado desconhecido | `PlaidFailClosedTests` |
| Webhook de pagamento com campo ilegível ou tipo desconhecido | `Lab.Providers/Payments/PaymentPort.cs` | Valor que não era número estourava; tipo desconhecido não contava em lugar nenhum | `webhook.malformed`; tipo desconhecido continua `webhook.unsupported_type` e agora conta na métrica | `WebhookFailClosedTests` |
| Webhook de verificação com status numérico ou desconhecido | `Lab.Providers/Verification/VerificationPort.cs` | Um número fora do enum passava e a máquina de estados ignorava | `webhook.malformed` | `WebhookFailClosedTests` |
| Transferência: Accounts ainda processando a mesma chave | `Lab.Transfers.Host/HttpAccountsGateway.cs` | `idempotency.in_progress` virava recusa e a saga estornava um crédito que ainda podia cair | Exceção, a saga repete com a mesma referência | `AccountsGatewayFailClosedTests` |
| Transferência: timeout depois do envio ou status 1xx/3xx | `HttpAccountsGateway.cs` | Timeout escapava da repetição da saga; 3xx virava recusa | Exceção, repetição e, no fim, `NeedsAttention` | `AccountsGatewayFailClosedTests` |
| Evento antigo do Accounts com valor em `decimal` sem conversão exata para unidade menor | `Lab.Accounts.Domain/Upcasters.cs`, `Lab.EventSourcing/Upcasting.cs` | O evento não era convertido: o `decimal` com fração de centavo era lido e somado ao saldo | `EventUpcastException` na leitura; o agregado não carrega e a projeção para no evento sem pular, até alguém compensar ([VERSIONAMENTO-DE-EVENTOS.md](VERSIONAMENTO-DE-EVENTOS.md)) | `MinorUnitsUpcasterTests`, `MinorUnitsUpcastingTests` |
| Append ao EventStoreDB que estoura o prazo depois de enviado | `Lab.EventSourcing.EventStoreDb/EventStoreDbEventStore.cs`, `Lab.EventSourcing/AggregateExecutor.cs`, `Lab.Web/StoreOutcomeUnknown.cs` | O `RpcException` cru virava 500 mesmo com o evento gravado, e a cópia gêmea com a mesma chave levava 409 `idempotency.in_progress` | `AppendOutcomeUnknownException` para `DeadlineExceeded`, `Unavailable`, `Cancelled` sem cancelamento do chamador e `Internal` de ping de keepalive sem resposta ou de conexão caída; os comandos com chave recarregam e decidem de novo dentro de um orçamento próprio (2 decisões, espera de 100 a 1.000 ms, teto de 8 s contado do primeiro resultado desconhecido), nunca respondem 409 depois de um resultado desconhecido, e o que ainda escapa responde 503 `store.outcome_unknown` com `Retry-After`, para repetir com a mesma chave ([CONTA-QUENTE.md](CONTA-QUENTE.md)) | `AppendOutcomeUnknownTests`, `StoreFaultsTests`, `StoreOutcomeUnknownHttpTests` |
| Leitura do EventStoreDB que fica sem resposta | `Lab.EventSourcing.EventStoreDb/EventStoreDbEventStore.cs`, `EventStoreDbSnapshotStore.cs`, `Lab.Web/StoreOutcomeUnknown.cs` | O `RpcException` cru virava 500 | `StoreUnavailableException`, respondida como 503 `store.unavailable` com `Retry-After` e um detalhe que não fala de escrita; depois de um append de resultado desconhecido na mesma execução, vira o 503 `store.outcome_unknown` da escrita | `StoreFaultsTests`, `AppendOutcomeUnknownTests`, `StoreOutcomeUnknownHttpTests` |

## Soma de dinheiro sem estouro

Os projetos `Lab.Ledger.Domain`, `Lab.Ledger.Application`, `Lab.Ledger.Infrastructure` e `Lab.Providers` compilam com `CheckForOverflowUnderflow`, ou seja, toda conta de inteiro neles lança `OverflowException` em vez de dar a volta. O `Money` já fazia isso com `checked`.

O ponto que importa é o lançamento. `JournalRules.Apply` calcula o saldo de cada conta tocada em `Int128`, antes de gravar qualquer coisa, e recusa o lançamento inteiro com `ledger.amount_overflow` quando um saldo não cabe num `long`. O `InMemoryJournalStore` e o `PostgresJournalStore` usam esse cálculo, e o Postgres grava o saldo calculado sob o mesmo `FOR UPDATE` que já protegia o cheque especial. A cópia entre células recusa a cópia inteira se o Postgres acusar estouro. O balancete e o checksum da célula somam em `Int128`, porque saldos que cabem num `long` podem ter somas parciais que não cabem.

Os testes estão em `tests/Unit/Lab.Ledger.Tests/OverflowTests.cs`: um lançamento que estouraria uma carteira é recusado e nem o saldo nem o lançamento mudam, um lançamento balanceado cujas próprias linhas estouram uma conta é recusado, e três testes de propriedade com sementes fixas comparam com aritmética exata em `Int128` (400 lançamentos aleatórios perto de `long.MaxValue` contra o store, mil aplicações de `JournalRules.Apply` e duas mil somas e subtrações de `Money`). O mesmo caso de estouro roda contra o Postgres em `PostgresJournalTests`.

## O que não está provado

- Stripe, Plaid e o webhook de verificação não estão ligados a nenhum serviço. Para eles, a falha fechada termina na exceção e na métrica: não existe item na fila de operações porque não existe quem consuma essas portas.
- Um webhook de banco com referência que não é de nenhum payout conta na métrica, mas não abre item, já que não dá para saber o tenant. Se ele for de uma transferência liquidada, a conciliação o encontra como `UnknownAtLedger`.
- O estorno órfão fica num estacionamento em memória, o mesmo que já guardava a liquidação que chega antes da autorização; num reinício do processo, o estorno estacionado se perde e só o item na fila fica.
- A captura recusada pelo razão depois de passar pelas checagens anteriores abre `card.unapplied`, e isso é provado contra EventStoreDB e Postgres reais (veja a tabela). A liquidação recusada e o estorno recusado seguem o mesmo caminho no código, mas nenhum teste os força.
- Os testes do protocolo HTTP usam respostas montadas na mão, não um banco real nem o FakeBank com caos. A suíte `BankChaosTests` continua passando, mas não foi estendida para corpos ilegíveis.
- A recusa da cópia entre células por estouro está escrita, mas não tem teste.
- Não foi revisada toda aritmética fora do razão e dos provedores. O Accounts usa `decimal`, que lança em estouro por natureza.
