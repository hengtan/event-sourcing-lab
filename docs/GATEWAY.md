# Gateway L7: duas réplicas de Accounts atrás do YARP

Com esta página você entende como o gateway (`src/Services/Gateway/Lab.Gateway`, porta 5095) espalha os pedidos entre réplicas do Accounts, tira de circulação a réplica que adoece, repete só o que é seguro repetir e desliga sem cortar quem está no meio de um pedido ou de um stream SSE. Também fica claro o que foi provado, com que teste, e o que ainda não foi.

English version: [en/GATEWAY.md](en/GATEWAY.md).

## O desenho

```mermaid
flowchart LR
    C[Cliente ou BFF] -->|HTTP e SSE| G[Gateway YARP :5095]
    G -->|PowerOfTwoChoices| A1[accounts-api<br/>projeta]
    G --> A2[accounts-api-2<br/>só atende]
    G -.->|GET /health/ready a cada 2 s| A1
    G -.-> A2
    A1 --> ES[(EventStoreDB)]
    A2 --> ES
    A1 --> M[(MongoDB)]
    A2 --> M
    A1 <-->|aviso de saldo| R[(Redis)]
    A2 <--> R
```

O gateway é um processo .NET com YARP e não conhece o código de nenhum serviço, coisa que o teste de arquitetura `The_gateway_reaches_replicas_only_over_http_and_knows_no_service_code_or_store` garante. Toda a política mora em `appsettings.json`, na seção `ReverseProxy`, e o resto são quatro peças pequenas: a política passiva `ConsecutiveFailuresPassivePolicy`, a repetição `ReplayOnTransportFailure`, o fecho de stream `StreamDrainMiddleware` e a drenagem `ShutdownDrain`, que fica em `Lab.Web` e vale para todo serviço.

As duas réplicas leem e escrevem no mesmo EventStoreDB e no mesmo Mongo, por isso qualquer uma atende qualquer conta. No Compose local só a primeira roda as projeções, e a segunda sobe com `Projections:Run=false`, já que duas réplicas projetando no mesmo Mongo sem coordenação somariam o gasto mensal duas vezes. O serviço já sabe eleger um líder por lease no Postgres, com um fencing token em cada escrita de checkpoint ([ELEICAO-DE-LIDER.md](ELEICAO-DE-LIDER.md)), mas o Compose ainda não liga essa eleição. O aviso de saldo do SSE sai da projeção e chega à outra réplica pelo Redis, então um stream aberto na réplica 2 recebe o depósito projetado pela réplica 1.

## Balanceamento: PowerOfTwoChoices, e por que não LeastRequests

As duas políticas olham a mesma coisa, o número de pedidos em andamento que o próprio gateway mandou a cada réplica. A diferença está em como escolhem.

- O `LeastRequests` percorre todas as réplicas e pega a de menor contagem, e no empate fica com a primeira da lista. Com tráfego baixo e sequencial, que é o caso do lab, a contagem é zero em todas, e assim tudo vai para a réplica 1. Com vários gateways na frente, todos enxergam a mesma réplica "mais vazia" no mesmo instante e correm para ela juntos, o efeito manada.
- O `PowerOfTwoChoices` sorteia duas réplicas e fica com a menos ocupada das duas. Ele custa O(1), espalha o tráfego mesmo quando ninguém está ocupado, já que o sorteio desempata, e ainda foge da réplica sobrecarregada quando há carga, sem que vários gateways combinem a mesma escolha.

Por isso o cluster usa `PowerOfTwoChoices`. Um detalhe que pesa no SSE: um stream aberto conta como pedido em andamento enquanto durar, então uma réplica com muitos streams recebe menos pedidos novos. Para streams baratos isso é aceitável, mas é uma consequência a conhecer.

## Saúde ativa: `/health/ready`

Todo serviço que usa `Lab.Web` agora responde em duas rotas:

| Rota | Pergunta | Quando responde 503 |
|---|---|---|
| `/health` | O processo está vivo? | Nunca por causa da drenagem |
| `/health/ready` | Posso receber trabalho novo? | Desde o começo do desligamento |

O gateway sonda `/health/ready` de cada réplica a cada 2 s, com 1 s de timeout. Depois de 2 falhas seguidas (`ConsecutiveFailuresHealthPolicy.Threshold`), a réplica sai da lista, e uma sonda boa a traz de volta. No pior caso, uma réplica que deixou de ficar pronta ainda recebe tráfego por cerca de 4 s, o que define a drenagem mínima da seção abaixo.

## Saúde passiva: falhas de transporte seguidas

A sonda ativa enxerga a réplica de 2 em 2 s, mas o tráfego real enxerga antes. A política `ConsecutiveFailures` conta, por réplica, as falhas de transporte seguidas: conexão recusada, conexão caída antes da resposta, timeout e corpo cortado pela réplica. Na terceira (`PassiveConsecutiveFailures.Threshold`), a réplica fica fora por 10 s (`ReactivationPeriod`) e depois volta como "desconhecida", ou seja, disponível até que algo diga o contrário.

Entram na conta apenas as falhas de conversa com a réplica. Um 4xx ou 5xx é o serviço respondendo, e por isso não conta, já que um 503 `ledger.tenant_migrating` ou um 422 de regra de negócio não dizem nada sobre a saúde do processo. Um cliente que desistiu também não conta. Escolhemos falhas seguidas em vez da taxa de falha embutida no YARP (`TransportFailureRate`) porque, com pouco tráfego, a taxa precisa de um volume mínimo na janela para decidir, enquanto três falhas seguidas tiram uma réplica morta logo nos primeiros pedidos.

## Repetição: só o que é seguro repetir

Quando a réplica escolhida não pode ser alcançada ou derruba a conexão antes de responder, o gateway manda o mesmo pedido a outra réplica que ainda não tentou, até 3 tentativas no total. Isso vale apenas para:

- `GET`, `HEAD` e `OPTIONS`;
- escritas com `Idempotency-Key` e corpo de até 64 KiB, guardado em memória para poder ser reenviado. Repetir é seguro porque o serviço responde a uma chave repetida com o resultado da primeira vez, que é a regra de dinheiro do [AGENTS.md](../AGENTS.md).

Uma escrita sem `Idempotency-Key` nunca se repete, e quem chamou recebe 502. Também não se repete nada depois que o primeiro byte da resposta saiu para o cliente, o que inclui um SSE já aberto: ele termina, e o cliente reconecta com `Last-Event-ID`.

### O limite documentado ao matar uma réplica

Com pelo menos uma outra réplica pronta, nenhuma leitura e nenhuma escrita com chave falha por causa de uma réplica que morreu antes de responder. Falham, no máximo:

- as escritas sem `Idempotency-Key` que estavam em voo na réplica morta, mais as que o gateway mandou para ela antes de tirá-la (até a terceira falha seguida ou até a sonda ativa, o que vier primeiro);
- as respostas que já tinham começado a sair, como um SSE aberto ou um corpo grande no meio da cópia.

No teste `Killing_a_replica_under_load_fails_no_read_and_no_keyed_write`, 16 clientes em paralelo mandam leituras, escritas com chave e escritas sem chave por 3 s contra três réplicas que levam 20 ms para responder, e uma delas é derrubada com as conexões abortadas no meio. Em cinco execuções seguidas, de 560 a 721 leituras e de 555 a 720 escritas com chave passaram sem nenhuma falha, enquanto de 0 a 6 escritas sem chave (em 550 a 715) voltaram com 502. O teste exige zero falha nas leituras e nas escritas com chave, e no máximo 16 nas escritas sem chave, uma por cliente em voo.

Com o Accounts de verdade aparece um caso a mais, que as réplicas de mentira não têm. Se a réplica morre depois de reservar a `Idempotency-Key` no Mongo e antes de gravar o resultado, a repetição na outra réplica encontra a chave reservada e responde 409 `idempotency.in_progress`. Esse 409 é seguro, porque nada roda duas vezes, mas é uma falha para quem chamou, que precisa repetir a mesma chave depois, e o `Retry-After` da resposta diz quanto falta para a reserva vencer. Passados os 30 s da reserva, a repetição executa o comando de novo e devolve sucesso sem repetir o efeito, como explica a seção [A janela entre gravar o evento e gravar a chave](#a-janela-entre-gravar-o-evento-e-gravar-a-chave). A conta do limite, portanto, fica assim: com réplicas reais, as escritas com chave que estavam em voo na réplica morta podem voltar 409 `idempotency.in_progress`, e as leituras continuam sem falha.

## Drenagem: desligar sem cortar ninguém

O desligamento acontece em dois tempos, configurados por `Shutdown:DrainSeconds` e `Shutdown:GraceSeconds`:

1. No `SIGTERM`, o processo passa a responder 503 em `/health/ready`, mas continua atendendo normalmente durante `DrainSeconds`. É esse o tempo para o balanceador da frente perceber e parar de mandar trabalho novo.
2. Terminada a espera, os streams SSE abertos recebem `event: end` com `{"reason":"draining"}`, e o Kestrel para de aceitar conexões e espera os pedidos em andamento por até `GraceSeconds`.

Nas réplicas do Accounts, o `make up-gateway` usa `DrainSeconds=5`, acima dos cerca de 4 s que a sonda ativa leva para tirar a réplica. Sem configuração, a espera é zero e a graça é de 30 s, o mesmo padrão do .NET, então os serviços que não estão atrás do gateway não mudam de comportamento.

O próprio gateway drena do mesmo jeito (5 s e 20 s no `appsettings.json`). O caso difícil é o SSE que passa por ele: o YARP, quando cancela uma cópia já começada, derruba a conexão de propósito, para o cliente não achar que uma resposta cortada está completa. Para um stream de eventos, porém, isso é pior do que encerrar, já que o cliente vê um erro em vez de um fim limpo. O `StreamDrainMiddleware` resolve isso assim: quando a drenagem manda fechar, ele espera o fim do frame atual (`\n\n`), escreve o `end` com `draining`, cancela a chamada à réplica e devolve a resposta completa, com o chunk final. Se o frame não fechar em 1 s (`Gateway:Drain:FrameBoundaryWaitMs`), ele corta a conexão, porque um evento pela metade seria pior.

## SSE sem buffer

O YARP escreve no corpo da resposta cada pedaço que lê da réplica, assim que ele chega, e o Kestrel manda cada escrita para o cliente sem acumular. Além disso, o gateway não tem compressão nem outro middleware que segure bytes. O teste `Server_sent_events_cross_the_gateway_one_at_a_time_without_buffering` prova isso sem depender de tempo: a réplica manda o primeiro evento e fica parada até o teste receber esse evento pelo gateway, e só então libera o segundo. Se o gateway segurasse a resposta, o teste nunca veria o primeiro evento e falharia por timeout.

## Roteamento por tenant para a célula do Ledger: próximo passo

Ficou de fora, de propósito. Uma célula do Ledger hoje é um banco Postgres, não um processo: um único serviço Ledger roteia cada lançamento para a célula do tenant por dentro (`CellRoutedJournalStore`, com `TenantPlacements`), e não existe um Ledger por célula para o gateway escolher. Rotear por tenant no gateway exigiria, primeiro, um processo do Ledger por célula. Depois, o gateway leria o tenant do token, o que hoje ele não valida, e consultaria a alocação com cache. Fazer só a metade criaria uma rota sem destino. O desenho do próximo passo é este:

1. Subir um Ledger por célula, cada um configurado só com a própria célula.
2. No gateway, um cluster YARP por célula e uma escolha de cluster por pedido a partir do tenant do token validado, lendo `TenantPlacements` com o mesmo cache e o mesmo single-flight que o Ledger já usa.
3. Contar com a cerca que já existe: uma rota velha cai numa célula onde o tenant está `moved` ou `frozen`, que responde 503 `ledger.tenant_migrating` com `Retry-After`, e o cliente repete com a mesma chave depois que o cache do gateway virar.

## Kubernetes

O gateway não entrou nos manifestos do k3s. O Accounts, o EventStoreDB e o Mongo não estão no cluster local (`deploy/k8s` tem FakeBank, Ledger, AgentTools e os consumidores do checkout), e um gateway apontando para um serviço que não existe ali seria um manifesto sem prova. Dentro do cluster, aliás, o `Service` já espalha por conexão (L4); um gateway L7 passa a valer quando o Accounts for para o cluster, apontando para um `Service` headless para enxergar cada pod.

## Como rodar

```bash
make up-gateway      # EventStoreDB, Mongo, Redis, MinIO, as duas réplicas e o gateway em http://localhost:5095
curl -s localhost:5095/health/ready
make down-gateway    # para o gateway e a segunda réplica
```

O `make up-gateway` liga o Redis nas réplicas (`ACCOUNTS_REDIS_CONNECTION=redis:6379`) para o SSE atravessar entre elas e usa `ACCOUNTS_DRAIN_SECONDS=5`. O perfil `gateway` do Compose só sobe quando é pedido, então quem roda a stack de sempre não paga a memória da segunda réplica.

### O que foi visto com as réplicas reais

Rodamos o perfil num projeto Compose isolado, com limites de taxa altos para não medir o limitador, e com um script que fala só com o gateway (token assinado com a chave do `.env`, nunca impresso). Os números abaixo vêm de várias rodadas numa máquina só, então leia como prova de comportamento, não como capacidade.

- Quatro streams SSE da mesma conta abertos pelo gateway caíram dois em cada réplica, e cada um recebeu o evento de cada um dos 20 depósitos feitos pelo gateway. Os streams da réplica 2 receberam os depósitos projetados pela réplica 1 pelo Redis.
- Com `docker stop` na réplica 2 (drenagem de 5 s), nas quatro rodadas em que medimos, o `stop` levou de 5,2 s a 5,3 s, todos os depósitos feitos durante a drenagem (de 59 a 71 por rodada) voltaram 200, e os dois streams presos à réplica 2 receberam `end` com `draining` 5,0 s depois do `stop`, enquanto os outros dois seguiram abertos.
- Com `docker kill` na réplica 2 no meio da carga (8 clientes, leituras e depósitos com chave, uma conta por cliente), nenhuma leitura falhou em seis rodadas (de 1.153 a 1.441 por rodada). Das escritas com chave, de 0 a 2 por rodada voltaram 409 `idempotency.in_progress`, como explicado acima. Em duas rodadas, a soma dos saldos ficou um acima do número de depósitos aceitos, ou seja, uma escrita que recebeu 409 tinha sido gravada. Nas três rodadas em que repetimos essas chaves 32 s depois, todas voltaram 200 e a soma fechou com os depósitos aceitos, sem duplicar.
- Com `docker stop` no próprio gateway e um SSE aberto por ele, o stream recebeu `end` com `draining` 5,2 s depois, e a resposta chunked terminou com o chunk final, sem reset da conexão.

O último ponto da queda com `docker kill` revelou uma lacuna que não é do gateway e que vale para qualquer queda de processo: a mesma chave, repetida depois que a reserva vence, executava o comando de novo. Ela foi reproduzida e fechada, e a seção a seguir conta como.

## A janela entre gravar o evento e gravar a chave

O `IdempotentCommandHandler` reserva a chave no Mongo, roda o comando, que grava o evento no EventStoreDB, e só então grava o resultado da chave. São dois bancos sem transação entre eles, por isso um processo que cai entre os dois passos deixa o evento gravado e a chave reservada sem resultado. A reserva vence em 30 s e, a partir daí, a mesma chave executa o comando de novo. Até esta mudança, o agregado só reconhecia uma repetição pela `reference`, de modo que um depósito, um saque ou uma compra no cartão sem `reference` entrava duas vezes.

### Reproduzido antes de corrigir

O teste `CrashedIdempotencyTests` (`tests/Unit/Lab.Accounts.Tests`) monta dois processos que dividem o mesmo event store e o mesmo registro de chaves, este com as regras de reserva do `MongoIdempotencyStore` e um relógio que o teste avança. O primeiro processo morre logo depois do append, sem concluir nem liberar a chave. O segundo recebe a repetição, responde 409 `idempotency.in_progress` enquanto a reserva vale e, depois dos 30 s, executa de novo. No código anterior, um depósito de 25 sem `reference` numa conta com 100 terminou em 150 em vez de 125, e o saque e a compra no cartão terminaram em 50 em vez de 75.

O mesmo teste achou um segundo caminho, sem queda nenhuma. Quando o append dá certo e a gravação do resultado lança um erro, o decorador libera a chave, e a repetição imediata aplicava o efeito outra vez. Contra o EventStoreDB e o `MongoIdempotencyStore` reais (`CrashedIdempotencyRealInfraTests`, numa máquina local), o código anterior terminou em 140 em vez de 120 depois de repetir um depósito, um saque e uma compra, e em 150 em vez de 125 no caso do processo lento descrito abaixo.

### A correção: o id do evento vem da chave

Cada escrita com chave no Accounts grava o evento com um id derivado da operação, do stream da conta e da `Idempotency-Key` (`DerivedId`, um UUID versão 8 tirado do SHA-256), e o agregado guarda os ids derivados dos eventos sem `reference`. Assim, toda tentativa com a mesma chave na mesma conta calcula o mesmo id, encontra o próprio evento na conta e não faz nada, do mesmo jeito que uma `reference` repetida. Como cada conta pertence a um tenant só, o stream já carrega o tenant, e a operação no cálculo impede que um depósito e um saque com a mesma chave se confundam.

O ponto que fecha o caso mais difícil é que a conferência acontece dentro da decisão do agregado, e não antes dela. Se o primeiro processo não morreu e só ficou lento além dos 30 s, os dois decidem sobre a mesma versão da conta, e o append de quem chega por último falha pela revisão esperada. Ele então recarrega a conta, encontra o evento do outro e devolve sucesso sem gravar nada. O teste `A_slow_first_attempt_that_appends_after_the_retry_already_did_is_turned_away_by_the_expected_revision` força essa ordem, segurando o append do primeiro processo até o segundo terminar, e a versão contra o EventStoreDB real termina com um depósito só.

### Por que não as outras saídas

- Gravar o resultado da chave na mesma unidade do evento exigiria levar a chave para o EventStoreDB ou o evento para o Mongo. O EventStoreDB não tem transação entre streams, e um stream só de chaves seria um segundo append com a mesma janela.
- Procurar nos metadados do stream um evento com a chave, ao reaproveitar uma reserva vencida, resolve a queda, mas não o processo lento, que recarrega a conta depois do conflito de revisão e decide de novo sem olhar metadados. Ainda obrigaria a ler o stream inteiro, já que a conta carrega a partir do snapshot.
- Usar a chave como `reference` mudaria o sentido de um campo que o cliente escolhe e que aparece no extrato, e confundiria duas operações diferentes que usassem a mesma chave na mesma conta.

O id derivado não muda o formato de nenhum evento, porque todos já tinham `eventId`. O snapshot ganhou o campo opcional `keyedEvents`, que os snapshots antigos simplesmente não têm, e por isso o arquivo aprovado do replay mudou só com esse campo vazio. Os eventos gravados antes da mudança têm ids versão 7 e ficam fora do conjunto, por isso a proteção vale para as escritas que a versão nova grava. Uma escrita da versão antiga que caiu na janela pouco antes da troca ainda pode se repetir.

### Os caminhos cobertos

| Caminho | Por que a repetição depois da queda não repete o efeito | No código anterior |
|---|---|---|
| Depósito, saque e compra no cartão sem `reference` | Id derivado da chave, reconhecido pela conta | Aplicava duas vezes |
| Débito da transferência (`transfers-out`) | A `reference` é a própria chave, e o id também passa a ser derivado | Já era seguro |
| Crédito e estorno da transferência | `reference` `{chave}:credit` e `{chave}:refund`, vindas da saga | Já era seguro |
| Crédito numa conta quente | O token do shard é a `reference` ou a chave | Já era seguro |
| Depósito que caiu na conta antes de ela virar quente | A conta principal reconhece o id derivado antes de mandar o crédito ao shard, e o processo que já sabia que a conta é quente confere os ids que ela tinha ao virar quente | Creditava de novo no shard |

O teste parametrizado roda os sete caminhos das quatro primeiras linhas nas duas janelas, a queda com reserva vencida e o erro depois do append, e os que já eram seguros ficam como proteção contra regressão. O último caso tem teste próprio, que também falha se a conferência da conta principal for retirada.

### O mesmo buraco no Ledger

O Ledger guardava as chaves só em memória, então um reinício esquecia todas. A reserva de saldo já tirava o id do tenant e da chave, mas a autorização de cartão pela API, o pedido de payout e a abertura de depósito a prazo geravam um id novo a cada tentativa, e uma repetição depois de um reinício abria outra autorização, outro payout ou outro depósito, retendo o dinheiro de novo. Agora os três usam `DerivedId` com o tenant e a chave, como a reserva. A repetição encontra o agregado que já existe e devolve o mesmo id, um payout que o primeiro processo não conseguiu enviar sai com a mesma referência no banco, e a mesma chave com outro corpo recebe 422 `idempotency.key_reuse`. `RestartIdempotencyTests` (`tests/Unit/Lab.Ledger.Tests`) falhou nos três antes da mudança e passa agora. Depois disso, a chave do Ledger foi para o Postgres, ao lado do razão, e a repetição passou a receber a resposta original byte a byte também depois de um reinício ([LEDGER.md](LEDGER.md#idempotência-durável)).

### As lacunas que ficaram, fechadas uma a uma

Depois do id derivado sobraram cinco pontos. Cada um ganhou primeiro um teste que falhava no código anterior e só então a correção.

#### Chaves por tenant e por quem chama

O registro guardava a chave por tipo de comando e nada mais, de modo que dois tenants, ou dois clientes do mesmo tenant, que escolhessem a mesma `Idempotency-Key` disputavam o mesmo documento. Com corpos diferentes, o segundo recebia 422 `idempotency.key_reuse` por uma escrita que nunca fez; com corpos iguais, receberia o resultado guardado do outro. Agora o `IdempotentCommandHandler` acrescenta ao escopo o tenant e o `sub` do token (o `IdempotencyScope` os recebe depois da autenticação, codificados para que uma barra no nome não junte dois donos), e o id no Mongo passa a ser `{comando}/{tenant}/{quem chama}|{chave}`. Quem chama é o cliente, ou o próprio serviço quando a chamada vem de outro serviço, como o crédito da transferência, e é sempre o mesmo nas repetições de uma escrita. Fora de uma requisição HTTP o escopo continua só o comando. Os documentos antigos não têm o tenant gravado, por isso não dá para migrá-los para o id novo. Em vez disso, uma chave nova que não encontra documento no escopo novo procura o documento antigo e o reaproveita apenas quando o hash do pedido é idêntico, e então grava a resposta também no escopo novo. Um hash idêntico exige o mesmo comando, com a mesma conta ou, na abertura, o mesmo tenant e o mesmo cliente, e a conta de outro tenant já responde 404 antes do handler. Ou seja, o caminho antigo só devolve a resposta à mesma escrita que a gravou. No caso de o hash ser outro, a chave antiga é ignorada e não bloqueia ninguém. `TenantIsolationTests` mostrava 422 para o segundo tenant e para o segundo cliente com a mesma chave e agora mostra 201 e 200, cada um com o próprio saldo.

#### Abertura de conta

O id da conta passou a vir de `DerivedId.For("open-account", "{tenant}/{cliente}", chave)`. Uma abertura repetida depois de uma queda, ou depois de um erro que veio após o append, encontra a conta que já existe e devolve o mesmo id, e a mesma chave com outra moeda recebe 422 `idempotency.key_reuse`. No código anterior, os testes novos de `CrashedIdempotencyTests` contavam duas contas abertas para o mesmo cliente em vez de uma.

#### Depósito a prazo cancelado

Quando a abertura não consegue travar o principal, o depósito é cancelado e a primeira resposta é o erro, por exemplo 422 `ledger.insufficient_funds`. Como o decorador não guarda falhas, a repetição imediata com a mesma chave, sem precisar de reinício, devolvia sucesso com o id do depósito cancelado. Escolhemos que a repetição continue sendo erro, porque a primeira tentativa falhou e um 2xx faria quem chamou acreditar que o dinheiro foi aplicado: a resposta é 422 `deposit.cancelled`, com o id do depósito na mensagem e a instrução de mandar uma chave nova. Devolver o recurso com o estado atual seria a escolha certa se a primeira resposta tivesse sido sucesso, mas um depósito só chega a cancelado sem nunca ter ficado ativo, e por isso a primeira resposta nunca foi sucesso. Nenhum dinheiro se move em nenhum dos casos, e uma chave nova abre outro depósito normalmente.

#### Crédito numa conta que virou quente entre as tentativas

O processo que já sabe que a conta é quente mandava o crédito sem `reference` direto ao shard. Agora o diretório de contas quentes guarda, junto com o número de shards, os ids derivados que a conta principal tinha quando foi vista quente. Esse conjunto não muda mais, já que depois disso todo crédito vai para um shard, por isso a conferência acontece na memória, sem ler a principal. O teste novo liga a conta quente no processo que recebe a repetição e terminava com 175 em vez de 150.

#### 409 enquanto a reserva vale

O 409 `idempotency.in_progress` continua sendo o contrato, mas agora traz `Retry-After` e `retryAfterSeconds` no corpo. No Mongo, o valor é o tempo que falta para a reserva vencer, ou seja, o momento a partir do qual a repetição com certeza não esbarra nesta reserva; repetir antes também é seguro e recebe o resultado guardado se a primeira tentativa já terminou. Quando o registro não sabe a idade da reserva, como o da memória, o valor é 1 s. O contrato OpenAPI de toda escrita com chave descreve o 409 com o cabeçalho, e o cliente TypeScript foi gerado de novo.

### O que continua de fora

- O conjunto de ids derivados cresce com a conta, como o de referências, e vai junto no snapshot. O diretório de contas quentes guarda uma cópia desse conjunto por conta quente em cada processo.
- O documento antigo de uma chave, gravado antes do escopo por tenant, só é lido quando a chave nova não tem documento; não existe tarefa que apague ou converta os antigos, e o Mongo continua sem TTL nas chaves.
- Enquanto a reserva vale, a chave continua respondendo 409 por até 30 s. O `Retry-After` diz quanto esperar, mas não encurta a espera de quem caiu no meio de uma queda.
- Os testes provocam a queda injetando a falha entre o append e a gravação da chave, em memória e contra EventStoreDB e Mongo reais numa máquina local. Nenhum mata um processo de verdade no meio do append, e o escopo por tenant foi provado pela API em memória e pelo `MongoIdempotencyStore` contra o Mongo real, não com duas réplicas.


## Prova

| O quê | Onde |
|---|---|
| Os pedidos se espalham pelas três réplicas (300 leituras, cada réplica com mais de 50) | `Requests_spread_across_every_replica` |
| Uma réplica que responde 503 em `/health/ready` deixa de receber pedidos (0 em 100) e volta depois de uma sonda boa | `A_replica_that_reports_not_ready_stops_getting_traffic_and_gets_it_back_when_ready` |
| Três falhas de transporte seguidas tiram a réplica, as leituras vão para a outra sem erro, e a réplica volta depois do período | `Consecutive_transport_failures_eject_a_replica_passively_and_the_reads_are_replayed_elsewhere` |
| Matar uma réplica sob carga não derruba leitura nem escrita com chave | `Killing_a_replica_under_load_fails_no_read_and_no_keyed_write` |
| Escrita sem chave não se repete (502) | `A_write_without_an_idempotency_key_is_not_replayed` |
| SSE atravessa o gateway evento a evento | `Server_sent_events_cross_the_gateway_one_at_a_time_without_buffering` |
| Na drenagem, `/health/ready` vira 503 e um pedido em andamento termina com 200 | `Draining_reports_not_ready_and_lets_an_in_flight_request_finish` |
| Na drenagem, um SSE aberto termina com `end` `draining` e o gateway para em menos de 5 s | `Draining_ends_an_open_event_stream_with_an_end_event_instead_of_a_reset` |
| Uma chave repetida depois de uma queda entre o append e a chave, ou de um erro depois do append, aplica o comando uma vez em cada caminho com chave do Accounts | `CrashedIdempotencyTests` (`Lab.Accounts.Tests`) |
| O mesmo contra EventStoreDB e Mongo reais, incluindo o processo lento que grava depois da repetição | `CrashedIdempotencyRealInfraTests` (`Lab.Accounts.IntegrationTests`) |
| Autorização de cartão, payout e depósito a prazo repetidos depois de um reinício do Ledger usam o mesmo agregado; um depósito cancelado na abertura responde 422 `deposit.cancelled` na repetição | `RestartIdempotencyTests` (`Lab.Ledger.Tests`) |
| A mesma chave em dois tenants ou em dois clientes não bloqueia nem devolve o resultado do outro | `TenantIsolationTests` (`Lab.Accounts.IntegrationTests`), `IdempotencyTests` (`Lab.BuildingBlocks.Tests`) |
| O id no Mongo leva o tenant e quem chama, e um documento anterior ao escopo só responde ao pedido idêntico | `MongoIdempotencyScopeTests` (`Lab.Accounts.IntegrationTests`) |
| Abrir conta repetido depois de uma queda devolve a mesma conta | `CrashedIdempotencyTests` (`Lab.Accounts.Tests`) |
| O 409 `idempotency.in_progress` traz `Retry-After`, e o contrato diz isso em toda escrita com chave | `IdempotencyInProgressTests` (`Lab.Accounts.IntegrationTests`) |
| Num serviço com `Lab.Web`: prontidão em 503, `/health` em 200, pedido novo atendido durante a espera e SSE encerrado com `draining` | `ShutdownDrainTests` (`Lab.BuildingBlocks.Tests`) |

Os testes do gateway (`tests/Integration/Lab.Gateway.IntegrationTests`) sobem o gateway de verdade e réplicas de mentira, cada uma num Kestrel numa porta real, porque o que está em teste é o comportamento do gateway, e uma réplica de mentira deixa o teste controlar a prontidão, a demora e a morte. Eles não precisam de infraestrutura e rodam no CI. Para garantir que medem o que dizem, cada um foi conferido ao contrário: sem repetição (`Gateway:Retry:MaxAttempts=1`) o teste de matar a réplica falha, sem saúde passiva o teste passivo falha, e sem o `StreamDrainMiddleware` o SSE da drenagem fica pendurado até a graça e o teste falha.

## Limites (leia antes de afirmar algo)

- As réplicas reais do Accounts atrás do gateway foram exercitadas só no Compose local, numa máquina; nenhum teste automatizado sobe as duas réplicas reais, e a demo pública continua com uma réplica e sem gateway.
- No Compose local só a réplica 1 projeta. Se ela cair, as leituras do read model e o SSE param de avançar até ela voltar, embora as escritas continuem na réplica 2. A eleição de líder com `Leadership:ConnectionString` resolve isso e está provada em teste ([ELEICAO-DE-LIDER.md](ELEICAO-DE-LIDER.md)), mas o Compose ainda não a liga.
- Sem a eleição ligada, o `HotAccountSweeper` e o `StatementExportWorker` rodam nas duas réplicas. Com ela, cada um roda só no dono do seu lease.
- O limite por chamador fica na memória de cada réplica, então com duas réplicas ele dobra (já documentado em [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)). E, como o gateway não está na lista de proxies confiáveis, o limite por endereço de quem não tem token passa a enxergar o IP do gateway.
- O gateway é um só, e ele mesmo vira ponto único de falha; a resiliência descrita aqui é das réplicas atrás dele.
- O gateway não valida token nem aplica limite de taxa. Ele só encaminha, e quem decide continua sendo o serviço.
- Não houve teste de carga pelo gateway nem medida de quanta latência ele acrescenta.
