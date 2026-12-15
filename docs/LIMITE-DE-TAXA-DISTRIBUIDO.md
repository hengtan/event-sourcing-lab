# Limite de taxa compartilhado entre réplicas

Com esta página você entende como o limite por chamador deixou de valer N vezes com N réplicas, por que o lab escolheu o GCRA em vez de uma janela deslizante no Redis, o que acontece com cada rota quando o Redis cai e quais testes provam cada parte. O resumo de todas as defesas de tráfego continua em [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md).

Versão em inglês: [en/DISTRIBUTED-RATE-LIMIT.md](en/DISTRIBUTED-RATE-LIMIT.md).

## O problema

O limite por chamador (`RateLimit:Global`, 600 por minuto, e `RateLimit:Write`, 120 por minuto) nasceu como uma janela deslizante do `Microsoft.AspNetCore.RateLimiting`, com o estado na memória do processo. Isso basta para uma réplica, só que, quando o gateway espalha o mesmo chamador por duas réplicas do Accounts, cada uma conta apenas a metade que viu, e o chamador consegue o dobro. O teste `Without_the_shared_store_two_instances_let_the_same_caller_through_twice_the_limit` sobe duas instâncias sem o Redis, com limite de 6, e confirma que 12 chamadas passam.

A cota por tenant já morava no Redis, mas ela olha o tenant inteiro e só as escritas. Ou seja, ela não segura um único chamador que faz leituras demais, nem impede que um chamador sozinho gaste a cota do tenant inteiro mais rápido do que deveria.

## A escolha do algoritmo

Quatro desenhos cabiam aqui, e todos rodam dentro de um script Lua para que ler, decidir e gravar seja um passo atômico.

| Algoritmo | Estado por chamador | Precisão | Por que ficou de fora ou foi escolhido |
|---|---|---|---|
| Janela fixa (`INCR` com `EXPIRE`) | um contador | deixa passar o dobro na virada da janela | simples, mas o pico na virada é justamente o que um limite quer evitar |
| Janela deslizante por log (`ZSET` com cada chamada) | uma entrada por chamada, até 600 por chamador | exata | com 600 por minuto, dez mil chamadores ativos ocupam milhões de entradas, e o Redis do Compose tem 128 MB com `allkeys-lru` |
| Janela deslizante por contadores (duas janelas ponderadas) | dois contadores | aproximada, supõe chamadas uniformes dentro da janela anterior | barata, mas o `Retry-After` vira uma estimativa |
| GCRA (equivalente a um balde de fichas) | um número, o TAT | exata para o modelo dele | **escolhido**: uma chave de poucos bytes, aritmética inteira e um `Retry-After` exato |

O GCRA guarda só o instante teórico em que a próxima chamada caberia, o TAT. Cada chamada aceita empurra o TAT um intervalo de emissão para frente (`janela / permit`, por exemplo 100 ms para 600 por minuto), e uma chamada é aceita enquanto o TAT novo não passar de uma janela inteira à frente de agora. Por isso o `Retry-After` de uma recusa é exatamente o tempo até o TAT voltar para dentro dessa janela, e não uma aproximação.

A contrapartida é de comportamento, e o lab a assume de propósito. Um chamador ocioso por uma janela pode gastar o `permit` inteiro de uma vez e depois segue na taxa média, então, sob pressão constante, uma janela qualquer pode ver até duas vezes o `permit` (a rajada mais o que reabasteceu durante ela). A janela deslizante por log nunca passa do `permit` em janela nenhuma. O teste `Under_constant_pressure_any_window_admits_at_most_twice_the_permit_and_the_long_run_rate_is_the_permit` mede esse teto e a taxa de longo prazo. Para um limite de proteção, em que o que importa é a taxa sustentada e a memória do Redis, o lab prefere essa troca. Já a cota por tenant continua com o seu próprio balde de fichas, que é o mesmo modelo, guardado em dois campos.

## Como o script trabalha

O código está em `src/BuildingBlocks/Lab.Web/DistributedRateLimiting.cs`, e a mesma aritmética existe em C# (`Gcra.Take`) para os testes de unidade.

- O tempo vem do `TIME` do próprio Redis, em microssegundos. Com isso, réplicas com relógios diferentes tiram do mesmo orçamento, já que nenhuma manda o seu relógio para o script. Microssegundos de época cabem com folga nos 53 bits que o Lua representa sem perda.
- Uma escrita é checada contra duas regras, `all` e `write`, na mesma chamada. O script calcula as duas e só grava se as duas aceitarem, de modo que uma escrita recusada pela regra de escrita não gasta a regra global. O teste `A_call_refused_by_the_write_budget_does_not_spend_the_global_budget` prova isso.
- Uma recusa não grava nada. Martelar o limite não empurra a espera para mais longe, e o `Retry-After` encolhe à medida que o tempo passa.
- A chave é `lab:rl:serviço:{chamador}:regra`, em que o serviço é o nome da aplicação em minúsculas (`lab.accounts.api`, por exemplo). Assim, as réplicas de um serviço dividem um orçamento só, enquanto Accounts e Transfers, que usam o mesmo Redis, continuam cada um com o seu, como era com o limite em memória. O teste `Each_service_keeps_its_own_budget_for_the_same_caller_in_the_shared_redis` prova essa separação. O chamador fica entre chaves, que no Redis Cluster formam uma hash tag, por isso as duas chaves de uma chamada caem no mesmo slot e o script continua válido num cluster.
- Cada chave expira quando o TAT volta a ser passado, então um chamador que some não deixa lixo.
- Quando o intervalo não divide exato (7 por segundo dá 142.857 µs), ele é arredondado para baixo. A rajada continua exatamente igual ao `permit`, e a taxa de longo prazo fica, no máximo, um microssegundo por chamada mais generosa.

## O Retry-After

O script devolve a espera em microssegundos, e a resposta arredonda para cima, em segundos inteiros e nunca abaixo de 1 (`LabRateLimiting.RetryAfterSeconds`). Quem espera o tempo do cabeçalho, portanto, nunca é recusado de novo pelo mesmo motivo. O corpo `application/problem+json` repete o valor em `retryAfterSeconds`, igual ao limite em memória. Com limite de 6 por hora, a sétima chamada recebe `Retry-After: 600` em qualquer das duas réplicas, como mostra o teste de duas instâncias.

## Quando o Redis cai, a rota decide

O Redis do lab não tem réplica, e por isso cada rota precisa dizer o que prefere quando ele não responde em `StoreTimeoutMs` (250 ms). Depois de uma falha, um disjuntor pula o Redis por `BreakSeconds` (5 s) naquela réplica, o mesmo desenho do cache quente e da cota por tenant.

| Modo | O que acontece | Onde é usado |
|---|---|---|
| `local` (padrão do serviço) | a réplica usa o limitador em memória, com as mesmas regras, então o limite vale N vezes durante a queda | leituras, depósito, saque, cartão, transferência e todo o resto |
| `closed` | 503 `rate_limit_unavailable` com `Retry-After: 1`, nada é feito | `POST /accounts/{id}/statement-exports` |
| `open` | a chamada passa sem limite nenhum | nenhuma rota hoje; existe para quem precisar e está coberto por teste de unidade |

O padrão do serviço vem de `RateLimit:Distributed:WhenStoreUnavailable`, e uma rota troca o dela com `.WhenLimitStoreUnavailable(LimitStoreFailMode.Closed)`. Os motivos de cada escolha são estes:

- Pagamentos ficam em `local` porque a correção do dinheiro não depende do Redis. `Idempotency-Key`, revisão esperada, lançamento que soma zero e checagem de saldo continuam valendo. Falhar fechado faria de uma queda de cache uma queda de pagamentos, e falhar aberto tiraria toda a proteção de um chamador abusivo.
- A exportação de extrato falha fechada porque cada pedido aceito vira um job que lê o razão e grava um arquivo no MinIO. Durante a queda, N réplicas aceitariam N vezes mais jobs, e a recusa é barata, já que nada foi feito e a mesma `Idempotency-Key` pode ser reenviada depois.
- Nenhuma leitura falha fechada na configuração do lab, por causa da regra da página de limites: perder uma dependência de leitura nunca vira erro para quem lê. Quem mudar o padrão do serviço para `closed` quebra essa regra, já que as leituras herdam o padrão.

A cota por tenant ganhou o mesmo meio-termo. Com `TenantQuota:WhenStoreUnavailable=local`, cada réplica segura o tenant num balde próprio em memória durante a queda, em vez de deixar passar tudo (`open`, que continua o padrão) ou recusar tudo (`closed`).

## Configuração

| Variável do Compose | Chave | Padrão |
|---|---|---|
| `RATE_LIMIT_DISTRIBUTED_ENABLED` | `RateLimit:Distributed:Enabled` | `true` em Accounts e Transfers no Compose, `false` no código |
| `RATE_LIMIT_REDIS` | `RateLimit:Distributed:Redis` (senão `Redis:ConnectionString`) | `redis:6379` |
| `RATE_LIMIT_WHEN_STORE_UNAVAILABLE` | `RateLimit:Distributed:WhenStoreUnavailable` | `local` |
| (sem variável) | `RateLimit:Distributed:StoreTimeoutMs`, `RateLimit:Distributed:BreakSeconds` | 250, 5 |
| `TENANT_QUOTA_WHEN_STORE_UNAVAILABLE` | `TenantQuota:WhenStoreUnavailable` | `open` (aceita `local` e `closed`) |

Ligar o limite compartilhado sem nenhum Redis configurado, ou usar um modo desconhecido, impede o serviço de subir. Os limites de `RateLimit:Global` e `RateLimit:Write` continuam sendo os mesmos.

## Métricas

`lab.rate_limit.rejections` conta os 429 `rate_limited` por `store`: `redis` quando quem recusou foi o limite compartilhado e `local` quando foi o limitador em memória, seja por padrão, seja por queda. Já `lab.rate_limit.store_unavailable` conta, por `mode` (`local`, `open`, `closed`), as decisões tomadas sem o Redis. Somadas às da cota por tenant, que agora também conta `mode="local"`, essas duas métricas mostram se um 429 veio do orçamento global ou da réplica e quanto tempo o Redis ficou fora.

## O que prova cada parte

| Comportamento | Teste |
|---|---|
| Duas instâncias de Accounts com um Redis real somam um limite só para o mesmo chamador, e as duas devolvem 429 com `Retry-After` de 599 a 600 s; outro chamador não sente | `DistributedRateLimitTests.Two_instances_sharing_one_redis_enforce_one_global_limit_for_a_caller` (integração) |
| Sem o Redis, as mesmas duas instâncias deixam passar o dobro | `DistributedRateLimitTests.Without_the_shared_store_two_instances_let_the_same_caller_through_twice_the_limit` |
| 200 pedidos em paralelo, por duas conexões com relógios locais 2 h adiantado e 2 h atrasado, recebem exatamente 50 de 50 permitidos, e cada recusa espera entre 60 e 72 s | `DistributedRateLimitTests.Concurrent_bursts_from_two_stores_with_skewed_clocks_hand_out_exactly_the_permit` |
| Depois da rajada, o `Retry-After` é a espera real e exatamente uma chamada cabe quando ele passa | `DistributedRateLimitTests.After_a_burst_the_retry_after_is_the_real_wait_and_one_call_fits_once_it_passes` |
| Uma escrita recusada pela regra de escrita não gasta a regra global | `DistributedRateLimitTests.A_call_refused_by_the_write_budget_does_not_spend_the_global_budget` |
| Com o Redis inalcançável, leituras e escritas de dinheiro voltam para o limite da réplica e a exportação recebe 503 | `DistributedRateLimitTests.With_redis_unreachable_reads_and_money_writes_fall_back_to_the_local_limit_and_a_new_export_fails_closed` |
| Rajada exata, `Retry-After` que encolhe, recusa que não grava, ociosidade que não acumula, relógio que volta sem reabastecer, teto de duas vezes o `permit` por janela, intervalo que não divide exato | `Lab.BuildingBlocks.Tests.DistributedRateLimitTests` (unidade, sobre `Gcra.Take`) |
| Os modos `local`, `open` e `closed` e o padrão do serviço, num servidor real com uma loja de mentira | os testes `With_the_store_down_*` e `The_service_wide_default_mode_applies_to_routes_that_name_none` em `Lab.BuildingBlocks.Tests.DistributedRateLimitTests` |
| A cota por tenant em `local`, na unidade e com duas escritas contra um Redis inalcançável | `TenantQuotaTests.In_local_mode_a_store_that_cannot_answer_hands_the_decision_to_a_per_replica_bucket` e `TenantQuotaTests.With_the_store_unreachable_and_fail_local_each_replica_still_holds_the_tenant_to_its_quota` |

## O que ainda não foi provado

- As duas instâncias dos testes rodam no mesmo processo, contra um Redis local. O limite nunca foi medido com réplicas em máquinas diferentes, sob carga, nem com o Compose de pé, e o custo de uma ida ao Redis por pedido não foi medido.
- O teto de duas vezes o `permit` numa janela foi provado sobre o `Gcra.Take` em C#. Contra o script Lua, os testes provam a rajada exata, a espera, o reabastecimento de uma chamada e o tudo ou nada, mas não esse teto.
- O relógio das réplicas não pesa porque o script usa o `TIME` do Redis, e é isso que o teste com relógios adiantados prova. Uma troca do Redis por outro nó com relógio diferente (failover) não foi testada, e nela o TAT gravado pode ficar no futuro ou no passado do relógio novo.
- A hash tag foi desenhada para o Redis Cluster, mas o lab nunca rodou num cluster.
- O Redis do Compose usa `allkeys-lru`. Sob pressão de memória, ele pode despejar a chave de um chamador, que volta com o orçamento cheio; isso afrouxa o limite, mas nunca recusa a mais.
- No modo `local`, o limitador em memória começa vazio no momento da queda, porque ele não acompanha o que o Redis contou. Durante os 5 s do disjuntor, a réplica decide sozinha mesmo que o Redis já tenha voltado.
- Quando o Redis passa dos 250 ms, a réplica desiste de esperar, mas o script pode ainda rodar e gastar o orçamento. Nesse caso a mesma chamada conta no Redis e no limitador da réplica, o que nunca deixa passar a mais, e nenhum teste mede esse efeito.
- A descrição do 503 nos contratos OpenAPI ainda não cita `rate_limit_unavailable`, já que os contratos e o cliente TypeScript não foram gerados de novo.
- O limite compartilhado está ligado só em Accounts e Transfers no Compose. BFF, Identity, os outros serviços, a demo pública e os manifestos de Kubernetes continuam com o limite em memória, e os limites por endereço do Identity (login, cadastro) não foram para o Redis.
- A cota por tenant continua com o seu balde de fichas, e o modo `local` dela não está ligado em lugar nenhum por padrão. Não existe cota de tenant para leituras.
