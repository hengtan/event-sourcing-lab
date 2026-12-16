# Razão, depósito a prazo e cartão (Fase 14)

> Este é o razão que **vale**: o serviço `Lab.Ledger` em Postgres, a fonte da verdade do dinheiro. O [RAZAO.md](RAZAO.md) descreve o razão derivado que veio antes (a projeção `accounts-journal` no Mongo), por isso, na dúvida, siga este documento. Versão em inglês: [en/LEDGER.md](en/LEDGER.md).
>
> Última verificação contra o código: 13 de dezembro de 2026. Os testes de Postgres são pulados quando a infraestrutura não está de pé.

Aqui você entende como o `Lab.Ledger` guarda o dinheiro, que garantias ele dá e como cada uma é provada. A ideia central é simples: o saldo de uma pessoa nunca é um campo que alguém atualiza, e sim a soma dos lançamentos que tocam a conta dela.

## Modelo

- **Valores em unidade menor** (`long`: pence, cents, centavos), sem `decimal` e sem arredondamento escondido. A moeda precisa estar na tabela ISO 4217 de `Lab.SharedKernel.Currency`, que fornece o expoente, e as contas com pontos-base passam por `Money.ApplyBasisPoints`, que não transborda. Os detalhes estão em [DINHEIRO.md](DINHEIRO.md).
- **Lançamento (journal)** é um grupo de linhas assinadas que soma zero: valor positivo aumenta a conta e negativo diminui.
- **Conta** tem o nome `tenant:tipo:dono:moeda`. Como o tenant e a moeda fazem parte do nome, um banco nunca toca a conta de outro, e uma linha na moeda errada é recusada antes de gravar.
- **Tipos** de conta: `wallet`, `hold` (reserva do cartão, do saque e de fundos), `deposit` (principal travado), `merchant`, `reward` (quem paga a recompensa) e `clearing` (contrapartida do banco). As quatro primeiras nunca ficam negativas.
- **Referência única por tenant**: postar a mesma referência com as mesmas linhas é um no-op (`Duplicate`), enquanto postar com linhas diferentes é conflito (`ledger.reference_reused`). É isso que torna qualquer retry seguro.

## Quem garante o quê

| Garantia | Onde mora | Como se prova |
|---|---|---|
| Lançamento soma zero | Domínio (`Journal.Create`) e gatilho deferido no Postgres | teste unitário e um teste que contorna o serviço e tenta commitar uma linha solta |
| Livro só cresce | Gatilho `BEFORE UPDATE OR DELETE` nas duas tabelas | teste que tenta `UPDATE` e `DELETE` direto no banco |
| Saldo nunca negativo | Verificação ao postar e `CHECK` na tabela de saldos | 20 gastos concorrentes de 30 sobre 100 deixam passar exatamente 3, no Postgres real |
| Saldo = soma dos lançamentos | `BalancesFromPostingsAsync` | teste que compara o saldo guardado com o recalculado |
| Retry não duplica | Referência determinística por passo | repetir `open`, `authorize`, `fund` e as transições não move dinheiro duas vezes |
| Nenhuma escrita concorrente se perde | `SELECT ... FOR UPDATE` nas linhas de saldo, em ordem fixa de conta, sob Read Committed | 60 créditos simultâneos na mesma carteira somam exatamente 60, e 60 transferências em sentidos opostos terminam sem deadlock ([NIVEIS-DE-ISOLAMENTO.md](NIVEIS-DE-ISOLAMENTO.md)) |

## Depósito a prazo (o produto)

O depósito segue o ciclo `Opened → Funded → Active → (Matured) → Redeemed`, ou termina em `Cancelled`.

1. Abrir trava o principal: `wallet −P`, `deposit +P`.
2. Ativar paga a recompensa **à vista**, financiada pelo comerciante: `reward −R`, `wallet +R`, com `R = P × pontos-base / 10.000`.
3. No resgate no vencimento, o principal volta e a recompensa fica com o cliente.
4. No resgate **antecipado**, o principal volta descontada a recompensa, que retorna ao comerciante.
5. Se não há saldo para travar o principal, o depósito é cancelado e nada se move. Repetir a abertura com a mesma chave responde 422 `deposit.cancelled`, e outra tentativa precisa de chave nova.

## Cartão

O pagamento com cartão segue `Authorized → Captured → Settled`, com `Reversed` para o cancelamento antes da captura e `Refunded` para a devolução depois dela.

- Autorizar reserva o valor (`wallet → hold`) sem gastar.
- Capturar leva ao comerciante só o valor capturado e devolve a sobra ao cliente, o que permite captura parcial.
- Liquidar transfere o saldo do comerciante para o `clearing` do banco.
- Capturar, liquidar e estornar depois da captura cabem ao banco ou à rede de cartão (papel `service`, `operator` ou `admin`). O cliente só autoriza e cancela a própria reserva.

Captura e estorno fecham a autorização e, por isso, postam na mesma referência, `card:{id}:close`, do mesmo jeito que a reserva de fundos. A unicidade `(tenant, referência)` do livro aceita o primeiro fechamento e recusa o outro com `ledger.reference_reused`, então só um deles move dinheiro, mesmo quando outra autorização do mesmo cliente mantém a conta `hold` acima de zero e o `CHECK` de saldo não teria como barrar o segundo. Antes, cada passo tinha a sua referência (`card:{id}:capture` e `card:{id}:reverse`), os dois lançamentos entravam e o dinheiro da outra autorização ia parar na carteira.

Quem perde no livro responde 409 `card.already_closed`. Antes de responder, ele grava no stream o evento que o livro já diz (captura, se o lançamento tem a linha do comerciante, ou estorno, se não tem), na revisão que leu, já que o vencedor pode ter caído entre o lançamento e o evento. Se isso acontece enquanto o vencedor ainda está a caminho, o append do vencedor perde por concorrência, ele relê, encontra o pagamento fechado exatamente como pediu e responde sucesso, porque o dinheiro dele foi o que se moveu.

Os eventos não mudaram, então os streams já capturados ou estornados continuam fazendo replay como antes. Um pagamento que ficou só com o lançamento na referência antiga, sem evento, é tratado antes de qualquer fechamento novo: o evento é gravado a partir desse lançamento e nada é postado de novo em `card:{id}:close`. Não existe captura parcial em várias etapas no cartão, a captura é uma só e continua limitada por `MaxCapture` (a autorização mais a tolerância da rede).

## Reserva de fundos com expiração

Uma reserva (`FundHold`) separa dinheiro da carteira até um prazo, como a autorização de um hotel ou de uma bomba de combustível: `Active → Captured | Released | Expired`, e cada reserva termina uma vez só.

### Onde mora e por quê

A reserva mora no razão, e não em Accounts, porque o razão já é o dono do saldo disponível: a conta `wallet` é o que o cliente pode gastar e a conta `hold` é o que está reservado. Reservar é o lançamento `wallet −A, hold +A`, ou seja, "disponível = saldo menos reservas ativas" não é uma conta feita na leitura, é o próprio saldo da carteira. Assim, o `CHECK` que impede carteira negativa garante que uma reserva nunca deixa o disponível abaixo de zero. `GET /wallets/{cliente}/{moeda}` devolve `balanceMinor` (disponível) e `heldMinor` (reservado).

Accounts tem `CardPurchaseAuthorized`, que debita direto e não tem reserva. Colocar reservas lá criaria um segundo dono do disponível.

### Lançamentos

| Passo | Referência | Linhas |
|---|---|---|
| Reservar | `fund-hold:{id}:place` | `wallet −A`, `hold +A` |
| Capturar C (C ≤ A) | `fund-hold:{id}:close` | `hold −A`, `merchant +C`, `wallet +(A − C)` |
| Liberar ou expirar | `fund-hold:{id}:close` | `hold −A`, `wallet +A` |

### Um vencedor só

Capturar, liberar e expirar postam na mesma referência de fechamento. A unicidade `(tenant, referência)` do livro aceita a primeira e recusa outras linhas com `ledger.reference_reused`, por isso só um fechamento move dinheiro. Liberar e expirar têm as mesmas linhas, então o segundo vira um `Duplicate`, a revisão esperada do stream decide qual evento fica e o dinheiro volta uma vez de qualquer jeito. Sem essa referência única, como o lançamento vem antes do evento, duas transições diferentes poderiam postar cada uma o seu lançamento antes de uma delas perder no stream.

### Expiração durável

A hora de vencimento fica na tabela `ledger_fund_hold_due` do Postgres, gravada **antes** de qualquer dinheiro se mover, com tudo o que a reserva sabia. O `FundHoldExpiryWorker` roda em todo processo, lê essa tabela a cada `Holds:ExpiryPollSeconds` (5 por padrão) e pega as linhas vencidas com `FOR UPDATE SKIP LOCKED` e um arrendamento de 30 segundos, de modo que duas réplicas raramente pegam a mesma linha. Quando isso acontece, o livro ainda deixa um só fechar. Não há timer em memória nem TTL do Redis, já que a reserva não usa Redis nem como dica. Para desligar o worker num processo, use `Holds:ExpiryWorker = false`.

### Ordem na reserva e o que cada queda deixa

A reserva grava primeiro a linha da agenda, depois o lançamento e por último o evento. Cada queda no meio desse caminho tem saída:

- Se o processo cai depois da linha, o worker não acha lançamento, fecha a linha como `never_placed` e lê o livro de novo. Uma reserva que estava só lenta posta o lançamento e depois reabre a linha, então ou o worker vê o lançamento ou a reserva vê a linha fechada.
- Se cai depois do lançamento, o worker reconstrói a reserva a partir da linha (mesmo id, mesmo prazo) e a expira.
- Se uma captura ganhou o livro e caiu antes do evento, o worker lê o lançamento de fechamento, vê a linha do comerciante e grava a captura, não a expiração.

### Prazo

`expiresInSeconds` vai de 1 segundo a 30 dias. Capturar na hora do vencimento ou depois recebe 422 `fund_hold.expired`, mesmo que o worker ainda não tenha rodado, porque o prazo é conferido no relógio do processo que decide, no momento em que decide.

### Idempotência

O id da reserva vem do tenant e do `Idempotency-Key` (SHA-256), então repetir a reserva depois de um reinício, com o cache de idempotência vazio, cai na mesma reserva e nas mesmas referências, e a mesma chave com outro corpo recebe 422 `idempotency.key_reuse`. A autorização de cartão pela API, o pedido de payout e a abertura de depósito a prazo seguem a mesma regra, com o id tirado de `DerivedId` ([GATEWAY.md](GATEWAY.md#o-mesmo-buraco-no-ledger)). Nos passos, a repetição devolve a resposta guardada byte a byte, mesmo depois de um reinício, porque a chave mora no Postgres junto com o razão (ver [Idempotência durável](#idempotência-durável)).

### Erros

Os erros são 400 `fund_hold.invalid`, `fund_hold.invalid_amount` e `fund_hold.invalid_expiry`; 422 `ledger.insufficient_funds`, `fund_hold.capture_too_large` e `fund_hold.expired`; e 409 `fund_hold.wrong_state` e `fund_hold.already_closed`. Capturar cabe ao banco ou ao adquirente (`service`, `operator`, `admin`), enquanto o cliente reserva e libera a própria reserva.

### Testes

O unitário `tests/Unit/Lab.Ledger.Tests/FundHoldTests.cs` tem 30 casos. Eles cobrem a máquina de estados, o replay do stream, a reserva maior que o disponível, 20 reservas concorrentes de 30 sobre 100 (exatamente 3 passam), a captura parcial e as três recuperações acima, além de 300 corridas de captura contra expiração e 200 de liberação contra expiração, cada uma com exatamente um vencedor e o dinheiro movido uma vez.

O de integração, `tests/Integration/Lab.Ledger.IntegrationTests/FundHoldTests.cs`, tem 7 testes: 3 pela API e 4 contra EventStoreDB e Postgres reais. Esses 4 provam a expiração depois de descartar o processo que reservou, com replay do stream e repetição sem efeito; duas instâncias expirando juntas 20 reservas, cada uma fechada uma vez; 40 corridas de captura contra expiração; e a captura parcial conferida pelo recálculo das partidas.

## Ordem das escritas, sem transação distribuída

O lançamento é postado **antes** do evento do agregado, com a mesma referência em toda tentativa. Assim, se o processo cai entre os dois, o retry posta de novo (um no-op) e o evento entra. A ordem inversa poderia deixar um evento sem dinheiro por trás, que é o pior defeito possível.

## Idempotência durável

Toda rota do Ledger que move dinheiro (as 15 escritas de carteira, depósito a prazo, cartão, reserva e payout) passa pelo filtro `DurableIdempotency`, e a chave fica na tabela `ledger_idempotency`, no mesmo banco do razão. Por isso a pergunta "mesma chave, mesma resposta?" tem a mesma resposta antes e depois de um reinício, e também quando a repetição cai em outra réplica.

O caminho de uma escrita com chave é este:

1. **Reserva.** Um `INSERT ... ON CONFLICT DO NOTHING` grava a chave com o tenant, quem chama, a rota, o hash do pedido (método, caminho e corpo) e um token da reserva. Só um pedido ganha a chave e, enquanto ele roda, um `LeaseHeartbeat` renova a reserva a cada terço do prazo, então a repetição recebe 409 durante todo o tempo em que o dono estiver vivo.
2. **Lançamento.** Cada lançamento que a rota posta entra em `journal_references` da chave **dentro da transação do próprio lançamento** (`PostgresJournalStore` com `recordsIdempotency`). Assim, a chave e o dinheiro que ela moveu são gravados juntos ou não são gravados. Se a reserva já não é deste pedido, porque outro a assumiu depois que o prazo dela venceu, o lançamento é desfeito. Um lançamento cuja referência já está no razão vira `Duplicate` antes mesmo da checagem da reserva, e isso é seguro: quem assumiu a chave manteve as `journal_references`, e a própria referência impede que o dinheiro se mova duas vezes.
3. **Resposta.** Quando a rota dá certo (2xx), o status, o `Location`, o tipo de conteúdo e os bytes exatos do corpo vão para a chave, e a resposta sai desses mesmos bytes. Toda repetição devolve o mesmo corpo com `Idempotency-Replayed: true`, mesmo que o recurso já tenha mudado: repetir uma captura depois da liquidação devolve a captura, não o estado atual. A resposta só é gravada enquanto a reserva ainda é deste pedido. Um pedido que perdeu a chave nunca responde com o próprio resultado, nem quando deu certo: ele responde com o que a chave guarda agora, ou seja, a resposta de quem a assumiu ou 409 com o prazo que falta para esse outro pedido, se ele ainda está rodando. Assim, uma chave nunca dá dois sucessos diferentes.
4. **Falha.** Uma recusa (4xx ou 5xx) ou uma exceção devolve a chave, para que a mesma chave funcione quando a causa for corrigida. A exceção é a chave que já postou um lançamento: ela continua no banco, com o prazo da reserva encerrado, para que nunca se esqueça do dinheiro que moveu e a próxima repetição a assuma na hora.

As regras de quem chega com uma chave que já existe ficam assim:

| Estado da chave | Resposta |
|---|---|
| Concluída, mesmo pedido | A resposta original, byte a byte, com `Idempotency-Replayed: true` |
| Qualquer estado, outro pedido | 422 `idempotency.key_reuse` |
| Reservada e dentro do prazo (30 s por padrão) | 409 `idempotency.in_progress` com `Retry-After` igual ao tempo que falta |
| Reservada com o prazo vencido (o dono passou um prazo inteiro sem renovar) | O pedido assume a reserva, mantém os lançamentos já postados e roda de novo; a referência de cada lançamento impede que o dinheiro se mova duas vezes |
| Concluída e fora da retenção, ou já varrida | A rota roda de novo, mas a chave não vira uma operação nova (veja abaixo) |

O prazo só vence quando o dono para de renová-lo: o processo morreu ou ficou um prazo inteiro (30 s por padrão) sem alcançar o Postgres. Um dono nesse estado pode continuar rodando quando a repetição assume a chave, então por um tempo dois pedidos com a mesma chave podem rodar lado a lado. A cerca da reserva protege os lançamentos e a resposta guardada, mas não os appends no EventStoreDB nem as chamadas ao banco, e o que os mantém únicos é o nome que eles carregam: as referências determinísticas dos lançamentos (`Books.*`, `fund:{tenant}:{chave}`), os ids tirados da chave com `DerivedId`, a revisão esperada do stream e a referência da transferência enviada ao banco, que é o id do payout.

Quando uma chave concluída passa da retenção, os bytes guardados deixam de responder, mas o domínio continua lembrando da chave, já que as referências e os ids acima saem dela. Repetir um crédito em carteira com a mesma chave e o mesmo corpo roda a rota, encontra o lançamento `fund:{tenant}:{chave}` já no razão (`Duplicate`) e responde 201 com a carteira como está hoje, sem creditar de novo. Com outro valor, o razão responde 409 `ledger.reference_reused`. A autorização de cartão, a abertura de depósito a prazo, a reserva de saldo e o pedido de payout caem no agregado que a chave criou da primeira vez, por isso o devolvem ou o retomam de onde parou, e um corpo diferente recebe 422 `idempotency.key_reuse`; nenhum deles cria um novo. Ou seja, reusar a chave depois da retenção nunca move dinheiro duas vezes nem cria um segundo recurso, e o que se perde é só a cópia byte a byte da primeira resposta.

A repetição é respondida antes das checagens de tenant e de cliente da própria rota. Isso é seguro porque a chave pertence ao tenant, a quem chama e à rota ao mesmo tempo, então nenhum outro chamador consegue ler uma resposta guardada.

A retenção é de 30 dias e se configura em `Ledger:Idempotency:RetentionDays`. O `LedgerIdempotencySweeper` roda a cada hora (`Ledger:Idempotency:SweepMinutes`), em lotes de 500 (`Ledger:Idempotency:SweepBatch`), e apaga só chaves concluídas com a retenção vencida. Uma reserva em andamento nunca é apagada, nem quando o processo dela morreu. O prazo da reserva é `Ledger:Idempotency:LeaseSeconds` e `Ledger:Idempotency:Sweeper=false` desliga a varredura. Sem Postgres, o mesmo filtro usa um registro em memória que reserva, renova, conclui e varre do mesmo jeito e que se perde no reinício. Como o razão em memória não grava lançamentos na chave, ali uma falha sempre devolve a chave.

O `IdempotentCommandHandler` com o registro em memória continua por baixo do filtro. Ele atende quem chama os handlers sem HTTP, como a rede de cartão e o webhook do banco, que se protegem pela referência do lançamento e pelo id do evento do banco.

O Accounts guarda as chaves no Mongo (`MongoIdempotencyStore`) com a mesma retenção: o resultado ganha um `ExpiresAt` em data BSON quando é gravado, e o índice TTL `ttl_expires_at` o remove depois de 30 dias (`Idempotency:RetentionDays`). Uma chave em andamento não tem `ExpiresAt`, então o TTL nunca a remove. Os documentos gravados antes dessa mudança também não têm, e ficam até alguém apagá-los.

## API

`POST /wallets/fund` (só banco), `GET /wallets/{cliente}/{moeda}` e `/statement`, `POST /deposits` e `/{id}/advance|redeem|cancel`, `POST /card-payments` e `/{id}/capture|settle|reverse|refund`, `POST /fund-holds`, `GET /fund-holds/{id}` e `/{id}/capture|release`, `POST /payouts` e `/{id}/advance`, `GET /ledger/trial-balance` (só equipe) e o webhook do banco (ver [BANCO-SIMULADO](BANCO-SIMULADO.md)). Toda escrita exige `Idempotency-Key` e, quando é repetição, responde `Idempotency-Replayed: true`. O contrato está em `contracts/openapi/ledger.json` e o client tipado em `clients/typescript`.

Para entender uma divergência da conciliação, `GET /ops/divergence-evidence` (só equipe, somente leitura) junta o payout reconstruído dos próprios eventos numa data ou revisão, os lançamentos dele, o saldo da conta de liquidação naquela data e a linha do banco, com limite de eventos e de janela. É o que a ferramenta de agente `explain_divergence` lê ([EXPLICAR-DIVERGENCIA.md](EXPLICAR-DIVERGENCIA.md)).

## Tenant e catálogo

O razão só atende um tenant que o catálogo (`Lab.Tenancy`) conhece e mantém ligado ([MULTITENANCY.md](MULTITENANCY.md)):

- Toda rota admite o tenant do token antes de rodar, tanto na leitura quanto na escrita. Tenant desconhecido recebe 403 `tenant.unknown`, e tenant desligado recebe 403 `tenant.disabled`.
- Financiar carteira, abrir depósito, autorizar cartão e pedir pagamento ao banco também conferem a moeda: fora de `AllowedCurrencies` do tenant, a resposta é 422 `tenant.currency_not_allowed`, antes de qualquer lançamento. Um tenant sem lista não tem restrição de moeda.
- Os passos seguintes (avançar, resgatar, capturar, liquidar, estornar, devolver) agem sobre um agregado que já nasceu admitido, na moeda dele.
- Um tenant nunca lê carteira, extrato, depósito, cartão, pagamento ou balancete de outro, porque a conta tem o tenant no nome e o recurso lido pelo id responde 404 `aggregate.not_found`.

O razão ainda não aplica `MaxOperation` nem `KycRequired` do catálogo.

## Células: um armazenamento de lançamentos por grupo de tenants

Com `Ledger:Cells` configurado, cada tenant mora numa célula (`Tenants:{id}:Settings:Cell`, padrão `shared`), e cada célula é um Postgres próprio (banco ou schema), com pool e bulkhead de escrita próprios. O desenho completo, a migração e o que falta estão em [MULTITENANCY.md](MULTITENANCY.md). No razão, isso muda o seguinte:

- O domínio e os handlers continuam iguais. `CellRoutedJournalStore` implementa `IJournalStore` e encaminha cada chamada para a célula do tenant. As garantias da tabela acima (soma zero, só cresce, saldo nunca negativo) valem dentro de cada célula, já que todas têm as mesmas tabelas e gatilhos, e o teste de gatilho com dois schemas confirma que o gatilho é criado em cada um.
- Uma cerca protege o tenant. Toda postagem pega um advisory lock compartilhado do tenant e lê `ledger_tenant_fences` dentro da transação. Se a cerca está `frozen` (migração em curso) ou `moved` (o tenant mora em outra célula), a postagem não lança nada e responde 503 `ledger.tenant_migrating` com `Retry-After`, para que o cliente repita depois com a mesma chave de idempotência.
- A migração é provada pela soma. `cells move TENANT CELULA` congela o tenant, copia com os mesmos ids, compara as duas células por um checksum (lançamentos, linhas, soma por conta e moeda, saldos, balancete por moeda e um SHA-256) e só então vira a alocação. Qualquer diferença aborta a migração, e o tenant fica na origem.
- As métricas saem por célula: `lab.ledger.journal.duration` (histograma em segundos, com `cell`, `operation` = `post` ou `read`, e `outcome` = `posted`, `duplicate`, `refused`, `frozen`, `saturated` ou `error`) e `lab.ledger.journal.errors` (com `cell`, `operation` e `reason` = `timeout`, `lock`, `database`, `canceled`, `saturated` ou `exception`).

Esta é a saída real da migração no teste `Moving_a_tenant_copies_every_journal_and_both_cells_add_up_to_the_same_money` (o digest muda a cada rodada, porque os ids mudam):

```text
$ cells move grow whale-1  (exit 0)
placement of grow: shared -> whale-1, state migrating
writes frozen in shared and whale-1 (in-flight writes drained)
shared: journals=7 lines=14 accounts=8 trial balance GBP=0 digest=06224eec238f68de
copied 7 of 7 journals into whale-1 (0 were already there)
whale-1: journals=7 lines=14 accounts=8 trial balance GBP=0 digest=06224eec238f68de
checksums match: same journals, lines, sums per account and currency, balances and trial balance
placement flipped: grow lives in whale-1, writes open there; shared keeps a fence that refuses the tenant
outcome: moved
```

## Teste de propriedade contra um modelo de referência

`tests/Unit/Lab.Ledger.Tests/LedgerModelPropertyTests.cs` gera sequências de comandos com o [CsCheck](https://github.com/AnthonyLloyd/CsCheck) e roda cada uma, lado a lado, no Ledger de verdade e num modelo puro (`Model/LedgerModel.cs`). O modelo guarda só o que se espera: o saldo de cada carteira, `hold`, comerciante, `clearing` e recebível de cartão por tenant e moeda, o estado de cada cartão, reserva e payout, e a resposta que cada `Idempotency-Key` já recebeu. Ele não chama código de produção para decidir nada; do Ledger, usa apenas os nomes de conta, os enums de status e a derivação do id a partir da chave.

Cada sequência tem até 80 passos sobre dois tenants (`uk` e `ie`), dois clientes por tenant e duas moedas (GBP e EUR). Os passos são depósito na carteira; autorização, captura (com e sem a tolerância da bandeira), liquidação, estorno e reembolso de cartão; reserva de fundos com captura, liberação e expiração, com o relógio avançando e o worker de expiração rodando; payout com os eventos do banco (criado, liquidado, falho e com valor errado); repetição de um comando já enviado com a mesma chave; reinício do processo, que perde o cache de idempotência em memória e mantém o event store, o livro e a agenda de reservas; e corridas. Uma corrida põe dois comandos em threads separadas e segura o primeiro lançamento de cada um até os dois chegarem lá, então eles disputam o livro de fato: captura contra estorno do mesmo cartão, captura contra liberação da mesma reserva, liberação contra o worker de expiração e dois gastos na mesma carteira. A corrida passa quando o Ledger termina exatamente onde termina uma das duas ordens seriais no modelo.

Depois de cada passo, o teste confere a resposta (aceito ou recusado, e o id derivado da chave), todos os saldos dos dois tenants contra o modelo, o balancete zerado em cada moeda, nenhuma conta protegida negativa, o número de lançamentos de cada tenant, nenhuma referência lançada duas vezes e o estado de cada cartão, reserva e payout lido do event store. No fim, o livro inteiro é relido conta a conta: soma zero, referências únicas e saldo guardado igual à soma das partidas.

A mesma classe roda sobre os dois livros. Em memória, sobre o `InMemoryJournalStore`; no Postgres, sobre o `PostgresJournalStore` e a agenda de reservas em Postgres, cada sequência num schema próprio que é apagado no fim.

| Perfil | Onde roda | Quanto |
|---|---|---|
| Curto | Todo push: em memória no job de testes unitários e no Postgres no job de integração `accounts` | 300 sequências em memória (cerca de 10.000 passos, em 1 ou 2 s) e 120 no Postgres (cerca de 4.000 passos, em 30 a 40 s numa máquina de desenvolvimento) |
| Longo | Toda noite, em `.github/workflows/ledger-model.yml`, com `LAB_MODEL_PROFILE=long` | 600 s por livro. Numa máquina de desenvolvimento, 10 s davam cerca de 5.000 sequências em memória e 50 no Postgres |

Cada sequência tira a própria semente. Quando uma falha, a mensagem traz a semente da menor sequência que o CsCheck encontrou, e `make ledger-model SEED=<semente>` (ou `CsCheck_Seed=<semente>` no `dotnet test`) roda essa sequência primeiro. O job noturno escreve no resumo da execução quantas sequências e passos rodaram em cada livro, quantos passos de cada tipo foram aceitos e recusados e, quando falha, a semente.

### Encolhimento

O CsCheck encolhe a falha procurando ao acaso sequências menores que ainda falham. Como a busca é aleatória, o `PropertyCheck` continua o trabalho de forma determinística sobre as cinco menores sequências que falharam e fica com o menor resultado. Ele tira cada passo e renumera os slots dos passos seguintes, para que continuem apontando para o mesmo cartão, reserva, payout ou comando; junta dois depósitos, payouts ou reservas da mesma carteira num só; troca uma corrida por um dos lados e uma repetição pelo comando que ela repetia; e baixa os slots. Cada mudança só fica se a falha continuar, e o processo para quando nada mais muda. `The_minimizer_cuts_a_counterexample_down_to_the_steps_the_bug_needs` prende cada uma dessas regras com uma sequência que, sem ela, parava com 5 a 11 passos; tirar qualquer uma das regras faz ao menos um caso falhar.

### O bug antigo, encontrado de novo

Para provar que a propriedade pega o que deve, a referência antiga voltou ao código de produção numa cópia local: em `Books.cs`, a captura passou a lançar em `card:{id}:capture` e o estorno em `card:{id}:reverse`. As duas propriedades falharam e encolheram a falha para três passos. Em memória (semente `bnL5EF3I4Sq7`, que repete a mesma falha):

```text
  1. fund uk/customer1/EUR 91.06
  2. race [authorize a card on uk/customer1/EUR for 15.79 at shop] against [authorize a card on uk/customer1/EUR for 17.60 at pump]
  3. race [capture card slot 0 at 53% of the authorization] against [reverse card slot 0]

After step 3 the Ledger and the model disagree:
  the race matches neither serial order.
  first then second: uk:hold:00000000000040008000000000000001:EUR is 1.81 in the book, 17.60 in the model; uk:wallet:00000000000040008000000000000001:EUR is 80.89 in the book, 65.10 in the model; uk has 5 journals in the book, the model expects 4
  second then first: the model answers refused / ok, the Ledger answered ok / refused (card.wrong_state)
```

A captura venceu e o estorno foi recusado, mas o lançamento do estorno ficou: a carteira recebeu de volta os 15,79 de uma autorização que a captura já tinha fechado, e o `hold` caiu para 1,81, comendo a reserva de 17,60 da outra autorização. No Postgres (semente `5pfnZmVQrAB8`), o contraexemplo também teve três passos: depósito de 77,63, duas autorizações de 32,46 e 43,16 em corrida, e captura de 94% contra estorno do primeiro cartão. Ali o estorno venceu, e o lançamento da captura recusada deixou 30,51 com o comerciante que o modelo não tem. Os três passos são exatamente o que o bug precisa: dinheiro na carteira, a autorização que vai ser fechada, outra na mesma conta `hold` para o livro aceitar os dois fechamentos, e a corrida. Com a correção de volta, as duas propriedades passam. A cada push, `The_property_catches_and_shrinks_the_old_card_reference_bug` repete a prova com um decorador que regrava a referência na frente do livro e exige um contraexemplo de no máximo cinco passos com a corrida entre captura e estorno; em 40 rodadas seguidas, ele parou em três ou quatro.

Uma segunda mutação tirou o `FOR UPDATE` da leitura de saldo no `PostgresJournalStore`. A propriedade em memória passou, como devia, e a do Postgres falhou e encolheu para três passos: depósito de 111,87, autorização de 15,37 e duas reservas de 17,52 e 85,22 em corrida, que juntas passam do disponível. Sem a trava, as duas leram o mesmo saldo e as duas foram aceitas, coisa que o modelo não aceita em nenhuma ordem. É o tipo de defeito que só aparece no armazenamento real.

## O que está provado

- 45 testes unitários, entre eles 5 sequências aleatórias de 300 passos (sementes fixas) que conferem, a cada passo, balanço zero e nenhuma conta protegida negativa.
- `LedgerModelPropertyTests` compara o Ledger com um modelo de referência em sequências geradas de cartão, reserva, payout, repetição de chave, reinício e corrida, com dois tenants e duas moedas, no livro em memória e no Postgres, e encolhe a falha aos passos que a causam. Com a referência antiga do cartão de volta, ele achou o vazamento nos dois livros em três passos; sem o `FOR UPDATE`, achou no Postgres uma reserva a mais aceita. O que ele cobre e como repetir uma falha estão na seção acima.
- 19 testes de integração: 8 contra o Postgres real e 11 pela API, com token, tenant, papel e idempotência.
- A idempotência durável é provada em `DurableIdempotencyTests` (integração, 27 casos contra EventStoreDB e Postgres reais). Para cada uma das 14 escritas de dinheiro que a API alcança, o teste descarta o processo, sobe outro, repete a chamada e confere o mesmo status, o mesmo `Location` e os mesmos bytes, nenhum 409, nenhum lançamento novo e cada referência gravada uma vez só. Outro caso mata o processo antes e depois de o lançamento da captura confirmar: antes, não há chave concluída nem lançamento; depois, a chave em andamento já aponta para o lançamento. Em ambos, a repetição recebe 409 enquanto a reserva vale e, vencido o prazo, termina uma vez, com um lançamento e a resposta guardada. Os demais provam que um lançamento sob uma reserva assumida por outro pedido é desfeito, que uma falha devolve a chave sem lançamento e mantém a que tem, e que a varredura apaga só chaves concluídas vencidas, nunca uma reserva em andamento. Três casos passam pela API com um razão que segura o lançamento e depois segue normalmente. Um pedido lento, com prazo de 3 s e segurado por 6 s, mantém a chave, e a repetição vinda de outro processo recebe 409, não uma segunda execução. Um pedido ultrapassado por um processo cujo relógio já passou do prazo, e que volta depois de o outro responder e creditar a carteira de novo, responde com os bytes guardados de quem assumiu, não com o próprio saldo mais novo. E um crédito em carteira repetido com a chave fora da retenção, antes e depois da varredura, credita uma vez só com o mesmo corpo e recebe 409 `ledger.reference_reused` com outro valor. O cancelamento de depósito ficou fora da matriz, porque, pela API, um depósito só fica num estado que se pode cancelar quando o processo cai no meio da abertura.
- Em memória, `LedgerApiTests` prova que a repetição de uma captura depois da liquidação devolve os bytes da captura e que uma escrita recusada não guarda a chave. No Accounts, `MongoIdempotencyRetentionTests` confere o índice TTL, o `ExpiresAt` em data BSON e que a chave em andamento não tem expiração.
- O catálogo de tenants no razão é coberto por `LedgerTenantCatalogTests` (integração, 5 testes, 2 deles com dois casos), `TenantCatalogTests` (unitário, 4 testes, um com três casos) e `One_tenant_cannot_read_or_advance_another_tenants_payout` em `TenantBankTests`.
- A corrida entre captura e estorno do mesmo pagamento, com uma segunda autorização de 40 na mesma conta `hold`, está em `CardRaceTests`: 300 corridas no unitário e 300 no de integração, contra EventStoreDB e Postgres reais e com cada lado num processo próprio. Cada corrida confere que só um lado venceu, que a outra autorização continua com os 40 reservados e que carteira e `hold` batem com o que as partidas dizem. Antes da correção, o unitário encontrou o vazamento em 5 de 300 corridas e o de integração em 300 de 300; depois, em nenhuma. O mesmo arquivo prova a referência única, a adoção de um lançamento antigo sem evento e o replay dos streams já fechados.
- 4 regras de arquitetura: domínio puro, aplicação sem infraestrutura, contratos sem dependências nossas e nenhuma referência a outro serviço.
- As 46 operações da API passam pelo client TypeScript, e 15 delas são do Ledger.
- As células são cobertas por `LedgerCellTests` (integração, 13 testes contra o Postgres real, um banco por célula) e `CellPlacementTests` (unitário, 16 casos). O que cada um prova está em [MULTITENANCY.md](MULTITENANCY.md).
- O `PostgresJournalStore` e a agenda de reservas também rodam sob corrida em `LabPathsUnderConcurrencyTests` (integração, 8 testes, cada um num schema próprio). Foi ali que apareceu um defeito real: quando a mesma referência chegava muitas vezes ao mesmo tempo, cada chamada repetida segurava uma conexão e pedia outra para ler o lançamento que já existia, por isso 30 repetições com um pool de 20 esgotavam o pool e falhavam depois de 15 segundos. Agora a conexão é devolvida antes da leitura, e o teste confere que exatamente uma das 30 grava e as outras 29 voltam como duplicata. O porquê de cada trava está em [NIVEIS-DE-ISOLAMENTO.md](NIVEIS-DE-ISOLAMENTO.md).

## O que não está provado

- No teste de propriedade, os eventos e as chaves de idempotência ficam em memória mesmo no perfil do Postgres, os comandos entram pela camada de aplicação e não pela API, e o reinício acontece entre passos, nunca no meio de um comando. O modelo não gera depósito a prazo, recompensa, células nem catálogo com moeda proibida. O encolhimento é guloso: o contraexemplo não tem passo sobrando, mas pode não ser o menor que existe. O agendamento noturno só passa a valer depois do merge; até aqui, o workflow rodou pelo pull request, um minuto por livro.
- Pode sobrar um lançamento órfão: se o processo cai depois de postar e antes do evento, e ninguém tenta de novo, fica um lançamento sem evento. Quem vai encontrá-lo é a conciliação da Fase 16.
- Com células, a tabela `ledger_idempotency` fica no banco de controle e o lançamento em outro banco, então a chave e o lançamento não estão na mesma transação. O `PostgresJournalStore` de cada célula não grava a referência na chave, e o que vale para elas é a referência do lançamento. A demo e os contêineres rodam sem células.
- A morte do processo nos testes de idempotência é simulada: o lançamento para num ponto escolhido e nunca volta, e o teste sobe outro processo. O dono ultrapassado também é simulado, por um segundo processo com o relógio além do prazo, e não por uma pausa real nem por uma conexão perdida. Nenhum teste repete um webhook do banco depois de um reinício: o webhook ainda passa pelo `IdempotentCommandHandler` em memória e se protege só pelo id do evento do banco e pela referência do lançamento, o que os testes de webhook cobrem num processo só. Nenhum teste mata um processo de verdade no meio da transação, e a varredura nunca rodou com volume grande nem por 30 dias de verdade (o teste muda o relógio).
- Há um servidor Postgres só, sem réplica, sem backup testado e sem teste de carga. As células foram testadas como bancos (e schemas) do mesmo servidor, e a demo e os contêineres rodam sem células.
- As células cobrem só os lançamentos. Os streams dos agregados, a fila de operações e a tabela de idempotência continuam compartilhados, e a migração congela o tenant durante a cópia inteira, sem medição com volume grande.
- A corrida entre captura e estorno do cartão roda 300 vezes em memória e 300 vezes contra EventStoreDB e Postgres reais, mas o caminho em que o perdedor grava o evento do vencedor antes dele depende do escalonamento e nenhum teste o força de forma determinística. A adoção de um lançamento na referência antiga foi testada só em memória.
- Na reserva de fundos, as duas instâncias do teste são dois contêineres de serviços no mesmo processo, não réplicas em máquinas diferentes. Os relógios de réplicas diferentes não foram medidos, e uma réplica atrasada pode aceitar uma captura depois do prazo, até o tamanho do atraso. Também não houve medição sob carga nem com muitas reservas vencendo ao mesmo tempo. Sem Postgres, a agenda fica em memória e não sobrevive a um reinício, e nada disso foi implantado na demo pública.
- Não há juros, IOF, câmbio nem tarifas. Um tenant pode ter mais de uma moeda permitida, mas não existe conversão entre elas, e a recompensa é um valor fixo definido na abertura.
- O comerciante é só um nome numa conta. Quem de fato paga a recompensa e quando o dinheiro chega fica por conta do banco simulado (Fase 15) e da rede de cartão (Fase 19).
