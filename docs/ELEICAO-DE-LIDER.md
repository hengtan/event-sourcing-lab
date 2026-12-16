# Eleição de líder com lease e fencing token

Com esta página você entende como várias réplicas do Accounts decidem quem roda as projeções, a varredura de contas quentes e o worker de exportação, e por que um líder antigo que acorda de uma pausa longa não consegue estragar o trabalho do líder novo. Ela também mostra como ligar a eleição, que testes provam cada garantia e o que continua sem prova.

Versão em inglês: [en/LEADER-ELECTION.md](en/LEADER-ELECTION.md).

## O problema

Até aqui, só a réplica 1 projetava e a réplica 2 subia com `Projections:Run=false` ([GATEWAY.md](GATEWAY.md)). Isso evita duas réplicas somando o mesmo gasto mensal, mas deixa as leituras paradas quando a réplica 1 cai, já que ninguém assume. A varredura de contas quentes e o worker de exportação, por outro lado, rodavam nas duas réplicas sem coordenação nenhuma.

Uma trava simples não resolve sozinha. Se o líder fica parado por uma pausa de GC, uma VM congelada ou uma rede que some por alguns segundos, o lease dele expira, outra réplica assume, e o líder antigo acorda achando que ainda manda. Ele termina a escrita que estava no meio e move um checkpoint que já pertence ao líder novo. Por isso a eleição vem acompanhada de um fencing token, um número que só cresce e que toda escrita de checkpoint carrega: o armazenamento recusa quem chega com número menor que o que já viu.

## Como funciona

Cada papel tem o seu lease, numa linha da tabela `leader_leases` do Postgres: `accounts/projections`, `accounts/hot-account-sweeper` e `accounts/statement-exports`. Assim os papéis podem liderar de réplicas diferentes, e a carga não fica toda numa só.

1. Toda réplica faz campanha pelo papel com `PostgresLeaseStore.TryAcquireAsync`. É um único upsert que só toma a linha quando o lease atual já expirou e, no mesmo comando, soma 1 ao token. Como a troca de dono e o incremento acontecem juntos, o token nunca se repete nem volta.
2. Quem ganha roda o trabalho do papel e renova o lease a cada `Leadership:RenewSeconds`. A renovação só vale se o mesmo dono ainda tem o mesmo token e o lease ainda não venceu.
3. O líder desiste sozinho antes do fim do lease, contado pelo relógio dele a partir do momento em que mandou o pedido, menos uma margem de um quinto do TTL. Se a renovação falha por erro de rede, ele continua até essa hora e então para; se a renovação responde que perdeu o lease, ele para na hora.
4. Ao parar, o `LeaderElector` cancela o trabalho, espera ele terminar e libera o lease, de modo que um desligamento normal passa a liderança logo. Liberar só marca o lease como vencido e mantém o token, para o próximo mandato continuar contando de onde parou.
5. A validade do lease é sempre julgada por `clock_timestamp()` no Postgres, nunca pelo relógio de uma réplica, então réplicas com relógios diferentes concordam sobre quem é o dono.

O `ProjectionHost` roda as projeções dentro de `LeaderElection.RunAsLeaderAsync`. Ao ganhar o mandato, ele guarda o token, liga cada projeção com o token posto em `ProjectionFence` (um valor ambiente que acompanha o fluxo assíncrono) e, ao perder, cancela todas e espera elas pararem. Uma projeção cuja escrita é recusada pela cerca para de rodar naquela réplica, porque isso só acontece quando um líder mais novo já assumiu.

## O fence no checkpoint

Cada checkpoint guarda, ao lado da posição, o maior token que já escreveu nele. A regra vale em todos os armazenamentos de checkpoint do Accounts:

| Onde | Como a cerca é checada |
|---|---|
| Mongo (`MongoReadModelStore`, `MongoCheckpointStore`, `MongoTenantEventFeedStore`) | `MongoFencedCheckpoints` faz um upsert filtrado por `Fence <= token`. Se o fence guardado é maior, o upsert tenta inserir um segundo documento com o mesmo id e a chave duplicada o recusa, dentro da mesma transação da mudança no read model, que então é desfeita inteira. |
| Postgres (`PostgresTenantAnalyticsStore`, `PostgresStatementSearchStore`) | `PostgresCheckpointFence.ClaimAsync` roda primeiro na transação: sobe o fence para o token e trava a linha, ou não devolve linha nenhuma porque o fence já é maior, e aí a transação toda é recusada. |
| Memória (`InMemoryReadModelStore`, `InMemoryCheckpointStore`) | `InMemoryFences` aplica a mesma regra, o que permite testar o host sem infraestrutura. |

Há um detalhe que fecha uma brecha. O líder novo, ao ler o checkpoint para saber de onde começar, já reivindica o fence com o token dele. Sem isso, o líder antigo ainda poderia escrever entre a leitura e a primeira escrita do novo, e o novo reaplicaria um evento que não é idempotente, como a soma do gasto mensal. Com a reivindicação na leitura, qualquer escrita posterior do antigo é recusada.

O reset de uma reconstrução também passa pela cerca. No Mongo, ele primeiro reivindica o fence, depois apaga os documentos e só no fim limpa a posição, mantendo o fence, de modo que um líder antigo é barrado antes de apagar qualquer coisa e uma falha no meio do caminho nunca deixa a posição zerada com os documentos velhos ainda lá (o que faria a reconstrução somar tudo de novo por cima). Uma réplica que não roda as projeções responde a `POST /admin/projections/{name}/rebuild` com 409 `projection.not_leader`, em vez de apagar um read model que ela não vai reconstruir, e a mesma resposta vale para um líder cujo reset a cerca recusou porque outro token já assumiu a projeção.

Uma escrita sem token, que é o caso de quem roda com a eleição desligada, não checa nem mexe no fence. Assim os bancos que já existiam continuam funcionando, e um checkpoint gravado antes da cerca é lido normalmente e reivindicado pelo primeiro líder.

## Varredura e exportação

O `HotAccountSweeper` faz a varredura periódica só enquanto lidera `accounts/hot-account-sweeper`. A habilitação das contas quentes listadas na configuração continua rodando em toda réplica, já que é idempotente e protegida pela revisão esperada do stream. Uma varredura de um líder antigo também esbarra na revisão esperada do EventStoreDB, por isso esse papel não precisa de fence próprio.

O `StatementExportWorker` só reivindica e processa jobs enquanto lidera `accounts/statement-exports`. Cada job continua com o seu lease no Mongo, que já impedia dois workers de pegar o mesmo job ao mesmo tempo.

## Por que lease no Postgres, e não advisory lock nem Redis

Um advisory lock do Postgres pertence à sessão. Ele não tem TTL, exige uma conexão presa durante todo o mandato (o que briga com pool e com PgBouncer em modo transação) e não dá token nenhum. Pior, um processo pausado com a conexão aberta continua dono da trava, e ninguém assume. Já um lease com SET NX e TTL no Redis expira sozinho, mas o token precisaria de um INCR à parte, que não é atômico com a posse, e um Redis que perde dados num failover pode devolver o contador para trás, o que quebra a única garantia que importa. O Postgres já está na pilha, guarda o token de forma durável e faz a posse e o incremento num só comando, com o relógio do próprio banco.

## Como ligar

| Chave | Padrão | Efeito |
|---|---|---|
| `Leadership:ConnectionString` | vazio | Liga a eleição usando esse Postgres. Vazio deixa a eleição desligada e `Projections:Run` decide, como antes. |
| `Leadership:TtlSeconds` | 10 | Duração do lease. É o pior tempo até um seguidor assumir depois que o líder morre sem liberar. |
| `Leadership:RenewSeconds` | 3 | Intervalo de renovação. Precisa ser menor que o TTL menos a margem, senão o serviço não sobe. |
| `Leadership:RetrySeconds` | 2 | Intervalo de campanha de quem não lidera. |

Com a eleição ligada, as duas réplicas podem subir com `Projections:Run=true`. O Compose local ainda não faz isso: a réplica 2 continua com `Projections:Run=false` e nenhuma das duas recebe `Leadership:ConnectionString`.

## O que os testes provam

| Garantia | Teste |
|---|---|
| Só um de dois candidatos lidera enquanto o líder renova, em 16 rodadas de renovação num relógio que só o teste avança, de modo que uma máquina ocupada não consegue deixar o lease expirar entre duas renovações | `Only_one_of_two_electors_leads_while_the_leader_keeps_renewing` (`Lab.BuildingBlocks.Tests`) |
| O token só cresce, e um lease vencido não renova | `Lease_store_hands_out_one_lease_at_a_time_and_a_growing_token` (`Lab.BuildingBlocks.Tests`), `Postgres_lease_token_only_grows_and_an_expired_holder_cannot_renew` (`Lab.Accounts.IntegrationTests`) |
| Quando o líder morre sem liberar, ele deixa de liderar pelo próprio relógio antes de o lease vencer no store, e o seguidor assume com token maior entre o fim do lease e uma retentativa depois, sem que os dois liderem juntos em nenhum passo do relógio | `Follower_takes_over_within_the_lease_after_the_leader_dies_without_releasing` (memória) e `Follower_takes_the_postgres_lease_within_the_ttl_after_the_leader_dies` (Postgres real) |
| O host projeta só no líder, o seguidor recusa rebuild e, quando o líder morre, assume dentro do mesmo prazo e retoma do checkpoint sem duplicar, sem que os dois hosts projetem juntos em nenhum passo do relógio | `Projection_host_runs_on_the_leader_only_and_the_follower_resumes_after_the_leader_dies` (`Lab.BuildingBlocks.Tests`) |
| Um líder pausado no meio da escrita perde o lease, o novo assume, e a escrita atrasada do antigo, feita com o token velho, é recusada sem mexer no read model | `A_leader_paused_mid_write_loses_the_lease_and_its_late_write_is_fenced_off` (`Lab.BuildingBlocks.Tests`) |
| A cerca recusa o token antigo no Postgres real, e o read model de analytics fica só com o que o líder novo escreveu | `A_paused_leader_wakes_up_after_losing_the_lease_and_postgres_refuses_its_analytics_write` (`Lab.Accounts.IntegrationTests`) |
| A cerca recusa o token antigo no Mongo real, na escrita, no checkpoint, na leitura e no reset, e o reset sob token mantém o fence | `A_paused_leader_cannot_overwrite_the_new_leaders_mongo_checkpoint_or_its_read_model` (`Lab.Accounts.IntegrationTests`) |
| A simples leitura do checkpoint pelo líder novo já barra o antigo, antes de o novo escrever qualquer coisa, em memória, no Postgres (analytics e busca no extrato) e no Mongo | `A_new_leader_that_only_read_the_checkpoint_already_fences_off_the_old_leader` (`Lab.BuildingBlocks.Tests`), `A_new_leader_that_only_read_the_postgres_checkpoints_already_fences_off_the_old_leader` e `A_new_leader_that_only_read_the_mongo_checkpoint_already_fences_off_the_old_leader` (`Lab.Accounts.IntegrationTests`) |
| Um líder cujo reset a cerca recusa responde como não líder e não apaga o read model | `A_leader_whose_projection_a_newer_token_claimed_refuses_the_rebuild_and_keeps_the_read_model` (`Lab.BuildingBlocks.Tests`) |
| `Leadership:ConnectionString` liga um lease por papel com o escopo `accounts`, e uma renovação mais longa que o lease impede a subida | `Leadership_connection_string_turns_election_on_for_every_accounts_role_and_rejects_a_renewal_that_outlives_the_lease` (`Lab.Accounts.IntegrationTests`) |
| Um checkpoint gravado antes da cerca é lido e reivindicado | `Checkpoints_written_before_fencing_existed_are_read_and_claimed` (`Lab.Accounts.IntegrationTests`) |

Os testes de troca de líder em memória (`Follower_takes_over_within_the_lease_after_the_leader_dies_without_releasing`, `Projection_host_runs_on_the_leader_only_and_the_follower_resumes_after_the_leader_dies` e `A_leader_paused_mid_write_loses_the_lease_and_its_late_write_is_fenced_off`) rodam no mesmo relógio que só o teste avança, compartilhado pelos dois candidatos e pelo lease store. O teste anda 10 ms de cada vez, ou até o próximo timer armado se ele vencer antes, e espera os dois candidatos e os hosts assentarem antes de olhar. Em cada passo ele confere que os dois nunca lideram nem projetam juntos e que quem lidera ainda está antes da última renovação bem-sucedida mais TTL menos a margem. Por isso uma máquina lenta não consegue acordar o timer de renúncia do líder antigo tarde demais, que foi exatamente o que derrubou o teste do host no CI quando ele usava o relógio do sistema. O tempo real só aparece como limite de travamento, nunca numa asserção de prazo.

Os testes de integração precisam de Postgres em `localhost:5432` e, os de Mongo, também de `localhost:27017` com replica set; sem isso eles se pulam. A "morte" de uma réplica é simulada por um `ILeaseStore` que, depois de morto, não alcança mais o banco e nunca libera o lease, que é o que um processo morto ou isolado da rede faz.

## O que ainda não foi provado

- Nenhum teste sobe dois processos reais do Accounts com a eleição ligada. A troca de líder foi provada com dois candidatos no mesmo processo, contra o Postgres de verdade e contra o host em memória, e a morte é simulada cortando o acesso ao lease store, não matando um processo.
- A pausa de GC é simulada por uma projeção que para antes de escrever e só volta quando o teste manda. Não houve pausa real de runtime nem congelamento de VM.
- A cerca dos stores em memória de busca no extrato, feed do tenant e analytics não foi feita, porque esse estado é de cada processo e duas réplicas não o compartilham. Só os stores em Mongo e Postgres, e os read models genéricos em memória, checam o token.
- A cerca protege o checkpoint e o read model, não os efeitos que uma projeção dispara antes de gravar. Um líder antigo que acorde ainda pode publicar uma mensagem no broker pelo `AccountsIntegrationPublisher`, que publica primeiro e grava o checkpoint depois, antes de ter a escrita do checkpoint recusada. A mensagem tem id estável e o destino deduplica, mas nenhum teste exercita essa duplicata vinda de um líder antigo.
- O reset no Mongo não é uma transação: a ordem (reivindicar, apagar documentos, limpar a posição) evita a soma dobrada depois de uma falha no meio, mas nenhum teste derruba o processo entre esses passos.
- O OpenAPI do rebuild ainda não lista o 409 `projection.not_leader` à parte; ele cai na resposta `default` de problema.
- O `StatementExportWorker` não leva o token até o job. Um worker antigo que acorde ainda pode concluir um job cujo lease de job venceu e que outro worker pegou; a proteção ali continua sendo só o lease do job.
- A varredura de contas quentes depende da revisão esperada do EventStoreDB para recusar um líder antigo, e isso não foi testado com dois líderes de verdade varrendo a mesma conta.
- O Compose local e a demo pública não ligam a eleição, então nada disso roda fora dos testes ainda.
- Os testes em memória provam o prazo de troca em tempo simulado, com TTL de 0,8 s, e o teste no Postgres real mede a troca em tempo de verdade com TTL de 2 s, numa máquina só. Não há medida com o TTL padrão de 10 s sob carga nem com o Postgres distante.
- Se o próprio Postgres dos leases cair, ninguém consegue renovar e todos os papéis param no fim do TTL. Esse modo de falha é intencional, mas não há teste dele.
