# Cache de leitura quente e notificador em Redis

Aqui você vê como o saldo quente e o sinal de tempo real do Accounts usam Redis, que regra mantém o cache consistente e o que foi medido. As duas peças do lado de leitura ganharam um adaptador de Redis atrás de uma porta, mas o Mongo continua sendo a fonte da verdade do read model, e o EventStoreDB, a do domínio. Sem `Redis:ConnectionString`, tudo roda em memória, como antes.

## O que existe

| Peça | Porta | Adaptadores |
|---|---|---|
| Saldo quente (`GET /accounts/{id}`) | `IHotReadCache` | `InMemoryHotReadCache` (padrão), `RedisHotReadCache` |
| Sinal do SSE (`GET /accounts/{id}/stream`) | `IAccountChangeNotifier` | `InProcessAccountChangeNotifier` (padrão), `RedisAccountChangeNotifier` |

A porta e o adaptador em memória ficam em `Lab.Accounts.Application`. Os adaptadores de Redis ficam em `Lab.Accounts.Infrastructure`, o único projeto que conhece `StackExchange.Redis`, e o teste de arquitetura proíbe a camada de aplicação e o domínio de depender desse pacote.

A configuração vem de variáveis de ambiente, em que `__` vira `:`:

| Chave | Padrão | Efeito |
|---|---|---|
| `Redis__ConnectionString` | vazio | Vazio: tudo em memória. Preenchido: os dois adaptadores de Redis. |
| `Cache__HotRead__TtlSeconds` | 5 | Vida de uma entrada desde a última escrita aceita, antes do jitter. |
| `Cache__HotRead__TtlJitter` | 0,2 | Espalha cada TTL em ±20%, de modo que, com 5 s, a entrada vive entre 4 s e 6 s ([CACHE-STAMPEDE.md](CACHE-STAMPEDE.md)). |

No Compose, `ACCOUNTS_REDIS_CONNECTION=redis:6379` liga o `accounts-api` ao serviço `redis` (perfil `core`, 128 MB, `allkeys-lru`, sem persistência, já que é cache), e `ACCOUNTS_HOT_CACHE_TTL_SECONDS` muda o TTL.

![Leitura, projeções e notificações](imagens/diagramas/account-read-path.pt.png)

*Figura: o cache quente e o notificador no caminho de leitura.*

## A regra de consistência do cache

Esta é a regra exata, que dispensa conferir a revisão no Mongo a cada leitura:

1. Só a projeção `AccountReadModelProjection` escreve de propósito no cache, e só depois que o Mongo confirmou. A ordem é Mongo, cache, notificador, por isso quem recebe o sinal do SSE e relê já encontra no cache uma revisão igual ou maior que a do sinal.
2. A escrita é `SetIfNewer`: só grava se a revisão for estritamente maior que a guardada. No Redis, isso é um script Lua (`HGET rev`, compara, `HSET`, `PEXPIRE`), atômico no servidor; no adaptador em memória, é um `AddOrUpdate` com a mesma comparação. Assim a revisão nunca regride, nem com escritores concorrentes, nem com um preenchimento lento que leu o Mongo antes.
3. A leitura é read-through. No acerto, o valor sai do cache sem tocar no Mongo; na falha, a leitura vai ao Mongo e preenche o cache com a mesma regra `SetIfNewer`. Conta inexistente não é guardada.
4. Só uma escrita aceita renova o TTL, e ler não renova. Por isso uma entrada que perdeu uma atualização morre no máximo `TtlSeconds × (1 + TtlJitter)` depois da última escrita aceita (6 s com os padrões), e a leitura seguinte vai ao Mongo. Falhas simultâneas da mesma conta num processo compartilham uma única leitura ao Mongo e um único preenchimento, como explica [CACHE-STAMPEDE.md](CACHE-STAMPEDE.md).
5. Com o Redis fora do ar, a leitura cai para o Mongo e a escrita é descartada, sem nunca virar erro para o cliente. Cada chamada tem timeout de 250 ms (`OperationTimeout`) e passa por um `CircuitBreaker` (`Lab.Resilience`): 3 falhas seguidas o abrem por 5 s, e nesse tempo o cache é pulado sem custo. Depois disso, o breaker deixa passar uma chamada de teste.

O que essa regra garante, e o que ela não garante:

- A revisão no cache nunca anda para trás e nunca passa a que o Mongo já teve, exceto depois de um rebuild de projeção (item abaixo).
- Uma resposta do cache tem no máximo `TtlSeconds × (1 + TtlJitter)` de defasagem em relação à última escrita aceita, mesmo que depois disso o Redis tenha perdido escritas.
- A regra não garante leitura forte. Entre o commit no Mongo e a escrita no cache há uma janela de milissegundos em que uma leitura devolve a revisão anterior, e, se a escrita no cache falha (Redis fora), a entrada antiga pode ser servida por até o TTL. Quem precisa de leitura forte usa `GET /accounts/{id}/ledger`, que lê do EventStoreDB e não passa pelo cache; o corpo traz `version`, e o cliente pode comparar.
- A regra também não cobre rebuild. `POST /admin/projections/{name}/rebuild` zera o Mongo e reprojeta, mas o cache não é invalidado. Como o replay reproduz as mesmas revisões, o valor guardado continua o mesmo, a menos que a lógica do projetor tenha mudado entre as versões; nesse caso, a entrada antiga vive até o TTL. Não existe `InvalidateAll`.
- O cache guarda só `AccountView` (saldo, revisão, moeda, titular, tenant). O extrato, o gasto mensal e o diário não passam por ele, e a checagem de tenant e de dono continua acontecendo depois da leitura, em cima do `AccountView` que veio do cache.

## O notificador em Redis

`RedisAccountChangeNotifier` compõe o notificador em processo, então quem está conectado na própria instância recebe pelo caminho local, sem ida e volta ao Redis. O `PUBLISH` para as outras instâncias vai com `FireAndForget`, num canal por conta (`lab:accounts:changes:{id}`), com a identidade da instância de origem dentro da mensagem para a instância não entregar duas vezes a quem já recebeu localmente.

Cada instância assina o canal de uma conta só enquanto tem ao menos um cliente SSE naquela conta (contagem de referências), e o último cliente que sai cancela a assinatura. O limite de 5 streams por cliente continua contado por instância.

Se o Redis cai, a publicação não bloqueia a projeção (`FireAndForget`) e os clientes da mesma instância continuam recebendo. Já os clientes em outras instâncias deixam de receber o push, e o console cai no polling que já existia. O endpoint do stream continua descartando revisões repetidas, por isso uma entrega duplicada é inofensiva.

## Ler a própria escrita com X-Min-Revision

Toda escrita do Accounts já devolve `version`, a revisão do stream depois do comando. Quem acabou de depositar e quer ver o saldo novo no read model manda esse número em `X-Min-Revision` no `GET /accounts/{id}` ou no `GET /accounts/{id}/statement`, e a leitura espera a projeção chegar lá antes de responder. Sem o cabeçalho, nada muda: a leitura continua passando pelo cache quente, com a defasagem descrita acima.

Com o cabeçalho, o caminho é este:

1. Um valor que não é um inteiro não negativo responde 400 `read.invalid_min_revision`.
2. A leitura confere o stream no EventStoreDB. Conta inexistente é 404, e uma revisão que o stream nunca alcançou responde 400 `read.revision_not_written` na hora, sem esperar, já que esperar não resolveria.
3. A leitura assina o notificador da conta antes de ler o Mongo, por isso uma mudança que chega entre a leitura e a espera não se perde. Se o read model já está na revisão pedida, a resposta sai na hora.
4. Caso contrário, a leitura espera o sinal que a projeção já publica depois de gravar no Mongo. Não há polling: cada leitura faz uma consulta ao Mongo antes e outra depois da espera, e a espera dura no máximo `ReadYourWrites:MaxWaitMilliseconds` (1000 ms por padrão).
5. Se a projeção chegou, a resposta é 200 com o documento relido do Mongo, sem passar pelo cache. Se não chegou, a resposta é 409 `projection.behind`, com `Retry-After: 1` e os campos `minRevision` e `currentRevision` no corpo.

O 409 foi escolhido de propósito. O 425 Too Early existe para requisições repetidas de TLS early data (RFC 8470), e um cliente HTTP pode tratá-lo de um jeito que não tem nada a ver com projeção. Um 503 diria que o serviço caiu, contaria contra o orçamento de erro e dispararia alerta, quando a leitura está certa e só chegou cedo demais. Já o 409 diz que o estado atual do recurso ainda não satisfaz o que o pedido exige, e o `Retry-After` deixa claro que é passageiro. Quem não pode esperar tem `GET /accounts/{id}/ledger`, que lê o stream.

A espera é limitada nas duas pontas: o teto de tempo vale para qualquer causa, inclusive Redis fora do ar ou uma projeção parada, e o cliente que desiste cancela a espera junto com a requisição. O custo por leitura com cabeçalho é uma leitura do stream (com snapshot), uma ou duas consultas ao Mongo e uma assinatura no notificador enquanto espera.

## Como foi provado

| O quê | Teste |
|---|---|
| Revisão igual ou menor nunca substitui; escritores concorrentes; TTL; teto de entradas | `HotReadCacheTests` (unidade) |
| Acerto não toca o Mongo; conta inexistente não é guardada; preenchimento lento não sobrescreve a projeção | `HotReadCacheTests` |
| Cache fora do ar, travado (timeout) ou com breaker aberto cai para o read model e nunca falha; o chamador que desiste não conta como falha | `HotReadCacheTests`; o teste do chamador que desiste cancela o token logo depois de chamar, e não por um timer de 50 ms, que num runner lento disparava depois do teto de 250 ms do cache e virava falha de cache |
| Entrada que perdeu uma atualização morre no TTL e o Mongo vence | `HotReadCacheTests` |
| Projeção grava no cache depois do read model e não falha com cache quebrado | `HotReadCacheTests` |
| Mesmos casos de regressão e TTL contra o Redis real, incluindo 300 escritores paralelos | `RedisHotPathTests` (integração) |
| Duas instâncias do notificador ligadas ao mesmo Redis: evento publicado em uma chega ao cliente da outra, uma vez só, e não chega a quem observa outra conta | `RedisHotPathTests` |
| Redis inalcançável (`localhost:1`): leituras vêm do read model e o notificador segue local | `RedisHotPathTests` (não exige infraestrutura) |
| API em processo com Redis: saldo cacheado depois da projeção e o stream entrega a mudança | `RedisHotPathTests` |
| Contra os containers com o `accounts-api` ligado ao Redis: `make smoke` 59/59, e `e2e/realtime.spec.ts` 5/5 | executado |
| Com o Redis parado: `make smoke` 59/59, com os avisos `Hot read cache ... failed` no log | executado |
| `X-Min-Revision`: resposta imediata quando o read model já chegou, espera que termina no sinal da revisão pedida, desistência no teto com a revisão atual, conta ainda não projetada, cancelamento pelo cliente | `FreshReadsTests` (unidade) |
| Com EventStoreDB e Mongo reais e 600 ms de atraso injetado na projeção da conta: sem o cabeçalho o saldo ainda é o antigo, com o cabeçalho a resposta é 200 com o saldo novo, e o extrato mostra o saque logo depois dele | `ReadYourWritesTests` (integração) |
| Projeção da conta parada: 409 `projection.behind` com `Retry-After: 1` depois de 0,8 s de espera, também no extrato, e 200 assim que a projeção volta | `ReadYourWritesTests` |
| Revisão nunca escrita e cabeçalho inválido respondem 400 sem esperar; conta desconhecida é 404 | `ReadYourWritesTests` |

## Latência medida

A medida vem de `HotReadLatencyTests` (`LAB_BENCH_SAMPLES=2000`), numa máquina local com um nó de cada (Mongo 7, Redis 7 em containers no Docker Desktop). A chamada é em processo ao `AccountQueries.GetAsync`, sem HTTP, sobre um documento de read model com 200 linhas de extrato, com 50 leituras de aquecimento descartadas e 2000 amostras por caso. Foram duas execuções seguidas, em ms:

| Caminho | execução | média | p50 | p95 | p99 | máx |
|---|---|---|---|---|---|---|
| Mongo (cache ignorado) | 1 | 1,92 | 0,96 | 10,46 | 11,22 | 24,76 |
| Mongo (cache ignorado) | 2 | 1,53 | 1,13 | 3,79 | 7,94 | 11,54 |
| Acerto no Redis | 1 | 0,32 | 0,28 | 0,49 | 0,74 | 10,29 |
| Acerto no Redis | 2 | 0,34 | 0,30 | 0,55 | 0,95 | 10,18 |
| Acerto em memória | 1 e 2 | 0,001 | 0,001 | 0,001 | 0,002 | 0,019 |

Leia esses números com cuidado:

- É loopback, num nó, sem concorrência e sem carga, então não diz nada sobre produção, rede entre máquinas nem Redis em cluster.
- A cauda do Mongo variou bastante entre as duas execuções (p95 de 10,46 ms para 3,79 ms), e não investiguei a causa. A mediana do Redis é cerca de 3 a 4 vezes menor que a do Mongo, enquanto a cauda do Mongo é o que mais muda. Ou seja, o número serve como ordem de grandeza, não como garantia.
- O ganho depende do tamanho do documento. O `AccountView` guardado no cache é pequeno, enquanto o Mongo devolve o documento com o extrato inteiro e o `AccountQueries.GetAsync` descarta o extrato depois, de modo que, com um documento menor, a diferença encolhe.
- Não medi o efeito sob escrita contínua nem a taxa de acerto real em tráfego de usuário.

## Limites

- Não foi feito teste de carga nem de falha do Redis no meio de uma rajada de escritas.
- Duas instâncias do `accounts-api` rodando projeções ao mesmo tempo contra o mesmo Mongo não foram testadas. A prova de entrega entre instâncias é feita no nível do notificador, com dois objetos e um Redis, e não com dois processos da API.
- A ordem entre eventos de uma mesma conta no Pub/Sub é a do Redis para uma conexão. Entre `PUBLISH` de instâncias diferentes não há ordem global, e o endpoint trata isso descartando revisões que não são maiores que a última enviada.
- A conexão com o Redis no Compose não tem autenticação nem TLS, e ele escuta só em `127.0.0.1` do host e na rede do Compose.
- A espera do `X-Min-Revision` foi provada num processo só. Com o notificador em Redis ligado, o teste passa, mas o sinal chega pelo caminho local da mesma instância; o caso de a projeção rodar numa réplica e a leitura em outra não foi testado. Também não há métrica para quantas leituras terminam em 409.
- A métrica `lab_cache_reads_total{outcome}` (`hit`, `miss`, `error`, `bypassed`) existe, mas não tem painel nem alerta.
