# Cache de leitura quente e notificador em Redis

Duas peças do lado de leitura de Accounts ganharam adaptador de Redis atrás de uma porta. O Mongo continua sendo a fonte da verdade do read model, e o EventStoreDB a do domínio. Sem `Redis:ConnectionString` tudo roda em memória, como antes.

## O que existe

| Peça | Porta | Adaptadores |
|---|---|---|
| Saldo quente (`GET /accounts/{id}`) | `IHotReadCache` | `InMemoryHotReadCache` (padrão), `RedisHotReadCache` |
| Sinal do SSE (`GET /accounts/{id}/stream`) | `IAccountChangeNotifier` | `InProcessAccountChangeNotifier` (padrão), `RedisAccountChangeNotifier` |

A porta e o adaptador em memória ficam em `Lab.Accounts.Application`. Os adaptadores de Redis ficam em `Lab.Accounts.Infrastructure`, o único projeto que conhece `StackExchange.Redis`. O teste de arquitetura proíbe a camada de aplicação e o domínio de depender desse pacote.

Configuração (variáveis de ambiente, `__` vira `:`):

| Chave | Padrão | Efeito |
|---|---|---|
| `Redis__ConnectionString` | vazio | Vazio: tudo em memória. Preenchido: os dois adaptadores de Redis. |
| `Cache__HotRead__TtlSeconds` | 5 | Vida máxima de uma entrada desde a última escrita aceita. |

No Compose, `ACCOUNTS_REDIS_CONNECTION=redis:6379` liga o `accounts-api` ao serviço `redis` (perfil `core`, 128 MB, `allkeys-lru`, sem persistência: é cache). `ACCOUNTS_HOT_CACHE_TTL_SECONDS` muda o TTL.

![Leitura, projeções e notificações](imagens/diagramas/account-read-path.pt.png)

*Figura: o cache quente e o notificador no caminho de leitura.*

## A regra de consistência do cache

A regra exata, sem verificação de revisão no Mongo a cada leitura:

1. Só a projeção `AccountReadModelProjection` escreve de propósito no cache, e só depois que o Mongo confirmou. A ordem é Mongo, cache, notificador. Quem recebe o sinal do SSE e relê já encontra no cache uma revisão igual ou maior que a do sinal.
2. A escrita é `SetIfNewer`: só grava se a revisão é estritamente maior que a guardada. No Redis isso é um script Lua (`HGET rev`, compara, `HSET`, `PEXPIRE`), atômico no servidor. No adaptador em memória é um `AddOrUpdate` com a mesma comparação. A revisão nunca regride, nem com escritores concorrentes, nem com um preenchimento lento que leu o Mongo antes.
3. Leitura é read-through. Acerto devolve o valor do cache sem tocar no Mongo. Falha lê o Mongo e preenche o cache com a mesma regra `SetIfNewer`. Conta inexistente não é guardada.
4. O TTL só é renovado por uma escrita aceita. Ler não renova. Uma entrada que perdeu uma atualização morre no máximo `TtlSeconds` depois da última escrita aceita, e a leitura seguinte vai ao Mongo.
5. Redis fora do ar: a leitura cai para o Mongo e a escrita é descartada, nunca vira erro para o cliente. Cada chamada tem timeout de 250 ms (`OperationTimeout`) e passa por um `CircuitBreaker` (`Lab.Resilience`): 3 falhas seguidas abrem por 5 s, e nesse tempo o cache é pulado sem custo. Depois o breaker deixa passar uma chamada de teste.

O que isso garante e o que não garante:

- Garante: a revisão no cache nunca anda para trás e nunca passa a que o Mongo já teve, exceto após rebuild de projeção (item abaixo).
- Garante: uma resposta do cache tem no máximo `TtlSeconds` de defasagem em relação à última escrita aceita, mesmo que depois disso o Redis tenha perdido escritas.
- Não garante: leitura forte. Entre o commit no Mongo e a escrita no cache há uma janela de milissegundos em que uma leitura devolve a revisão anterior. Se a escrita no cache falha (Redis fora), a entrada antiga pode ser servida por até o TTL. Quem precisa de leitura forte usa `GET /accounts/{id}/ledger`, que lê do EventStoreDB e não passa pelo cache. O corpo traz `version`, e o cliente pode comparar.
- Não cobre rebuild: `POST /admin/projections/{name}/rebuild` zera o Mongo e reprojeta. O cache não é invalidado. Como o replay reproduz as mesmas revisões, o valor guardado é o mesmo, a menos que a lógica do projetor tenha mudado entre as versões. Nesse caso a entrada antiga vive até o TTL. Não existe `InvalidateAll`.
- O cache guarda só `AccountView` (saldo, revisão, moeda, titular, tenant). O extrato, o gasto mensal e o diário não passam por ele. A checagem de tenant e de dono continua depois da leitura, em cima do `AccountView` que veio do cache.

## O notificador em Redis

`RedisAccountChangeNotifier` compõe o notificador em processo. Quem está conectado na própria instância recebe pelo caminho local, sem ida e volta ao Redis. O `PUBLISH` para as outras instâncias vai com `FireAndForget`, num canal por conta (`lab:accounts:changes:{id}`), com a identidade da instância de origem dentro da mensagem para a instância não entregar duas vezes a quem já recebeu localmente.

Cada instância assina o canal de uma conta só enquanto tem ao menos um cliente SSE naquela conta (contagem de referências). O último cliente que sai cancela a assinatura. O limite de 5 streams por cliente continua contado por instância.

Se o Redis cai: a publicação não bloqueia a projeção (`FireAndForget`) e os clientes da mesma instância continuam recebendo. Clientes em outras instâncias deixam de receber o push. O console cai no polling que já existia. O endpoint do stream ainda descarta revisões repetidas, então uma entrega duplicada é inofensiva.

## Como foi provado

| O quê | Teste |
|---|---|
| Revisão igual ou menor nunca substitui; escritores concorrentes; TTL; teto de entradas | `HotReadCacheTests` (unidade) |
| Acerto não toca o Mongo; conta inexistente não é guardada; preenchimento lento não sobrescreve a projeção | `HotReadCacheTests` |
| Cache fora do ar, travado (timeout) ou com breaker aberto cai para o read model e nunca falha; o chamador que desiste não conta como falha | `HotReadCacheTests` |
| Entrada que perdeu uma atualização morre no TTL e o Mongo vence | `HotReadCacheTests` |
| Projeção grava no cache depois do read model e não falha com cache quebrado | `HotReadCacheTests` |
| Mesmos casos de regressão e TTL contra o Redis real, incluindo 300 escritores paralelos | `RedisHotPathTests` (integração) |
| Duas instâncias do notificador ligadas ao mesmo Redis: evento publicado em uma chega ao cliente da outra, uma vez só, e não chega a quem observa outra conta | `RedisHotPathTests` |
| Redis inalcançável (`localhost:1`): leituras vêm do read model e o notificador segue local | `RedisHotPathTests` (não exige infraestrutura) |
| API em processo com Redis: saldo cacheado depois da projeção e o stream entrega a mudança | `RedisHotPathTests` |
| Contra os containers com o `accounts-api` ligado ao Redis: `make smoke` 59/59, e `e2e/realtime.spec.ts` 5/5 | executado |
| Com o Redis parado: `make smoke` 59/59, com os avisos `Hot read cache ... failed` no log | executado |

## Latência medida

Medido por `HotReadLatencyTests` (`LAB_BENCH_SAMPLES=2000`): máquina local, um nó de cada (Mongo 7, Redis 7 em containers no Docker Desktop), chamada em processo ao `AccountQueries.GetAsync` sem HTTP, documento de read model com 200 linhas de extrato, 50 leituras de aquecimento descartadas, 2000 amostras por caso. Duas execuções seguidas, em ms:

| Caminho | execução | média | p50 | p95 | p99 | máx |
|---|---|---|---|---|---|---|
| Mongo (cache ignorado) | 1 | 1,92 | 0,96 | 10,46 | 11,22 | 24,76 |
| Mongo (cache ignorado) | 2 | 1,53 | 1,13 | 3,79 | 7,94 | 11,54 |
| Acerto no Redis | 1 | 0,32 | 0,28 | 0,49 | 0,74 | 10,29 |
| Acerto no Redis | 2 | 0,34 | 0,30 | 0,55 | 0,95 | 10,18 |
| Acerto em memória | 1 e 2 | 0,001 | 0,001 | 0,001 | 0,002 | 0,019 |

Leia com cuidado:

- É loopback, um nó, sem concorrência e sem carga. Não diz nada sobre produção, rede entre máquinas, nem sobre Redis em cluster.
- A cauda do Mongo variou bastante entre as duas execuções (p95 de 10,46 ms para 3,79 ms) e não investiguei a causa. A mediana do Redis é cerca de 3 a 4 vezes menor que a do Mongo; a cauda do Mongo é o que mais muda. O número serve como ordem de grandeza, não como garantia.
- O ganho depende do tamanho do documento: o `AccountView` guardado no cache é pequeno, enquanto o Mongo devolve o documento com o extrato inteiro e o `AccountQueries.GetAsync` descarta o extrato depois. Com documento menor, a diferença encolhe.
- Não medi o efeito sob escrita contínua nem a taxa de acerto real em tráfego de usuário.

## Limites

- Não foi feito teste de carga nem de falha do Redis no meio de uma rajada de escritas.
- Duas instâncias do `accounts-api` rodando projeções ao mesmo tempo contra o mesmo Mongo não foram testadas. A prova de entrega entre instâncias é no nível do notificador, com dois objetos e um Redis, não com dois processos da API.
- A ordem entre eventos de uma mesma conta no Pub/Sub é a do Redis para uma conexão. Entre `PUBLISH` de instâncias diferentes não há ordem global, e o endpoint trata isso descartando revisões que não são maiores que a última enviada.
- Sem autenticação nem TLS na conexão com o Redis no Compose: ele escuta só em `127.0.0.1` do host e na rede do Compose.
- Métrica `lab_cache_reads_total{outcome}` (`hit`, `miss`, `error`, `bypassed`) existe, sem painel nem alerta.
