# Réplica de leitura e read-your-writes no razão

Aqui você vê como o razão manda as leituras de saldo e extrato da carteira para uma réplica do Postgres sem que o cliente perca a própria escrita. A página mostra como ligar a réplica, o token que a escrita devolve, o que acontece quando a réplica está atrasada, como o atraso é medido e como tudo isso se compara com o `X-Min-Revision` que o lab já usa no read model do Mongo. No fim estão os testes que provam cada parte e o que continua sem prova.

Versão em inglês: [en/READ-REPLICA.md](en/READ-REPLICA.md).

## O problema que a réplica traz

Uma réplica por streaming recebe o WAL do primário e o reaplica alguns milissegundos depois, às vezes muito mais. Ela tira leitura do primário, mas abre uma janela em que quem acabou de escrever lê da réplica e não encontra a própria escrita: o saldo volta ao valor antigo e o lançamento some do extrato. Para um app de dinheiro essa é a pior experiência possível, porque o cliente acha que o depósito não entrou e tenta de novo.

O lab resolve isso com um token de posição. A escrita devolve a posição do WAL em que o primário estava depois do commit, e a leitura que manda esse token só é servida pela réplica quando ela já reaplicou até ali. Se a réplica não chega a tempo, a leitura vai para o primário.

## O caminho escolhido

A réplica serve só duas rotas do Ledger, que leem do livro no Postgres:

- `GET /wallets/{cliente}/{moeda}`, o saldo da carteira, do que está bloqueado e do que está aplicado;
- `GET /wallets/{cliente}/{moeda}/statement`, o extrato da carteira com os lançamentos e o saldo.

Todo o resto continua no primário: os lançamentos, o corpo da resposta de cada escrita, o balancete (`GET /ledger/trial-balance`), a fila de operações e as leituras de depósito, cartão, payout e bloqueio, que vêm do EventStoreDB. O código fica em `src/Services/Ledger/Lab.Ledger.Application/ReplicaReads.cs` (a decisão), `src/Services/Ledger/Lab.Ledger.Infrastructure/PostgresReplica.cs` (as posições do WAL e as métricas) e `src/Services/Ledger/Lab.Ledger.Api/ReplicaReadEndpoints.cs` (os cabeçalhos).

## Como ligar

No Compose, a réplica vive no perfil `replica` e sobe com:

```bash
make up-ledger
make up-replica
```

O `scripts/replica-up.sh` acrescenta `host replication all all scram-sha-256` ao `pg_hba.conf` do primário, recarrega a configuração e só então sobe o `postgres-replica`, que clona o primário com `pg_basebackup -R -X stream` e passa a seguir o WAL. A edição do `pg_hba.conf` é feita no volume que já existe, então os dados e o resto da stack ficam como estavam. A réplica escuta em `127.0.0.1:5433` (`POSTGRES_REPLICA_PORT`), e o script termina mostrando `pg_stat_replication` com o estado `streaming` e o atraso em bytes.

O Ledger só lê da réplica quando recebe a string de conexão dela. No `.env`:

```bash
LEDGER_REPLICA_CONNECTION_STRING=Host=postgres-replica;Port=5432;Username=lab;Password=lab;Database=ledger
```

Sem essa variável nada muda: as leituras continuam no primário e nenhum cabeçalho novo aparece. As outras chaves têm padrão e raramente precisam mudar:

| Chave | Padrão | O que faz |
|---|---|---|
| `Postgres:ReplicaConnectionString` | vazia | Liga a réplica |
| `Postgres:ReplicaMaxWaitMilliseconds` | 500 | Quanto uma leitura com token espera a réplica antes de ir ao primário |
| `Postgres:ReplicaPollMilliseconds` | 10 | O intervalo entre duas consultas à posição de replay da réplica |
| `Postgres:ReplicaLagSampleSeconds` | 5 | O intervalo da amostra de atraso que alimenta a métrica |

Réplica e células (`Ledger:Cells`) não convivem ainda. Como cada célula precisaria da sua própria réplica, o serviço se recusa a subir com as duas configuradas, em vez de ler de uma réplica que não corresponde à célula do tenant.

## O token

Com a réplica ligada, toda escrita bem-sucedida nas rotas de carteira, depósito, cartão, payout, bloqueio e operações do Ledger responde com o cabeçalho `X-Commit-Position`, por exemplo `0/3000148`. O valor sai de `pg_current_wal_lsn()` consultado no primário depois que o commit já aconteceu, por isso ele está no registro de commit ou além dele. Ou seja, uma réplica que reaplicou até essa posição já mostra a escrita, e talvez outras que vieram depois, o que não atrapalha. Se a consulta da posição falhar, a escrita continua valendo, porque já foi gravada, e a resposta só vem sem o cabeçalho.

A leitura devolve o token em `X-Min-Position`, e a resposta conta de onde veio em dois cabeçalhos:

```http
GET /wallets/{cliente}/GBP/statement
X-Min-Position: 0/3000148

200 OK
X-Read-Source: replica
X-Read-Reason: caught_up
```

| `X-Read-Source` | `X-Read-Reason` | Quando |
|---|---|---|
| `replica` | `unpinned` | A leitura não mandou token e aceita o atraso da réplica |
| `replica` | `caught_up` | A réplica já tinha reaplicado até o token, ou chegou lá dentro da espera |
| `primary` | `replica_behind` | A réplica não chegou ao token em `ReplicaMaxWaitMilliseconds`, inclusive quando já tinha respondido atrasada e a consulta seguinte não terminou dentro do que restava da espera |
| `primary` | `replica_unavailable` | A réplica falhou ao informar a posição, não respondeu à primeira consulta dentro da espera ou falhou durante a própria leitura |
| `primary` | `replica_not_replaying` | A conexão da réplica aponta para um banco que não está em recuperação, como uma réplica promovida |

Uma réplica que já respondeu atrasada e cuja consulta seguinte esgota o resto da espera continua sendo `replica_behind`. A última consulta recebe só o que sobrou da espera, às vezes poucos milissegundos, e num runner lento ela estoura sem que a réplica tenha caído. Antes isso virava `replica_unavailable`, e o CI da main pegou a diferença em `ReadReplicaTests` em 15/12/2026. O teste `A_replica_that_answered_behind_and_runs_out_the_wait_on_a_later_check_is_behind_not_unavailable` reproduz o caso sem depender de tempo de máquina.

Um `X-Min-Position` que não é uma posição do WAL, ou que vem repetido, recebe 400 `read.invalid_min_position`. Um token de uma posição que o primário ainda nem alcançou, inventado ou de outro banco, custa a espera máxima e termina no primário, então ele nunca faz a leitura mentir.

A réplica também é usada sem token. Nesse caso o cliente aceita ver o livro alguns milissegundos atrás, o que serve para quem abre o app e não acabou de escrever nada. Quem acabou de escrever manda o token.

## Por que cair no primário, e como isso se compara ao X-Min-Revision

O lab já tinha read-your-writes no serviço de contas. Lá, `GET /accounts/{id}` e `GET /accounts/{id}/statement` aceitam `X-Min-Revision`, que é a revisão do stream da conta no EventStoreDB. A leitura espera a projeção no Mongo chegar àquela revisão ouvindo a notificação de mudança que a própria projeção publica, sem polling, por até `ReadYourWrites:MaxWaitMilliseconds` (1 s). Se a projeção não chega, a resposta é 409 `projection.behind` com `Retry-After`, e o cliente que quer o valor na hora lê `/accounts/{id}/ledger`, que dobra os eventos do stream ([CONSISTENCIA-POR-OPERACAO.md](CONSISTENCIA-POR-OPERACAO.md)).

As duas soluções resolvem o mesmo problema com a mesma ideia, um token causal que a escrita entrega e a leitura cobra, mas fazem três escolhas diferentes.

A primeira é o alcance do token. A revisão do Accounts vale para um stream só, então ela diz "a conta X chegou à versão N" e não sabe nada das outras contas. A posição do WAL é global ao banco: ela cobre todas as escritas commitadas antes dela, de qualquer carteira. Isso permite que um cliente guarde só o último token que recebeu e o mande em qualquer leitura, mesmo de outra carteira, já que as posições só crescem.

A segunda é o que fazer quando a cópia atrasa. No Accounts não existe um Mongo "certo" para onde desviar, já que a fonte da verdade é outra estrutura, o stream de eventos, e montar a resposta a partir dele é trabalho diferente. Por isso a escolha foi recusar com 409 e deixar o cliente decidir. No Ledger, o primário tem exatamente as mesmas tabelas que a réplica, e a mesma consulta roda nele sem mudar nada. Cair no primário então custa só a leitura que a réplica deveria ter absorvido, e o cliente sempre recebe a resposta certa.

A terceira é como a espera acompanha a cópia. A projeção do Accounts avisa quando muda, e a espera reage ao aviso. A réplica do Postgres não avisa ninguém, então o roteador consulta `pg_last_wal_replay_lsn()` a cada `ReplicaPollMilliseconds` até chegar ao token ou estourar o prazo.

Os dois tokens são independentes. Uma `X-Commit-Position` do Ledger não diz nada sobre a projeção do Mongo, e uma `X-Min-Revision` não diz nada sobre a réplica do Postgres. Um cliente que escreve nos dois serviços guarda os dois.

Cair no primário tem um custo que precisa ficar claro: quando a réplica atrasa muito, todas as leituras com token voltam para o primário ao mesmo tempo, justamente no momento em que ele pode estar ocupado. O contador `lab.ledger.replica.reads` com `reason=replica_behind` existe para enxergar isso.

## Como o atraso é medido

`PostgresWalPositions.LagAsync` compara a posição atual do primário com a posição de replay da réplica e devolve a diferença em bytes de WAL, junto com o tempo desde a última transação reaplicada (`pg_last_xact_replay_timestamp()`). Esse segundo número cresce sozinho quando o primário fica parado, porque não há transação nova para reaplicar, então os bytes são a medida que vale. Um serviço em segundo plano tira essa amostra a cada `ReplicaLagSampleSeconds` e publica no medidor `Lab`:

| Métrica | Tipo | O que mostra |
|---|---|---|
| `lab.ledger.replica.lag_bytes` | gauge | Bytes de WAL que a réplica ainda não reaplicou; -1 quando a réplica não respondeu |
| `lab.ledger.replica.reads` | contador | Leituras por `source` e `reason` |
| `lab.ledger.replica.wait` | histograma, em segundos | Quanto as leituras com token esperaram antes de ser roteadas |

Numa execução dos testes de integração num notebook, com o replay pausado, 20 lançamentos deixaram a réplica 32.648 bytes atrás, e o atraso voltou a zero depois de retomar o replay. Com o streaming normal, 30 leituras com token logo depois de cada escrita foram todas servidas pela réplica, com mediana de 0,8 ms e máximo de 1,8 ms até a resposta. São números de uma rodada só, com primário e réplica na mesma máquina, e servem para ilustrar a ordem de grandeza, não como meta.

## Os testes

Os testes unitários em `tests/Unit/Lab.Ledger.Tests/ReplicaReadsTests.cs` cobrem a leitura e a escrita da posição no formato do Postgres e a recusa de tudo que não é posição. Eles também provam cada decisão do roteador: sem token vai para a réplica sem consultá-la, com a réplica adiante vai para ela, com a réplica alcançando no meio da espera também, com a réplica parada atrás cai no primário depois do prazo, e com a réplica fora do ar ou fora de recuperação cai no primário na hora. Uma réplica que trava em vez de recusar a conexão também não segura a leitura além do prazo, porque cada consulta da posição recebe só o que sobra da espera. E o roteador nunca desiste antes da espera inteira: um timer pode disparar uma fração de milissegundo antes de o relógio dizer que o prazo acabou, o que fazia o teste da réplica atrasada falhar de vez em quando no CI com 149,6 ms numa espera de 150 ms, por isso o timeout só é reportado depois de esperar o que o relógio ainda deve. `A_timer_that_fires_early_still_falls_back_only_after_the_whole_wait` prova isso com timers que disparam a nove décimos do prazo. Por fim, mostram que uma réplica que falha durante a leitura é trocada pelo primário e que um erro de programação não é confundido com indisponibilidade.

Os testes de integração em `tests/Integration/Lab.Ledger.IntegrationTests/ReadReplicaTests.cs` sobem, com Testcontainers, um Postgres 16 primário e uma réplica de verdade feita com `pg_basebackup`, numa rede Docker própria e em portas aleatórias (`PostgresReplicaFixture.cs`). Para que o atraso seja um fato controlado e não uma corrida, o teste pausa o replay da réplica com `pg_wal_replay_pause()`. Com isso eles provam que:

- sem token, a leitura logo depois da escrita vem da réplica e mostra o saldo antigo, enquanto o primário já mostra o novo;
- com o token, a leitura fica esperando enquanto o replay está pausado e, quando ele volta, é servida pela réplica com o saldo novo;
- com o token e a réplica parada além do prazo, a leitura vem do primário com o saldo novo;
- com o token e o contêiner da réplica congelado (`docker pause`), que não responde nem recusa, a leitura vem do primário com `replica_unavailable` em menos de 2 s, mesmo com a espera de 300 ms; sem o limite por consulta, a mesma leitura ficava presa por dezenas de segundos nos timeouts do driver;
- o atraso em bytes é maior que zero com o replay pausado e cai depois que ele volta;
- com o streaming normal, 30 leituras com token seguidas de 30 escritas foram todas servidas pela réplica com o valor certo;
- pela API, com o Ledger inteiro em `WebApplicationFactory`, o `POST /wallets/fund` devolve `X-Commit-Position`, o extrato sem token vem da réplica com saldo zero, com o token vem do primário enquanto a réplica está pausada e da réplica depois que ela alcança, e um token inválido recebe 400.

Esses testes se pulam sozinhos quando não há Docker rodando, e um teste pulado não conta como aprovado.

## O que ainda não foi provado

- Primário e réplica só rodaram na mesma máquina, nos testes e no Compose. Nenhum atraso foi medido com rede de verdade entre eles, sob carga ou durante uma partição, e os números desta página vêm de uma rodada só.
- Réplica e células não funcionam juntas, e o serviço se recusa a subir com as duas.
- Não há failover. Se o primário cair, nada promove a réplica nem troca as strings de conexão, e uma réplica promovida passa a ser tratada como `replica_not_replaying`, ou seja, as leituras com token vão para a conexão do primário antigo.
- O extrato faz duas consultas, uma para os lançamentos e outra para o saldo, fora de uma transação com snapshot único. Na réplica, o replay pode avançar entre as duas, e o saldo pode incluir um lançamento que a lista ainda não trouxe. Isso já valia para o primário e não foi corrigido aqui.
- O token cobre só o livro no Postgres. Depósitos, cartões, payouts e bloqueios lidos do EventStoreDB não passam pela réplica e não são afetados por ela.
- O contrato OpenAPI e o cliente TypeScript não anunciam `X-Commit-Position`, `X-Min-Position` nem os cabeçalhos de origem, e nem o BFF nem o console guardam ou repassam o token. Só os testes chamam o Ledger com ele.
- A réplica não está ligada na demo pública nem no deploy, e a métrica de atraso não tem painel nem alerta.
- A posição devolvida é a do primário depois do commit, não o LSN exato do commit. Ela é segura, porque nunca fica antes do commit, mas pode fazer a leitura esperar por escritas de outros clientes que vieram logo depois. O efeito disso sob carga não foi medido.
- Só a consulta da posição respeita o prazo. Uma leitura sem token, ou uma com token que já foi liberada para a réplica, roda a consulta do saldo direto nela e, se a réplica travar nesse momento, espera os timeouts do Npgsql antes de cair no primário.
- Uma leitura sem token não pergunta se a réplica ainda está em recuperação. Se ela for promovida e passar a divergir do primário, essas leituras continuam nela, cada vez mais desatualizadas, até alguém trocar a configuração.
- O token supõe `synchronous_commit` ligado, que é o padrão e o que o laboratório usa. Com ele desligado, `pg_current_wal_lsn()` pode ficar antes do registro de commit, e o token deixaria de garantir a leitura da própria escrita. Isso não foi testado.
- Alternativas que o Postgres oferece, como `synchronous_commit = remote_apply` para que o commit só volte depois que a réplica aplicou, não foram testadas nem comparadas.
