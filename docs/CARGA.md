# Teste de carga, com números honestos

Esta página mostra como rodar o teste de carga de novo, o que ele mediu e onde a pilha saturou.

> Antes de tudo: é uma execução local, num nó só, em Docker, e **não é uma afirmação de capacidade**. Os números abaixo dizem como esta máquina se comportou numa tarde, com o gerador de carga na mesma máquina que os serviços. Por isso servem para achar gargalos e comparar o antes e o depois de uma mudança, não para prever produção.

## Como rodar de novo

Você precisa da pilha de pé (`make up-services`, `make up-transfers`, `make up-ledger`, como em [DEMO.md](DEMO.md)) e de Node 22 ou mais novo. O script não tem dependências: ele cadastra e autentica os clientes pelo Identity, abre uma conta com saldo para cada um e só então começa a medir.

```bash
make load
LOAD_STEPS=1,4,16,64,128 LOAD_TRANSFER_STEPS=1,4,16,64 LOAD_OUT=/tmp/carga.json node scripts/load/load.mjs
```

| Variável | Padrão | Efeito |
|---|---|---|
| `LOAD_SCENARIOS` | `reads,deposits,transfers` | Cenários, em ordem |
| `LOAD_STEPS` | `1,4,16,64` | Degraus de concorrência (clientes virtuais, cada um com a sua conta) |
| `LOAD_TRANSFER_STEPS` | igual a `LOAD_STEPS` | Degraus só das transferências |
| `LOAD_STEP_SECONDS` | `10` | Duração de cada degrau |
| `LOAD_PAUSE_SECONDS` | `0` | Pausa entre degraus. Use 65 com os limites padrão: as janelas dos limites são de 60 s e o orçamento de um degrau vaza para o seguinte |
| `LOAD_DRAIN_SECONDS` | `600` | Quanto esperar as sagas terminarem depois do último degrau |
| `LOAD_OUT` | vazio | Grava o relatório em JSON |
| `IDENTITY_URL`, `ACCOUNTS_URL`, `TRANSFERS_URL` | portas locais | Onde medir |

Cada cliente virtual é um laço fechado, sem tempo de espera entre chamadas, ou seja, manda a próxima assim que a anterior volta. A latência é medida do ponto de vista do cliente e inclui a rede local e o Node. Na classificação, 2xx é sucesso, 429 é limitado, 503 é recusado por capacidade e todo o resto (inclusive falha de rede) conta como erro.

### Os dois modos

- O modo relaxado mede a capacidade: `RATE_LIMIT_GLOBAL_PERMIT` e `RATE_LIMIT_WRITE_PERMIT` ficam em 100000 no `.env`, seguidos de `docker compose ... up -d --force-recreate accounts-api transfers`. Assim você mede o serviço sem o limitador no caminho.
- O modo padrão exercita o limitador com os valores de [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md): 600 por minuto na regra global e 120 na de escrita, por cliente.

## Cenários

| Cenário | O que cada chamada faz | O que mede |
|---|---|---|
| `reads` | `GET /accounts/{id}` autenticado, a mesma conta do cliente | Leitura quente. O cache do saldo é o em memória (sem `ACCOUNTS_REDIS_CONNECTION` no `.env`), então quase tudo é acerto de cache |
| `deposits` | `POST /accounts/{id}/deposits`, chave nova a cada chamada | Caminho de escrita: EventStoreDB, idempotência no Mongo, projeção |
| `transfers` | `POST /transfers` de uma conta do cliente para a de outro cliente | O tempo para **aceitar** a transferência (202). Depois, uma amostra de 100 sagas é acompanhada até terminar |

## Ambiente

Apple M2, 8 núcleos, 24 GB; Docker Desktop com 8 núcleos e 8 GB para a VM, ~25 contêineres da pilha rodando juntos (EventStoreDB, Mongo, Postgres, Kafka, os serviços, Redis, mais um k3s de outro estudo). O gerador de carga é um único processo Node na mesma máquina, e cada degrau dura 10 s. Houve uma execução por modo, sem repetição, então não há barra de erro.

Duas condições mudam o resultado, e vale conhecê-las:

- O Mongo foi limitado a 1 GB de cache do WiredTiger (`MONGO_CACHE_GB`, novo no Compose). Sem o limite, o Mongo chegou a 2,7 GB e foi morto pelo OOM da VM do Docker (código 137) três vezes durante os testes preliminares. Com o limite, ele foi morto mais uma vez, enquanto uma imagem Docker era compilada na mesma VM (a causa provável, não verificada).
- Nos testes finais, Jaeger, Prometheus, Grafana, Alertmanager e Keycloak estavam parados para aliviar a memória da VM, então o tráfego não gerava traces nem métricas coletadas.

## Resultado 1: limites relaxados (capacidade do serviço)

### Leitura de uma conta (acerto de cache)

| Concorrência | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Erros |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 449.56 | 1.86 | 3.91 | 7.45 | 4496 | 0 | 0 | 0 |
| 4 | 1480.08 | 2.29 | 5.12 | 8.6 | 14804 | 0 | 0 | 0 |
| 16 | 2533.88 | 5.32 | 12.11 | 20.76 | 25342 | 0 | 0 | 0 |
| 64 | 4849.77 | 12.35 | 21.99 | 29.95 | 48521 | 0 | 0 | 0 |
| 128 | 5252.77 | 22.42 | 40.18 | 80.05 | 52586 | 0 | 0 | 0 |

### Depósito (escrita)

| Concorrência | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Erros |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 84.64 | 11.01 | 18.19 | 24.42 | 847 | 0 | 0 | 0 |
| 4 | 173.08 | 20.75 | 38.85 | 56.63 | 1735 | 0 | 0 | 0 |
| 16 | 357.69 | 40.87 | 70.34 | 95.16 | 3588 | 0 | 0 | 0 |
| 64 | 575.83 | 99.98 | 183.37 | 281.6 | 5832 | 0 | 0 | 0 |
| 128 | 574.27 | 209.3 | 362.3 | 403.13 | 5905 | 0 | 0 | 0 |

### Transferência (aceitar a requisição)

| Concorrência | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Erros |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 90.44 | 10.03 | 17.81 | 28.04 | 906 | 0 | 0 | 0 |
| 4 | 246.12 | 14.25 | 27.38 | 53.28 | 2464 | 0 | 0 | 0 |
| 16 | 518.74 | 27.38 | 56.39 | 78.23 | 5202 | 0 | 0 | 0 |
| 64 | 758.29 | 77.32 | 151.18 | 209.27 | 7624 | 0 | 0 | 0 |

### Transferência de ponta a ponta

Aceitar uma transferência é rápido porque o serviço só grava a saga e responde 202. Quem executa as etapas depois é um único laço em segundo plano no Transfers. Foi isto o que se mediu:

| | |
|---|---|
| Transferências aceitas nos 4 degraus | 16196 |
| Vazão de aceite no melhor degrau | 758 por segundo |
| Vazão ponta a ponta (aceitas dividido pelo tempo até a última terminar) | 30.56 por segundo |
| Tempo até terminar, amostra de 100 sagas: p50 / p95 / máximo | 263.47 s / 467.6 s / 489.91 s |
| Amostra que terminou como Concluída | 100 de 100 |
| Espera total para a fila esvaziar depois do último aceite | 489.91 s |

O aceite corria a 758 por segundo enquanto a execução andava a cerca de 30 por segundo, e o resto virava fila no Postgres. A saga continuava correta (nenhuma da amostra falhou), mas **uma transferência aceita sob carga levava minutos para completar**. Isso foi corrigido, como mostra a próxima seção.

### Backpressure das transferências: causa, correção e medida

#### Por que só ~30 por segundo

O executor era um único laço: listava até 50 sagas abertas e levava **uma de cada vez** até o estado final (`foreach` com `await`). Cada saga faz duas chamadas HTTP ao Accounts (débito e crédito, cada uma uma escrita no EventStoreDB) mais quatro gravações de estado no Postgres, o que soma algumas dezenas de milissegundos. Um laço serial rende, portanto, 1 dividido por esse tempo, perto de 30 por segundo, não importa quanta CPU sobre. O problema não era o intervalo de espera entre consultas (50 ms com fila, 250 ms sem) nem o Postgres, e sim a ausência de paralelismo.

#### Correção 1: paralelismo com ordem por saga

O executor agora conduz até `Transfers:RunnerConcurrency` sagas ao mesmo tempo (padrão 32, variável `TRANSFERS_RUNNER_CONCURRENCY`). Cada id de saga fica em no máximo uma tarefa por processo, por isso os passos de uma mesma transferência continuam em ordem. Entre processos, a proteção é a que já existia: a gravação confere a versão. A espera ociosa também caiu de 250 para 100 ms (`Transfers:RunnerIdleMillis`).

#### Efeito colateral encontrado e corrigido

Com o paralelismo, duas transferências da mesma conta de origem passaram a correr juntas, e o Accounts respondia 409 `aggregate.concurrency` a uma delas. O gateway tratava isso como recusa de negócio, e a saga terminava Compensada (13 de 5000 numa execução com 48 em paralelo). Agora esse 409 é tratado como falha transitória (uma exceção, que o orquestrador repete com a mesma referência idempotente), e o padrão de `Transfers:RetryAttempts` subiu de 3 para 5. O teste dispara 24 transferências da mesma conta em paralelo, e todas terminam Concluídas com o saldo exato.

#### Correção 2: controle de admissão

Mesmo com um executor mais rápido, aceitar sem limite só empurra o problema para a frente. Por isso o `POST /transfers` agora recusa com **503**, `Retry-After` e `application/problem+json` (título `service_saturated`, o mesmo código do teto de escritas) quando há sagas em andamento demais:

| Variável | Padrão | Efeito |
|---|---|---|
| `TRANSFERS_MAX_IN_FLIGHT` | 5000 | Teto global de sagas não terminais (Running ou Compensating). 0 desliga |
| `TRANSFERS_MAX_IN_FLIGHT_PER_TENANT` | 2000 | Teto por tenant. 0 desliga |
| `TRANSFERS_ADMISSION_RETRY_AFTER_SECONDS` | 5 | Valor do `Retry-After` |

Quando recusa, nada é gravado, então a mesma `Idempotency-Key` pode ser repetida depois. **Uma chave já aceita nunca recebe 503**: repetir a chamada devolve a transferência original. A contagem usa o índice parcial de sagas abertas (e um índice por tenant, `ix_sagas_open_tenant`) e para no teto, de modo que custa pouco mesmo com o teto cheio. O teto é aproximado, já que duas requisições simultâneas no limite podem passar as duas, por poucas unidades.

#### Medida, antes e depois

A medida foi local, num nó, com a mesma máquina e o mesmo script (`LOAD_SCENARIOS=transfers LOAD_TRANSFER_STEPS=16 LOAD_STEP_SECONDS=3`), uma execução de cada, sem repetição e com os limites relaxados do `.env` local. O degrau é pequeno de propósito, para não inflar a pilha de desenvolvimento.

| | Antes (executor serial) | Depois (32 em paralelo, tetos padrão) | Depois, teto global 300 |
|---|---:|---:|---:|
| Transferências aceitas (202) | 2391 | 731 | 655 |
| Recusadas com 503 | 0 | 0 | 699 |
| Aceite, req/s (só 2xx) | 794 | 237 | 218 |
| p50 / p95 do aceite, ms | 19 / 31 | 61 / 114 | 16 / 99 |
| Vazão ponta a ponta, sagas/s | 34.5 | 129.6 | 146.1 |
| Fila esvaziou depois do último aceite | 66.4 s | 2.8 s | 1.7 s |
| Amostra de 100: p50 / máximo para terminar | 35.2 s / 66.4 s | 2.3 s / 2.9 s | 2.0 s / 2.8 s |
| Amostra concluída | 100 de 100 | 100 de 100 | 100 de 100 |
| Erros | 0 | 0 | 0 |

O aceite caiu de 794 para 237 por segundo porque agora o executor disputa CPU e o Accounts com o aceite, na mesma máquina. O que importa é que a transferência aceita termina em segundos e não em minutos, e que a vazão ponta a ponta subiu de cerca de 34 para cerca de 130 por segundo. Com o teto em 300, o serviço aceitou 655, recusou 699 com 503 (p50 de 16 ms, ou seja, a recusa é barata) e a fila não passou do teto. Em execuções intermediárias com 16 e 48 em paralelo, a vazão ponta a ponta foi de 91 e 133 por segundo (um degrau de 5 s), então o ganho de 32 para 48 é pequeno e o padrão ficou em 32.

Os mesmos avisos continuam valendo: um nó, o gerador na mesma máquina, nenhuma repetição e nenhuma afirmação de capacidade de produção. Os backlogs de 16 mil a 60 mil das execuções grandes não foram reproduzidos de novo, já que só o degrau pequeno foi medido.

## Resultado 2: limites padrão, o limitador em ação

Aqui valem 600 por minuto na regra global e 120 na de escrita, por cliente, com degraus de 10 s e uma pausa de 65 s entre eles. Cada cliente virtual é um cliente autenticado diferente.

| Concorrência | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Erros |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 821.4 | 0.81 | 3.29 | 6.94 | 598 | 7616 | 0 | 0 |
| 16 | 5610.07 | 2.06 | 6.77 | 11.55 | 9600 | 46507 | 0 | 0 |

| Concorrência | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Erros |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 1012.06 | 0.74 | 1.41 | 10.48 | 120 | 10001 | 0 | 0 |
| 16 | 2338.58 | 3.05 | 37.85 | 57.3 | 1920 | 21468 | 0 | 0 |

| Concorrência | Req/s | p50 ms | p95 ms | p99 ms | 2xx | 429 | 503 | Erros |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 990.48 | 0.65 | 2.2 | 8.04 | 120 | 9785 | 0 | 0 |
| 16 | 3008.41 | 2.58 | 21.61 | 42.9 | 1920 | 28166 | 0 | 0 |

O que os números mostram:

- O orçamento é exato: com 1 cliente, 598 leituras passam (limite 600) e 120 escritas passam (limite 120). Com 16 clientes, 9600 leituras (16 vezes 600) e 1920 escritas (16 vezes 120). Cada cliente tem o seu orçamento, e nenhum gasta o do outro.
- Tudo o que passa do orçamento vira 429 sem custo, com p50 abaixo de 1 ms para 1 cliente. O limitador rejeita mais rápido do que o serviço atende, e é por isso que a "vazão" bruta da coluna Req/s é maior aqui do que no modo relaxado. **A coluna Req/s inclui os 429, e a vazão útil é a coluna 2xx dividida por 10 s**.
- Não houve erro nem 503 em nenhum dos dois modos. No cenário de transferência, a checagem de dono que o Transfers faz em Accounts (`GET /accounts/{id}/ledger` com o token do cliente) também gasta o orçamento global do cliente em Accounts. Se ele estoura, o Transfers devolve ao cliente o 429 de Accounts, com o mesmo `Retry-After` (implementado em `OwnershipProblemAsync`, sem teste dedicado).
- Na saga, as 2040 transferências aceitas levaram, na amostra, p50 de 58.98 s e máximo de 135.8 s para terminar.

## Onde saturou (o que foi observado, e o que não foi)

- Na leitura, a vazão chega a uns 5 mil por segundo a partir de 64 clientes, e a latência continua subindo (p50 de 12 ms para 22 ms ao dobrar para 128). Não se sabe se o gargalo é o serviço ou o gerador de carga (um processo Node só), porque isso não foi medido separadamente.
- O depósito satura perto de 575 por segundo (64 e 128 clientes dão a mesma vazão, e a latência dobra). Como não foi feito perfil, não dá para afirmar se o limite é o EventStoreDB, a idempotência no Mongo ou a projeção.
- O aceite de transferência chega a 758 por segundo com 64 clientes, e o p50 sobe de 10 para 77 ms. O gargalo real era o executor de sagas serial, já corrigido (ver acima).
- O teto de escritas (503) nunca disparou nos testes de carga, porque o máximo de clientes virtuais (128) não passa de 128 vagas e cada depósito dura poucos milissegundos. O 503 está provado só pelo teste automatizado com uma dependência travada (ver [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)).

## O que a carga encontrou na pilha (fora do que se pediu)

1. O Mongo foi morto pelo OOM da VM sob escrita contínua, com a configuração de cache padrão. A mitigação aplicada foi `--wiredTigerCacheSizeGB` com `MONGO_CACHE_GB` (padrão 1) no Compose. Cada vez que o Mongo caiu, escritas e leituras de Accounts passaram a falhar com 500, e as sagas ficaram paradas até ele voltar.
2. O Postgres ficou sem conexões ("too many clients already", 284 ocorrências no log do Transfers) enquanto uma versão anterior do script acompanhava 200 transferências com 200 leituras simultâneas de `GET /transfers/{id}`. O teto de capacidade cobre só escritas, então a leitura de transferência não tem proteção própria, e o script atual limita o acompanhamento a 8 leituras simultâneas. A causa exata não foi isolada além dessa coincidência.
3. A fila de sagas não tinha limite. Isso foi corrigido com o executor paralelo e o controle de admissão, descritos acima.

## Depois da carga

`make smoke` passou 59 de 59 operações depois de a fila de sagas esvaziar e com os limites de volta ao modo relaxado do `.env`.

## O que isto não prova

- Não prova capacidade de produção, comportamento com vários nós nem rede real.
- Houve uma execução por modo, com 10 s por degrau, então a variação entre execuções não foi medida.
- O gerador e os serviços disputam as mesmas CPUs, por isso os números do gerador mais lento (o laço de leitura) podem estar limitados por ele.
- A latência é medida no cliente, em milissegundos, e o próprio script a arredonda para duas casas.
