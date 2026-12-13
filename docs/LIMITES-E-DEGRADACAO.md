# Limites de requisição e degradação graciosa

Três defesas, todas em `Lab.Web`, ligadas pelo mesmo `AddLabWeb` e `UseLabWeb`, nesta ordem no pipeline:

1. **Limite de taxa** (`RateLimiting.cs`): quanto cada chamador pode pedir por minuto. Estouro devolve **429** `rate_limited`. Vale em todo serviço, com o estado na memória de cada instância.
2. **Cota de escrita por tenant** (`TenantQuota.cs`): quantas escritas o tenant inteiro pode fazer por janela, somando todos os chamadores e todas as réplicas, com o estado no Redis. Estouro devolve **429** `tenant_quota_exceeded`. Ligada só onde `TenantQuota:Enabled` é verdadeiro (no Compose, Accounts e Transfers).
3. **Teto de escritas simultâneas** (`WriteCapacity.cs`): quantas escritas o serviço aceita ao mesmo tempo. Sem vaga em até 1 s, devolve **503**, rápido, em vez de deixar a requisição esperar até estourar o timeout.

Não existe framework novo aqui. É o `Microsoft.AspNetCore.RateLimiting`, um script Lua no Redis e um `SemaphoreSlim`.

## Limite de taxa

| Regra | Aplica a | Janela deslizante (6 segmentos) | Padrão |
|---|---|---|---|
| `RateLimit:Global` | toda rota não isenta | por chamador | 600 por 60 s |
| `RateLimit:Write` | operações que exigem `Idempotency-Key` (depósito, saque, cartão, transferência, pedido, payout, etc.), somada à global | por chamador | 120 por 60 s |
| `RateLimit:Login`, `RateLimit:Register`, `RateLimit:Refresh`, `RateLimit:Confirm` e `RateLimit:Resend` | só o Identity, janela fixa por endereço | por endereço | 10, 5, 30, 10 e 3 por 60 s |

A regra de escrita é descoberta pelo próprio contrato: o marcador que já gera o cabeçalho `Idempotency-Key` no OpenAPI (`RequiresIdempotencyKey`) é o que liga a janela mais estrita. Uma operação nova de escrita herda o limite sem ninguém lembrar de configurar.

**Quem é o chamador.** O `sub` do token quando há um cliente autenticado (`customer:{sub}`), senão o endereço do cliente (`ip:{endereço}`), com a mesma `ClientAddress` do Identity: o `X-Forwarded-For` só vale quando a conexão vem de um proxy configurado em `Proxy:TrustedProxies` ou `Proxy:TrustedNetworks`. O limitador roda depois da autenticação, por isso enxerga o `sub`.

**Nunca limitados por esta regra:**

- tokens com o papel `service` (as chamadas entre serviços, como a saga de transferência chamando Accounts). Sem isso uma rajada de clientes faria a saga levar 429 e travar;
- `/health`, `/metrics`, `/openapi`;
- fluxos SSE (`/stream` ou `Accept: text/event-stream`). Eles têm teto próprio, `Streams:MaxPerCustomer`, que devolve 429 com o seu próprio corpo.

**Configuração** (a chave `__` vira `:`). Valor menor que 1 impede o serviço de subir.

| Variável do Compose | Chave | Padrão |
|---|---|---|
| `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_GLOBAL_WINDOW_SECONDS` | `RateLimit:Global` | 600, 60 |
| `RATE_LIMIT_WRITE_PERMIT`, `RATE_LIMIT_WRITE_WINDOW_SECONDS` | `RateLimit:Write` | 120, 60 |
| `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`, `RATE_LIMIT_REFRESH_PERMIT` | só Identity | 10, 5, 30 |
| `CAPACITY_WRITE_CONCURRENCY` | `Capacity:WriteConcurrency` | 128 |
| `CAPACITY_QUEUE_WAIT_MS` | `Capacity:QueueWaitMs` | 1000 |

O Identity mantém 300 por minuto na regra global pelo Compose (login e cadastro são o alvo de abuso).

## Cota de escrita por tenant

O limite por chamador não protege um tenant do outro: mil clientes de um banco parceiro, cada um dentro dos seus 120 por minuto, ainda podem ocupar todas as vagas de escrita, e com N réplicas cada limite vale N vezes. A cota por tenant fecha essas duas brechas para as escritas.

**O que conta.** As mesmas operações da regra de escrita (`IsWrite`: as que exigem `Idempotency-Key` e, no BFF, os métodos não seguros). No Compose a cota está ligada em Accounts (abrir conta, depósito, saque, cartão) e em Transfers (`POST /transfers`). Não está ligada no BFF, de propósito: uma escrita que passa pelo BFF e depois por Accounts contaria duas vezes no mesmo balde.

**Quem é o tenant.** O `tenant` do token. Sem token não há cota de tenant (a escrita leva 401 antes, ou cai no limite por endereço). Com a autenticação desligada (testes, `dotnet run` sem chave) o tenant é `default`. Tokens com o papel `service` ficam fora, como no limite por chamador: a saga chamando Accounts não gasta a cota do tenant uma segunda vez, porque o `POST /transfers` já gastou.

**O algoritmo.** Um balde de fichas por tenant (`lab:quota:write:{tenant}` no Redis), que se enche inteiro uma vez por janela. Um único script Lua lê, reabastece e tira uma ficha, com o relógio do próprio Redis (`TIME`), então duas réplicas com relógios diferentes tiram do mesmo orçamento sem corrida. A conta é toda em inteiros: o nível fica em fichas vezes milissegundos, um balde cheio vale `cota × janela_ms`, cada escrita custa `janela_ms` e cada milissegundo devolve `cota`. A mesma aritmética existe em C# (`TokenBucket.Take`), usada pela loja em memória e pelos testes de unidade. A chave expira depois de uma janela, quando o balde já estaria cheio de novo.

Comparado com a janela deslizante do limite por chamador, o balde permite uma rajada de até a cota inteira depois de um período ocioso e depois segura a taxa média. Para um tenant (muitos chamadores somados) esse é o comportamento desejado; para um chamador sozinho, a janela deslizante continua.

**De onde vem o limite.** Do catálogo de tenants: `Tenants:{id}:Settings:WriteQuota`. Quem não define herda `TenantQuota:DefaultWriteQuota`, 3.000 por janela de 60 s (50 por segundo, contra 120 por minuto de um chamador). Um tenant fora do catálogo usa o padrão. Cota menor que 1 ou maior que 1.000.000, janela fora de 1 a 3.600 s ou modo de falha desconhecido impedem o serviço de subir.

| Variável do Compose | Chave | Padrão |
|---|---|---|
| `TENANT_QUOTA_ENABLED` | `TenantQuota:Enabled` | `true` no Compose, `false` no código |
| `TENANT_QUOTA_REDIS` | `TenantQuota:Redis` (senão `Redis:ConnectionString`) | `redis:6379` |
| `TENANT_WRITE_QUOTA` | `TenantQuota:DefaultWriteQuota` | 3000 |
| `TENANT_QUOTA_WINDOW_SECONDS` | `TenantQuota:WindowSeconds` | 60 |
| `TENANT_QUOTA_WHEN_STORE_UNAVAILABLE` | `TenantQuota:WhenStoreUnavailable` | `open` |
| (sem variável) | `TenantQuota:StoreTimeoutMs`, `TenantQuota:BreakSeconds` | 250, 5 |

Ligada e sem nenhum Redis configurado, a cota usa uma loja em memória: vale por processo, como o limite por chamador.

**Redis fora do ar: falha aberta, por decisão.** Se o Redis não responde em 250 ms, ou dá erro, a escrita segue sem a cota e um disjuntor pula o Redis por 5 s (o mesmo desenho do cache quente). O motivo, para escritas que movem dinheiro:

- A cota protege a justiça entre tenants e a capacidade, não a correção do dinheiro. A correção não depende do Redis: `Idempotency-Key`, revisão esperada no stream, lançamento que soma zero e checagem de saldo continuam valendo com o Redis caído.
- Falhar fechado faria do Redis, que neste lab não tem réplica, um ponto único de parada para todo depósito, saque e transferência. Uma queda do cache viraria uma queda de pagamentos.
- Sem a cota, um tenant barulhento ainda esbarra no limite por chamador (por réplica), no teto de 128 escritas simultâneas por réplica e no teto de 2.000 transferências em andamento por tenant, que fica no Postgres.

O risco aceito: durante a queda, um tenant pode passar da sua cota em até o que os limites por chamador de todas as réplicas deixam. A queda aparece na métrica `lab.tenant_quota.store_unavailable{mode="open"}` e num aviso no log. Quem preferir o contrário escolhe `TenantQuota:WhenStoreUnavailable=closed`: a escrita recebe 503 `tenant_quota_unavailable` com `Retry-After: 1` e nada é feito, então a mesma `Idempotency-Key` pode ser reenviada.

**Métricas.** `lab.tenant_quota.rejections` (no Prometheus, `lab_tenant_quota_rejections_total`) conta os 429 por `tenant`; um id fora do catálogo vira `other`, para a cardinalidade ficar limitada. `lab.tenant_quota.store_unavailable` conta as decisões tomadas sem o Redis, por `mode`.

## O contrato das respostas

Igual em todos os serviços.

| Status | `title` (código estável) | Cabeçalho | Corpo |
|---|---|---|---|
| 429 | `rate_limited` | `Retry-After: n` (segundos, no mínimo 1) | `application/problem+json` com `retryAfterSeconds` igual ao cabeçalho |
| 429 | `tenant_quota_exceeded` | `Retry-After: n` (até a próxima ficha do tenant) | `application/problem+json` com `retryAfterSeconds`, `tenant`, `quota` e `windowSeconds` |
| 503 | `service_saturated` | `Retry-After: 1` | `application/problem+json` com `retryAfterSeconds` |
| 503 | `tenant_quota_unavailable` (só com a falha fechada) | `Retry-After: 1` | `application/problem+json` com `retryAfterSeconds` |

O `title` separa os dois 429: `rate_limited` diz que este chamador passou do seu limite; `tenant_quota_exceeded` diz que o tenant inteiro gastou a cota, mesmo que este chamador tenha feito pouco. Nos dois, nada foi feito. A cota é checada antes da idempotência, então até a repetição de uma chave já aceita leva 429 enquanto o tenant estiver sem fichas, como já acontece com o limite por chamador.

O 503 só sai de operação de escrita, e quando sai **nada foi feito**: a mesma `Idempotency-Key` pode ser reenviada depois do `Retry-After`. O console faz exatamente isso (guarda a chave da intenção até a escrita dar certo).

No OpenAPI, toda operação (menos `/health`) documenta o 429 com `Retry-After`, e toda escrita documenta também o 503. Nas escritas, a descrição do 429 cita os dois títulos. `make audit` falha se faltar. `retryAfterSeconds`, `tenant`, `quota` e `windowSeconds` estão no esquema de problema.

O 503 conta contra a disponibilidade do SLO (`docs/SLO.md` conta todo 5xx). É de propósito: um teto estourando é um sinal que o alerta deve mostrar. O 429 não conta, como todo 4xx.

## Degradação graciosa

A regra é: perder uma dependência de **leitura** nunca vira erro para quem lê; perder capacidade de **escrita** vira uma recusa rápida, honesta e segura de repetir.

| Situação | O que o sistema faz | Onde está provado |
|---|---|---|
| Redis (cache quente) fora do ar ou lento | A leitura cai para o read model no Mongo. A escrita no cache é descartada. Timeout de 250 ms e disjuntor de 3 falhas por 5 s. Detalhes em [CACHE-QUENTE.md](CACHE-QUENTE.md) | `RedisHotPathTests.With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local`, `HotReadCacheTests` |
| Stream SSE recusado (teto de 5 por cliente, 429) ou runtime sem suporte | O console cai para polling e continua mostrando o saldo e a transferência | `useStream.test.tsx` ("falls back to polling ... when streaming is refused outright", "falls back for too many streams"), `TransferStream.test.tsx` ("keeps plain polling when streaming is refused"), `AccountStreamTests` e `TransferStreamTests` (o 429 do teto) |
| Todas as vagas de escrita ocupadas (EventStoreDB ou Postgres lentos seguram as vagas) | A escrita nova espera no máximo `QueueWaitMs` e recebe 503 com `Retry-After`. Leituras e streams seguem respondendo | `ThrottlingTests.When_every_write_slot_is_taken_the_next_write_is_a_fast_503_and_reads_still_answer` |
| Cliente passa do limite de taxa | 429 com o tempo de espera; outros clientes não sentem; chamadas de serviço não são afetadas | `ThrottlingTests` (Accounts) e `RateLimitTests` (Identity) |
| Um tenant gasta a sua cota de escrita | 429 `tenant_quota_exceeded` para qualquer chamador daquele tenant, em qualquer réplica; outro tenant segue escrevendo; chamadas de serviço não são afetadas | `TenantQuotaTests.Two_instances_draw_from_one_tenant_budget_and_a_tenant_that_exhausts_it_leaves_another_untouched` (duas instâncias de Accounts e um Redis real), `TransferTenantQuotaTests` (`POST /transfers`, nenhuma saga criada na recusa) |
| Redis da cota fora do ar | Falha aberta: a escrita segue e a métrica conta `mode="open"`. Com `closed`, 503 `tenant_quota_unavailable` e nada é feito | `TenantQuotaTests.With_the_store_unreachable_and_fail_open_writes_go_through_and_the_metric_says_so` e `TenantQuotaTests.With_the_store_unreachable_and_fail_closed_a_write_is_a_503_that_did_nothing` |
| Console recebe 429 ou 503 | Uma mensagem calma, no lugar de sempre (sem toast), em pt-BR e en, com o tempo de espera. A tentativa seguinte reusa a `Idempotency-Key` | `lib.test.ts` (vitest) e `e2e/throttle.spec.ts` (Playwright, com axe) |
| Redis das sessões (BFF) fora do ar | **Falha fechada**: 503 `bff.session_store_unavailable` com `Retry-After`, sem repassar a chamada e sem cair para memória. É o contrário do cache quente, de propósito: sem sessão não há como saber de quem é a chamada | `SessionFlowTests` e `RedisSessionStoreTests`, em `Lab.Bff.IntegrationTests` |

A saga de transferência trata 5xx e 429 de Accounts como falha transitória e repete com a mesma chave (`HttpAccountsGateway`), então um 503 do teto de escritas de Accounts vira uma nova tentativa da saga, não uma transferência perdida. Isso foi lido no código, não há teste que force um 503 no meio de uma saga.

## Admissão de transferências (teto de sagas em andamento)

`POST /transfers` recusa com 503, `Retry-After` e título `service_saturated` quando o número de sagas não terminais passa de `TRANSFERS_MAX_IN_FLIGHT` (global, padrão 5000) ou de `TRANSFERS_MAX_IN_FLIGHT_PER_TENANT` (por tenant, padrão 2000); 0 desliga o teto. Nada é gravado na recusa, e uma `Idempotency-Key` já aceita nunca recebe 503. Causa, números antes e depois e limites da medida: [CARGA.md](CARGA.md).

## O que isto não faz

- O BFF usa os mesmos limitadores, e métodos não seguros em `/api/*` contam como escrita (`WritesOnUnsafeMethods`), não só os que exigem `Idempotency-Key`. Os serviços atrás do BFF enxergam o BFF como chamador; o Identity recebe o IP real em `X-Forwarded-For` (só confia nele vindo da rede do BFF) e por isso o limite por IP de login continua valendo por pessoa. Detalhes em [BFF.md](BFF.md).
- O limite por chamador continua na memória de cada instância: com N réplicas ele vale N vezes. O que é compartilhado entre réplicas é a cota por tenant, e só para escritas. Leituras não têm cota de tenant.
- A cota não manda cabeçalhos de cota restante nas respostas aceitas; só a recusa diz quanto esperar.
- O Redis do Compose roda com `allkeys-lru` e 128 MB. Sob pressão de memória ele pode despejar a chave de um balde, que volta cheio. Isso afrouxa a cota, nunca recusa a mais. Um Redis só para a cota, com `noeviction`, evitaria.
- O teste das duas instâncias roda as duas no mesmo processo, apontando para o mesmo Redis. Não foi medido com réplicas em máquinas diferentes nem sob carga.
- A demo pública (`deploy/vps`) e os manifestos de Kubernetes não ligam a cota; ela vale no Compose local e no CI.
- O teto de escritas limita a concorrência, não detecta dependência lenta por tempo de resposta. Ele protege porque as vagas se esgotam quando a dependência demora; não há disjuntor nem timeout novos aqui.
- Os valores padrão não saíram de um estudo de capacidade. Veja [CARGA.md](CARGA.md) para o que a máquina local mostrou.
- A rajada que prova o 429 roda dentro do processo, com limites baixos, em `ThrottlingTests`. O `make smoke` roda contra a pilha com limites relaxados (`.env`) e não faz rajada.
