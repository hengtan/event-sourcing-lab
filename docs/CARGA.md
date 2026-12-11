# Teste de carga, com números honestos

> **Local, um nó, Docker, não é uma afirmação de capacidade.** Os números abaixo dizem como esta máquina se comportou numa tarde, com o gerador de carga na mesma máquina que os serviços. Servem para achar gargalos e comparar antes e depois de uma mudança, não para prever produção.

## Como rodar de novo

Pré-requisitos: a pilha de pé (`make up-services`, `make up-transfers`, `make up-ledger` como em [DEMO.md](DEMO.md)) e Node 22 ou mais novo. O script não tem dependências. Ele cadastra e autentica os clientes pelo Identity, abre uma conta com saldo para cada um e só então mede.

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

Cada cliente virtual é um laço fechado, sem tempo de espera entre chamadas: manda a próxima assim que a anterior volta. A latência é do ponto de vista do cliente (inclui a rede local e o Node). Classificação: 2xx é sucesso, 429 é limitado, 503 é recusado por capacidade, o resto (e falha de rede) é erro.

### Os dois modos

- **Relaxado (capacidade):** `RATE_LIMIT_GLOBAL_PERMIT` e `RATE_LIMIT_WRITE_PERMIT` em 100000 no `.env`, e `docker compose ... up -d --force-recreate accounts-api transfers`. Mede o serviço, sem o limitador no caminho.
- **Padrão (limitador):** os padrões de [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md), 600 por minuto na global e 120 na de escrita, por cliente.

## Cenários

| Cenário | O que cada chamada faz | O que mede |
|---|---|---|
| `reads` | `GET /accounts/{id}` autenticado, a mesma conta do cliente | Leitura quente. O cache do saldo é o em memória (sem `ACCOUNTS_REDIS_CONNECTION` no `.env`), então quase tudo é acerto de cache |
| `deposits` | `POST /accounts/{id}/deposits`, chave nova a cada chamada | Caminho de escrita: EventStoreDB, idempotência no Mongo, projeção |
| `transfers` | `POST /transfers` de uma conta do cliente para a de outro cliente | O tempo para **aceitar** a transferência (202). Depois, uma amostra de 100 sagas é acompanhada até terminar |

## Ambiente

Apple M2, 8 núcleos, 24 GB; Docker Desktop com 8 núcleos e 8 GB para a VM, ~25 contêineres da pilha rodando juntos (EventStoreDB, Mongo, Postgres, Kafka, os serviços, Redis, mais um k3s de outro estudo). O gerador de carga é um único processo Node na mesma máquina. Duração de cada degrau: 10 s. Uma execução por modo, sem repetição, então não há barra de erro.

Duas condições que mudam o resultado e que vale conhecer:

- O Mongo foi limitado a 1 GB de cache do WiredTiger (`MONGO_CACHE_GB`, novo no Compose). Sem o limite, o Mongo chegou a 2,7 GB e foi morto pelo OOM da VM do Docker (código 137) três vezes durante os testes preliminares. Com o limite, ele foi morto mais uma vez, enquanto uma imagem Docker era compilada na mesma VM (a causa provável, não verificada).
- Nos testes finais, Jaeger, Prometheus, Grafana, Alertmanager e Keycloak estavam parados para aliviar a memória da VM. O tráfego não gerava traces nem métricas coletadas.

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

Aceitar uma transferência é rápido porque só grava a saga e responde 202. Quem executa as etapas é um único laço em segundo plano no serviço Transfers. O que se mediu:

| | |
|---|---|
| Transferências aceitas nos 4 degraus | 16196 |
| Vazão de aceite no melhor degrau | 758 por segundo |
| Vazão ponta a ponta (aceitas dividido pelo tempo até a última terminar) | 30.56 por segundo |
| Tempo até terminar, amostra de 100 sagas: p50 / p95 / máximo | 263.47 s / 467.6 s / 489.91 s |
| Amostra que terminou como Concluída | 100 de 100 |
| Espera total para a fila esvaziar depois do último aceite | 489.91 s |

O aceite corre a 758 por segundo e a execução anda a cerca de 30 por segundo. O resto vira fila no Postgres. A saga continua correta (nenhuma da amostra falhou), mas **uma transferência aceita sob carga pode levar minutos para completar**. Não existe hoje um limite de fila de sagas abertas nem contrapressão no `POST /transfers`: é o próximo item a decidir, e este teste é a evidência.

## Resultado 2: limites padrão, o limitador em ação

Com 600 por minuto na global e 120 na de escrita por cliente, um degrau de 10 s com pausa de 65 s entre eles. Cada cliente virtual é um cliente autenticado diferente.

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

Leitura dos números:

- O orçamento é exato: com 1 cliente, 598 leituras passam (limite 600) e 120 escritas passam (limite 120). Com 16 clientes, 9600 leituras (16 vezes 600) e 1920 escritas (16 vezes 120). Cada cliente tem o seu orçamento, e um não gasta o do outro.
- Tudo acima do orçamento vira 429 sem custo: p50 abaixo de 1 ms com 1 cliente. O limitador rejeita mais rápido do que o serviço atende, e é por isso que a "vazão" bruta da coluna Req/s é maior aqui do que no modo relaxado. **Req/s inclui os 429. A vazão útil é a coluna 2xx dividida por 10 s.**
- Zero erros e zero 503 nos dois modos. No cenário de transferência, a checagem de dono que o Transfers faz em Accounts (`GET /accounts/{id}/ledger` com o token do cliente) também gasta o orçamento global do cliente em Accounts. Se ele estoura, o Transfers devolve ao cliente o 429 de Accounts, com o mesmo `Retry-After` (implementado em `OwnershipProblemAsync`, sem teste dedicado).
- Com a saga: as 2040 transferências aceitas levaram p50 58.98 s e máximo 135.8 s para terminar na amostra.

## Onde saturou (o que foi observado, e o que não foi)

- **Leitura:** a vazão sobe até uns 5 mil por segundo a partir de 64 clientes e a latência segue subindo (p50 de 12 ms para 22 ms ao dobrar para 128). Não se sabe se o gargalo é o serviço ou o gerador de carga (um processo Node só); não foi medido separadamente.
- **Depósito:** satura perto de 575 por segundo (64 e 128 clientes dão a mesma vazão, e a latência dobra). Não foi feito perfil, então não se afirma se o limite é o EventStoreDB, a idempotência no Mongo ou a projeção.
- **Aceite de transferência:** 758 por segundo com 64 clientes, e a latência sobe de 10 para 77 ms de p50. O gargalo real é o executor de sagas, descrito acima.
- **Teto de escritas (503):** nunca disparou nos testes de carga, porque o máximo de clientes virtuais (128) não passa de 128 vagas e cada depósito dura poucos milissegundos. O 503 está provado só pelo teste automatizado com uma dependência travada (ver [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)).

## O que a carga encontrou na pilha (fora do que se pediu)

1. **Mongo morto pelo OOM da VM** sob escrita contínua com a configuração de cache padrão. Mitigação aplicada: `--wiredTigerCacheSizeGB` com `MONGO_CACHE_GB` (padrão 1) no Compose. Cada vez que o Mongo caiu, escritas e leituras de Accounts passaram a falhar com 500 e as sagas ficaram paradas até ele voltar.
2. **Postgres sem conexões** ("too many clients already", 284 ocorrências no log do Transfers) enquanto uma versão anterior do script acompanhava 200 transferências com 200 leituras simultâneas de `GET /transfers/{id}`. O teto de capacidade cobre só escritas, então a leitura de transferência não tem proteção própria. O script atual limita o acompanhamento a 8 leituras simultâneas. A causa exata não foi isolada além dessa coincidência.
3. **Fila de sagas sem limite**, descrita acima.

## Depois da carga

`make smoke` passou 59 de 59 operações depois de a fila de sagas esvaziar e com os limites de volta ao modo relaxado do `.env`.

## O que isto não prova

- Nenhuma capacidade de produção, nenhum vários nós, nenhuma rede real.
- Uma execução por modo, 10 s por degrau: variação entre execuções não foi medida.
- O gerador e os serviços disputam as mesmas CPUs. Os números do gerador mais lento (o laço de leitura) podem estar limitados por ele.
- Latência em milissegundos arredondada em duas casas pelo próprio script, medida no cliente.
