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

As duas réplicas leem e escrevem no mesmo EventStoreDB e no mesmo Mongo, por isso qualquer uma atende qualquer conta. Só a primeira roda as projeções. A segunda sobe com `Projections:Run=false`, porque hoje as projeções não têm líder nem trava entre processos, e duas réplicas projetando no mesmo Mongo nunca foram testadas (o gasto mensal, por exemplo, soma). O aviso de saldo do SSE sai da projeção e chega à outra réplica pelo Redis, então um stream aberto na réplica 2 recebe o depósito projetado pela réplica 1.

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

Com o Accounts de verdade aparece um caso a mais, que as réplicas de mentira não têm. Se a réplica morre depois de reservar a `Idempotency-Key` no Mongo e antes de gravar o resultado, a repetição na outra réplica encontra a chave reservada e responde 409 `idempotency.in_progress`. Esse 409 é seguro, porque nada roda duas vezes, mas é uma falha para quem chamou, que precisa repetir a mesma chave depois. A conta do limite, portanto, fica assim: com réplicas reais, as escritas com chave que estavam em voo na réplica morta podem voltar 409 `idempotency.in_progress`, e as leituras continuam sem falha.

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

O último ponto da queda com `docker kill` revelou uma lacuna que não é do gateway e que vale para qualquer queda de processo. A reserva da chave no `MongoIdempotencyStore` expira em 30 s e, depois disso, a mesma chave executa o comando de novo. Se a escrita interrompida já tinha gravado o evento, a nova execução só deixa de repetir o efeito quando o depósito tem `reference`, porque o agregado reconhece a referência (`HasReference`). Um depósito sem `reference`, repetido depois de 30 s, entraria duas vezes. Isso vem da leitura do código e não foi reproduzido: na rodada em que uma escrita sem `reference` foi gravada e recebeu 409, a chave não foi repetida, e na rodada em que repetimos, a escrita gravada era a que tinha `reference`. Por isso a garantia "repetir não repete o efeito" só vale por inteiro para escritas com `reference`, e a dívida está registrada em [REQUISITOS.md](REQUISITOS.md).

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
| Num serviço com `Lab.Web`: prontidão em 503, `/health` em 200, pedido novo atendido durante a espera e SSE encerrado com `draining` | `ShutdownDrainTests` (`Lab.BuildingBlocks.Tests`) |

Os testes do gateway (`tests/Integration/Lab.Gateway.IntegrationTests`) sobem o gateway de verdade e réplicas de mentira, cada uma num Kestrel numa porta real, porque o que está em teste é o comportamento do gateway, e uma réplica de mentira deixa o teste controlar a prontidão, a demora e a morte. Eles não precisam de infraestrutura e rodam no CI. Para garantir que medem o que dizem, cada um foi conferido ao contrário: sem repetição (`Gateway:Retry:MaxAttempts=1`) o teste de matar a réplica falha, sem saúde passiva o teste passivo falha, e sem o `StreamDrainMiddleware` o SSE da drenagem fica pendurado até a graça e o teste falha.

## Limites (leia antes de afirmar algo)

- As réplicas reais do Accounts atrás do gateway foram exercitadas só no Compose local, numa máquina; nenhum teste automatizado sobe as duas réplicas reais, e a demo pública continua com uma réplica e sem gateway.
- Só a réplica 1 projeta. Se ela cair, as leituras do read model e o SSE param de avançar até ela voltar, embora as escritas continuem na réplica 2. Não há eleição de líder para as projeções.
- O `HotAccountSweeper` e o `StatementExportWorker` rodam nas duas réplicas, e a concorrência deles entre processos não foi testada.
- O limite por chamador fica na memória de cada réplica, então com duas réplicas ele dobra (já documentado em [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)). E, como o gateway não está na lista de proxies confiáveis, o limite por endereço de quem não tem token passa a enxergar o IP do gateway.
- O gateway é um só, e ele mesmo vira ponto único de falha; a resiliência descrita aqui é das réplicas atrás dele.
- O gateway não valida token nem aplica limite de taxa. Ele só encaminha, e quem decide continua sendo o serviço.
- Não houve teste de carga pelo gateway nem medida de quanta latência ele acrescenta.
