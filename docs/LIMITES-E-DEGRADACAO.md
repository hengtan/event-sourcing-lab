# Limites de requisição e degradação graciosa

Duas defesas, as duas em `Lab.Web`, ligadas em todo serviço pelo mesmo `AddLabWeb` e `UseLabWeb`:

1. **Limite de taxa** (`RateLimiting.cs`): quanto cada chamador pode pedir por minuto. Estouro devolve **429**.
2. **Teto de escritas simultâneas** (`WriteCapacity.cs`): quantas escritas o serviço aceita ao mesmo tempo. Sem vaga em até 1 s, devolve **503**, rápido, em vez de deixar a requisição esperar até estourar o timeout.

Não existe framework novo aqui. É o `Microsoft.AspNetCore.RateLimiting` e um `SemaphoreSlim`.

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

## O contrato das respostas

Igual em todos os serviços.

| Status | `title` (código estável) | Cabeçalho | Corpo |
|---|---|---|---|
| 429 | `rate_limited` | `Retry-After: n` (segundos, no mínimo 1) | `application/problem+json` com `retryAfterSeconds` igual ao cabeçalho |
| 503 | `service_saturated` | `Retry-After: 1` | `application/problem+json` com `retryAfterSeconds` |

O 503 só sai de operação de escrita, e quando sai **nada foi feito**: a mesma `Idempotency-Key` pode ser reenviada depois do `Retry-After`. O console faz exatamente isso (guarda a chave da intenção até a escrita dar certo).

No OpenAPI, toda operação (menos `/health`) documenta o 429 com `Retry-After`, e toda escrita documenta também o 503. `make audit` falha se faltar. `retryAfterSeconds` está no esquema de problema.

O 503 conta contra a disponibilidade do SLO (`docs/SLO.md` conta todo 5xx). É de propósito: um teto estourando é um sinal que o alerta deve mostrar. O 429 não conta, como todo 4xx.

## Degradação graciosa

A regra é: perder uma dependência de **leitura** nunca vira erro para quem lê; perder capacidade de **escrita** vira uma recusa rápida, honesta e segura de repetir.

| Situação | O que o sistema faz | Onde está provado |
|---|---|---|
| Redis (cache quente) fora do ar ou lento | A leitura cai para o read model no Mongo. A escrita no cache é descartada. Timeout de 250 ms e disjuntor de 3 falhas por 5 s. Detalhes em [CACHE-QUENTE.md](CACHE-QUENTE.md) | `RedisHotPathTests.With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local`, `HotReadCacheTests` |
| Stream SSE recusado (teto de 5 por cliente, 429) ou runtime sem suporte | O console cai para polling e continua mostrando o saldo e a transferência | `useStream.test.tsx` ("falls back to polling ... when streaming is refused outright", "falls back for too many streams"), `TransferStream.test.tsx` ("keeps plain polling when streaming is refused"), `AccountStreamTests` e `TransferStreamTests` (o 429 do teto) |
| Todas as vagas de escrita ocupadas (EventStoreDB ou Postgres lentos seguram as vagas) | A escrita nova espera no máximo `QueueWaitMs` e recebe 503 com `Retry-After`. Leituras e streams seguem respondendo | `ThrottlingTests.When_every_write_slot_is_taken_the_next_write_is_a_fast_503_and_reads_still_answer` |
| Cliente passa do limite de taxa | 429 com o tempo de espera; outros clientes não sentem; chamadas de serviço não são afetadas | `ThrottlingTests` (Accounts) e `RateLimitTests` (Identity) |
| Console recebe 429 ou 503 | Uma mensagem calma, no lugar de sempre (sem toast), em pt-BR e en, com o tempo de espera. A tentativa seguinte reusa a `Idempotency-Key` | `lib.test.ts` (vitest) e `e2e/throttle.spec.ts` (Playwright, com axe) |
| Redis das sessões (BFF) fora do ar | **Falha fechada**: 503 `bff.session_store_unavailable` com `Retry-After`, sem repassar a chamada e sem cair para memória. É o contrário do cache quente, de propósito: sem sessão não há como saber de quem é a chamada | `SessionFlowTests` e `RedisSessionStoreTests`, em `Lab.Bff.IntegrationTests` |

A saga de transferência trata 5xx e 429 de Accounts como falha transitória e repete com a mesma chave (`HttpAccountsGateway`), então um 503 do teto de escritas de Accounts vira uma nova tentativa da saga, não uma transferência perdida. Isso foi lido no código, não há teste que force um 503 no meio de uma saga.

## Admissão de transferências (teto de sagas em andamento)

`POST /transfers` recusa com 503, `Retry-After` e título `service_saturated` quando o número de sagas não terminais passa de `TRANSFERS_MAX_IN_FLIGHT` (global, padrão 5000) ou de `TRANSFERS_MAX_IN_FLIGHT_PER_TENANT` (por tenant, padrão 2000); 0 desliga o teto. Nada é gravado na recusa, e uma `Idempotency-Key` já aceita nunca recebe 503. Causa, números antes e depois e limites da medida: [CARGA.md](CARGA.md).

## O que isto não faz

- O BFF usa os mesmos limitadores, e métodos não seguros em `/api/*` contam como escrita (`WritesOnUnsafeMethods`), não só os que exigem `Idempotency-Key`. Os serviços atrás do BFF enxergam o BFF como chamador; o Identity recebe o IP real em `X-Forwarded-For` (só confia nele vindo da rede do BFF) e por isso o limite por IP de login continua valendo por pessoa. Detalhes em [BFF.md](BFF.md).
- O estado dos limitadores fica na memória de cada instância. Com N réplicas o limite efetivo é N vezes maior. Para um limite global seria preciso um contador compartilhado (Redis), que não foi feito.
- O teto de escritas limita a concorrência, não detecta dependência lenta por tempo de resposta. Ele protege porque as vagas se esgotam quando a dependência demora; não há disjuntor nem timeout novos aqui.
- Os valores padrão não saíram de um estudo de capacidade. Veja [CARGA.md](CARGA.md) para o que a máquina local mostrou.
- A rajada que prova o 429 roda dentro do processo, com limites baixos, em `ThrottlingTests`. O `make smoke` roda contra a pilha com limites relaxados (`.env`) e não faz rajada.
