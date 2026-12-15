# Carga de SSE: streams abertos e latência de entrega

Com esta página você roda de novo o teste de carga dos streams de conta, entende o que cada número mede e vê o que uma execução numa máquina só mostrou de fato.

> Antes de tudo: foram execuções locais, numa máquina só, com o gerador de carga e todos os containers dividindo a mesma CPU, e **nenhum número aqui é afirmação de capacidade**. Pior que isso, a máquina estava sendo usada por outros processos pesados ao mesmo tempo (a carga média do sistema chegou a 148 num processador de 8 núcleos nas amostras feitas durante as execuções), por isso as latências variaram muito de uma execução para a outra. O que vale tirar daqui é o que se repetiu em todas as execuções, e a seção do fim diz qual é.

## O que o script faz

O `scripts/load/sse-load.mjs` não tem dependências e fala só com o BFF, do mesmo jeito que o console: cookie de sessão, `Origin` permitida e `X-Lab-Csrf` nas escritas. Ele segue estes passos:

1. Cadastra, confirma (lendo o e-mail no Mailpit) e autentica `ceil(N / 5)` clientes pelo BFF, e abre uma conta para cada um.
2. Abre N streams em `/api/accounts/accounts/{id}/stream`, cinco por cliente, que é o limite padrão por cliente (`Streams:MaxPerCustomer`). Os cinco streams de um cliente olham a mesma conta, então cada depósito vira cinco frames.
3. Cada cliente faz `SSE_DEPOSITS` depósitos de 1 unidade, um a cada `SSE_DEPOSIT_INTERVAL_MS`, começando num instante aleatório dentro do primeiro intervalo para espalhar as escritas. A taxa total de depósitos é `clientes × 1000 / intervalo` por segundo.
4. Casa cada frame recebido com o depósito que o gerou pela revisão (a `version` da resposta do depósito é a `revision` do frame) e calcula os percentis.

O primeiro frame de cada stream é o estado atual e fica fora da medida, do mesmo jeito que no histograma do servidor, porque a revisão dele é anterior a todo depósito do script e não casa com nenhum. Como o casamento é pela revisão, e não pela posição, um stream aberto antes de a conta aparecer no modelo de leitura também não perde o primeiro frame ao vivo.

| Variável | Padrão | Efeito |
|---|---|---|
| `SSE_STREAMS` | `50` | Quantos streams abrir |
| `SSE_STREAMS_PER_CUSTOMER` | `5` | Streams por cliente, ou seja, quantos clientes são cadastrados |
| `SSE_DEPOSITS` | `20` | Depósitos por cliente |
| `SSE_DEPOSIT_INTERVAL_MS` | `250` | Intervalo entre os depósitos de um mesmo cliente |
| `SSE_SETTLE_SECONDS` | `10` | Quanto esperar os últimos frames depois do último depósito |
| `BFF_URL`, `FRONT_ORIGIN`, `MAILPIT_URL` | portas locais | Onde medir |
| `LOAD_OUT`, `LOAD_LABEL` | vazio, `sse` | Grava o relatório em JSON |

O relatório traz duas latências, e a diferença entre elas importa:

- `deliveryFromDepositSent` mede do momento em que o script mandou o `POST` do depósito até o frame chegar ao script. Ou seja, inclui o BFF, a escrita no EventStoreDB, a projeção, o push e o BFF de novo na volta.
- `deliveryFromEventTime` mede do `occurredAt` do evento, gravado pelo serviço, até o frame chegar ao script. É a mesma ideia do histograma `lab.sse.delivery_latency`, só que medida no cliente e com o relógio do host contra o relógio do container. Os dois relógios podem divergir, e essa diferença entra na medida.

## Como rodar de novo

Você precisa de Node 22 ou mais novo e da pilha com EventStoreDB, Mongo, Redis, MinIO, Accounts, Identity, Mailpit e BFF de pé. Para não brigar por porta com outra pilha na mesma máquina, as execuções abaixo usaram um projeto de Compose separado, com as portas trocadas por variáveis no arquivo de ambiente:

```bash
docker compose -p sseload -f infra/docker-compose.yml --env-file sse.env \
  --profile core --profile services up -d --build eventstore mongo redis minio accounts-api identity mailpit bff

BFF_URL=http://localhost:5294 MAILPIT_URL=http://localhost:8225 \
  SSE_STREAMS=1000 SSE_DEPOSITS=20 SSE_DEPOSIT_INTERVAL_MS=2500 \
  LOAD_OUT=/tmp/sse-1000.json node scripts/load/sse-load.mjs
```

Os limites de taxa ficaram relaxados no `sse.env` (`RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_WRITE_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`, `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_CONFIRM_PERMIT`, `BFF_RATE_LIMIT_GLOBAL_PERMIT` e `BFF_RATE_LIMIT_WRITE_PERMIT` em 100000), porque com os padrões o cadastro de dezenas de clientes da mesma origem recebe 429 antes de o teste começar. O limite de streams por cliente ficou no padrão, 5.

## Ambiente

| Item | Valor |
|---|---|
| Máquina | Apple M2, 8 núcleos, 24 GB |
| Docker | 29.10.2, com 8 CPUs e 8 GB para a VM |
| Node do gerador | 23.11.0, na mesma máquina |
| Réplicas | uma de cada serviço, com o notificador em memória (sem `ACCOUNTS_REDIS_CONNECTION`) |
| Outros processos | sim, pesados e fora do controle do teste, com carga média entre 45 e 148 nas amostras |

## O que foi medido

Todas as execuções usaram 20 depósitos por cliente e a mesma taxa total, 80 depósitos por segundo, de modo que só o número de streams (e, com ele, o de frames por segundo) muda de uma linha para a outra. Com 5 streams por conta, 80 depósitos por segundo são 400 frames por segundo.

| Streams pedidos | Abertos | Frames esperados | Frames recebidos | Depósito, p50 / p95 | Entrega desde o evento, p50 / p95 / p99 | Execução |
|---|---|---|---|---|---|---|
| 100 | 100 | 2.000 | 2.000 | 24 ms / 75 ms | 21 ms / 79 ms / 102 ms | 1 |
| 100 | 100 | 2.000 | 2.000 | 224 ms / 938 ms | 1,8 s / 4,1 s / 4,4 s | 2 |
| 500 | 500 | 9.000 | 9.000 | 158 ms / 21,4 s | 125 ms / 61,8 s / 62,2 s | 1 |
| 1.000 | 1.000 | 20.000 | 20.000 | 117 ms / 853 ms | 9,1 s / 14,6 s / 15,4 s | 1 |
| 1.000 | 1.000 | 20.000 | 20.000 | 17 ms / 176 ms | 13 ms / 2,0 s / 2,9 s | 2 |
| 2.000 | 1.908 | 38.160 | 38.160 | 62 ms / 369 ms | 3,5 s / 14,0 s / 14,3 s | 1 |

"Frames esperados" conta só os streams que abriram e só os depósitos aceitos. Na execução de 500 streams, 200 depósitos falharam (100 com 500 e 100 com 504, e a causa não foi registrada), por isso o esperado é 9.000 e não 10.000. Na de 2.000, 92 streams não abriram: 52 com `ECONNREFUSED` na porta do BFF, 37 com 503 e 2 com 500, além de um `EPIPE`.

## O que dá para concluir

- Em todas as execuções, todo stream que abriu recebeu todos os frames dos depósitos aceitos, sem perda e sem `end` antes da hora. Isso inclui 1.908 streams abertos ao mesmo tempo pelo BFF e 38.160 frames casados um a um.
- Até 1.000 streams, todos abriram, em 0,7 s a 2,1 s. Com 2.000, cerca de 5% das conexões foram recusadas, e a causa não foi isolada: pode ser o proxy de portas do Docker Desktop, o Kestrel do BFF, o próprio Node do gerador ou a máquina sobrecarregada.
- As latências não servem para comparar tamanhos, porque a mesma configuração deu 21 ms numa execução e 1,8 s na outra, e 1.000 streams chegaram a ser mais rápidos que 100. Quando a entrega fica em segundos, o depósito também fica lento na mesma execução, o que aponta para o caminho de escrita e de projeção disputando CPU com o resto da máquina, e não para o push em si. Essa leitura é uma hipótese, porque o histograma do servidor e a defasagem da projeção (`lab.projection.event_age`) não foram coletados durante estas execuções.
- As execuções com p50 de dezenas de milissegundos mostram o que o caminho consegue quando sobra CPU, mas nenhuma rodou numa máquina tranquila, então não dá para dizer que esse é o comportamento normal.

## O que ainda não foi provado

- A capacidade continua desconhecida, já que nenhuma execução rodou numa máquina dedicada, nem com o gerador separado dos serviços, nem repetida o bastante para ter intervalo de confiança.
- O gargalo não foi localizado. Faltou coletar `lab.sse.open_streams`, `lab.sse.delivery_latency` e `lab.projection.event_age` no Prometheus durante a carga, por isso a separação entre atraso da projeção e atraso do push é inferida, não medida.
- O stream de transferência ficou de fora: o script só abre streams de conta, e o de transferência, que lê o Postgres a cada 250 ms por stream, não passou por carga.
- Nada rodou com várias réplicas. Foi uma réplica do Accounts e uma do BFF, então a entrega entre instâncias pelo Redis sob carga não foi medida.
- Não se sabe a causa das conexões recusadas com 2.000 streams, nem se elas somem com o Docker no Linux ou com mais descritores de arquivo.
- O navegador ficou de fora, porque o gerador é Node, sem o limite de 6 conexões HTTP/1.1 por origem que o navegador impõe, então o resultado não diz nada sobre muitas abas.
