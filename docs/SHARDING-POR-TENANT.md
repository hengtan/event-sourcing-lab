# Sharding por tenant no razão

Com esta página você entende como o razão pode espalhar os tenants por vários bancos Postgres sem que ninguém precise escolher à mão onde cada um mora, como um tenant grande ganha um shard só para ele e como um tenant muda de shard enquanto continua escrevendo. No fim estão os testes que provam cada parte e, com a mesma franqueza, o que ainda não foi provado.

Versão em inglês: [en/TENANT-SHARDING.md](en/TENANT-SHARDING.md).

## Sharding não é particionamento

As duas palavras aparecem juntas com frequência, mas resolvem problemas diferentes. Particionar é dividir uma tabela em pedaços dentro do mesmo banco, como o `PARTITION BY` do Postgres: o planejador descarta partições que a consulta não toca, o vacuum fica mais leve e apagar dados antigos vira um `DROP` de partição. Ainda assim, tudo divide a mesma CPU, o mesmo disco, o mesmo WAL e o mesmo pool de conexões, por isso particionar não aumenta a capacidade de escrita do banco.

Sharding é dividir os dados entre bancos diferentes, cada um com seus próprios recursos. Assim a capacidade cresce somando bancos, e uma falha ou um lock pesado num shard não trava os outros. O preço é que nada atravessa shards de graça: não existe transação, chave estrangeira nem `JOIN` entre dois bancos, então a chave de sharding precisa ser aquela que quase toda operação já carrega. No razão essa chave é o tenant, porque toda conta tem o tenant no nome (`tenant:tipo:dono:moeda`) e todo lançamento pertence a um tenant só.

O razão já tinha células ([LEDGER.md](LEDGER.md)), em que o catálogo de tenants diz explicitamente em qual banco cada tenant mora. Isso funciona bem para poucos tenants grandes, mas não escala para milhares de tenants pequenos, já que alguém teria de escolher um banco para cada um. O sharding desta página completa as células com uma regra automática para a cauda longa e mantém a escolha explícita só para quem precisa dela.

## Do tenant ao shard

O `TenantShardRouter` (`src/Services/Ledger/Lab.Ledger.Infrastructure/TenantShards.cs`) responde, a cada chamada, onde um tenant mora agora. Primeiro ele olha o diretório de exceções; se o tenant não tem entrada, a resposta vem do anel de hash consistente.

### O anel de hash consistente

O `ConsistentHashRing` (`src/BuildingBlocks/Lab.Tenancy/ConsistentHashRing.cs`) coloca cada shard em 160 pontos de um círculo de 64 bits, os nós virtuais, e o tenant pertence ao primeiro ponto igual ou depois do hash dele, dando a volta no fim do círculo. O hash são os primeiros oito bytes do SHA-256 do id do tenant em minúsculas, e nunca `string.GetHashCode()`, que muda a cada processo no .NET. Por isso duas réplicas, ou a mesma réplica depois de reiniciar, sempre põem o tenant no mesmo shard.

Os nós virtuais existem porque, com um ponto só por shard, os arcos ficam de tamanhos muito diferentes. No teste com 100 mil tenants e quatro shards, um ponto por shard deixou o pior shard 113,6% longe da parte justa, enquanto 160 pontos por shard deixaram o pior a 6,3%.

A vantagem sobre `hash % n` aparece quando um shard entra. Com o anel, o shard novo só toma os tenants dos arcos onde os pontos dele caíram, e no teste entrar um quinto shard moveu 18,9% dos tenants, todos para o shard novo. Com `hash % n`, a troca de 4 para 5 mudaria o shard de 80,1% dos tenants, e cada um deles seria uma migração de dados. Quando um shard sai do anel, só os tenants dele mudam de lugar.

### O diretório de exceções

O `ITenantShardDirectory` guarda uma entrada por tenant que foge do anel, na tabela `ledger_shard_directory` do banco de controle. A entrada tem o shard, o estado (`active`, `copying` ou `frozen`), o destino durante uma mudança e uma versão. Toda mudança é um compare-and-set sobre a versão que quem escreve leu, ou seja, `UPDATE ... WHERE version = @lida`, e a primeira entrada exige que nenhuma exista ainda. Cada mudança aceita também vai para `ledger_shard_directory_history`, que nunca é editada. Assim, dois operadores ou duas migrações que leram a mesma versão nunca vencem os dois: no teste, de 20 escritas concorrentes a partir da mesma versão, exatamente uma entra.

Uma entrada `active` fixa o tenant num shard. É assim que um tenant grande vai para um shard dedicado que não está no anel, de modo que nenhum outro tenant cai lá por acaso, e é também assim que um tenant fica onde está enquanto o anel muda.

### Como o roteador responde

O roteador implementa `ITenantCellResolver`, a mesma interface que as células usam, e por isso o `CellRoutedJournalStore` continua sendo o único lugar que fala com os shards. Ele já traz o bulkhead de escrita por shard, a métrica por shard, a cerca que recusa a escrita de um tenant congelado e a nova tentativa quando o tenant acabou de mudar.

| Entrada no diretório | Leituras vão para | Escritas |
|---|---|---|
| nenhuma | o shard do anel | aceitas no shard do anel |
| `active` | o shard da entrada | aceitas no shard da entrada |
| `copying` | a origem | aceitas na origem |
| `frozen` | a origem | recusadas com 503 `ledger.tenant_migrating` |

O roteador não guarda cache: ele lê o diretório a cada chamada, uma busca por chave primária no banco de controle. Isso custa uma ida ao banco por operação, mas garante que uma leitura nunca caia num shard que o tenant já deixou. As células fazem cache por alguns segundos e aceitam essa defasagem porque, para a escrita, a cerca do shard antigo já recusa o que chega atrasado. Para a leitura não há cerca, então um cache traria de volta a chance de ler um saldo velho.

## Mudar um tenant de shard sem parar as escritas

A migração das células congela o tenant durante a cópia inteira. A `OnlineTenantMigration` (`src/Services/Ledger/Lab.Ledger.Infrastructure/OnlineTenantMigration.cs`) congela só no fim e só pelo tempo de copiar o que faltou e conferir. Os passos são estes:

1. A entrada vai para `copying`, com a versão lida. O tenant continua lendo e escrevendo na origem, e o destino recebe uma cerca para que nada escreva nele por fora.
2. Um snapshot copia os lançamentos do tenant em lotes, em ordem de `seq`, guardando a maior sequência lida. A importação mantém o id de cada lançamento e pula o que já existe com as mesmas linhas, então repetir um lote não duplica nada.
3. Rodadas de catch-up copiam o que entrou depois da última sequência lida, como quem segue um stream de mudanças. Elas terminam quando uma rodada copia poucos lançamentos (50 por padrão) ou quando o número máximo de rodadas acaba.
4. A entrada vai para `frozen`, de novo com a versão lida, e a cerca da origem sobe. Subir a cerca espera as escritas que já estavam em andamento, porque cada escrita segura um advisory lock compartilhado do tenant e a cerca pede o mesmo lock exclusivo.
5. Sob o congelamento, copia-se a cauda depois da última sequência e, em seguida, comparam-se os ids dos dois lados. Um lançamento que está no destino e não na origem aborta a mudança; um que está na origem e não no destino é copiado.
6. Os dois shards precisam dar o mesmo checksum, ou seja, o mesmo número de lançamentos e linhas, as mesmas somas por conta e moeda, saldos que batem com as linhas e balancete zerado. Se algo diverge, a mudança aborta.
7. A troca libera o destino, põe na origem uma cerca permanente de "mudou" e vira a entrada para `active` no destino, mais uma vez só a partir da versão lida.

### Por que comparar ids sob o congelamento

A coluna `seq` é um `bigserial`, e o Postgres entrega o número na inserção, não no commit. Uma transação que pegou a sequência 10 e demorou a commitar pode aparecer depois que a cópia já leu a 11, e aí nenhuma rodada que pede "depois da 11" vai encontrá-la. A comparação de ids sob o congelamento fecha essa brecha, e não é um caso teórico: nas três execuções do teste com quatro escritores concorrentes, ela recuperou 6, 18 e 11 lançamentos que tinham commitado abaixo de uma sequência já lida. Um teste dedicado deixa uma transação aberta de propósito durante o snapshot e confirma que o lançamento dela chega ao destino.

### Leituras durante a mudança

Enquanto a entrada está em `copying` ou `frozen`, toda leitura vai para a origem, que tem tudo o que foi confirmado. Depois da troca, toda leitura vai para o destino, que já tem tudo o que a origem tinha. A ordem da troca importa: o destino só aceita escrita depois que a entrada vira, então nenhuma leitura que começa depois de uma escrita confirmada no destino ainda vai para a origem. O teste concorrente confere, em cada uma de milhares de leituras, que o balancete fecha em zero, que a soma das carteiras nunca diminui e que ela inclui tudo o que já tinha sido confirmado quando a leitura começou.

### Quanto tempo o tenant fica congelado

No Postgres local, com 600 a 2.100 lançamentos e quatro escritores, o congelamento durou entre 150 e 180 ms nas três execuções, e de 110 a 165 tentativas de escrita receberam `ledger.tenant_migrating` nesse intervalo, todas repetidas com sucesso logo depois. Esse tempo inclui a comparação de ids e os dois checksums, que percorrem o tenant inteiro. Por isso a cópia sob congelamento é pequena, mas a conferência cresce com o tamanho do tenant.

### Quando algo falha

Qualquer falha antes da troca derruba a cerca da origem e devolve a entrada para `active` na origem, de modo que o tenant volta a escrever onde estava. As cópias que ficaram no destino continuam cercadas e sem uso, e uma nova tentativa as reaproveita, porque a importação pula o que já existe. Se a entrada do diretório mudou durante a cópia, a migração para antes de congelar qualquer coisa. Se o processo cai no meio, rodar a migração de novo continua do estado gravado: de `copying` ela refaz a cópia, e de `frozen` ela vai direto para a conferência. Enquanto ninguém roda de novo, um tenant que caiu em `frozen` continua com as escritas recusadas.

A retomada a partir de `frozen` também passa por um compare-and-set: ela grava a entrada de novo em `frozen`, a partir da versão que leu, antes de tocar em qualquer cerca. Assim, se a primeira execução ainda estiver viva quando uma segunda retoma, só uma delas é dona da entrada. A que perdeu nunca desfaz o trabalho da outra: o aborto só baixa a cerca da origem depois de devolver a entrada a `active` na origem a partir da versão que ela mesma gravou, e uma troca que perde o compare-and-set relê o diretório e acerta as cercas pelo que ele diz agora. Quando a outra execução já levou o tenant para o destino, a que perdeu deixa as cercas como estão, em vez de congelar o shard onde o tenant passou a morar ou de tirar a cerca do shard que ele deixou.

## Tenant quente

Um tenant grande demais para dividir um shard é o caso do diretório: ele migra online para um shard dedicado fora do anel, e os outros tenants nem percebem, porque o anel não muda. Isso resolve o tenant que pesa no shard inteiro, mas não resolve uma única conta que recebe uma rajada de créditos. Para essa existe a conta quente com sub-saldos ([CONTA-QUENTE.md](CONTA-QUENTE.md)), já que o sharding por tenant nunca divide um tenant entre dois bancos.

## Mudar o anel

Pôr um shard novo no anel muda o lugar de cerca de 1/n dos tenants, e os dados deles continuam no shard antigo. Por isso o anel novo nunca entra direto. `TenantShardRouter.Rebalance` lista os tenants sem exceção que o anel novo mandaria para outro lugar. Cada um deles recebe primeiro uma entrada `active` no shard atual, depois o anel novo entra sem mover ninguém e, por fim, cada tenant da lista migra online, um por vez. Hoje só o plano é código; a execução dessa sequência é manual.

## Consultas entre shards

Toda rota do razão já recebe o tenant, então toda consulta cai num shard só. Uma visão da plataforma inteira, como o balancete de todos os tenants, teria de perguntar a cada shard e juntar as respostas na aplicação, e cada resposta reflete um instante diferente. Para análises, o caminho é uma projeção alimentada pelos eventos, como o [analytics do tenant](ANALYTICS-DO-TENANT.md), e não um `JOIN` entre bancos. Ainda não existe consulta entre shards no razão.

## Por que a saga já resolve a transferência entre shards

A transferência é uma saga orquestrada ([ARQUITETURA.md](ARQUITETURA.md)): debitar a conta A, creditar a conta B e, se o crédito falhar antes do pivô, estornar o débito. Cada passo é uma escrita local num único agregado, com a chave idempotente `sagaId:passo`, e o estado da saga fica gravado a cada passo para que ela retome de onde parou. Em nenhum momento as duas contas participam da mesma transação. Por isso não faz diferença se A e B moram no mesmo banco ou em bancos diferentes: a saga troca a atomicidade de uma transação distribuída por passos que se repetem sem efeito duplo e por uma compensação explícita. No razão, um lançamento pertence a um tenant só e cada tenant mora num shard só, então nenhum lançamento atravessa shards.

## O que os testes provam

- `tests/Unit/Lab.BuildingBlocks.Tests/ConsistentHashRingTests.cs`:
  - com 160 nós virtuais, nenhum de quatro shards fica a mais de 10% da parte justa em 100 mil tenants, e um ponto por shard fica pelo menos três vezes pior;
  - entrar um quinto shard move entre 15% e 25% dos tenants, todos para o shard novo, enquanto `hash % n` moveria mais de 75%;
  - tirar um shard move só os tenants dele;
  - a posição não depende da ordem dos shards nem de maiúsculas, e o hash de `acme` está fixado para pegar qualquer troca de algoritmo.
- `tests/Unit/Lab.Ledger.Tests/TenantShardRouterTests.cs`: o roteamento pelo anel, a exceção que leva um tenant grande a um shard fora do anel, a escrita aceita na origem durante `copying` e recusada em `frozen`, o compare-and-set que recusa versão velha, o plano de rebalanceamento e o roteador que se recusa a subir com um shard do anel sem banco.
- `tests/Integration/Lab.Ledger.IntegrationTests/LedgerShardingTests.cs`, contra um Postgres real, com dois bancos de shard e um de controle:
  - a migração online sob quatro escritores e um leitor concorrentes termina sem perder nem duplicar lançamento, com o conjunto de referências no destino igual ao conjunto confirmado, a origem sem nenhuma escrita depois do congelamento, escritas continuando direto no destino depois da troca e todas as leituras corretas;
  - o lançamento que commita tarde, abaixo de uma sequência já copiada, é achado pela comparação de ids;
  - uma mudança no diretório durante a cópia para a migração antes de congelar, e o tenant continua escrevendo;
  - um destino com um lançamento que a origem não tem aborta a mudança, e o tenant volta a escrever na origem;
  - um tenant grande vai para um shard dedicado e os outros continuam no anel;
  - uma migração que cai depois de uma rodada de cópia, ou sob o congelamento, termina quando roda de novo;
  - quando uma segunda execução retoma e conclui uma migração enquanto a primeira ainda está sob o congelamento, a primeira não congela o destino nem tira a cerca da origem, tanto quando não acha nada novo quanto quando aborta por ver no destino uma escrita feita depois da troca;
  - de 20 escritas concorrentes no diretório a partir da mesma versão, só uma vence.

## O que ainda não foi provado

- O roteador por anel não está ligado na configuração do serviço nem no comando `cells` do binário do razão. Ele existe como biblioteca e foi exercitado pelos testes; o serviço continua usando as células do catálogo.
- O sharding cobre o livro do razão, ou seja, lançamentos, linhas, saldos e cercas, que moram juntos no banco do shard. A fila de operações, os agendamentos das reservas e os streams de eventos do serviço continuam onde estavam.
- Os shards foram testados como bancos num mesmo servidor Postgres local, sem rede entre eles, sem réplicas e sem carga de produção.
- O congelamento foi medido com até 2.100 lançamentos. A comparação de ids e os checksums percorrem o tenant inteiro, então com milhões de linhas o congelamento cresce, e isso não foi medido.
- O roteador lê o diretório a cada chamada. O custo dessa leitura extra por operação não foi medido, e o diretório de controle é um ponto único que ainda não tem réplica nem cache.
- A troca do anel é um plano em código, mas a sequência de fixar, trocar o anel e migrar cada tenant não é automatizada nem foi testada de ponta a ponta.
- Um tenant que caiu em `frozen` fica com as escritas recusadas até alguém rodar a migração de novo. Não há alarme nem retomada automática para esse caso.
- As cercas no banco do shard não guardam a versão da entrada do diretório. Duas execuções simultâneas da mesma migração estão cobertas nas ordens que os testes montam, mas uma execução que já tinha lido a entrada e ergue a cerca logo depois de a outra concluir a troca ainda pode congelar o destino, e nada desfaz isso sozinho.
- Não existe consulta entre shards, e a afirmação sobre a saga vale pelo desenho dela, já que nenhum teste roda a saga de transferência com as contas em bancos diferentes.
