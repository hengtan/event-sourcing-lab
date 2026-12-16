---
title: Novidades
lead: As mudanças relevantes por data e por módulo, junto com as lacunas conhecidas que ainda não começaram.
sources:
  - docs/ROADMAP-PRODUTO.md
  - docs/ROADMAP.md
  - README.md
---
## 2026-12-16 | platform | A tela de entrar do console baixa um terço a menos de JavaScript, e o CI segura cada tela num orçamento de bytes

O console saía num único arquivo JavaScript de 762 KB, então abrir a tela de entrar também baixava os gráficos, a biblioteca de animação e o código de doze telas que ficam atrás do login. Agora quem chega sem sessão baixa só os 503.288 bytes iniciais, 155.365 com gzip, 34% a menos, em qualquer rota, inclusive no link de uma conta. Cada tela atrás do login tem o próprio chunk, e quando a página carrega com sessão o código da tela da rota começa a baixar assim que o BFF confirma a sessão, enquanto a página espera no indicador de boot por no máximo 2 segundos, então a tela já aparece pronta. A primeira carga de quem tem sessão economiza menos, e quanto depende da tela: 14,9% na lista de contas e 5,8% no extrato de uma conta, que ainda precisa do `d3` e do `motion`. Dentro do console, o código de uma tela começa a baixar quando o ponteiro ou o teclado chega ao link do menu, e um pedido que falha ali, por exemplo sem conexão, é esquecido, então a tela abre normalmente quando a conexão volta. Um job novo do CI reprova quando o JavaScript inicial passa de 530.000 bytes ou de 165.000 com gzip, quando o que uma tela soma passa do próprio limite ou quando uma tela volta para o pacote inicial, tanto no build padrão quanto no que a VPS publica. Depois ele roda a spec do navegador contra esse build de produção e confere que cada visitante baixa exatamente os arquivos que o relatório lista. Uma tela cujo código não chega durante a renderização, por exemplo depois que um deploy o substituiu, mantém o título, leva o foco até ele e oferece recarregar a página em vez de ficar em branco. Como as telas agora chegam depois do boot, a borda também mudou: o Caddy respondia a um chunk apagado com o `index.html` e cache de um ano, o que depois de um rollback quebraria aquela tela de vez, então um arquivo que falta em `/assets/` agora recebe 404 sem cache, e o deploy da VPS mantém os chunks da release anterior para que uma aba aberta antes dele ainda encontre as telas. Só os bytes foram medidos: os tempos de carga e de interação (LCP e INP) não, a aba aberta durante um deploy de verdade foi simulada abortando o pedido, e só o Chrome foi testado.

## 2026-12-15 | ledger | Uma repetição depois de um reinício recebe a resposta original byte a byte, e a chave é gravada junto com o dinheiro que moveu

O Ledger guardava as chaves de `Idempotency-Key` em memória, por isso, depois de um reinício, uma captura, uma liquidação, uma liberação ou um estorno podiam responder 409 em vez da resposta original. Agora toda rota que move dinheiro reserva a chave no Postgres com `INSERT ... ON CONFLICT`, grava cada lançamento na chave dentro da transação do próprio lançamento e guarda a resposta inteira, que volta byte a byte em toda repetição, mesmo que o recurso já tenha mudado. A chave de um processo que morreu responde 409 `idempotency.in_progress` com `Retry-After` até o prazo da reserva vencer, e aí a repetição termina o trabalho uma vez só. Um pedido lento que continua vivo renova a reserva, e um que perdeu a chave responde com a resposta guardada, não com a própria. As chaves ficam 30 dias e depois são varridas, nunca enquanto estão em andamento, e o Accounts passou a dar os mesmos 30 dias às chaves do Mongo com um índice TTL. Testes contra EventStoreDB e Postgres reais reiniciam o serviço depois de cada uma das 14 escritas de dinheiro e param uma captura antes e depois de o lançamento confirmar. A morte do processo é simulada, sem matar um processo de verdade, e com células a chave e o lançamento ficam em bancos diferentes.

Leia o [módulo Razão](area:ledger).

## 2026-12-15 | platform | Os alertas chegam a um webhook já roteados e agrupados, e o log de uma requisição é achado no Loki pelo correlation id

O Alertmanager entrou no perfil de observabilidade com uma rota para o crítico e uma rota padrão, agrupamento por alerta e por job, duas regras de inibição e aviso de resolução, tudo entregue a um receptor de webhook local de teste que registra em qual chamada cada alerta chegou. Testes de integração disparam alertas sintéticos no Alertmanager em execução e conferem no receptor a rota, o agrupamento, a inibição e o aviso de resolução. Todo serviço HTTP passou a registrar uma linha por requisição com o template da rota e o correlation id, e dentro de um container escreve JSON com os escopos de log, por isso o Grafana Alloy leva a saída de todos os containers ao Loki e um teste acha a requisição pelo id, tanto pelo texto quanto pelo campo. O Loki guarda 72 horas em disco local, ninguém é chamado de verdade, e o caminho real da requisição ainda aparece no escopo do JSON.

## 2026-12-15 | identity | Uma rajada de logins recebe um 503 rápido em vez de esgotar o serviço

O Argon2id é trabalho de CPU e de memória, então o `await` não libera thread nenhuma, e uma rajada de logins sem limite rodava todos os hashes ao mesmo tempo. Agora o Identity limita quantos hashes rodam juntos, por padrão o menor entre o número de núcleos e um orçamento de 512 MiB dividido pela memória de um hash, deixa uma fila curta esperar até 2 segundos e responde o resto com 503 `identity.hashing_saturated` e `Retry-After`. Um login recusado não conta tentativa errada, então uma rajada não bloqueia a conta de ninguém. Os testes mostram que 32 chamadas num portão de 2 vagas nunca rodam mais de 2 ao mesmo tempo e que 24 logins simultâneos num portão de 1 vaga recebem 200 ou 503, nunca 500. O limite vale por processo, e nenhum teste mede a latência das outras requisições durante uma rajada.

Leia o [módulo Identidade](area:identity).

## 2026-12-15 | transfers | Cotação de câmbio com três mesas ao mesmo tempo

`GET /fx/quotes` pergunta a três mesas de câmbio simuladas ao mesmo tempo, cada uma com o próprio prazo, e devolve a melhor taxa, o valor convertido em unidade menor e como cada mesa respondeu. Uma mesa travada ou em falha aparece como `timed_out` ou `failed` sem segurar as outras, e quando nenhuma responde a tempo a resposta é 503 `fx.no_quote` com `Retry-After`. Os testes mostram que mesas de 200, 400 e 600 ms respondem juntas em menos de um segundo, enquanto esperá-las uma a uma leva pelo menos 1,2 segundo. As mesas são simulações com uma tabela fixa de taxas, e nenhuma transferência usa a cotação por enquanto.

Leia o [módulo Transferências](area:transfers).

## 2026-12-14 | agent-tools | Um agente pode perguntar por que o razão e o banco discordam, com o payout reconstruído no momento em que aconteceu

A nova ferramenta `explain_divergence` recebe um item da conciliação, ou uma moeda, uma referência do banco e uma data, e responde com o payout reconstruído dos próprios eventos até aquele momento ou revisão, o saldo da conta de liquidação na data, o lançamento de liquidação ou a falta dele, a linha do banco e a causa provável em linguagem simples, como uma taxa do banco ou um webhook de liquidação que nunca chegou. Ela lê por um novo `GET /ops/divergence-evidence` do Ledger, só para a equipe, que nunca abre nem fecha item da fila. A ferramenta limita eventos e janela de tempo, recusa tenant diferente do token, mascara cliente, destino e id da transferência e registra cada chamada na cadeia de auditoria que já existia. Um teste de arquitetura lê o IL compilado e falha se o caminho alcançar qualquer escrita, e ele pegou as duas mutações com que foi testado. A causa é uma hipótese baseada em regras, não uma causa verificada, e os casos com linha do banco foram testados com um banco roteirizado, não com um banco de verdade.

Leia o [módulo AgentTools](area:agent-tools).

## 2026-12-14 | accounts | A chave de idempotência pertence ao tenant e a quem chama, e abrir conta de novo depois de uma queda devolve a mesma conta

A mesma `Idempotency-Key` nomeava uma escrita só por comando, somando todos os tenants, por isso um segundo tenant ou um segundo cliente que escolhesse a mesma chave recebia 422 `idempotency.key_reuse` por uma escrita que nunca fez. Agora a chave vale por tenant e por quem chama, e uma chave gravada antes da mudança continua respondendo ao pedido idêntico que a gravou. A abertura de conta tira o id do tenant, do cliente e da chave, então a repetição depois de uma queda devolve a conta que a primeira tentativa abriu, em vez de uma segunda conta vazia. Um crédito repetido numa instância que já sabia que a conta é quente não entra mais duas vezes, o 409 `idempotency.in_progress` passou a trazer `Retry-After` na resposta e no contrato, e um depósito a prazo cancelado na abertura responde 422 `deposit.cancelled` na repetição, em vez de sucesso. Cada caso ganhou antes um teste que falhava no código antigo. Os testes injetam a queda em vez de matar um processo de verdade, e o escopo foi provado contra um Mongo real numa máquina só, não com duas réplicas.

## 2026-12-14 | accounts | Repetir depois de uma queda entre o evento e a chave não aplica mais a escrita duas vezes

O Accounts grava o evento no EventStoreDB e o resultado da chave no Mongo, e um processo que morria entre os dois deixava a chave reservada. Passados 30 segundos, a mesma chave executava o comando de novo, e por isso um depósito, um saque ou uma compra no cartão sem `reference` entrava duas vezes, o que os testes reproduziram em memória e contra EventStoreDB e Mongo reais antes da correção. Agora toda escrita com chave grava o evento com um id derivado da operação, da conta e da chave, e a conta trata esse id como já aplicado, então a repetição devolve sucesso e o saldo anda uma vez só. A conferência fica dentro da decisão da conta, o que também barra uma primeira tentativa que só estava lenta e grava depois da repetição. O Ledger tinha o mesmo buraco depois de um reinício, porque guarda as chaves em memória, e a autorização de cartão, o payout e o depósito a prazo passaram a tirar o id do tenant e da chave, como a reserva de saldo já fazia. A chave ainda responde 409 `idempotency.in_progress` por até 30 segundos depois de uma queda, abrir conta de novo depois de uma queda ainda cria uma segunda conta vazia, e os testes injetam a falha em vez de matar um processo de verdade.

Leia o [módulo Accounts](area:accounts).

## 2026-12-14 | identity | As senhas passam para Argon2id com pepper rotacionável, e os hashes antigos migram no login

As senhas novas usam Argon2id sobre um HMAC-SHA256 com pepper, num formato que guarda a versão do esquema, os parâmetros e o id da chave do pepper. O PBKDF2-SHA256 de 600 mil iterações usado antes já atendia a recomendação do OWASP, por isso o ganho está no caminho de migração: depois de um login bom, um hash PBKDF2, com parâmetros antigos ou com outra chave de pepper é refeito com a configuração atual, e várias chaves de pepper conferem ao mesmo tempo enquanto só a atual assina os hashes novos. Fora de Development, o Identity não sobe sem o pepper. Os testes cobrem a migração, a subida de parâmetros, o pepper errado, a rotação de chave e 24 hashes malformados, e os testes de tempo do login passam com as mesmas faixas. Enquanto uma conta antiga não entra de novo, uma senha errada nela custa menos que um e-mail desconhecido, e essa diferença não tem teste.

Leia o [módulo Identity](area:identity).

## 2026-12-14 | accounts | Uma rajada de leituras da mesma conta não vira mais uma rajada de leituras no banco

Quando muitas requisições da mesma conta encontram o cache de saldo vazio ao mesmo tempo, cada instância agora lê o MongoDB uma vez só e entrega a mesma resposta a todas, e uma leitura que falha chega a todas as requisições que esperavam sem ficar guardada, de modo que a próxima simplesmente tenta de novo. As entradas do cache agora vivem 5 segundos, 20% para mais ou para menos, por isso contas cacheadas juntas deixam de expirar no mesmo instante. Isso também quer dizer que um saldo cacheado que perdeu uma atualização pode ficar até 6 segundos atrasado, e não mais 5. O cache de alocação de tenants do Ledger funciona do mesmo jeito. Nos testes, 200 falhas simultâneas fizeram exatamente uma leitura. A divisão acontece dentro de cada instância, não entre instâncias, e ainda não foi medida sob carga real. Leituras com `X-Min-Revision` e débitos continuam sem usar o cache.

Leia o [módulo Accounts](area:accounts).

## 2026-12-14 | ledger | Resposta ilegível do banco nunca liquida nem devolve nada

Um timeout depois do envio do payout, um corpo que não é JSON, um status desconhecido, uma transferência que não é a que mandamos e um webhook assinado que não dá para aplicar agora deixam o dinheiro retido, abrem um item na fila de operações e contam na métrica `lab.external.outcome_unknown`. Antes, alguns desses casos estouravam com 500, um redirecionamento era lido como recusa e devolvia o dinheiro, e um extrato vazio podia fechar itens reais da conciliação. Um lançamento que levaria um saldo além de 64 bits é recusado inteiro antes de gravar, o que testes de propriedade com sementes fixas conferem contra aritmética exata, e uma vez contra o Postgres. Um estorno de cartão que chega antes da autorização fica estacionado em vez de ignorado, e Transferências não estorna mais um crédito que Contas ainda está processando com a mesma chave. Os testes usam respostas montadas na mão, não um banco real.

Leia o [módulo Razão](area:ledger).

## 2026-12-14 | accounts | Eventos antigos são reprocessados contra arquivos aprovados no CI

Um corpus gravado de 88 eventos e 29 lançamentos, com transferências que falham e devolvem, capturas e reembolsos de cartão, reservas de saldo que vencem, uma conta quente com shards e varreduras, duas células do razão e uma conta guardada no formato antigo v1 de depósito, agora passa a cada build por todo projetor do Accounts, pelas dobras dos agregados do Accounts e do Ledger e pela cadeia de upcasters. Cada resultado precisa bater com um arquivo aprovado, e qualquer diferença derruba o CI com um diff. Quebrar de propósito o upcaster de depósito ou o projetor de gasto mensal derrubou exatamente o arquivo correspondente. O corpus foi gravado de cenários em memória que rodam os handlers e as sagas reais, não capturado de um event store no ar, e roda sem infraestrutura.

Leia o [módulo Accounts](area:accounts).

## 2026-12-14 | checkout | Consumidores escalam pelo atraso do Kafka no cluster local

No k3s local, o KEDA agora acompanha o atraso dos grupos do antifraude e da nota fiscal e acrescenta réplicas quando eles ficam para trás, até 6, o número de partições de cada tópico, e depois as retira quando a fila esvazia. Numa execução ao vivo com 150.000 pedidos, o antifraude foi de 1 a 6 réplicas em 27 segundos, esvaziou a fila cerca de duas vezes mais rápido com as 6 prontas, voltou a 1 réplica 85 segundos depois de a fila zerar e gravou exatamente uma marcação de fraude por pedido. O CI valida todos os manifestos contra os esquemas do Kubernetes e do KEDA e falha se um teto passar do número de partições. Foi um nó só, dividido com outras cargas, então isso mostra como a escala se comporta, não quanto ela aguenta, e a demo continua com uma réplica de cada consumidor.

Leia o [módulo Checkout](area:checkout).

## 2026-12-13 | accounts | Exporte o extrato em CSV

`POST /accounts/{id}/statement-exports` recebe um intervalo de datas e responde 202 com o id da exportação, e um worker monta o CSV em segundo plano e grava no MinIO. `GET /statement-exports/{id}` avisa quando ficou pronto e entrega uma URL pré-assinada que expira em 5 minutos, e o bucket apaga o arquivo depois de 7 dias. Os valores mantêm as casas exatas da moeda e as células que virariam fórmula na planilha são neutralizadas. Os testes contra EventStoreDB, Mongo e MinIO reais baixam o arquivo pela URL, veem a URL parar de funcionar quando vence e terminam um job que um worker abandonou pela metade antes de um restart. A demo pública ainda não tem armazenamento de objetos, por isso lá a resposta é 503.

Leia o [módulo Contas](area:accounts).

## 2026-12-13 | accounts | A conta quente aceita quase todos os créditos de uma rajada

Agora uma conta de lojista pode ser dividida em sub-saldos, e uma rajada de créditos deixa de disputar um stream só. Cada crédito cai num shard escolhido pela referência ou pela chave de idempotência, e uma varredura leva o dinheiro para a conta num append só, exatamente uma vez, enquanto os repasses continuam gastando só a própria conta e nunca ficam a descoberto. Numa execução local contra um EventStoreDB real, 1000 créditos simultâneos passaram de cerca de 2% aceitos para todos aceitos com 16 shards em três de quatro execuções (985 na quarta, com a máquina sobrecarregada), embora o p95 não tenha melhorado, e um verificador que conciliava a conta enquanto créditos, repetições, repasses e varreduras corriam juntos nunca achou dinheiro criado nem perdido. Ligar a conta quente exige configuração; as contas que já existem não mudam e fazem replay como antes.

Leia o [módulo Contas](area:accounts).

## 2026-12-13 | accounts | Leia o saldo que você acabou de escrever

Mande em `X-Min-Revision`, no saldo ou no extrato, a `version` que a escrita devolveu, e a leitura espera a projeção chegar lá por até um segundo. Se a projeção ficar atrasada por mais tempo, a resposta é 409 `projection.behind` com `Retry-After`, em vez de um saldo velho. Os testes contra EventStoreDB e Mongo reais injetam atraso na projeção e veem o saldo novo voltar, e veem um 409 limpo quando a projeção está parada.

Leia o [módulo Contas](area:accounts).

## 2026-12-13 | accounts | Busque de novo os eventos do seu tenant

`GET /v1/events?after=<cursor>&limit=<n>` percorre todos os eventos do seu tenant, do mais antigo para o mais novo, para o integrador recuperar entregas que perdeu. Cada item é o mesmo envelope que o Accounts publica no Kafka, com um `eventId` estável para descartar repetidos e um cursor que o token de outro tenant não consegue usar. Os testes contra EventStoreDB e Mongo reais percorrem o feed enquanto depósitos continuam chegando em dois tenants, e cada evento volta uma vez, na ordem em que foi escrito, e só para o próprio tenant.

Leia o [módulo Contas](area:accounts).

## 2026-12-13 | ledger | Captura e estorno de cartão não movem mais dinheiro os dois

Capturar e estornar o mesmo pagamento de cartão ao mesmo tempo postava os dois lançamentos quando o cliente tinha uma segunda autorização na mesma conta de reserva, e o dinheiro dessa outra autorização ia parar na carteira. Agora os dois passos lançam numa referência de fechamento só, por isso o livro aceita o primeiro e recusa o segundo com 409 `card.already_closed`. Em 300 corridas em memória e 300 contra EventStoreDB e Postgres reais, o código antigo vazou em 5 e em 300 delas, e o novo em nenhuma. Os eventos do cartão não mudaram, então os pagamentos que já existem fazem replay como antes.

Leia o [módulo Razão](area:ledger).

## 2026-12-13 | ledger | Reservas de fundos que expiram sozinhas

Uma reserva separa dinheiro da carteira até um prazo e pode ser capturada toda ou em parte antes dele, ou liberada. Depois do prazo um worker devolve o dinheiro a partir de uma agenda guardada no Postgres, então a expiração sobrevive a um reinício e é dividida entre as réplicas. Captura e expiração correndo sobre a mesma reserva têm exatamente um vencedor. Isso roda nos testes contra EventStoreDB e Postgres reais; não está implantado na demo.

Leia o [módulo Razão](area:ledger).

## 2026-12-13 | ledger | Uma célula própria para um tenant grande

Agora os lançamentos do razão podem ser divididos em células, cada uma um banco ou schema Postgres próprio, com pool e bulkhead de escrita próprios. Assim, se uma célula trava, os tenants das outras continuam escrevendo. Um tenant só muda de célula depois que os dois lados dão o mesmo checksum e balancete zero, e qualquer diferença aborta a mudança e o deixa onde estava. Isso roda nos testes contra um Postgres real, enquanto a demo mantém uma célula só.

Leia o [módulo Razão](area:ledger).

## 2026-12-13 | platform | O desenho para Azure compila no CI

A cada push, o CI compila o arquivo Bicep e roda o linter tratando todas as regras como erro, menos a idade da versão de API. Logo a primeira compilação achou um erro que teria barrado qualquer implantação. O desenho continua sem implantação, já que sem uma assinatura do Azure não há what-if.

Leia o [escopo e os limites](step:9).

## 2026-12-13 | fakebank | Um provedor de banco por tenant

Cada tenant pode ir para o próprio banco, com cliente, timeout, retry, disjuntor e bulkhead próprios, e um tenant sem rota é recusado antes de reter qualquer dinheiro. Um segundo protocolo, com o seu adaptador, prova que plugar um banco novo é só configuração mais um adaptador. Isso roda nos testes, mas a demo mantém um banco só.

Leia o [módulo FakeBank](area:fakebank).

## 2026-12-11 | platform | Demo ao vivo e documentação no ar

O console, os serviços e esta documentação rodam num único servidor. A demo usa dados sintéticos e é zerada de tempos em tempos.

:::note Dados de demonstração
As contas e os movimentos da demo são gerados, ou seja, nada ali é dinheiro real nem cliente real.
:::

Leia o [escopo e os limites](step:9).

## 2026-12-11 | bff | As sessões do console passam para o BFF

O navegador não guarda mais token nenhum. Os tokens ficam cifrados no servidor e o navegador recebe um cookie opaco, e as requisições que alteram estado passam a exigir um cabeçalho CSRF e a checagem de origem.

Leia o [módulo BFF](area:bff).

## 2026-12-11 | identity | Confirmação de e-mail

O cadastro agora exige confirmação de e-mail. Entraram os endpoints de confirmar e de reenviar, a entrega em fila e as telas do console, e o token viaja no fragmento da URL.

Leia o [módulo Identidade](area:identity).

## 2026-12-10 | platform | Entrega e operação

Os alertas de queima do SLO chegam ao Alertmanager, e a pilha roda num Kubernetes local (k3s) com segurança restrita de pods e políticas de rede.

:::note Não implantado
Um desenho para Azure foi escrito, mas nunca foi compilado nem implantado.
:::

Leia o [passo de confiabilidade](step:6).

## 2026-12-10 | agent-tools | Regras e ferramentas somente leitura para agentes de IA

Entraram o `AGENTS.md`, as regras de revisão e uma varredura de segredos, além de um servidor MCP somente leitura com tokens de escopo e um registro de auditoria encadeado por hash.

Leia o [módulo AgentTools](area:agent-tools).

## 2026-12-10 | ledger | Simulação da rede de cartão

A simulação cobre autorização, compensação, liquidação e estorno, incluindo captura acima do autorizado e compensações estacionadas, tudo conferido contra o razão.

Leia o [módulo Razão](area:ledger).

## 2026-12-10 | fakebank | FakeBank com caos de semente fixa

Chegou um banco simulado com falhas de semente fixa, webhooks assinados, saques, retry com recuo e disjuntor.

Leia o [módulo FakeBank](area:fakebank).

## 2026-12-10 | ledger | Razão em partidas dobradas no Postgres

O razão chegou com lançamentos balanceados, depósitos a prazo, pagamentos de cartão como máquinas de estado e conciliação contra os extratos do banco.

Leia o [caminho do dinheiro](step:3).

## 2026-12-10 | identity | Multi-tenancy de ponta a ponta

O tenant agora vai do token até a conta do razão, e o Keycloak passa a ser aceito ao lado do emissor do próprio lab.

Leia o [passo de tenants e porta do banco](step:5).

## 2026-12-09 | accounts | As primeiras fases

As primeiras fases trouxeram contas como streams de eventos, transferências orquestradas, checkout por coreografia e o outbox e o inbox entre serviços.

Leia o [sistema num relance](step:2).

## planned | platform | Adaptadores de provedores contra os sandboxes

Os adaptadores de open banking e de pagamento foram feitos contra contratos documentados, mas rodá-los contra sandboxes exige chaves que ainda não foram configuradas.

## planned | agent-tools | Revogação e limite de taxa para agentes

Os tokens de agente duram no máximo 60 minutos e não podem ser revogados antes disso, e também não há limite de taxa para agentes. Nenhum dos dois trabalhos começou.

## planned | platform | Carga em mais de um nó

A única execução de carga local usou um nó de cada serviço, então a capacidade em vários nós ainda não foi medida.
