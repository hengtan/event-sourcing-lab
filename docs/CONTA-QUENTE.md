# Conta quente: sub-saldos para uma conta que recebe milhares de créditos

Aqui você vê o que acontece quando uma conta de lojista recebe centenas de créditos ao mesmo tempo, como o Accounts divide essa conta em sub-saldos (shards) para tirar a disputa de um stream só, e o que os testes provam sobre o dinheiro nesse caminho. Os números vêm de uma máquina local e servem para comparar antes e depois, não como capacidade.

Versão em inglês: [en/HOT-ACCOUNT.md](en/HOT-ACCOUNT.md).

## O problema, medido antes de mexer

Toda escrita numa conta passa pelo `AggregateExecutor`: carrega o stream, decide e grava com a revisão esperada. Se outro escritor gravou no meio, o append falha com `ConcurrencyException`, e o executor recarrega e tenta de novo, até cinco vezes, sem espera. Com poucos escritores isso basta. Com centenas de créditos simultâneos no mesmo stream, cada rodada tem um vencedor e todos os outros perdem, ou seja, a maioria esgota as cinco tentativas e volta 409 `aggregate.concurrency`.

O teste `HotAccountContentionTests` mede isso contra o EventStoreDB real: abre uma conta e dispara N depósitos de 1,00 ao mesmo tempo pela API em processo (`WebApplicationFactory`), com o limitador de taxa e o bulkhead de escrita levantados para que toda requisição chegue ao stream. O que se mede é a corrida pela revisão, não a admissão. Para cada rodada ele registra os aceitos, os 409, os retries (`lab.aggregate.concurrency_retries`), a vazão de créditos aceitos e os percentis de latência.

Antes do sub-saldo, em duas execuções locais (a faixa vai da menor à maior):

| Conta | N | Aceitos | 409 | Retries | Vazão aceita | p50 | p95 |
|---|---|---|---|---|---|---|---|
| comum | 200 | 10 a 13 | 187 a 190 | 781 | 13,8 a 15,1/s | 0,66 a 0,81 s | 0,71 a 0,83 s |
| comum | 1000 | 23 a 30 | 970 a 977 | 3.949 a 3.964 | 8,1 a 10,3/s | 2,8 s | 2,8 a 2,9 s |

Ou seja, de 1000 créditos ao mesmo tempo só 2% a 3% entram, e o resto o cliente precisa repetir. O saldo, conferido no stream ao fim de cada rodada, é exatamente o número de aceitos, então o problema é de vazão, não de dinheiro.

## O desenho

Uma conta marcada como quente ganha K streams de sub-saldo, `accountshard-{conta}.{k}`, numa categoria própria. O stream da conta, a principal, continua o mesmo e segue com todos os débitos.

### Crédito

O `DepositHandler` lê a principal uma vez para saber se ela é quente (o `HotAccountDirectory` guarda a resposta, já que uma conta quente nunca volta a ser comum e K nunca muda). Se for, o crédito vai para um shard escolhido pelo token do crédito: a `reference`, quando existe, ou a `Idempotency-Key`. A escolha usa SHA-256 do token módulo K, estável entre processos e reinícios, por isso uma repetição cai no mesmo shard e o shard, que guarda os tokens que já viu, transforma a repetição num no-op. Uma `reference` que a principal já tinha recebido antes de virar quente também continua sendo no-op.

Dentro de um processo, os créditos de um mesmo shard entram numa fila (um `SemaphoreSlim` por shard), então não brigam entre si; só escritores de processos diferentes ainda podem colidir. Para esses, o crédito no shard usa uma política de retry própria (`ConcurrencyRetry`): até 30 tentativas com espera aleatória crescente de até 50 ms. Repetir um crédito mais vezes é seguro porque não existe estado novo que torne um crédito inválido. O débito continua com as cinco tentativas imediatas de sempre.

O evento do shard, `AccountShardCredited`, carrega o valor e o total acumulado do shard depois dele. Assim o último evento de cada shard basta para saber quanto o shard tem, numa leitura só (`IEventStore.ReadLastAsync`), em vez de carregar o shard inteiro.

### Varredura

O shard só recebe: nada sai dele diretamente. O dinheiro passa para a principal quando a principal grava `ShardSwept(shard, revisão do shard, total do shard, valor)`. A principal guarda, por shard, até que revisão já varreu e quanto. Como o shard só cresce, o total dele numa revisão é um fato que nunca muda, então:

- uma varredura com revisão igual ou anterior à marca d'água é ignorada, e repetir a varredura não move nada;
- duas varreduras concorrentes disputam o stream da principal com revisão esperada, e a perdedora recarrega, vê a marca d'água nova e não move nada;
- um shard que reporte menos do que já foi varrido é recusado (`account.shard_went_backwards`).

Uma varredura é um append só na principal, com um evento por shard, por isso ou acontece inteira ou não acontece. Não existe dinheiro "em trânsito" entre dois streams.

O `HotAccountSweeper` varre todas as contas quentes a cada `HotAccounts:SweepIntervalSeconds` (5 s por padrão; 0 desliga). Débitos também varrem sob demanda. Com a eleição de líder ligada, a varredura periódica roda só na réplica que detém o lease `accounts/hot-account-sweeper` ([ELEICAO-DE-LIDER.md](ELEICAO-DE-LIDER.md)).

### Débito

O débito (saque, transferência e compra no cartão) só gasta o saldo da principal, com a mesma regra de sempre: `Balance < amount` é `account.insufficient_funds`, conferido na revisão esperada. Se a principal não tiver o bastante e a conta for quente, o handler varre os shards uma vez e, se a varredura achou dinheiro pendente, tenta o débito de novo, que recarrega a principal.

A alternativa considerada foi reservar o valor espalhado por vários shards. Ela exige coordenar vários streams numa operação só (reservar em cada um, confirmar ou desfazer), o que traz de volta o estado em trânsito e uma saga para um débito simples. Numa conta de lojista os créditos são muitos e os débitos são poucos (repasses), por isso concentrar o débito num stream que já tem a regra provada custa pouco: o débito de uma conta quente pode esperar uma varredura, e nunca há saque a descoberto, já que a principal nunca gasta dinheiro que ainda não foi varrido para ela.

### Saldo reportado

O saldo que a conta reporta é o da principal mais o que os shards têm e ainda não foi varrido:

`saldo = principal + soma por shard de (total do shard - total já varrido dele)`

A leitura forte (`GET /accounts/{id}/ledger` e a resposta de toda escrita) lê a principal primeiro e os shards depois. Como o shard só cresce, o total lido depois cobre tudo o que a principal já tinha varrido, então nenhum crédito é contado duas vezes nem some. O `balance-at` faz a mesma conta com os eventos até o instante pedido.

A leitura pelo read model (`GET /accounts/{id}`) soma a projeção da conta, que agora guarda o total varrido por shard (`Swept`), à projeção `accounts-hot-shards`, que guarda o total de cada shard. As duas andam em ritmos diferentes, e por isso a conta usa, por shard, o maior entre o total do shard e o total varrido. O efeito é que uma leitura atrasada mostra menos, nunca mais. Conta quente não entra no cache quente, porque o saldo dela depende de duas projeções.

O extrato da conta quente mostra as linhas `sweep`, cada uma com o valor consolidado de um shard, e o diário contábil lança cada varredura como depósito (caixa contra depósitos de clientes). Os créditos individuais ficam nos streams dos shards.

### Ligar por conta

Nenhuma conta é quente por padrão. `HotAccounts:Accounts` lista as contas e o número de shards (`id=16;id=8`, de 2 a 64), e na subida o serviço grava `HotAccountEnabled` na principal e abre os shards que faltam. A marca fica no stream, então o roteamento não depende da configuração depois disso: tirar a conta da lista não a faz voltar a ser comum, e mudar K não muda nada. Contas e streams que já existiam não mudam, e o replay de uma conta comum é o mesmo de antes.

| Chave | Padrão | Efeito |
|---|---|---|
| `HotAccounts__Accounts` | vazio | Contas quentes e seus shards, `id=K;id=K` |
| `HotAccounts__SweepIntervalSeconds` | 5 | Intervalo da varredura de fundo; 0 desliga |
| `HotAccounts__CreditMaxAttempts` | 30 | Tentativas de um crédito no shard |
| `HotAccounts__CreditMaxBackoffMs` | 50 | Espera máxima entre tentativas do crédito |
| `HotAccounts__QueuePerShard` | true | Fila por shard dentro do processo |

## Conservação: o que é conferido

`HotAccounts.ReconcileAsync` refaz a conta de uma conta quente direto dos eventos brutos e falha se qualquer destas regras quebrar:

1. O saldo da principal, somando cada evento em ordem, nunca fica negativo e termina igual ao do agregado.
2. Por shard, a soma dos `ShardSwept` é igual ao total varrido que a principal guarda, e esse total nunca passa do que o shard recebeu.
3. O total acumulado em cada `AccountShardCredited` bate com a soma dos créditos até ele.
4. O saldo reportado é igual a todos os créditos e débitos externos (os da principal e os dos shards), sem contar as varreduras, que só movem dinheiro dentro da conta.

Os testes que provam isso:

- `HotAccountTests` (unidade, em memória): ligar duas vezes mantém o K do primeiro, K fora de 2 a 64 é recusado, varredura repetida não move nada, shard que anda para trás é recusado, token repetido é no-op, o roteador é estável e cobre os K shards, uma conta com histórico vira quente sem mudar o passado, débito maior que a principal varre antes e nunca saca a descoberto, seis varreduras concorrentes movem cada crédito uma vez. E o teste de conservação: 25 rodadas, com e sem a fila por shard, de 120 créditos, cada um mandado duas vezes e alguns com `reference` repetida, 30 saques e 10 varreduras ao mesmo tempo, enquanto um verificador reconcilia sem parar. Metade das operações só parte depois da primeira amostra do verificador, por isso ele sempre olha a conta pelo menos uma vez com trabalho em andamento, por mais rápido que o resto termine. Toda amostra é saudável, o saldo final é o depósito inicial mais os créditos aceitos menos os saques aceitos, nada fica pendente depois da última varredura, e sem a fila os shards têm retries de verdade.
- `HotAccountContentionTests` (integração, EventStoreDB real): a medida antes e depois, e a conservação com o mesmo desenho, 3 rodadas com a fila e 3 sem, cada uma com 300 pedidos de crédito (150 chaves mandadas duas vezes), 20 saques e a varredura de fundo a cada segundo. Aqui também metade dos pedidos espera a primeira amostra do verificador. Ao fim, a reconciliação de cada conta é saudável, o `ledger` e o read model mostram o saldo esperado, e o `/admin/reconciliation` do diário contábil fica saudável e balanceado.

## Quando o event store não confirma a escrita

Esta seção explica o que acontece quando o EventStoreDB grava um evento, mas a resposta não chega a tempo ao serviço, e o que o cliente faz quando recebe `store.outcome_unknown` ou `store.unavailable`.

### O incidente de 15/12/2026 no CI

Nesse dia, o `HotAccountContentionTests.Money_is_conserved_on_a_hot_account_under_concurrent_credits_payouts_retries_and_sweeps` falhou com saldo reportado de 675,15 contra 668,32 esperados. A diferença de 6,83 é um único crédito, o de índice 105 da sequência de `new Random(2)`: ele estava gravado no stream do shard, mas as duas cópias do pedido, com a mesma `Idempotency-Key`, receberam respostas diferentes de 200, uma 500 e a outra 409 `idempotency.in_progress`. Como o teste soma só o que foi aceito, o saldo, que estava certo, pareceu maior que o esperado.

O mecanismo é este: com o EventStoreDB saturado, o append chega a ser confirmado no servidor, mas o cliente gRPC recebe `RpcException` com `DeadlineExceeded`, já que o prazo padrão é de 10 s. O `EventStoreDbEventStore` só traduzia `WrongExpectedVersionException`, o `AggregateExecutor` só repetia `ConcurrencyException`, e o `IdempotentCommandHandler` liberava a chave e relançava a exceção, que virava 500. Enquanto isso, a cópia gêmea já tinha levado 409, porque a chave ainda estava reservada. Saques passavam pelo mesmo caminho, então um payout debitado também podia responder 500. Nada foi aplicado duas vezes, porque o shard ignora um token repetido e o débito com chave ignora o id de evento derivado da chave.

O defeito foi reproduzido localmente com um EventStoreDB 24.10 descartável, com a mesma configuração do `infra/docker-compose.yml` e limitado a 0,25 CPU (`docker update --cpus 0.25`). O teste de diagnóstico achou créditos gravados e não confirmados nas duas rodadas com o limite, e nenhum nas rodadas sem limite.

### Recarregar e decidir de novo

Agora o `EventStoreDbEventStore` lança `AppendOutcomeUnknownException` quando o append termina sem que o próprio chamador tenha cancelado a requisição e a falha do gRPC é uma destas: `DeadlineExceeded`, `Unavailable`, `Cancelled` ou `Internal` causado por um ping de keepalive que o servidor deixou de responder (o detalhe traz `KeepAlive` ou "didn't respond to a ping") ou por uma conexão que caiu no meio da chamada (com um `HttpRequestException` ou `IOException` por baixo). Em todas elas o pedido pode já ter chegado ao servidor, então o resultado é tão desconhecido quanto num prazo estourado. O `Internal` com keepalive e o `Cancelled` entraram depois da reprodução com o EventStoreDB limitado: quando o store congelou por minutos, o cliente gRPC falhou assim, e não com `DeadlineExceeded`, e a requisição virava 500. Qualquer outro `Internal` é um erro que o servidor relatou, não silêncio, e continua com a exceção original. Uma chamada que o próprio chamador cancelou também continua sendo cancelamento. O predicado fica em `StoreFaults.LeavesOutcomeUnknown`, e os nomes dos testes de `StoreFaultsTests` descrevem cada caso.

Uma leitura que falha do mesmo jeito vira `StoreUnavailableException`, com o código `store.unavailable`. Ela fica no `Lab.SharedKernel`, ao lado de `StoreOutcomeUnknownException`, para o `Lab.Web` reconhecer as duas sem depender do event sourcing. Uma leitura não muda nada, por isso essa exceção não fala de escrita. O store em memória não tem essa ambiguidade, já que o append acontece sob um lock e termina ou falha por inteiro, e não lança nenhuma das duas.

O `AggregateExecutor` aceita, na `ConcurrencyRetry`, um `UnknownOutcomeBudget` opcional, ligado com `Resolving(...)` e pelo atalho `ConcurrencyRetry.Keyed`. Com ele, um resultado desconhecido leva o executor a recarregar o agregado, decidir de novo e salvar, contando a nova tentativa em `lab.aggregate.outcome_unknown_retries`. Isso só garante efeito exatamente uma vez quando duas condições valem. A primeira é que o append usou uma revisão esperada concreta, e aqui ela sempre é: o executor só salva um agregado que conseguiu carregar, então a revisão é `At(n)` e no máximo um append de `n` entra, seja o original atrasado, seja a nova tentativa. A segunda é que a decisão encontra o próprio efeito já gravado e não levanta nada. Sem o orçamento, a política padrão continua igual e a exceção sobe para quem chamou.

### Orçamento próprio para o resultado desconhecido

O resultado desconhecido não gasta as tentativas de conflito. O `MaxAttempts` da política conta só conflitos de revisão, então o crédito no shard continua com suas 30 tentativas para corridas, e o resultado desconhecido tem um orçamento à parte, pequeno, já que o store que acabou de estourar o prazo está sobrecarregado. Os valores padrão de `UnknownOutcomeBudget.Default` são estes:

| Campo | Padrão | O que limita |
|---|---|---|
| `MaxRedecides` | 2 | Quantas vezes uma execução recarrega e decide de novo depois de um resultado desconhecido |
| `MinBackoff` e `MaxBackoff` | 100 ms e 1.000 ms | Espera aleatória antes de cada nova decisão. Vale sempre, seja qual for o `MaxBackoff` da política de conflitos, que é zero na `ConcurrencyRetry.Default` |
| `ElapsedCap` | 8 s | Nenhuma nova decisão começa depois desse tempo, contado desde o primeiro resultado desconhecido da execução |

O teto conta a partir do primeiro resultado desconhecido, e não do início da execução, porque esse resultado só chega quando o prazo do cliente gRPC já acabou, 10 s no padrão. A primeira versão do orçamento contava desde o início com um teto de 5 s, e a reprodução com o EventStoreDB limitado mostrou o efeito: nenhum resultado desconhecido chegou antes de 6 s, então nenhuma nova decisão começava, e os créditos já gravados voltavam a ser respondidos com 503. O teste `An_unknown_outcome_that_arrives_after_a_full_client_deadline_is_still_redecided_once_and_succeeds` fixa isso com um relógio que anda 10 s durante o append. O teto existe por causa do `MongoIdempotencyStore`, que entrega a chave a uma cópia gêmea depois de 30 s (`StaleAfter`). No caso comum, o primeiro resultado desconhecido chega por volta dos 10 s, a nova decisão começa até 1 s depois e a recarga e o append dela terminam bem antes dos 30 s. O teto não é um limite absoluto da requisição: uma nova decisão cuja recarga e cujo append também esgotem o prazo pode passar dos 30 s, e uma requisição que encadeia execuções (o débito com a varredura sob demanda, o depósito quente com o crédito no shard) soma os tempos de cada uma (INFERIDO, não medido). Se a cópia gêmea assumir a chave nesse caso, o dinheiro continua seguro pelo token do shard, pelos ids derivados da chave e pela revisão `At(n)`, e uma das duas respostas pode ser 503. Quando o orçamento acaba, o resultado desconhecido sobe e vira 503. Nos testes, o orçamento é trocado pelo DI com espera zero, e o tempo decorrido vem do `Clock` do orçamento, que os testes substituem por um relógio que avança sozinho, sem dormir.

### Depois de um resultado desconhecido, nunca 409

Se uma tentativa da execução terminou com resultado desconhecido, a execução não responde mais `aggregate.concurrency`. O caso perigoso é o append atrasado: a tentativa seguinte recarrega antes de ele aparecer, decide de novo e perde a corrida para o próprio original, que entra logo antes. Se isso acontecer com tentativas de conflito sobrando, a próxima recarga encontra o efeito e a execução termina em sucesso uma vez só. Se acontecer na última tentativa, o executor relança o resultado desconhecido guardado, que vira 503 `store.outcome_unknown`, e não um 409 que um cliente poderia ler como "não aplicado" e repetir com outra chave. Uma recarga que o store não responde depois de um resultado desconhecido também relança o resultado desconhecido da escrita, e não o `store.unavailable` da leitura, porque a escrita pode ter entrado. Pela mesma razão, quando a escrita termina e a leitura que monta a resposta (`AccountEndpoints.RespondAsync`) fica sem resposta, a requisição responde `store.outcome_unknown`, e não `store.unavailable`: o dinheiro já entrou e o registro de idempotência já foi guardado, então a repetição com a mesma chave devolve o resultado gravado. A reprodução com o store limitado achou esse caminho durante um congelamento, com 10 respostas `store.unavailable` para escritas que tinham entrado.

| Comando | Com orçamento | Por que a decisão não aplica duas vezes |
|---|---|---|
| Crédito no shard da conta quente | sim, sempre | `AccountShard.Credit` não faz nada quando o token já está no shard |
| Depósito com chave na conta comum | sim | `Account.Deposit` não faz nada com uma `reference` repetida ou com o id de evento derivado da chave |
| Saque, compra no cartão e transferência de saída | sim | `CheckDebit` reconhece a `reference` ou o id derivado antes de olhar o saldo, então a repetição passa mesmo que o saldo já tenha caído |
| Ligar a conta quente | sim | `EnableHot` numa conta que já é quente não faz nada |
| Varredura | sim | A marca d'água de cada shard faz a segunda decisão não mover nada que a primeira já moveu |

O crédito no shard resolve o resultado desconhecido seja qual for o `HotAccounts:CreditMaxAttempts` configurado, porque o token o torna seguro em qualquer política.

### A varredura sob demanda

Na primeira versão, a varredura ficou de fora, porque a nova decisão devolve zero como valor movido quando o dinheiro já entrou com a resposta perdida. O `DebitAsync` só repetia o débito quando o valor movido era maior que zero, então devolveria saldo insuficiente, e esse erro de negócio ficaria guardado na chave. A reprodução mostrou o custo de deixar de fora: com o store limitado, um único `DeadlineExceeded` na varredura sob demanda já virava 503 no saque.

Agora a varredura usa o mesmo orçamento, e o `DebitAsync` não confia mais no valor movido. Ele tenta o débito de novo sempre que a varredura achou dinheiro pendente e terminou com sucesso, e o segundo débito recarrega o primário, então só gasta o que de fato está lá. O `SweepAsync` continua devolvendo apenas o que a própria chamada sabe que moveu, o que mantém exata a soma de `A_sweep_repeated_or_raced_moves_each_credit_exactly_once`, que não mudou. Depois de uma resposta perdida, esse valor é zero, e a métrica `lab.accounts.hot_sweeps` não conta essa varredura.

### O contrato do 503

O que ainda escapa, seja por um comando sem orçamento, por um orçamento esgotado ou por uma leitura que o store não respondeu, não vira mais um 500. O `StoreOutcomeUnknownHandler`, no `Lab.Web`, responde 503 com `Retry-After` e o mesmo problem+json dos outros 503, com `retryAfterSeconds` no corpo. O title diz o que aconteceu:

| Title | Quando | O que o cliente faz |
|---|---|---|
| `store.outcome_unknown` | O event store não confirmou uma escrita a tempo, então ela pode ou não ter entrado | Repete a mesma requisição, com a mesma `Idempotency-Key`, depois do `Retry-After`. Nunca troque a chave, porque uma chave nova é outra operação e pode mover o dinheiro de novo |
| `store.unavailable` | O event store não respondeu uma leitura a tempo e a requisição parou antes de terminar | Tenta de novo depois do `Retry-After`, com a mesma `Idempotency-Key` se a requisição tinha uma. O detalhe não fala de escrita |

Como o `IdempotentCommandHandler` libera a chave quando a exceção passa por ele, a repetição roda de novo. A promessa de que ela encontra a escrita que entrou, nunca aplica duas vezes e responde com o resultado só aparece onde isso foi verificado no código e nos testes: depósito, saque e compra no cartão do Accounts, marcados com `SettlesUnknownOutcomeOnRepeat()`. Nesses endpoints, o detalhe do problem e a descrição do 503 no OpenAPI dizem isso. Nas outras escritas com chave, como as do razão, de pedidos e de transferências, que não passaram por essa verificação, o texto genérico diz que a escrita pode ou não ter entrado e pede para conferir o recurso antes de mandar um pedido novo para a mesma intenção.

Os testes que provam isso:

- `AppendOutcomeUnknownTests` em `Lab.BuildingBlocks.Tests`: um append gravado e sem resposta termina em sucesso com o evento uma vez; com a política padrão, a exceção sobe; um append atrasado que gasta a última tentativa de conflito sobe como resultado desconhecido, com um efeito só, e a repetição termina em sucesso sem segundo efeito; com tentativas sobrando, a recarga seguinte encontra o efeito; o orçamento para depois de `MaxRedecides` e quando o `ElapsedCap` passa; os resultados desconhecidos não gastam as tentativas de conflito; uma recarga sem resposta depois de um resultado desconhecido sobe como escrita desconhecida; e a espera fica entre 100 ms e 1.000 ms.
- `StoreFaultsTests` em `Lab.BuildingBlocks.Tests`: o predicado com cada código do gRPC, o `Internal` de keepalive com os dois textos reais da reprodução, o `Internal` de conexão caída, outros `Internal`, o `Cancelled` com e sem o token do chamador cancelado, e a leitura que vira `store.unavailable`.
- `AppendOutcomeUnknownTests` em `Lab.Accounts.Tests`: um crédito de 6,83 numa conta quente, um saque com chave e um depósito com chave numa conta comum, cada um com o primeiro append gravado e sem resposta, terminam em sucesso, com a reconciliação saudável e o evento uma vez. A varredura com a resposta perdida move o dinheiro uma vez só, e um saque de 12 que precisava dessa varredura debita uma vez em vez de responder saldo insuficiente.
- `StoreOutcomeUnknownHttpTests` em `Lab.Accounts.IntegrationTests`, em memória e sem infraestrutura: um depósito cujo append entra, mas cuja recarga falha, responde 503 `store.outcome_unknown` com o detalhe forte, e a repetição com a mesma chave responde 200 com um único depósito; um depósito cuja primeira leitura falha responde 503 `store.unavailable`, com um detalhe que não fala de escrita; um depósito que entra, mas cuja leitura para a resposta falha, responde 503 `store.outcome_unknown`, e a repetição devolve o resultado gravado com um único depósito; e só as escritas verificadas prometem, no OpenAPI, que a repetição nunca aplica duas vezes.

## Antes e depois

O mesmo teste rodou quatro vezes depois da mudança, com K = 16, contra o mesmo EventStoreDB. A primeira execução, com a máquina menos ocupada (load average perto de 25), foi esta:

| Modo | N | Aceitos | 409 | Retries | Vazão aceita | p50 | p95 |
|---|---|---|---|---|---|---|---|
| comum | 200 | 10 | 190 | 778 | 11,4/s | 704 ms | 833 ms |
| comum | 1000 | 25 | 975 | 3.962 | 10,4/s | 2,3 s | 2,4 s |
| quente, só os shards (5 tentativas, sem fila) | 200 | 147 | 53 | 545 | 210,6/s | 533 ms | 691 ms |
| quente, só os shards (5 tentativas, sem fila) | 1000 | 271 | 729 | 3.520 | 85,0/s | 2,5 s | 3,2 s |
| quente, padrão (fila por shard e retry com espera) | 200 | 200 | 0 | 0 | 282,3/s | 338 ms | 661 ms |
| quente, padrão (fila por shard e retry com espera) | 1000 | 1000 | 0 | 0 | 266,0/s | 1,6 s | 3,6 s |

Nas quatro execuções, com 1000 créditos:

| Modo | Aceitos | Vazão aceita | p95 |
|---|---|---|---|
| comum | 14 a 25 | 0,6 a 10,4/s | 2,4 a 23,3 s |
| quente, só os shards | 151 a 321 | 7,9 a 85,0/s | 3,2 a 17,3 s |
| quente, padrão | 1000 em três execuções, 985 em uma | 35,4 a 266,0/s | 3,6 a 27,5 s |

Como ler os números:

- Dividir em 16 shards, sozinho, já faz entrar de 10 a 20 vezes mais créditos na primeira tentativa do cliente, mas com 1000 simultâneos ainda são cerca de 60 por shard disputando, e a maioria esgota as cinco tentativas.
- A fila por shard tira a corrida dentro do processo: nenhum 409 e quase nenhum retry. Na mesma execução, a vazão aceita da conta quente ficou de 25 a 64 vezes a da conta comum.
- O p95 não melhorou. Na conta comum ele mede quanto tempo o cliente leva para receber um 409; na quente, quanto leva para o crédito entrar, e com 1000 de uma vez é fila: cada resposta lê a principal e o último evento de cada um dos 16 shards, então o custo de leitura cresce com K. Numa medida anterior, com cada shard carregado inteiro na resposta, 64 shards ficaram mais lentos que 16.
- Na execução em que só 985 entraram, a máquina estava com load average perto de 60, e as 15 respostas restantes não foram nem 200 nem 409; todos os modos tiveram respostas assim nessa execução, e a causa não foi investigada na época. O saldo e a reconciliação continuaram batendo com o que foi aceito. O incidente da seção "Quando o event store não confirma a escrita" produz exatamente esse sintoma, mas não foi confirmado que foi ele nessa execução.

A máquina estava ocupada com outras cargas o tempo todo (load average entre 20 e 60), e a mesma rodada variou muito entre execuções. Compare as linhas de uma mesma execução, não execuções diferentes. Por padrão o teste roda só com 200, para não pesar na suíte; para os dois tamanhos, rode `HOT_ACCOUNT_CREDITS=200,1000 dotnet test tests/Integration/Lab.Accounts.IntegrationTests --filter HotAccountContention --logger "console;verbosity=detailed"`.

## O que isto não prova

- Os números são de uma máquina, um nó do EventStoreDB, cliente e serviço no mesmo processo, sem repetição controlada. Não são capacidade de produção.
- A fila por shard vale dentro de um processo. Com várias réplicas, os créditos de réplicas diferentes voltam a colidir no shard; o teste sem fila simula isso no mesmo processo, mas não houve réplicas de verdade nem medida de vazão com elas.
- O contrato não mudou: não existe endpoint para marcar uma conta como quente, só a configuração, e nem endpoint de reconciliação da conta quente, que existe só como serviço de aplicação usado pelos testes.
- O SSE de uma conta quente avisa quando a principal muda (débito ou varredura), não a cada crédito num shard.
- O diário contábil e o extrato registram a varredura, não cada crédito, então entre duas varreduras o diário fica atrás do saldo reportado.
- Uma conta quente nunca volta a ser comum, e K nunca muda depois de ligado.
- Uma versão anterior do serviço não lê os eventos novos, então os serviços precisam estar nesta versão antes de qualquer conta virar quente, e não há volta para uma versão sem esses leitores depois que existirem eventos de conta quente.
- Quantos shards são o bastante, e o intervalo de varredura certo, não foram estudados além de 16 e 64 shards.
- A reprodução com o EventStoreDB limitado a 0,25 CPU rodou três vezes. Na primeira versão (sem teto), nenhum crédito gravado ficou sem 200. Na segunda (teto de 5 s desde o início), nenhuma nova decisão começava e 52 créditos gravados voltaram como 503. Na terceira (teto de 8 s desde o primeiro resultado desconhecido, o código atual), 56 novas decisões terminaram gravando, nenhum crédito gravado voltou como `store.outcome_unknown` com o store respondendo, e o `HotAccountContentionTests` passou 5 de 5 nas duas execuções sem congelamento. As falhas que sobraram vieram de congelamentos do store emulado (Rosetta a 0,25 CPU), que pararam de responder por minutos. Com prazo de 10 s e teto de 8 s, um segundo append que também estoura o prazo já passa do teto, então na prática o `MaxRedecides` de 2 vale 1 para resultados vindos de prazo estourado (INFERIDO dos spans: todos registraram uma nova decisão). Os testes unitários simulam a resposta perdida e o append atrasado com stores em memória. Nenhum teste faz o cliente gRPC lançar um `RpcException` de verdade. O predicado do `StoreFaults` é testado direto com os textos reais da reprodução, e a ligação dele com o `AppendToStreamAsync` foi conferida lendo o código e a pilha da reprodução.
- O orçamento de 5 s fica abaixo dos 30 s do `StaleAfter` com o prazo padrão de 10 s do cliente gRPC. Um prazo configurado maior pode passar dos 30 s, e aí a cópia gêmea assume a chave e roda junto, o que não duplica dinheiro (token, id derivado e revisão esperada), mas dobra a carga.
- O log de requisição (`LabLogging.Completed`) ainda registra 500 para uma requisição que lançou exceção, mesmo quando o cliente recebe 503, porque o middleware de log fica dentro do `UseExceptionHandler`.
- `Unavailable` conta como resultado desconhecido mesmo quando o pedido nem chegou a sair do cliente. Isso custa só uma recarga a mais, já que a nova decisão grava o efeito que faltava.
