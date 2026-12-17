# Limites de requisição e degradação graciosa

Aqui você entende como o sistema se protege de excesso de tráfego sem perder dinheiro e o que acontece, para quem chama, quando uma dependência cai. São três defesas, todas em `Lab.Web`, ligadas pelo mesmo `AddLabWeb` e `UseLabWeb` e aplicadas nesta ordem no pipeline:

1. O **limite de taxa** (`RateLimiting.cs`) define quanto cada chamador pode pedir por minuto. Quem passa recebe **429** `rate_limited`. Ele vale em todo serviço. Por padrão o estado fica na memória de cada instância, mas onde `RateLimit:Distributed:Enabled` está ligado (no Compose e no compose da demo, em Accounts, Transfers, Identity e BFF) ele fica no Redis, vale uma vez só para todas as réplicas e a resposta traz os cabeçalhos `RateLimit-Policy` e `RateLimit`.
2. A **cota de escrita por tenant** (`TenantQuota.cs`) define quantas escritas o tenant inteiro pode fazer por janela, somando todos os chamadores e todas as réplicas, com o estado no Redis. Quem passa recebe **429** `tenant_quota_exceeded`. Ela só fica ligada onde `TenantQuota:Enabled` é verdadeiro (no Compose, em Accounts e Transfers).
3. O **teto de escritas simultâneas** (`WriteCapacity.cs`) define quantas escritas o serviço aceita ao mesmo tempo. Se não aparece vaga em até 1 s, a resposta é um **503** rápido, em vez de deixar a requisição esperando até estourar o timeout.

Nada disso exige framework novo: é o `Microsoft.AspNetCore.RateLimiting`, dois scripts Lua no Redis e um `SemaphoreSlim`.

## Limite de taxa

| Regra | Aplica a | Janela deslizante (6 segmentos) | Padrão |
|---|---|---|---|
| `RateLimit:Global` | toda rota não isenta | por chamador | 600 por 60 s |
| `RateLimit:Write` | operações que exigem `Idempotency-Key` (depósito, saque, cartão, transferência, pedido, payout, etc.), somada à global | por chamador | 120 por 60 s |
| `RateLimit:Login`, `RateLimit:Register`, `RateLimit:Refresh`, `RateLimit:Confirm` e `RateLimit:Resend` | só o Identity, por endereço: janela fixa na memória ou GCRA no Redis, com o limite compartilhado | por endereço | 10, 5, 30, 10 e 3 por 60 s |

A regra de escrita é descoberta pelo próprio contrato. O marcador que já gera o cabeçalho `Idempotency-Key` no OpenAPI (`RequiresIdempotencyKey`) é o mesmo que liga a janela mais estrita, então uma operação nova de escrita herda o limite sem ninguém precisar lembrar de configurar.

O chamador é identificado pelo `sub` do token quando há um cliente autenticado (`customer:{sub}`); sem isso, vale o endereço do cliente (`ip:{endereço}`), calculado pela mesma `ClientAddress` do Identity. Ou seja, o `X-Forwarded-For` só conta quando a conexão vem de um proxy configurado em `Proxy:TrustedProxies` ou `Proxy:TrustedNetworks`. O limitador roda depois da autenticação, e é por isso que ele enxerga o `sub`.

Três tipos de chamada nunca passam por essa regra:

- tokens com o papel `service`, usados nas chamadas entre serviços, como a saga de transferência chamando Accounts. Sem essa exceção, uma rajada de clientes faria a saga levar 429 e travar;
- `/health`, `/metrics` e `/openapi`;
- fluxos SSE (`/stream` ou `Accept: text/event-stream`), que já têm um teto próprio, `Streams:MaxPerCustomer`, com um 429 de corpo próprio.

Na configuração, a chave com `__` vira `:`, e um valor menor que 1 impede o serviço de subir.

| Variável do Compose | Chave | Padrão |
|---|---|---|
| `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_GLOBAL_WINDOW_SECONDS` | `RateLimit:Global` | 600, 60 |
| `RATE_LIMIT_WRITE_PERMIT`, `RATE_LIMIT_WRITE_WINDOW_SECONDS` | `RateLimit:Write` | 120, 60 |
| `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`, `RATE_LIMIT_REFRESH_PERMIT` | só Identity | 10, 5, 30 |
| `CAPACITY_WRITE_CONCURRENCY` | `Capacity:WriteConcurrency` | 128 |
| `CAPACITY_QUEUE_WAIT_MS` | `Capacity:QueueWaitMs` | 1000 |

No Compose, o Identity fica com 300 por minuto na regra global, já que login e cadastro são o alvo preferido de abuso.

### Limite compartilhado entre réplicas

Na memória, cada réplica conta só o que passou por ela, por isso duas réplicas deixam o mesmo chamador fazer o dobro, e o teste `Without_the_shared_store_two_instances_let_the_same_caller_through_twice_the_limit` mostra exatamente isso. Com `RateLimit:Distributed:Enabled=true`, as regras `Global` e `Write` passam a ser contadas no Redis por um único script Lua (o algoritmo GCRA, com uma chave por chamador e por regra), e o mesmo chamador recebe 429 na sétima chamada de um limite de seis, não importa em qual réplica ela caia. As regras, a chave do chamador, as isenções e o corpo do 429 continuam os mesmos; só muda o lugar onde a conta mora. Os limites por endereço do Identity (login, cadastro, refresh, confirmação e troca de senha) vão para o mesmo Redis pelo mesmo script, e toda resposta decidida lá diz, em `RateLimit-Policy` e `RateLimit`, qual é a regra, quantas chamadas ainda cabem e em quantos segundos o `permit` volta inteiro.

Quando o Redis não responde em 250 ms, quem decide é a rota. O padrão é `local`, que volta para o limitador em memória da réplica com 1/N de cada regra, em que N é `RateLimit:Distributed:Replicas`, então as N réplicas juntas continuam somando o limite, e não N vezes ele. Uma rota pode pedir `open`, que deixa passar sem o limite por chamador (o limite por endereço do Identity nunca abre e cai para `local`), ou `closed`, que responde 503 `rate_limit_unavailable` sem fazer nada. Hoje só a criação de exportação de extrato falha fechada, porque cada pedido vira um job caro e repetir depois não custa nada. Depósito, saque, cartão e transferência ficam em `local`, já que uma queda do Redis não pode parar pagamentos.

| Variável do Compose | Chave | Padrão |
|---|---|---|
| `RATE_LIMIT_DISTRIBUTED_ENABLED` | `RateLimit:Distributed:Enabled` | `true` em Accounts, Transfers, Identity e BFF no Compose e no compose da demo, `false` no código |
| `RATE_LIMIT_REDIS` | `RateLimit:Distributed:Redis` (senão `Redis:ConnectionString`) | `redis:6379` |
| `RATE_LIMIT_WHEN_STORE_UNAVAILABLE` | `RateLimit:Distributed:WhenStoreUnavailable` | `local` |
| `RATE_LIMIT_REPLICAS` | `RateLimit:Distributed:Replicas` | 1 |
| (sem variável) | `RateLimit:Distributed:StoreTimeoutMs`, `RateLimit:Distributed:BreakSeconds` | 250, 5 |

A escolha do algoritmo, o cálculo do `Retry-After`, o efeito do relógio, a rajada no pior caso e o que os testes não cobrem estão em [LIMITE-DE-TAXA-DISTRIBUIDO.md](LIMITE-DE-TAXA-DISTRIBUIDO.md).

## Cota de escrita por tenant

O limite por chamador não protege um tenant do outro. Mil clientes de um banco parceiro, cada um dentro dos seus 120 por minuto, ainda conseguem ocupar todas as vagas de escrita, e com N réplicas cada limite vale N vezes. A cota por tenant fecha essas duas brechas para as escritas.

### O que conta

Contam as mesmas operações da regra de escrita (`IsWrite`), ou seja, as que exigem `Idempotency-Key` e, no BFF, os métodos não seguros. No Compose, a cota está ligada em Accounts (abrir conta, depósito, saque, cartão) e em Transfers (`POST /transfers`). No BFF ela fica desligada de propósito, porque uma escrita que passa pelo BFF e depois por Accounts contaria duas vezes no mesmo balde.

### Quem é o tenant

O tenant é o `tenant` do token. Sem token não existe cota de tenant: a escrita leva 401 antes ou cai no limite por endereço. Num host que roda aberto (um host de teste que pediu isso, ou um `dotnet run` sem chave em Development), o tenant é `default`. Tokens com o papel `service` ficam de fora, como no limite por chamador, assim a saga chamando Accounts não gasta a cota do tenant uma segunda vez, já que o `POST /transfers` já gastou.

### O algoritmo

Cada tenant tem um balde de fichas (`lab:quota:write:{tenant}` no Redis) que se enche por inteiro uma vez por janela. Um único script Lua lê, reabastece e tira uma ficha usando o relógio do próprio Redis (`TIME`), por isso duas réplicas com relógios diferentes tiram do mesmo orçamento sem corrida. A conta é toda em inteiros: o nível fica em fichas vezes milissegundos, um balde cheio vale `cota × janela_ms`, cada escrita custa `janela_ms` e cada milissegundo devolve `cota`. A mesma aritmética existe em C# (`TokenBucket.Take`), usada pela loja em memória e pelos testes de unidade. A chave expira depois de uma janela, momento em que o balde já estaria cheio de novo.

Em comparação com a janela deslizante do limite por chamador, o balde deixa passar uma rajada de até a cota inteira depois de um período ocioso e, em seguida, segura a taxa média. É o comportamento que se quer para um tenant, que soma muitos chamadores; para um chamador sozinho, continua valendo a janela deslizante.

### De onde vem o limite

O limite vem do catálogo de tenants, em `Tenants:{id}:Settings:WriteQuota`. Quem não define herda `TenantQuota:DefaultWriteQuota`, que é de 3.000 por janela de 60 s (50 por segundo, contra 120 por minuto de um chamador), e um tenant fora do catálogo também usa o padrão. Cota menor que 1 ou maior que 1.000.000, janela fora de 1 a 3.600 s ou modo de falha desconhecido impedem o serviço de subir.

| Variável do Compose | Chave | Padrão |
|---|---|---|
| `TENANT_QUOTA_ENABLED` | `TenantQuota:Enabled` | `true` no Compose, `false` no código |
| `TENANT_QUOTA_REDIS` | `TenantQuota:Redis` (senão `Redis:ConnectionString`) | `redis:6379` |
| `TENANT_WRITE_QUOTA` | `TenantQuota:DefaultWriteQuota` | 3000 |
| `TENANT_QUOTA_WINDOW_SECONDS` | `TenantQuota:WindowSeconds` | 60 |
| `TENANT_QUOTA_WHEN_STORE_UNAVAILABLE` | `TenantQuota:WhenStoreUnavailable` | `open` |
| (sem variável) | `TenantQuota:StoreTimeoutMs`, `TenantQuota:BreakSeconds` | 250, 5 |

Se a cota estiver ligada sem nenhum Redis configurado, ela usa uma loja em memória e passa a valer por processo, como o limite por chamador.

### Redis fora do ar: falha aberta, por decisão

Se o Redis não responde em 250 ms, ou devolve erro, a escrita segue sem a cota e um disjuntor pula o Redis por 5 s, o mesmo desenho do cache quente. Para escritas que movem dinheiro, os motivos são estes:

- A cota protege a justiça entre tenants e a capacidade, não a correção do dinheiro. A correção não depende do Redis, porque `Idempotency-Key`, revisão esperada no stream, lançamento que soma zero e checagem de saldo continuam valendo com o Redis caído.
- Falhar fechado transformaria o Redis, que neste lab não tem réplica, num ponto único de parada para todo depósito, saque e transferência. Uma queda do cache viraria uma queda de pagamentos.
- Mesmo sem a cota, um tenant barulhento ainda esbarra no limite por chamador (por réplica), no teto de 128 escritas simultâneas por réplica e no teto de 2.000 transferências em andamento por tenant, que fica no Postgres.

O risco aceito é que, durante a queda, um tenant pode passar da sua cota em até o que os limites por chamador de todas as réplicas deixam. A queda aparece na métrica `lab.tenant_quota.store_unavailable{mode="open"}` e num aviso no log. Quem preferir o contrário escolhe `TenantQuota:WhenStoreUnavailable=closed`: aí a escrita recebe 503 `tenant_quota_unavailable` com `Retry-After: 1` e nada é feito, de modo que a mesma `Idempotency-Key` pode ser reenviada.

Entre os dois existe `TenantQuota:WhenStoreUnavailable=local`. Nele, cada réplica passa a tirar de um balde próprio em memória enquanto o Redis não responde, então o tenant continua com um teto durante a queda, que vale no máximo N vezes a cota com N réplicas, e a métrica conta essas decisões como `mode="local"`. O padrão continua `open`, no código e no Compose.

### Métricas

`lab.tenant_quota.rejections` (no Prometheus, `lab_tenant_quota_rejections_total`) conta os 429 por `tenant`, e um id fora do catálogo vira `other` para manter a cardinalidade limitada. Já `lab.tenant_quota.store_unavailable` conta, por `mode`, as decisões tomadas sem o Redis.

## O contrato das respostas

O contrato é o mesmo em todos os serviços.

| Status | `title` (código estável) | Cabeçalho | Corpo |
|---|---|---|---|
| 429 | `rate_limited` | `Retry-After: n` (segundos, no mínimo 1) | `application/problem+json` com `retryAfterSeconds` igual ao cabeçalho |
| 429 | `tenant_quota_exceeded` | `Retry-After: n` (até a próxima ficha do tenant) | `application/problem+json` com `retryAfterSeconds`, `tenant`, `quota` e `windowSeconds` |
| 503 | `service_saturated` | `Retry-After: 1` | `application/problem+json` com `retryAfterSeconds` |
| 503 | `tenant_quota_unavailable` (só com a falha fechada) | `Retry-After: 1` | `application/problem+json` com `retryAfterSeconds` |
| 503 | `rate_limit_unavailable` (só em rota que falha fechada com o Redis do limite fora do ar, hoje a criação de exportação de extrato) | `Retry-After: 1` | `application/problem+json` com `retryAfterSeconds` |

É o `title` que separa os dois 429. `rate_limited` diz que este chamador passou do seu limite, enquanto `tenant_quota_exceeded` diz que o tenant inteiro gastou a cota, mesmo que este chamador tenha feito pouco. Nos dois casos nada foi feito. Como a cota é checada antes da idempotência, até a repetição de uma chave já aceita leva 429 enquanto o tenant estiver sem fichas, exatamente como já acontece com o limite por chamador.

O 503 só sai de operação de escrita e, quando sai, **nada foi feito**, então a mesma `Idempotency-Key` pode ser reenviada depois do `Retry-After`. O console faz exatamente isso: guarda a chave da intenção até a escrita dar certo.

No OpenAPI, toda operação (menos `/health`) documenta o 429 com `Retry-After`, e toda escrita documenta também o 503; nas escritas, a descrição do 429 cita os dois títulos. Se faltar algum, `make audit` falha. `retryAfterSeconds`, `tenant`, `quota` e `windowSeconds` fazem parte do esquema de problema. A descrição do 503 no contrato ainda não cita `rate_limit_unavailable`, porque os contratos publicados não foram gerados de novo nesta mudança.

O 503 conta contra a disponibilidade do SLO (`docs/SLO.md` conta todo 5xx), e isso é de propósito: um teto estourando é um sinal que o alerta precisa mostrar. O 429, como todo 4xx, não conta.

## Degradação graciosa

A regra é simples. Perder uma dependência de **leitura** nunca vira erro para quem lê, e perder capacidade de **escrita** vira uma recusa rápida, honesta e segura de repetir.

| Situação | O que o sistema faz | Onde está provado |
|---|---|---|
| Redis (cache quente) fora do ar ou lento | A leitura cai para o read model no Mongo e a escrita no cache é descartada, com timeout de 250 ms e disjuntor de 3 falhas por 5 s. Detalhes em [CACHE-QUENTE.md](CACHE-QUENTE.md) | `RedisHotPathTests.With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local`, `HotReadCacheTests` |
| Stream SSE recusado (teto de 5 por cliente, 429) ou runtime sem suporte | O console cai para polling e continua mostrando o saldo e a transferência | `useStream.test.tsx` ("falls back to polling ... when streaming is refused outright", "falls back for too many streams"), `TransferStream.test.tsx` ("keeps plain polling when streaming is refused"), `AccountStreamTests` e `TransferStreamTests` (o 429 do teto) |
| Todas as vagas de escrita ocupadas (EventStoreDB ou Postgres lentos seguram as vagas) | A escrita nova espera no máximo `QueueWaitMs` e recebe 503 com `Retry-After`, enquanto leituras e streams seguem respondendo | `ThrottlingTests.When_every_write_slot_is_taken_the_next_write_is_a_fast_503_and_reads_still_answer` |
| Cliente passa do limite de taxa | 429 com o tempo de espera, sem que outros clientes sintam e sem afetar chamadas de serviço | `ThrottlingTests` (Accounts) e `RateLimitTests` (Identity) |
| O mesmo chamador alterna entre duas réplicas | Com o limite compartilhado, as duas somam um orçamento só e qualquer uma responde 429 com o mesmo `Retry-After` | `DistributedRateLimitTests.Two_instances_sharing_one_redis_enforce_one_global_limit_for_a_caller` (duas instâncias de Accounts e um Redis real) |
| Redis do limite por chamador fora do ar | Leituras e escritas de dinheiro voltam para o limite da réplica (`local`), e a criação de exportação de extrato responde 503 `rate_limit_unavailable` sem fazer nada | `DistributedRateLimitTests.With_redis_unreachable_reads_and_money_writes_fall_back_to_the_local_limit_and_a_new_export_fails_closed` |
| Um tenant gasta a sua cota de escrita | 429 `tenant_quota_exceeded` para qualquer chamador daquele tenant, em qualquer réplica, enquanto outro tenant segue escrevendo e as chamadas de serviço não são afetadas | `TenantQuotaTests.Two_instances_draw_from_one_tenant_budget_and_a_tenant_that_exhausts_it_leaves_another_untouched` (duas instâncias de Accounts e um Redis real), `TransferTenantQuotaTests` (`POST /transfers`, nenhuma saga criada na recusa) |
| Redis da cota fora do ar | Falha aberta: a escrita segue e a métrica conta `mode="open"`. Com `closed`, sai um 503 `tenant_quota_unavailable` e nada é feito. Com `local`, cada réplica segura o tenant num balde próprio | `TenantQuotaTests.With_the_store_unreachable_and_fail_open_writes_go_through_and_the_metric_says_so`, `TenantQuotaTests.With_the_store_unreachable_and_fail_closed_a_write_is_a_503_that_did_nothing` e `TenantQuotaTests.With_the_store_unreachable_and_fail_local_each_replica_still_holds_the_tenant_to_its_quota` |
| Console recebe 429 ou 503 | Uma mensagem calma, no lugar de sempre (sem toast), em pt-BR e en, com o tempo de espera. A tentativa seguinte reusa a `Idempotency-Key` | `lib.test.ts` (vitest) e `e2e/throttle.spec.ts` (Playwright, com axe) |
| Redis das sessões (BFF) fora do ar | **Falha fechada**: 503 `bff.session_store_unavailable` com `Retry-After`, sem repassar a chamada e sem cair para memória. É o contrário do cache quente, de propósito, porque sem sessão não há como saber de quem é a chamada | `SessionFlowTests` e `RedisSessionStoreTests`, em `Lab.Bff.IntegrationTests` |

A saga de transferência trata 5xx e 429 de Accounts como falha transitória e repete com a mesma chave (`HttpAccountsGateway`). Assim, um 503 do teto de escritas de Accounts vira uma nova tentativa da saga, não uma transferência perdida. Isso foi lido no código: não há teste que force um 503 no meio de uma saga.

## Admissão de transferências (teto de sagas em andamento)

`POST /transfers` recusa com 503, `Retry-After` e título `service_saturated` quando o número de sagas não terminais passa de `TRANSFERS_MAX_IN_FLIGHT` (global, padrão 5000) ou de `TRANSFERS_MAX_IN_FLIGHT_PER_TENANT` (por tenant, padrão 2000), e o valor 0 desliga o teto. Nada é gravado na recusa, e uma `Idempotency-Key` já aceita nunca recebe 503. A causa, os números de antes e depois e os limites da medida estão em [CARGA.md](CARGA.md).

Com `Transfers:WaitingRoom:Enabled` ligado, como no Compose, a recusa vira um lugar numa sala de espera: 503 `transfer_queued` com token assinado e posição, liberação em lotes justa entre tenants e envio com a mesma chave. Desligada, volta o 503 `service_saturated` descrito acima. Os detalhes estão em [SALA-DE-ESPERA.md](SALA-DE-ESPERA.md).

## O que isto não faz

- O BFF usa os mesmos limitadores, mas lá os métodos não seguros em `/api/*` contam como escrita (`WritesOnUnsafeMethods`), não só os que exigem `Idempotency-Key`. Os serviços atrás do BFF enxergam o BFF como chamador. O Identity, por sua vez, recebe o IP real em `X-Forwarded-For` (e só confia nele quando vem da rede do BFF), por isso o limite por IP de login continua valendo por pessoa. Detalhes em [BFF.md](BFF.md).
- O limite por chamador só é compartilhado entre réplicas onde `RateLimit:Distributed:Enabled` está ligado, ou seja, em Accounts, Transfers, Identity e BFF, no Compose e no compose da demo, que chega ao servidor no deploy seguinte. Nos outros serviços e nos manifestos de Kubernetes ele continua na memória de cada instância e vale N vezes com N réplicas. Enquanto o Redis do limite estiver fora, cada réplica fica com 1/N, e isso só soma o limite se `RATE_LIMIT_REPLICAS` estiver certo. O limite por e-mail do Identity (`Auth:EmailMaxPerHour`) continua na memória. Leituras não têm cota de tenant.
- A cota por tenant não manda cabeçalhos de cota restante nas respostas aceitas, e só a recusa diz quanto esperar. Os campos `RateLimit-Policy` e `RateLimit` descrevem o limite por chamador e o por endereço, não a cota do tenant.
- O Redis do Compose roda com `allkeys-lru` e 128 MB. Sob pressão de memória, ele pode despejar a chave de um balde, que volta cheio; isso afrouxa a cota, mas nunca recusa a mais. Um Redis só para a cota, com `noeviction`, evitaria o problema.
- O teste das duas instâncias roda as duas no mesmo processo, apontando para o mesmo Redis. Ainda não foi medido com réplicas em máquinas diferentes nem sob carga.
- A demo pública (`deploy/vps`) e os manifestos de Kubernetes não ligam a cota, que vale apenas no Compose local e no CI.
- O teto de escritas limita a concorrência, mas não detecta dependência lenta pelo tempo de resposta. Ele protege porque as vagas se esgotam quando a dependência demora; não há disjuntor nem timeout novos aqui.
- Os valores padrão não saíram de um estudo de capacidade. Para ver o que a máquina local mostrou, leia [CARGA.md](CARGA.md).
- A rajada que prova o 429 roda dentro do processo, com limites baixos, em `ThrottlingTests`. O `make smoke` roda contra a pilha com limites relaxados (`.env`) e não dispara rajada.
