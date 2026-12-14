# Cache stampede: uma leitura por chave e expiração espalhada

Aqui você vê como o lab evita que uma chave que expira, ou que nunca esteve no cache, vire uma rajada de leituras iguais no banco, e o que isso prova ou deixa de provar. São duas peças pequenas em `Lab.Resilience`, `SingleFlight<TKey, TValue>` e `TtlJitter`, reaproveitadas nos dois caminhos cache-aside que o repositório tem.

Versão em inglês: [en/CACHE-STAMPEDE.md](en/CACHE-STAMPEDE.md).

## O problema

Num caminho cache-aside, a leitura olha o cache e, na falha, vai ao banco e preenche o cache. Se mil requisições pedem a mesma conta no instante em que a entrada some, as mil falham juntas e as mil vão ao banco pedir o mesmo documento. É o cache stampede. Ele piora quando várias chaves foram escritas juntas, por exemplo depois de um deploy ou de um replay, porque todas expiram no mesmo segundo.

## Onde o lab lê com cache-aside

| Caminho | Cache | Fonte na falha | O que mudou |
|---|---|---|---|
| Saldo exibido, `GET /accounts/{id}` sem `X-Min-Revision` (`AccountQueries.GetAsync`) | `IHotReadCache`: `InMemoryHotReadCache` ou `RedisHotReadCache`, atrás do `FailOpenHotReadCache` | Read model no Mongo (`IReadModelStore<AccountReadModel>`) | Falhas simultâneas da mesma conta compartilham uma leitura; TTL com jitter nos dois adaptadores |
| Célula do tenant no Ledger (`TenantPlacements.ResolveAsync`) | Dicionário em memória, `Ledger:Placement:CacheSeconds` | Diretório de placements no Postgres de controle | Falhas simultâneas do mesmo tenant compartilham uma leitura; validade com jitter |

O resto foi conferido e não é cache-aside: as sessões do BFF ficam no Redis como armazenamento, não como cópia de outra fonte; a cota por tenant usa o Redis como contador; e `Cache-Control: no-store` nas respostas é cabeçalho HTTP. Nenhum código usa `IMemoryCache` nem `IDistributedCache`.

## Uma leitura por chave: `SingleFlight`

O primeiro chamador que encontra a chave vazia começa a carga e registra a tarefa dela num `ConcurrentDictionary`. Quem chega enquanto a carga roda encontra essa tarefa e espera o mesmo resultado, por isso 200 falhas simultâneas da mesma conta viram uma leitura no Mongo e uma escrita no cache. A carga sai do dicionário assim que termina, antes de entregar o resultado, então a próxima falha depois disso começa uma carga nova.

Três decisões sustentam o comportamento:

- Se a carga falha, todos os que esperavam recebem a mesma exceção, e nada fica guardado: nem no cache, nem no dicionário de cargas. A chamada seguinte tenta de novo.
- Cada chamador espera com o próprio `CancellationToken` (`WaitAsync`). Quem desiste para de esperar, mas a carga compartilhada continua para os outros, já que ela roda com `CancellationToken.None`. Ou seja, um cliente que fecha a conexão não derruba a leitura de quem ainda está esperando. O custo é que uma carga cujos chamadores desistiram todos ainda vai até o fim, limitada pelos timeouts do próprio driver.
- A coalescência é por processo. Cada réplica tem o seu dicionário, então N réplicas com a mesma chave vazia fazem até N leituras, uma por réplica. Coalescer entre processos exigiria um lock distribuído, que o lab não tem.

No saldo, a carga inclui o preenchimento do cache, de modo que o `SetIfNewer` acontece uma vez por rajada. A conta quente continua fora do cache: a leitura dela também é coalescida, mas o resultado volta para quem esperava e nunca é gravado.

## Expiração espalhada: `TtlJitter`

Cada escrita aceita no cache ganha um TTL sorteado de forma uniforme entre `TTL × (1 − spread)` e `TTL × (1 + spread)`, com `spread` de 0,2 por padrão. Assim, chaves escritas no mesmo segundo expiram ao longo de uma janela, e não todas juntas. Com o TTL padrão de 5 s, cada entrada vive entre 4 s e 6 s. Um `spread` 0 desliga o jitter, e um valor fora de `[0, 1)` impede o serviço de subir.

| Chave | Padrão | Onde |
|---|---|---|
| `Cache__HotRead__TtlJitter` | 0,2 | Saldo quente, nos adaptadores em memória e Redis |
| `Ledger__Placement__CacheJitter` | 0,2 | Cache de placement do Ledger |

Isso muda um número que outras páginas citam: a defasagem máxima de um saldo servido do cache depois de uma escrita perdida passou de `TtlSeconds` para `TtlSeconds × (1 + spread)`, ou seja, 6 s com os padrões.

## O que não mudou

- Leitura com `X-Min-Revision` não passa pelo cache nem pela coalescência: ela confere o stream, espera o sinal da projeção e relê o Mongo (`FreshReads`), como antes.
- Débito nunca lê o cache. Saque, compra no cartão e transferência decidem sobre o agregado carregado do EventStoreDB, e um teste percorre as dependências de todo `ICommandHandler` do Accounts para garantir que nenhum alcança `IAccountQueries`, `IHotReadCache`, `FailOpenHotReadCache` ou `HotReadFlights`.
- A regra `SetIfNewer`, o timeout de 250 ms, o disjuntor e a queda para o Mongo com Redis fora do ar continuam como em [CACHE-QUENTE.md](CACHE-QUENTE.md).

## Como foi provado

| O quê | Teste |
|---|---|
| 200 chamadas simultâneas na mesma chave fazem exatamente uma carga, e todas recebem o valor | `SingleFlightTests` (unidade) |
| Chaves diferentes carregam cada uma a sua, e uma chave lenta não segura outra | `SingleFlightTests` |
| Carga que falha (inclusive antes do primeiro `await`) chega a todos que esperavam, não fica guardada, e a chamada seguinte carrega de novo | `SingleFlightTests` |
| Quem cancela para de esperar; a carga não é cancelada e entrega o valor aos outros | `SingleFlightTests` |
| Jitter fica dentro de ±20% em 100 mil amostras, usa a faixa inteira e respeita um `spread` configurado; 0 desliga; fora de `[0, 1)` é recusado | `SingleFlightTests` |
| 200 leituras simultâneas de uma conta sem cache fazem uma leitura no read model e uma escrita no cache | `CacheStampedeTests` (unidade) |
| Read model que falha: as 50 leituras coalescidas recebem o erro, o cache fica vazio e a leitura seguinte vai ao Mongo de novo | `CacheStampedeTests` |
| Conta quente: 100 leituras coalescidas, saldo com os shards, nada gravado no cache | `CacheStampedeTests` |
| 2000 entradas escritas no mesmo instante com TTL de 10 s: todas vivas antes de 8 s, entre 800 e 1200 vivas em 10 s, nenhuma em 12 s | `CacheStampedeTests` |
| Nenhum handler de comando do Accounts depende do cache ou das leituras coalescidas | `CacheStampedeTests` |
| 200 resoluções simultâneas do mesmo tenant (com caixa diferente) fazem uma leitura do diretório; outro tenant faz a sua; falha chega a todos e a próxima chamada pergunta de novo | `PlacementStampedeTests` (unidade) |

Os testes de coalescência foram conferidos ao contrário: com o `SingleFlight` removido do `AccountQueries`, os três testes de rajada falham.

## O que não está provado

- Coalescência entre processos ou réplicas. Ela não existe, e N réplicas fazem até N leituras por chave.
- O ganho sob carga real. Não houve teste de carga com chave expirando no meio da rajada, nem medida de quantas leituras ao Mongo a coalescência evitou em produção; também não existe métrica para isso.
- O jitter no adaptador Redis é coberto pelos testes de integração que já existiam (`RedisHotPathTests`, incluindo a expiração com TTL de 400 ms e espera de 900 ms), que passaram contra um Redis 7 local; o CI sobe um Redis antes dos testes de integração. Não há teste que meça a distribuição do `PEXPIRE` no próprio Redis.
