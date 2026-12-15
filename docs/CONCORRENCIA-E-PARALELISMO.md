# Concorrência e paralelismo: I/O bound contra CPU bound

Esta página mostra, com dois exemplos que rodam no lab e com os testes que os provam, quando `async` ajuda e quando não ajuda. No primeiro, uma cotação de câmbio espera três provedores remotos ao mesmo tempo e paga só o tempo do mais lento. No segundo, o hash de senha com Argon2id ocupa CPU e memória de verdade, e por isso o Identity limita quantos rodam juntos em vez de confiar no `await`.

Versão em inglês: [en/CONCURRENCY-AND-PARALLELISM.md](en/CONCURRENCY-AND-PARALLELISM.md).

## Threads, trocas de contexto e o que o `await` libera

Uma thread é uma linha de execução que o sistema operacional agenda num núcleo. Quando há mais threads prontas do que núcleos, o sistema alterna entre elas: salva registradores e pilha de uma, carrega os da outra e segue. Essa troca de contexto custa microssegundos e, pior, esfria os caches do processador, de modo que mil threads disputando oito núcleos fazem menos trabalho útil do que oito threads bem ocupadas.

O ASP.NET Core atende requisições com o pool de threads do .NET, que começa com uma thread por núcleo e só cria mais aos poucos, quando percebe que as existentes estão presas. Por isso o recurso que importa é a thread do pool, e a pergunta certa sobre cada trecho de código é se ele precisa de uma thread enquanto espera.

Num trabalho I/O bound, a maior parte do tempo é espera: uma resposta de rede, uma leitura de disco, um banco. O `await` sobre uma operação dessas devolve a thread ao pool, e o sistema operacional avisa quando o dado chega. Ou seja, mil chamadas HTTP pendentes não ocupam mil threads, e várias chamadas independentes podem esperar juntas com `Task.WhenAll`, de forma que o tempo total vira o da mais lenta, e não a soma.

Num trabalho CPU bound, não existe espera para liberar. Calcular um hash é instrução atrás de instrução, e quem calcula é uma thread num núcleo do começo ao fim. Colocar esse cálculo atrás de um `await Task.Run(...)` só muda qual thread do pool fica presa, e disparar mais cálculos do que núcleos só acrescenta troca de contexto. O que protege o serviço é limitar quantos cálculos rodam ao mesmo tempo e recusar cedo o excedente.

## Exemplo I/O bound: cotação de câmbio com três provedores

`GET /fx/quotes?from=USD&to=BRL&amountMinor=10000` no Transfers pergunta a três mesas de câmbio simuladas qual a taxa e devolve a melhor. As mesas são `FakeFxProvider` (`src/BuildingBlocks/Lab.Providers/Fx`), que esperam uma latência injetada com `Task.Delay`, exatamente como uma leitura de socket: sem segurar thread e respeitando o cancelamento.

O `FxQuoteBroker` faz o trabalho em quatro passos:

1. Valida o par de moedas e o valor antes de chamar qualquer provedor, assim uma entrada ruim não custa nenhuma chamada remota.
2. Dispara as três chamadas de uma vez e espera todas com `Task.WhenAll`. Cada chamada tem o próprio prazo (`Fx:PerProviderTimeoutMs`, 800 ms por padrão), ligado ao cancelamento da requisição, de modo que um provedor travado é cortado no prazo dele e um cliente que desiste cancela todas as chamadas ainda pendentes. O prazo vale sobre a própria espera, e não só sobre o token, por isso até um provedor que ignora o cancelamento para de segurar a cotação quando o prazo vence, e o broker cancela a chamada antes de seguir.
3. Classifica cada resposta como `quoted`, `timed_out`, `failed` ou `not_quoted` e escolhe a maior taxa entre as que chegaram. Uma exceção inesperada de um provedor conta como `failed` daquele provedor e não derruba a cotação inteira. Um empate fica com o nome em ordem ordinal, para o resultado ser determinístico.
4. Converte o valor em unidade menor de origem para unidade menor de destino. A taxa é um `long` multiplicado por 1.000.000 (`RateMicros`), e a conta usa `Int128` com arredondamento em direção a zero, então nenhum `double` toca o dinheiro. Se o resultado, ou o produto intermediário que leva até ele, não cabe, a cotação é recusada em vez de estourar. A multiplicação em `Int128` é verificada (`checked`), porque sem isso uma taxa absurda vinda de um provedor daria a volta em silêncio e viraria um valor negativo.

Falha parcial não derruba a cotação: basta um provedor responder. A resposta lista como cada provedor se saiu, o que deixa visível quem está lento ou fora do ar. Se nenhum responde a tempo, a resposta é 503 com `Retry-After`, como o resto do lab faz para um recurso indisponível.

| Chave | Padrão | O que faz |
|---|---|---|
| `Fx__PerProviderTimeoutMs` | 800 | Prazo de cada provedor, contado a partir do disparo |
| `Fx__Providers__N__Name` | `alpha`, `bravo`, `charlie` | Nome de cada mesa simulada |
| `Fx__Providers__N__LatencyMs` | 80, 150, 250 | Latência injetada |
| `Fx__Providers__N__SpreadBps` | 40, 25, 10 | Spread sobre a taxa média, em pontos-base |
| `Fx__Providers__N__Behavior` | `Answer` | `Answer`, `Fail` (503 do provedor) ou `Hang` (nunca responde) |

As taxas médias das mesas são uma tabela fixa em `FxQuotes.MidRatesMicros`. Elas servem para o exemplo e não são cotação de mercado.

## Exemplo CPU bound: o portão do Argon2id no Identity

Cada login e cada cadastro calculam um Argon2id, que com os parâmetros padrão ocupa 64 MiB e três passadas. Um login para e-mail desconhecido também calcula, contra um hash fictício, para não revelar quais contas existem pelo tempo de resposta. Esse cálculo é CPU e memória do início ao fim, então uma rajada de logins sem limite faz duas coisas ruins: prende threads do pool, e o pool reage criando mais threads, o que gera troca de contexto e atrasa todas as outras requisições do processo; e soma 64 MiB por hash em andamento, de modo que 100 logins simultâneos pedem 6,4 GiB.

O `HashingGate` (`src/Services/Identity/Lab.Identity/HashingGate.cs`) envolve todo cálculo de Argon2id do `IdentityService`: o hash do cadastro, a verificação do login, o hash fictício, a atualização de hash antigo depois de um login bom e o hash da nova senha na redefinição. Ele funciona assim:

- Um `SemaphoreSlim` com `MaxConcurrent` vagas. O tamanho padrão é o menor entre o número de núcleos e o orçamento de memória dividido pela memória de um hash (`PasswordHashing:Gate:MemoryBudgetMiB`, 512 MiB por padrão, o que dá 8 vagas com 64 MiB), e nunca menos de uma.
- Uma fila curta: até `MaxQueued` chamadores (quatro vezes as vagas, por padrão) esperam no máximo `QueueWaitMs` (2 s) por uma vaga. A espera é um `await` de verdade, então quem está na fila não segura thread.
- Quem passa do limite da fila, ou espera além do prazo, recebe na hora o erro `identity.hashing_saturated`, que vira 503 com `Retry-After` (`RetryAfterSeconds`, 1 s por padrão). Nada foi alterado, então repetir a mesma requisição é seguro.
- Um login recusado pelo portão não conta como tentativa errada, porque a senha nem foi conferida. Assim uma rajada não bloqueia a conta de ninguém.
- Na redefinição de senha, o hash da nova senha passa pelo portão antes de o token ser gasto. Por isso, quando o portão recusa, a resposta é 503 com `Retry-After`, a senha antiga continua valendo e o mesmo link funciona na nova tentativa.
- Se o portão recusa só a atualização de um hash antigo, o login segue com o hash antigo, e a atualização fica para o próximo login.

| Chave | Padrão | O que faz |
|---|---|---|
| `PasswordHashing__Gate__MemoryBudgetMiB` | 512 | Memória que os hashes simultâneos podem somar; entra no cálculo das vagas |
| `PasswordHashing__Gate__MaxConcurrent` | calculado | Fixa as vagas e ignora o cálculo |
| `PasswordHashing__Gate__MaxQueued` | 4 × vagas | Quantos podem esperar por uma vaga |
| `PasswordHashing__Gate__QueueWaitMs` | 2000 | Quanto tempo um chamador espera na fila |
| `PasswordHashing__Gate__RetryAfterSeconds` | 1 | Valor do `Retry-After` na recusa |

O limite de taxa por IP do login (10 por minuto) continua valendo e vem antes. Ele protege contra um cliente insistente, enquanto o portão protege o processo contra a soma de muitos clientes legítimos ao mesmo tempo.

## Uma medida pequena

O teste `Benchmark_a_burst_of_real_argon2id_hashes_with_and_without_the_gate` calcula 24 hashes Argon2id reais com o mínimo da OWASP (19 MiB, duas passadas, uma lane), primeiro todos de uma vez com `Task.Run` e depois atrás de um portão de 3 vagas (orçamento de 64 MiB), e imprime o resultado. Em três execuções num notebook de 8 núcleos que rodava outros trabalhos ao mesmo tempo, o resultado foi este:

| Execução | Sem portão | Com portão de 3 vagas |
|---|---|---|
| 1 | 1320 ms, 24 hashes em andamento no pico, até 456 MiB | 875 ms, 3 em andamento no pico, até 57 MiB |
| 2 | 819 ms, 24 no pico, até 456 MiB | 618 ms, 3 no pico, até 57 MiB |
| 3 | 856 ms, 24 no pico, até 456 MiB | 803 ms, 3 no pico, até 57 MiB |

Dá para ler duas coisas daí. Sem portão, o pool chegou a 24 hashes simultâneos com só 8 núcleos, ou seja, criou threads além dos núcleos e pagou troca de contexto, e a memória de Argon2id em uso subiu oito vezes. Com o portão, a rajada terminou no mesmo tempo ou menos nessas execuções, com um oitavo da memória. A memória da tabela é a conta `hashes em andamento × memória do Argon2id`, e não uma medida do processo. Três execuções numa máquina compartilhada não são um benchmark estatístico, por isso o teste afirma só o limite de vagas e imprime os tempos sem compará-los.

## Como foi provado

| O quê | Teste |
|---|---|
| Três provedores de 200, 400 e 600 ms juntos levam pelo menos 580 ms e menos de 1 s, enquanto a soma seria 1,2 s | `FxQuoteBrokerTests.Three_providers_asked_together_cost_about_the_slowest_one_not_the_sum` (unidade) |
| Os mesmos provedores esperados um a um levam pelo menos 1,18 s | `FxQuoteBrokerTests.The_same_providers_awaited_one_by_one_cost_the_sum` |
| A maior taxa vence e o valor sai em unidade menor (100,00 USD a 5,4321 viram 543,21 BRL) | `FxQuoteBrokerTests` |
| Um provedor travado é cortado no prazo, o cancelamento chega até ele e os outros respondem | `FxQuoteBrokerTests` |
| Provedor que falha e provedor que não cota o par ficam registrados, e a melhor das outras vence | `FxQuoteBrokerTests` |
| Nenhuma resposta a tempo vira erro `Unavailable` com `RetryAfter`; cliente que desiste cancela tudo | `FxQuoteBrokerTests` |
| Conversão respeita o expoente de cada moeda (BRL, USD, JPY), arredonda para zero e recusa estouro, inclusive quando o produto intermediário passaria do `Int128` | `FxQuoteBrokerTests` |
| Um provedor que ignora o token de cancelamento é cortado no prazo, e um que lança uma exceção inesperada, antes ou depois do primeiro `await`, vira `failed` sem derrubar a cotação | `FxQuoteBrokerTests` |
| O endpoint, com Postgres real, responde em cerca do provedor mais lento e escolhe o menor spread | `FxQuoteTests` (integração) |
| Pelo endpoint, provedor travado aparece como `timed_out`, provedor em falha como `failed`, e a cotação sai | `FxQuoteTests` |
| Pelo endpoint, nenhuma resposta vira 503 com `Retry-After`; par igual ou valor zero viram 400; sem token, 401 | `FxQuoteTests` |
| As vagas são o menor entre núcleos e orçamento de memória por hash, com mínimo de um | `HashingGateTests` (unidade) |
| 32 chamadas num portão de 2 vagas nunca passam de 2 em andamento | `HashingGateTests` |
| Com vagas e fila cheias, o próximo é recusado em menos de 1 s com `Retry-After` e o trabalho dele não roda | `HashingGateTests` |
| Quem espera além do prazo é recusado; quem cancela na fila sai dela e não roda; um trabalho que lança exceção devolve a vaga | `HashingGateTests` |
| Login recusado pelo portão não conta tentativa errada nem bloqueia a conta; cadastro e e-mail desconhecido também são recusados | `HashingGateTests` |
| Redefinição recusada pelo portão mantém a senha antiga e o link continua valendo para a próxima tentativa | `HashingGateTests` |
| 24 logins simultâneos num portão de 1 vaga sem fila: alguns 200, os outros 503 com `Retry-After: 2`, nenhum 500, pico de 1 hash | `HashingGateTests` (integração do Identity) |
| A configuração calcula as vagas pelo orçamento e recusa `MaxConcurrent` 0 | `HashingGateTests` (integração do Identity) |

## O que ainda não foi provado

- Que o portão evita a falta de threads no pool sob carga real. Nenhum teste mede a latência de outras requisições durante uma rajada de logins, nem a contagem de threads do pool, então essa parte é o raciocínio desta página, não uma medida.
- O consumo de memória do processo. A tabela da medida multiplica hashes em andamento pela memória do Argon2id e não lê o uso real de memória, nem a coleta de lixo.
- O efeito das lanes do Argon2id. Com `Parallelism` maior que 1, a biblioteca pode usar mais de uma thread por hash, e o cálculo das vagas conta um núcleo por hash. Nenhum teste verifica quantas threads um hash usa.
- O caminho em que o portão recusa só a atualização de um hash antigo e o login segue com o hash antigo. O código faz isso, mas nenhum teste consegue ocupar o portão exatamente entre a verificação e a atualização, então esse comportamento não tem teste próprio.
- O portão é por processo. Com N réplicas, o limite total é N vezes o de uma, e não há coordenação entre elas.
- Os provedores de câmbio são simulados. Não há cliente HTTP real, nem retry, nem disjuntor por provedor, nem cache de cotação, e a tabela de taxas é fixa e não é cotação de mercado. A cotação também não é usada por nenhuma transferência: é só uma leitura.
- Os testes de tempo usam relógio real e margens largas para aguentar uma máquina ocupada. Eles provam a forma (o mais lento contra a soma), não um número exato de latência.
