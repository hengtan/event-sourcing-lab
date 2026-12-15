# Níveis de isolamento, provados no Postgres

Aqui você vê, contra um Postgres de verdade, as quatro corridas que mais derrubam sistemas de dinheiro e de estoque: atualização perdida, write skew, leitura não repetível e o último ingresso vendido duas vezes. Cada uma aparece primeiro quebrando sob Read Committed, o padrão do Postgres, e depois ao lado da correção que a resolve, com a letra do ACID que ela fere. No fim, o mesmo raciocínio é aplicado aos dois caminhos do lab que dependem disso, o `PostgresJournalStore` e a agenda de reservas, e à durabilidade, sem fingir queda de energia.

Versão em inglês: [en/ISOLATION-LEVELS.md](en/ISOLATION-LEVELS.md).

## Como os testes reproduzem uma corrida

Corrida que depende do agendador do sistema operacional aparece numa execução e some na outra, por isso os testes não disparam duas threads e torcem. Cada transação é um objeto `Tx` com conexão própria, e o teste dá um passo de cada vez: a primeira lê, a segunda lê, a primeira grava e confirma, a segunda grava. Assim a intercalação é exatamente a que o texto descreve, toda vez. Quando um passo precisa esperar uma trava, o teste confirma que ele continua bloqueado por 400 ms e só então libera a outra transação.

Os arquivos ficam em `tests/Integration/Lab.Ledger.IntegrationTests/Isolation`. Cada classe cria um schema descartável no Postgres do lab (`IsolatedSchema`), já que outros testes e outros processos usam o mesmo banco, e as classes rodam uma depois da outra (`IsolationRaces`) para não estourar o limite de 100 conexões do servidor. Sem Postgres em `localhost:5432` os testes são pulados, o que não conta como aprovação.

```bash
make up-infra   # sobe o Postgres junto com o resto da infraestrutura
dotnet test tests/Integration/Lab.Ledger.IntegrationTests --filter "FullyQualifiedName~Isolation"
```

## O mapa

| Corrida | Letra do ACID | Quebra sob | Correções que os testes provam |
|---|---|---|---|
| Atualização perdida | I | Read Committed | Repeatable Read (40001 e retry), `SELECT ... FOR UPDATE`, update relativo (`balance = balance - x`), Serializable com retry |
| Leitura não repetível e fantasma | I | Read Committed | Repeatable Read |
| Write skew | I, que deixa o C quebrar | Read Committed **e** Repeatable Read | Serializable com retry, travar a linha pai antes de ler |
| Último ingresso vendido duas vezes | C | Read Committed | `CHECK` com decremento relativo, `UNIQUE` por assento, `SELECT ... FOR UPDATE`, Serializable com retry |
| Lançamento pela metade | A | nunca, se for uma transação | a própria transação: um erro leva junto o que veio antes |
| Commit que some | D | `synchronous_commit = off` numa queda | `synchronous_commit = on` com `fsync = on`, o padrão |

O I aparece em quase toda linha porque é a causa: cada transação agiu como se estivesse sozinha. Já o C é a consequência que o negócio enxerga, uma regra que valia antes e deixou de valer. Por isso o write skew e o ingresso duplo ficam marcados como falha de consistência, mesmo que a origem seja isolamento.

## Atualização perdida

Duas transações leem o saldo de 100,00, a primeira grava 70,00 (gastou 30) e confirma, a segunda grava 50,00 (gastou 50) e confirma. O saldo final é 50,00, e os 30,00 da primeira somem sem erro nenhum (`Under_read_committed_a_read_modify_write_loses_the_first_spend`). O problema é que o valor novo foi calculado na aplicação a partir de uma leitura que já estava velha quando a escrita chegou.

Há quatro saídas, e os testes de `LostUpdateTests` provam todas. Sob Repeatable Read, a segunda escrita recebe `40001` (`could not serialize access due to concurrent update`), e repetir a transação inteira lê 70,00 e chega a 20,00. Com `SELECT ... FOR UPDATE`, a segunda leitura espera a primeira confirmar e já lê 70,00. Com `UPDATE ... SET balance = balance - 50`, nem existe leitura na aplicação, porque o Postgres reavalia a linha depois da espera. Por fim, 50 gastos simultâneos de 1,00 através de Serializable com retry deixam exatamente 50,00.

Repeatable Read e Serializable só funcionam se quem chama repetir a transação do começo, leitura incluída. O `SerializableRetry` do teste faz isso para `40001` e `40P01` (deadlock), com uma pausa curta e aleatória entre as tentativas.

## Leitura não repetível e fantasma

Sob Read Committed, cada comando enxerga um snapshot novo. Um relatório que lê o saldo, espera outra transação gastar 60,00 e lê de novo recebe 100,00 e depois 40,00, e a contagem de reservas passa de 0 para 1 no meio da mesma transação. Sob Repeatable Read, o relatório continua vendo 100,00 e zero reservas até o fim, embora o gasto já esteja confirmado para qualquer outra leitura (`ReadAnomalyTests`).

Dois detalhes do Postgres valem saber. O snapshot do Repeatable Read nasce no primeiro comando, não no `BEGIN`, e um teste prova isso lendo 40,00 numa transação aberta antes do gasto. Além disso, o Repeatable Read do Postgres também impede o fantasma, o que é mais forte do que o padrão SQL exige.

## Write skew

A regra "as reservas de uma carteira nunca passam do saldo" envolve várias linhas. Duas transações conferem que há 100,00 livres, uma insere uma reserva de 70,00, a outra uma de 60,00, e as duas confirmam: 130,00 reservados contra 100,00 de saldo. Ninguém escreveu numa linha que o outro escreveu, então nenhuma trava de linha entrou em conflito, e é por isso que o teste mostra o mesmo resultado sob Read Committed **e** sob Repeatable Read. Snapshot isolation não resolve write skew.

Serializable resolve: o Postgres acompanha o que cada transação leu, percebe que nenhuma ordem serial explica o resultado e aborta a segunda com `40001` no commit. Repetida, ela lê os 70,00 já reservados e recusa os 60,00, e o teste confere que foram exatamente duas tentativas, a primeira vendo 100,00 livres e a segunda vendo 30,00. Trinta reservas simultâneas de 30,00 contra 100,00 deixam passar exatamente três.

A outra saída é materializar o conflito, travando a linha da carteira antes de somar as reservas. O teste mostra uma pegadinha real aqui. Se a trava e a soma estiverem no mesmo comando (`SELECT saldo - (SELECT SUM(...)) ... FOR UPDATE OF w`), a segunda transação espera, relê a linha da carteira, mas a subconsulta continua com o snapshot antigo e devolve 100,00 livres. Só funciona com a trava num comando e a soma no seguinte, porque sob Read Committed o comando novo pega um snapshot novo (`Locking_the_parent_wallet_row_first_turns_the_skew_into_a_plain_conflict_under_read_committed`).

## O último ingresso vendido duas vezes

Duas compradoras veem um assento livre, as duas gravam `seats_left = 0` e um ingresso, e as duas confirmam. Ficam dois ingressos pagos para um assento, e o contador mostra 0, perfeitamente saudável, que é justamente por que ninguém percebe (`Under_read_committed_check_then_act_sells_the_last_seat_twice`).

As correções mais fortes levam a regra para o banco, onde nenhuma intercalação da aplicação consegue contorná-la. Um `CHECK (seats_left >= 0)` com decremento relativo faz a segunda compradora esperar e depois receber `23514`. Com assentos numerados e `UNIQUE (show_id, seat)`, a segunda inserção espera e recebe `23505`. `SELECT ... FOR UPDATE` e Serializable também resolvem, como nas seções anteriores. Para cada uma das quatro estratégias, 40 compradores disputando 5 assentos saem com exatamente 5 ingressos.

## Atomicidade

Uma transação que insere um pagamento válido e depois tenta um com valor negativo perde os dois: o `CHECK` recusa o segundo, o `COMMIT` vira `ROLLBACK` e o primeiro também não fica. O mesmo vale quando a sessão morre no meio: o teste mata o processo do servidor com `pg_terminate_backend` antes do commit, e nada do que foi escrito aparece para uma conexão nova.

## Durabilidade, sem fingir queda de energia

Uma queda de energia de verdade não cabe num teste automatizado honesto, por isso os testes medem o que dá para medir sem ela. Primeiro, uma sessão morta **depois** do commit não leva nada junto, e o pagamento continua lá para uma conexão nova. Segundo, o banco do lab roda com `fsync = on`, `full_page_writes = on` e `synchronous_commit = on`, e um teste falha se alguém mudar isso. Terceiro, com `synchronous_commit = on`, quando o commit volta para o cliente, a posição do WAL já gravada em disco (`pg_current_wal_flush_lsn()`) passou da posição da escrita, o que bate com um commit que esperou o `fsync` do log. Essa comparação sozinha não separa `on` de `off`, porque outras sessões e o WAL writer também gravam o log em disco o tempo todo; quem fixa o comportamento é o teste de configuração.

Com `SET LOCAL synchronous_commit = off`, o commit volta sem esperar o disco, segundo a documentação do Postgres. A linha aparece na hora para todo mundo e o banco continua íntegro, mas os commits dos últimos instantes (até três vezes `wal_writer_delay`, 200 ms no padrão) podem sumir se o servidor cair antes de o WAL writer gravá-los. O teste mostra que a configuração vale só para aquela transação e que a gravação em disco alcança a escrita logo depois, sem afirmar que ela perdeu algo, porque nada caiu. Para dinheiro, o lab não usa `synchronous_commit = off` em lugar nenhum.

## Onde o lab já usa isso

O `PostgresJournalStore` (`src/Services/Ledger/Lab.Ledger.Infrastructure/PostgresJournalStore.cs`) roda cada lançamento numa transação Read Committed. Ele insere o lançamento com `ON CONFLICT (tenant_id, reference) DO NOTHING`, garante as linhas de saldo, trava cada uma com `SELECT ... FOR UPDATE` em ordem alfabética de conta, confere a regra e só então grava. A referência única é a correção de unicidade, a trava é a correção de atualização perdida, a ordem fixa evita deadlock, e o `CHECK ledger_balance_never_negative` e o gatilho deferido de soma zero seguram o C mesmo se o serviço errar. O nível vem do Npgsql: `BeginTransactionAsync()` sem nível manda `READ COMMITTED` explicitamente, e um teste prova que o store continua funcionando quando o padrão do banco é `serializable`, caso em que a trava `FOR UPDATE` causaria `40001` sem retry.

A agenda de reservas (`PostgresFundHoldSchedule`, em `FundHoldSchedules.cs`) pega as reservas vencidas num único comando com `FOR UPDATE SKIP LOCKED` e um arrendamento. Uma linha que outra réplica está pegando é pulada, não esperada, e o fechamento de cada reserva continua sendo garantido pelo livro, não pela agenda.

`LabPathsUnderConcurrencyTests` prova esses caminhos com muitas conexões ao mesmo tempo, cada teste num schema próprio:

- 60 créditos simultâneos na mesma carteira somam 60,00, e o saldo guardado bate com o recalculado das partidas.
- 60 transferências de 1,00 em sentidos opostos entre duas carteiras terminam todas, sem deadlock, com as duas carteiras de volta a 100,00.
- 40 gastos de 7,00 contra 50,00 deixam passar exatamente 7, e os outros 33 recebem `ledger.insufficient_funds`.
- A mesma referência enviada 30 vezes ao mesmo tempo, com um pool de 20 conexões, grava uma vez e devolve 29 duplicatas.
- Oito réplicas pegando 40 reservas vencidas ao mesmo tempo nunca pegam a mesma duas vezes, e juntas pegam todas.
- Sem trava, duas réplicas que leem e depois arrendam ficam ambas com a mesma reserva, que é exatamente o que o `SKIP LOCKED` evita.

O teste da referência repetida encontrou um defeito real. Quando o `INSERT` não inseria nada, o store desfazia a transação mas mantinha a conexão aberta enquanto pedia outra ao pool para ler o lançamento existente. Com 30 repetições e 20 conexões, cada chamada segurava uma e esperava outra, o pool esgotava e todas falhavam depois de 15 segundos. Agora a conexão é fechada antes da leitura, e o teste falha se a linha for removida.

## O que ainda não foi provado

- Tudo roda num único Postgres 16 local, sem réplica. Nada aqui diz como um leitor numa réplica assíncrona se comporta, nem o que acontece num failover.
- Nenhuma queda real de energia ou de sistema operacional foi testada. A durabilidade com `synchronous_commit = on` é inferida da posição do WAL gravado e do que o Postgres documenta sobre `fsync`; a perda com `synchronous_commit = off` é descrita, não reproduzida. Também não há teste que meça que um commit com `off` volta antes do `fsync`; o teste só mostra que a configuração vale para a transação e que a gravação em disco alcança a escrita depois.
- As corridas de estresse (40 a 60 conexões) mostram que as correções seguram sob concorrência real, mas não provam ausência de bug em todas as intercalações possíveis. As intercalações exatas estão só nos testes passo a passo.
- O `SerializableRetry` vive no projeto de testes. Nenhum caminho de produção do lab usa Serializable hoje, então não há retry de `40001` em produção, nem medição de quantas tentativas ele precisa sob carga.
- O comportamento depende de o Npgsql mandar `READ COMMITTED` quando nenhum nível é pedido. Isso foi verificado na versão 9.0.5 e está preso por teste, mas uma troca de driver precisaria provar de novo.
- Células em bancos diferentes e o `ImportAsync` da migração de tenant não foram exercitados sob corrida aqui; eles têm os próprios testes em `LedgerCellTests`.
