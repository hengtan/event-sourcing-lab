---
title: Decisões
lead: Veja os trade-offs que moldam o sistema, cada um com o contexto, a escolha, a alternativa descartada e o que a escolha custa.
sources:
  - docs/en/ARCHITECTURE.md
  - docs/DUAL-WRITE.md
  - docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md
  - docs/BANCO-SIMULADO.md
  - docs/SLO.md
  - docs/BFF.md
  - docs/AGENTES.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/en/MONEY.md
  - docs/en/LEDGER.md
  - docs/CACHE-QUENTE.md
  - docs/en/STATEMENT-EXPORT.md
  - docs/en/HOT-ACCOUNT.md
  - docs/en/CONSISTENCY-PER-OPERATION.md
  - docs/en/MODULAR-MONOLITH.md
  - docs/en/MULTI-REGION-AND-DR.md
  - docs/en/SAGA-VS-TEMPORAL.md
  - docs/en/EVENT-REPLAY.md
  - docs/en/CI-PIPELINE.md
  - docs/en/DISTRIBUTED-RATE-LIMIT.md
---
Decisão de arquitetura sempre cobra um preço, e cada uma aqui é curta de propósito: diz o problema, a escolha e o que ela custa. O detalhe e os testes que a verificam ficam nas páginas ligadas.

Quando a página do tema nomeia a alternativa recusada, a decisão a mostra em Descartado. Uma decisão que deixa de valer nunca é reescrita: ela fica onde estava, marcada como substituída, e aponta para a decisão que tomou o lugar dela, de modo que dá para ler por que a escolha antiga fazia sentido na época.

## Event Sourcing nas contas {#event-sourcing}

@ruled-out Guardar o saldo como um número que cada mudança sobrescreve, o que diz quanto ele vale mas não por que mudou.

O saldo de uma conta é dinheiro, então não basta saber quanto vale agora: é preciso saber por que ele mudou.

Por isso cada mudança é guardada como evento num stream do EventStoreDB, e o saldo é uma dobra sobre esses eventos. As leituras vêm de projeções separadas no MongoDB.

O custo é que as projeções andam atrás do stream. A conciliação trata uma conta atrasada como atrasada, nunca como divergência, e os esquemas de evento precisam evoluir com leitores tolerantes e upcasting.

## Um coordenador central para transferências {#orchestration}

@ruled-out Coreografia nas transferências. O Checkout usa esse estilo, e lá um pedido atravessa seis bancos e seis tópicos, o que dificulta a depuração.

Uma transferência toca duas contas e precisa ser corrigida quando o segundo passo falha.

A escolha foi uma saga orquestrada, que guarda o estado no Postgres e compensa o débito. O Checkout, que envolve mais serviços e tem um pivô de pagamento, foi feito por coreografia justamente para que os dois estilos possam ser comparados.

Em troca, o coordenador precisa conhecer os passos e o protocolo do outro lado. Já a coreografia é mais difícil de depurar, porque um pedido atravessa seis bancos e seis tópicos.

## Outbox em vez de escrita dupla {#outbox}

@ruled-out Gravar a linha e publicar no Kafka em dois passos separados, em que uma queda no meio perde ou inventa um evento.

Gravar no banco e publicar no Kafka são duas escritas, e uma queda entre elas perde ou inventa um evento.

A solução é gravar a linha e uma linha de outbox na mesma transação do Postgres. Um relay publica pelo menos uma vez, e o consumidor deduplica pela caixa de entrada, usando o id da mensagem como chave.

Como a entrega é pelo menos uma vez, todo consumidor precisa ser idempotente, e o relay acrescenta um pouco de latência.

## Idempotência em todas as bordas {#idempotency}

A rede dá timeout, e os clientes repetem operações de dinheiro.

Por isso há uma proteção em cada borda: um cabeçalho `Idempotency-Key` na entrada, uma `reference` dentro do agregado e um id de evento no consumidor. Uma chamada repetida devolve o primeiro resultado. A chave também chega ao agregado: no Accounts, o evento é gravado com um id derivado da chave, e no Ledger o pagamento, o payout, o depósito e a reserva tiram o id do tenant e da chave. Assim, uma repetição cai no efeito da primeira tentativa mesmo quando o processo morreu depois de mover o dinheiro e antes de registrar a chave. O mesmo vale quando o event store grava a escrita mas a resposta não chega a tempo: o Accounts recarrega o agregado, encontra o próprio evento e responde uma vez só, e, se ainda não conseguir saber o que aconteceu, responde 503 `store.outcome_unknown` para o cliente repetir com a mesma chave.

O preço é guardar as chaves e fazê-las expirar. O Ledger guarda as suas no Postgres, na mesma transação dos lançamentos que elas postaram, com a resposta inteira por 30 dias, e o Accounts guarda os resultados no Mongo por 30 dias, sob um índice TTL. No Accounts, a chave de um processo que morreu continua respondendo 409 `idempotency.in_progress` por até 30 segundos antes de uma repetição passar, e o cabeçalho `Retry-After` diz quanto falta dessa espera. As chaves também valem por tenant e por quem chama, por isso dois clientes que escolham a mesma chave nunca dividem um resultado.

## Uma porta para o banco {#bank-port}

Não há banco real para testar, e um banco de verdade pode dar timeout, responder duas vezes ou avisar fora de ordem.

O dinheiro, então, sai por `IBankingProvider`. O adaptador fala com o FakeBank, que pode falhar de propósito, e a nossa referência serve de chave de idempotência no provedor.

O lado ruim é que o simulador inventa prazos de liquidação e formatos de arquivo. O adaptador é escolhido por tenant na configuração, e um tenant sem rota falha fechado. Isso roda nos testes, mas a demo continua com um banco só.

## Dado de outro tenant responde 404 {#tenant-404}

@ruled-out Responder ao pedido de dado de outro tenant de um jeito diferente do pedido de um dado que não existe, o que confirmaria que o id está lá.

Vários bancos parceiros dividem uma única plataforma.

Por isso o tenant vem do token e acompanha todo comando, evento, linha do modelo de leitura e conta do razão. Pedir um dado de outro tenant devolve 404, a mesma resposta de um dado que não existe.

O isolamento fica no nível da aplicação e do modelo de leitura. Como não há um stream por tenant, não é isolamento físico.

## Alertas de queima de SLO, não contagem de erros {#slo}

@ruled-out Acionar alguém por contagem de erros, o que acorda as pessoas por causa de ruído.

Acionar alguém a cada requisição com falha acorda as pessoas por causa de ruído.

A meta é de 99,5% de disponibilidade e de 95% das requisições abaixo de 500 ms em 30 dias. Os alertas comparam uma janela longa com uma curta pela velocidade de queima, e os mais lentos ficam suprimidos quando um mais rápido dispara.

Os limites vêm de prática publicada e foram testados com séries sintéticas, mas não foram ajustados com tráfego real.

## Um gateway para o navegador não guardar token {#bff}

@ruled-out Guardar o token no navegador, onde qualquer script da página consegue lê-lo.

Um token guardado no navegador pode ser lido por qualquer script da página.

Por isso um BFF na origem do console guarda os tokens cifrados no servidor. O navegador fica só com um cookie opaco `HttpOnly`, e as requisições que alteram estado exigem um cabeçalho próprio e uma origem permitida.

Isso custa um salto a mais e um armazenamento de sessões que precisa estar disponível: se ele cair, o BFF falha fechado. E o desenho não impede um script que roda enquanto a página está aberta.

## Ferramentas somente leitura para agentes {#agent-tools}

@ruled-out Ferramentas que escrevem. Uma delas só entraria por decisão explícita do dono, nunca por conveniência.

Um agente de IA pode ajudar a operar a plataforma, mas não pode conseguir mover dinheiro.

A resposta é um servidor MCP com cinco ferramentas somente leitura, quatro leituras `get_` e a `explain_divergence`, tokens com escopo e duração de no máximo 60 minutos, o tenant vindo do token e um registro de auditoria encadeado por hash. Um teste de arquitetura lê o IL compilado do caminho da divergência e falha se ele alcançar qualquer escrita.

A cadeia detecta edições, mas não as impede. Além disso, os tokens não podem ser revogados antes de expirar, e não há limite de taxa para agentes.

## Um tipo de dinheiro, convertido nas bordas {#money}

@ruled-out Reescrever no lugar os eventos `decimal` já gravados, porque evento gravado nunca é editado.

Accounts guardava valores em `decimal` de unidade maior, e o Ledger, em `long` de unidade menor. Como nada conferia o expoente da moeda, uma fração de centavo era gravada e uma transferência levava 10 reais para uma conta em ienes como 10 ienes.

A correção foi um tipo `Money` no shared kernel, com unidade menor, moeda ISO 4217 com o seu expoente, aritmética verificada e um rateio que nunca perde centavo. Comandos, lançamentos do razão e o débito da transferência convertem para ele. Depois, os eventos de dinheiro do Accounts ganharam novas versões com `amountMinor` e `currency`. Os eventos antigos em `decimal` não são reescritos: um upcaster busca a moeda no evento de abertura do stream e converte cada um na leitura, e um valor sem conversão exata faz a leitura falhar em vez de ser arredondado.

O que falta é que Accounts ainda fala `decimal` na API, no snapshot e nas projeções. Passar isso para unidade menor exige um campo versionado na API. Falhar fechado também tem custo: um único evento antigo com fração de centavo trava a conta e as projeções que o leem até alguém gravar uma compensação, e isso ainda não tem ferramenta.

## Uma cota por tenant que falha aberta {#tenant-quota}

@ruled-out Falhar fechado por padrão, o que transformaria uma queda do Redis numa queda de toda escrita de dinheiro.

O limite por chamador vivia em cada processo, então N réplicas deixavam passar N vezes o limite. Além disso, muitos chamadores de um mesmo tenant ainda podem tomar todas as vagas de escrita dos outros.

A saída foi uma cota de escrita por tenant no Redis: um balde de fichas por tenant, atualizado por um único script Lua, com o limite definido no catálogo de tenants. Quando o Redis não responde, as escritas de dinheiro continuam. Isso acontece porque a cota protege a justiça e a capacidade, enquanto a idempotência, a revisão esperada e o razão que soma zero protegem o dinheiro, e nenhum deles precisa do Redis.

Durante uma queda do Redis, um tenant pode passar da cota, contido só pelos limites por chamador e pelas vagas de escrita de cada réplica. Um serviço que prefira um 503 pode ser configurado para falhar fechado.

Depois, na pilha local, o próprio limite por chamador foi para o Redis em Accounts e Transfers, num script GCRA que conta uma vez só para todas as réplicas. Quando o Redis cai, cada rota escolhe o que fazer: os pagamentos voltam para o limite da réplica e a criação de exportação de extrato responde 503. A cota ganhou o mesmo meio-termo, um balde por réplica, que continua desligado por padrão.

## Um fallback do limite de taxa dividido pelo número de réplicas configurado {#rate-limit-share}

@ruled-out Contar as réplicas vivas por heartbeats no Redis, o que depende justamente do armazenamento que está fora quando o fallback roda.

Com o limite por chamador no Redis, uma queda mandava cada réplica de volta para o próprio limitador em memória com a regra inteira, então N réplicas deixavam o chamador passar N vezes o limite bem quando a conta compartilhada tinha sumido. Já os limites por endereço do Identity, de login, cadastro e e-mail, nunca tinham chegado ao Redis.

Por isso o fallback agora segura cada réplica em 1/N de cada regra, em que N é `RateLimit:Distributed:Replicas`, e os limites por endereço do Identity passam pelo mesmo script GCRA do limite por chamador, que também chegou ao BFF e ao Identity. Toda resposta que o Redis decidiu traz os cabeçalhos `RateLimit-Policy` e `RateLimit` do draft da IETF.

O N é configuração, então só está certo enquanto quem escala um serviço atualiza o número junto. Com menos réplicas que o configurado, o limite durante a queda fica mais apertado do que deveria, e com mais, mais frouxo. A checagem por endereço custa uma segunda ida ao Redis, porque a chave dela não cai no mesmo slot do cluster que a do chamador.

## Uma célula para o tenant grande, movido só quando o dinheiro bate {#ledger-cells}

@ruled-out Confiar só na cota por tenant, que não segura uma consulta lenta que trava uma tabela ou enche o pool.

O isolamento lógico deixa todos os tenants no mesmo Postgres. Assim, um tenant grande que trava uma tabela ou enche o pool atrasa todos os outros, e uma cota não segura uma consulta lenta.

Por isso os lançamentos do razão moram em células. Cada célula é um banco ou schema Postgres próprio, com pool e bulkhead de escrita próprios, e o catálogo de tenants diz em que célula cada tenant está. O domínio só enxerga a porta do armazenamento de lançamentos, e um roteador escolhe a célula a cada chamada.

Para mudar um tenant de célula, uma ferramenta congela as escritas dele (503 com Retry-After), copia os lançamentos com os mesmos ids e só troca a alocação quando as duas células dão o mesmo checksum e balancete zero. Qualquer outro resultado aborta e deixa o tenant onde estava.

O custo é que o tenant não escreve enquanto é copiado, então a mudança pede um momento calmo. Só os lançamentos são separados: os streams dos agregados, a fila de operações e o diretório de alocações continuam compartilhados, e a demo roda com uma célula só.

## Uma referência de fechamento decide a reserva {#fund-holds}

@ruled-out Um timer de expiração dentro de um processo, que some num reinício e dispara duas vezes com duas réplicas.

Uma reserva precisa terminar uma vez só: capturada antes do prazo, liberada ou expirada depois dele. A expiração não pode depender de um timer dentro de um processo, porque esse timer some num reinício e roda duas vezes quando há duas réplicas. Além disso, o razão posta o lançamento antes de gravar o evento, então dois fechamentos diferentes poderiam lançar dinheiro antes de um deles perder no stream.

Por isso as reservas moram no razão, onde o saldo da carteira já é o saldo disponível. A hora de vencimento é uma linha no Postgres gravada antes de qualquer dinheiro se mover, e um worker em cada réplica pega as linhas vencidas com `FOR UPDATE SKIP LOCKED` e um lease. Capturar, liberar e expirar lançam na mesma referência de fechamento, ou seja, a referência única do livro escolhe exatamente um vencedor e a revisão esperada do stream resolve o evento.

O custo é que a expiração atrasa até um intervalo de leitura, e uma réplica com o relógio atrasado pode aceitar uma captura com esse atraso. A agenda também é mais uma tabela para manter, e depois de uma queda no meio do caminho o worker precisa reconstruir a reserva, ou gravar a captura, a partir do livro.

## O feed de eventos do tenant lê uma projeção própria {#tenant-feed}

@ruled-out Filtrar o event store por tenant a cada pedido, o que faz o tenant pequeno pagar pelo tráfego dos grandes, e uma tabela de outbox que o Accounts não tem e teria de manter em dia.

O integrador que perdeu entregas do broker precisa buscar de novo os eventos do tenant dele, em ordem, sem nunca ver os de outro tenant. Só o evento de abertura diz o tenant, então filtrar o event store a cada pedido faria a página de um tenant pequeno pagar por todos os eventos que os tenants grandes escreveram antes.

Por isso uma projeção copia cada evento de integração para uma coleção no Mongo, com chave por tenant e posição no stream e um índice nos dois. Uma página é uma varredura de faixa no tenant de quem chama, o cursor é essa posição dentro de um envelope opaco que recusa o cursor de outro tenant, e reconstruir a projeção grava as mesmas entradas com os mesmos cursores.

O custo é uma escrita a mais por evento e uma cópia de cada evento guardada, ainda sem retenção. O feed cobre só o Accounts.

## Leitura que chega cedo demais recebe 409 {#read-your-writes}

@ruled-out Ler o stream a cada pedido, o que abre mão das leituras baratas que justificam a projeção, e responder 425 ou 503 em vez de 409.

Logo depois de um depósito, o saldo lido da projeção ainda pode ser o antigo, e o cliente que mostra esse valor faz o correntista achar que o dinheiro sumiu. Ler o stream toda vez resolveria, mas jogaria fora a leitura barata que é a razão de a projeção existir.

Por isso a leitura pode dizer em `X-Min-Revision` a revisão que a escrita produziu. Ela espera o sinal de mudança que a projeção já publica, por no máximo cerca de um segundo e sem polling, e responde com o dado novo ou com 409 `projection.behind` e `Retry-After`. O 409 foi escolhido porque o 425 é reservado para TLS early data e um 503 contaria uma leitura saudável, só adiantada, como queda.

O custo é uma leitura do stream e uma espera curta nas leituras que pedem isso, além de um status a mais para o cliente tratar. Foi provado num processo só; a projeção numa réplica e a leitura em outra não foram testadas.

## A exportação do extrato roda como job durável {#statement-export}

@ruled-out Montar o arquivo com a requisição aberta, o que prende uma conexão e perde o trabalho num reinício.

Um extrato longo demora para ser montado e precisa ir para um armazenamento de objetos que pode estar fora do ar naquela hora. Segurar a requisição aberta enquanto isso prenderia uma conexão e perderia o trabalho num restart. O cliente também precisa baixar o arquivo sem que o serviço faça o streaming.

Por isso o pedido só grava um job no Mongo e responde 202, e um worker em cada réplica pega os jobs com lease, numa atualização atômica só. A chave do objeto vem do id do job e o fim do intervalo é fixado na criação, ou seja, uma nova tentativa depois de uma queda grava o mesmo arquivo na mesma chave. O cliente baixa por uma URL pré-assinada de vida curta, e uma regra de ciclo de vida do bucket apaga o arquivo quando a retenção acaba.

O custo é mais uma peça de infraestrutura para manter, um estado para consultar em vez de uma resposta, e um atraso de até um lease antes de um job preso a um worker morto ser pego de novo. O arquivo é montado em memória, por isso tem teto de tamanho.

## A conta quente espalha os créditos e mantém os débitos num lugar só {#hot-account}

@ruled-out Espalhar os débitos pelos shards com uma reserva em cada um, o que traz de volta dinheiro em trânsito e uma saga para um saque simples.

Uma conta de lojista que recebe centenas de créditos ao mesmo tempo vira uma fila no próprio stream: cada append espera a revisão do anterior, e numa execução local com 1000 créditos simultâneos só cerca de 2% entraram antes de esgotar as tentativas.

Por isso a conta quente manda cada crédito para um de K streams de shard, escolhido pela referência ou pela chave de idempotência do crédito, de modo que uma repetição cai onde caiu a primeira tentativa, e varre os shards para o stream da própria conta num append só, com uma marca d'água por shard. Os débitos ficam no stream da conta e varrem antes quando falta saldo, porque espalhar um repasse por vários shards exigiria uma reserva em vários streams e uma saga para um saque simples.

O custo é um saldo que soma vários streams, então a leitura paga uma leitura a mais por shard, e um extrato e um diário que mostram varreduras em vez de cada crédito. Numa rajada o p95 não melhora, porque o tempo que ia para o 409 vira fila. A marca é ligada pela configuração, sem endpoint, e não tem volta.

## Cada leitura diz o quanto está fresca, e o débito nunca confia num cache {#consistency-per-operation}

Uma API bancária mistura leituras que precisam ser exatas com leituras que só precisam ser rápidas, e tratar todas do mesmo jeito deixa toda tela lenta ou deixa um número velho decidir alguma coisa.

Por isso cada operação tem um modelo declarado. Débito e crédito carregam o agregado do event store e gravam com a revisão esperada, o lançamento do razão é uma transação Postgres, e `/ledger`, `balance-at` e as leituras da carteira são fortes. A exceção é a réplica de leitura do razão, quando ligada: aí a carteira lida sem token é eventual, e quem manda a `X-Commit-Position` da escrita em `X-Min-Position` lê a própria escrita, da réplica ou do primário. O saldo da tela, o extrato, a busca no extrato, o diário, o gasto mensal e o feed do tenant vêm de projeções e são eventuais, e quem precisa ver a própria escrita manda `X-Min-Revision`. O saldo exibido é cacheado de propósito, já que a tela pode mostrar um número de alguns segundos atrás enquanto a decisão de debitar nunca lê o cache.

O preço é um atraso que ainda não tem meta: o atraso das projeções não tem alerta, e cada linha foi conferida com armazenamentos de um nó só, nunca sob partição de rede.

## Distribuído para estudar, monolito modular para começar um produto {#modular-monolith}

@ruled-out Microsserviços para um produto novo com um time pequeno, que cobram adiantado em rede, observabilidade, versionamento de contrato e consistência eventual.

Escrita dupla, saga que compensa, entrega pelo menos uma vez e projeção atrasada só aparecem quando há vários processos e vários bancos, e são esses os problemas que o lab existe para estudar.

Por isso o lab continua dividido em serviços, cada um com o próprio banco. Um time pequeno começando o mesmo produto partiria de um monolito modular: um processo, um schema por módulo, fronteiras travadas por teste de arquitetura e eventos saindo por um outbox. Um módulo só sairia quando aparecesse um sinal medido, como escala diferente, ritmo de implantação diferente, isolamento de falha, fronteira de segurança ou um time dedicado.

O preço da escolha do lab é ter mais processos, contratos e pontos de falha do que o produto precisa no primeiro dia. O monolito modular é uma recomendação e não foi construído.

## Um escritor por conta, mesmo com duas regiões {#multi-region}

@ruled-out Ativo-ativo para dinheiro, em que cada região aprovaria um saque do mesmo saldo, e consenso síncrono entre regiões, que faz toda escrita pagar uma ida e volta entre regiões.

Perder uma região não pode perder dinheiro, mas duas regiões aceitando débito na mesma conta aprovariam, cada uma, um saque do mesmo saldo.

Por isso o desenho tem uma região primária e uma secundária com réplicas assíncronas, um roteiro que congela a escrita, promove as réplicas e confere se o balancete de cada moeda dá zero antes de reabrir, e nenhum ativo-ativo para dinheiro. Ativo-ativo só funciona por tenant, com cada tenant escrevendo na sua região de casa.

Nada disso está implantado: o Bicep descreve uma região, sem alta disponibilidade, os números de RPO e RTO são metas, e nenhum failover foi ensaiado.

## Um motor de saga pequeno e próprio, até um fluxo precisar esperar {#saga-engine}

@ruled-out Um motor de workflow durável como o Temporal, que é mais um cluster para operar antes de algum fluxo precisar esperar.

Uma transferência precisa de estado que sobreviva a uma queda, de estorno quando o crédito falha e de passos que nunca rodam duas vezes, e uma plataforma de workflow completa é mais um cluster para operar.

Por isso as transferências rodam num motor de cerca de 300 linhas que grava a saga depois de cada passo no Postgres com versão otimista, retoma as sagas abertas pelo mesmo laço que as inicia, compensa em ordem inversa e deixa a saga parada para uma pessoa quando a compensação se esgota ou quando o resultado de um passo fica desconhecido. Uma transferência parada vira um item de atenção com o valor em risco, e a equipe a retoma, ou faz um estorno travado seguir adiante, por endpoints auditados.

O motor não tem timeout, timer durável, sinal externo nem versionamento de workflow, e a ferramenta de operação para nessa fila: não dá para pular um passo, não há busca entre sagas nem tela. Quando um fluxo precisar esperar horas ou dias, ou esperar um evento de fora, um motor de workflow durável como o Temporal passa a valer o custo.

## Eventos antigos são reprocessados contra arquivos aprovados a cada build {#event-replay}

Evento gravado nunca é reescrito, por isso toda versão futura de um projetor ou de um upcaster lê de novo os mesmos eventos, e uma mudança pequena num padrão ou numa dobra pode alterar sem alarde o saldo ou o diário de contas antigas.

Por isso um corpus pequeno e gravado, anonimizado, com uma conta ainda no formato v1 e metade dos eventos de dinheiro ainda em `decimal`, passa no CI por todo projetor, pelas dobras dos agregados e pela cadeia de upcasters, e cada resultado precisa bater byte a byte com um arquivo aprovado. Uma diferença derruba o build com um diff legível, e aprovar uma saída nova é um passo deliberado numa estação, que depois passa por revisão. Quebrar de propósito o upcaster de depósito ou a projeção de gasto mensal derrubou exatamente o arquivo que dependia deles.

O preço é um passo de aprovação sempre que uma projeção deve mudar, e uma cobertura que vai só até onde vai o corpus: ele foi gravado de cenários em memória, não capturado de um event store real, e os mapeamentos do Mongo e do Postgres não passam pelo replay.

## O servidor constrói as imagens que roda {#build-on-server}

@superseded-by build-once

Antes de as imagens serem promovidas pelo digest, a demo pública, que roda num servidor só, subia a partir do código-fonte.

O script de deploy sincronizava o código com o servidor e construía lá cada imagem, uma por vez, com `nice` e `ionice`. No CI, cada job que subia a pilha completa construía as mesmas imagens de novo no próprio runner.

O preço era uma imagem em produção que nunca foi a mesma que passou nos testes, um build que pesava no servidor e um mesmo commit compilado várias vezes a cada execução.

## As imagens são construídas uma vez e promovidas pelo digest {#build-once}

@supersedes build-on-server
@ruled-out Recompilar o commit em cada job de pilha e de novo no servidor, que é a decisão que esta substitui, e confiar na tag `sha-<commit>`, que pode mudar depois que os testes rodaram.

Vários jobs do CI e o servidor compilavam o mesmo commit, então o que chegava à produção nunca era, byte a byte, o que os testes tinham exercitado.

Por isso um job constrói uma vez todas as imagens do commit com `docker buildx bake`, empurra tudo e publica um mapa de cada nome para o seu digest. Todo job que sobe a pilha puxa esses digests e falha, em vez de construir, quando o mapa falta, exceto num pull request vindo de um fork, que não tem registry para onde empurrar e constrói no runner. No `main`, um passo de promoção que espera todos os outros jobs confere o registro da release e só então marca os digests testados, e o script de deploy lê os digests desse registro e os puxa, sem construir nada no servidor.

O preço é um registro que o servidor precisa alcançar. O deploy pelo digest está escrito, mas ainda não rodou contra o servidor, um caminho de emergência ainda constrói lá, e o grupo de integração do checkout ainda constrói o simulador do Service Bus no próprio runner. O caminho completo está na [página do pipeline de CI](repo:docs/PIPELINE-DE-CI.md).

## A home da documentação mostra capturas feitas com dados fixos, conferidas por impressão digital {#captures-from-fixtures}

@ruled-out Capturar o console contra a pilha rodando, o que exige todos os serviços e um usuário semeado e desenha datas e ids diferentes a cada execução, e comparar as imagens pixel a pixel no CI, o que quebra sempre que uma fonte renderiza diferente em outra máquina.

A imagem de uma tela na home da documentação fica velha no dia em que alguém muda aquela tela, e nada no build percebe.

Por isso o `make screenshots` dirige o console num navegador com os mesmos dados fixos de demonstração e o mesmo relógio travado que os testes de navegador usam, nas duas línguas e nos dois temas, e grava duas impressões digitais ao lado das imagens: uma para cada arquivo do repositório que as telas capturadas e o shell em volta delas executam, e uma para cada imagem. A checagem da documentação recalcula as duas em todo pull request e falha, dizendo qual arquivo, quando uma tela mudou depois da captura.

O preço é que as imagens mostram o console desenhando dados de demonstração, não os serviços de verdade respondendo, e que qualquer mudança numa tela capturada, mesmo uma que não mexe em nada visível, pede uma captura nova, enquanto a atualização de um pacote de terceiros, que o lockfile trava, não pede. Os detalhes estão na [página do pipeline de CI](repo:docs/PIPELINE-DE-CI.md).

## As imagens são assinadas sem chave e conferidas antes da promoção {#keyless-signing}

@ruled-out Uma chave do cosign de longa duração guardada como segredo do repositório, que precisa ser protegida e girada e só prova quem tinha a chave, e as atestações de SBOM e provenance que o próprio buildx sabe gerar, que embrulham cada imagem num índice e mudam o digest que o pipeline testa e promove.

O digest prova que o servidor roda o que o CI testou, mas nada provava quem empurrou aquele digest nem o que havia dentro dele, então qualquer um com escrita no registry poderia ter posto uma imagem lá.

Por isso um job próprio, o único que recebe token OIDC, gera um SBOM SPDX de cada digest publicado, assina o digest com o cosign por meio de um certificado de curta duração do Sigstore que registra o workflow, o ref e o commit, e anexa o SBOM como atestação assinada. O passo de promoção confere as duas coisas contra o `ci.yml` no `main` e o commit do push antes de gravar o registro da release, e o deploy roda a mesma conferência quando a estação de trabalho tem o cosign.

O preço é cerca de oito minutos de runner em cada execução, em paralelo com os jobs de pilha, e a dependência dos serviços públicos do Sigstore: se eles caírem, nada é promovido. As imagens ainda não carregam provenance do build, e nenhuma varredura de CVE lê os SBOMs por enquanto. Os detalhes estão na [página do pipeline de CI](repo:docs/PIPELINE-DE-CI.md).

## Uma pessoa entrega cada release a partir de uma estação de trabalho {#deploy-by-hand}

@superseded-by deploy-on-green

Mesmo depois de as imagens passarem a ser promovidas pelo digest, uma release só chegava à demo pública quando o dono rodava o script de deploy da própria máquina, com o `main` já verde.

A estação de trabalho descobria a release promovida, e o servidor a implantava por um hook que roda o deploy a partir do commit exato. A conexão usava a chave pessoal do dono, que abre um shell num servidor dividido com outras aplicações, e nada no GitHub registrava que commit foi ao ar nem quando.

O preço era uma demo que ficava atrás do `main` sempre que ninguém lembrava de entregar, um deploy que não deixava rastro no histórico de runs e uma chave com shell como única porta de entrada.

## Um main verde faz o próprio deploy, por uma chave que só sabe implantar {#deploy-on-green}

@supersedes deploy-by-hand
@ruled-out Uma chave SSH comum no Actions, que num servidor em que o usuário de deploy usa o Docker vale, na prática, o root de uma máquina dividida com outras aplicações; um agente no servidor consultando de tempos em tempos os commits verdes, que tira toda credencial do GitHub mas esconde cada deploy do histórico de runs e acrescenta o atraso da consulta; e mandar o registro da release pela conexão, que o servidor teria de aceitar em vez de buscá-lo a partir do commit.

Um merge deveria chegar à produção sem que alguém precise lembrar de entregar, e cada deploy deveria aparecer como um run com commit, log e endereço.

Por isso o workflow `deploy` roda depois que o `ci` passa num push no `main`, num environment `production` que só o `main` pode usar, e manda ao servidor apenas `deploy <sha>` e depois `status`. No servidor, a chave dele é instalada com um comando forçado que só alcança o hook, e o hook recusa qualquer outro pedido, um commit fora do `main`, um que o CI nunca promoveu e um mais velho que a release do ar, além de buscar sozinho a release promovida. Uma guarda no CI prende o workflow ao seu portão, ao environment, às permissões só de leitura, a um grupo de concorrência que nunca cancela um deploy e à ausência de expressões dentro do script.

O preço é que quem consegue fazer merge no `main` consegue mudar o que roda no servidor, então a proteção do `main` é a fronteira de verdade, e uma chave vazada ainda consegue implantar de novo qualquer commit promovido mais novo que o do ar. O workflow fica inerte até o dono terminar a preparação única e ligar o `LAB_CD`, então, até a primeira execução de verdade, o deploy automático está pronto, mas não ligado, e o próprio hook ainda não rodou no servidor. O caminho está na [página de entrega](delivery).

## A revisão de dependências barra todo pull request, e o CodeQL informa por conta própria {#security-scanning}

@ruled-out Pular o job de revisão fora de pull request e ensinar ao check agregado que um job pulado pode contar como verde, e pôr o check do CodeQL dentro do `ci-ok` antes de triar os primeiros alertas.

Um pull request podia trazer um pacote com vulnerabilidade conhecida, e nada lia o código atrás de falhas de segurança, embora as duas checagens não custem nada num repositório público.

Por isso o `ci.yml` ganhou um job de revisão de dependências que roda em todo evento e só revisa em pull request, onde reprova uma dependência nova ou atualizada com vulnerabilidade conhecida alta ou crítica. Como o job sempre roda, o `ci-ok` mantém a regra de que job pulado é falha. O CodeQL roda num workflow próprio sobre C#, JavaScript e TypeScript, Python e os próprios workflows, em todo pull request, em todo push no `main` e uma vez por semana, e os alertas vão para o code scanning, que informa o próprio check.

O preço é um check que não impede merge enquanto a regra do repositório não o exigir, e uma revisão que só enxerga o que o grafo de dependências lê dos manifestos. Esse grafo ainda está desligado no repositório, então por enquanto o job de revisão falha fechado em todo pull request. O detalhe está na [página do pipeline de CI](repo:docs/PIPELINE-DE-CI.md).
