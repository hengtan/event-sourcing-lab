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

O débito (saque, transferência e compra no cartão) só gasta o saldo da principal, com a mesma regra de sempre: `Balance < amount` é `account.insufficient_funds`, conferido na revisão esperada. Se a principal não tiver o bastante e a conta for quente, o handler varre os shards uma vez e tenta o débito de novo.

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
- Na execução em que só 985 entraram, a máquina estava com load average perto de 60, e as 15 respostas restantes não foram nem 200 nem 409; todos os modos tiveram respostas assim nessa execução, e a causa não foi investigada. O saldo e a reconciliação continuaram batendo com o que foi aceito.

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
