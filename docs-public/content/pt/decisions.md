---
title: Decisões
lead: Treze trade-offs que moldam o sistema, cada um com o contexto, a escolha e o que ela custa.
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
---
Cada decisão é curta de propósito. As páginas ligadas trazem o detalhe e os testes que a verificam.

## Event Sourcing nas contas {#event-sourcing}

**Contexto.** O saldo de uma conta é dinheiro. Precisamos saber por que ele mudou, não só quanto vale agora.

**Decisão.** Guardar cada mudança como evento num stream do EventStoreDB. O saldo é uma dobra sobre os eventos. As leituras vêm de projeções separadas no MongoDB.

**Custo.** As projeções ficam atrás do stream, então a conciliação conta uma conta atrasada como atrasada, nunca como divergência. Os esquemas de evento precisam evoluir com leitores tolerantes e upcasting.

## Um coordenador central para transferências {#orchestration}

**Contexto.** Uma transferência toca duas contas e precisa ser corrigida quando o segundo passo falha.

**Decisão.** Uma saga orquestrada guarda o estado no Postgres, com compensação para o débito. O Checkout, que tem mais serviços e um pivô de pagamento, é feito por coreografia para que os dois estilos possam ser comparados.

**Custo.** O coordenador conhece os passos e o protocolo do outro lado. A coreografia é mais difícil de depurar, porque um pedido atravessa seis bancos e seis tópicos.

## Outbox em vez de escrita dupla {#outbox}

**Contexto.** Gravar no banco e publicar no Kafka são duas escritas. Uma queda entre elas perde ou inventa um evento.

**Decisão.** Gravar a linha e uma linha de outbox na mesma transação do Postgres. Um relay publica pelo menos uma vez. O consumidor deduplica pela caixa de entrada, com o id da mensagem como chave.

**Custo.** A entrega é pelo menos uma vez, então todo consumidor precisa ser idempotente, e o relay soma um pouco de latência.

## Idempotência em todas as bordas {#idempotency}

**Contexto.** A rede dá timeout, e clientes repetem operações de dinheiro.

**Decisão.** Um cabeçalho `Idempotency-Key` na borda, uma `reference` dentro do agregado e um id de evento no consumidor. Uma chamada repetida devolve o primeiro resultado.

**Custo.** As chaves precisam ser guardadas e expirar. O Ledger guarda as suas em memória, então um reinício perde a marca de repetição, embora a referência continue protegendo o dinheiro.

## Uma porta para o banco {#bank-port}

**Contexto.** Não há banco real para testar, e um banco pode dar timeout, responder duas vezes ou avisar fora de ordem.

**Decisão.** O dinheiro sai por `IBankingProvider`. O adaptador fala com o FakeBank, que pode falhar de propósito. A nossa referência é a chave de idempotência no provedor.

**Custo.** O simulador inventa prazos de liquidação e formatos de arquivo. O adaptador é escolhido por tenant pela configuração, e um tenant sem rota falha fechado. Isso roda nos testes; a demo continua com um banco só.

## Dado de outro tenant responde 404 {#tenant-404}

**Contexto.** Vários bancos parceiros dividem uma única plataforma.

**Decisão.** O tenant vem do token e é levado a todo comando, evento, linha do modelo de leitura e conta do razão. Dado de outro tenant responde 404, igual ao de um dado que não existe.

**Custo.** O isolamento é no nível da aplicação e do modelo de leitura. Não há um stream por tenant, então não é isolamento físico.

## Alertas de queima de SLO, não contagem de erros {#slo}

**Contexto.** Acionar alguém a cada requisição com falha acorda as pessoas por ruído.

**Decisão.** Meta de 99,5% de disponibilidade e 95% abaixo de 500 ms em 30 dias. Os alertas comparam uma janela longa e uma curta pela velocidade de queima, e os alertas mais lentos ficam suprimidos quando um mais rápido dispara.

**Custo.** Os limites vêm de prática publicada e foram testados com séries sintéticas, não ajustados com tráfego real.

## Um gateway para o navegador não guardar token {#bff}

**Contexto.** Um token no armazenamento do navegador pode ser lido por qualquer script da página.

**Decisão.** Um BFF na origem do console guarda os tokens cifrados no servidor. O navegador tem um cookie opaco `HttpOnly`, e requisições que alteram estado exigem um cabeçalho próprio e uma origem permitida.

**Custo.** Um salto a mais, e um armazenamento de sessões que precisa estar disponível: se cair, o BFF falha fechado. Ele não impede um script que roda enquanto a página está aberta.

## Ferramentas somente leitura para agentes {#agent-tools}

**Contexto.** Um agente de IA pode ajudar a operar a plataforma, e não pode conseguir mover dinheiro.

**Decisão.** Um servidor MCP com quatro ferramentas `get_`, tokens com escopo de no máximo 60 minutos, o tenant vindo do token e um registro de auditoria encadeado por hash.

**Custo.** A cadeia detecta edições, mas não as impede. Os tokens não podem ser revogados antes de expirar, e não há limite de taxa para agentes.

## Um tipo de dinheiro, convertido nas bordas {#money}

**Contexto.** Accounts guardava valores em `decimal` de unidade maior e o Ledger em `long` de unidade menor. Nada conferia o expoente da moeda, então uma fração de centavo era gravada e uma transferência levava 10 reais para uma conta em ienes como 10 ienes.

**Decisão.** Um tipo `Money` no shared kernel: unidade menor, moeda ISO 4217 com o seu expoente, aritmética verificada e um rateio que nunca perde centavo. Comandos, lançamentos do razão e o débito da transferência convertem para ele. Os eventos gravados mantêm o formato, então nenhum upcaster é necessário.

**Custo.** Accounts ainda fala `decimal` na API, nos eventos e nas projeções. Passar isso para unidade menor exige novas versões dos eventos e um campo versionado na API.

## Uma cota por tenant que falha aberta {#tenant-quota}

**Contexto.** O limite por chamador vive em cada processo, então N réplicas deixam passar N vezes o limite, e muitos chamadores de um tenant ainda podem tomar todas as vagas de escrita dos outros.

**Decisão.** Uma cota de escrita por tenant no Redis, um balde de fichas por tenant atualizado por um único script Lua, com o limite no catálogo de tenants. Quando o Redis não responde, as escritas de dinheiro seguem: a cota protege a justiça e a capacidade, enquanto a idempotência, a revisão esperada e o razão que soma zero protegem o dinheiro, e nenhum deles precisa do Redis.

**Custo.** Durante uma queda do Redis, um tenant pode passar da cota, limitado só pelos limites por chamador e pelas vagas de escrita de cada réplica. Um serviço que prefira um 503 pode ser configurado para falhar fechado.

## Uma célula para o tenant grande, movido só quando o dinheiro bate {#ledger-cells}

**Contexto.** O isolamento lógico deixa todos os tenants no mesmo Postgres. Um tenant grande que trava uma tabela ou enche o pool atrasa todos os outros, e uma cota não segura uma consulta lenta.

**Decisão.** Os lançamentos do razão moram em células: cada célula é um banco ou schema Postgres próprio, com pool e bulkhead de escrita próprios, e o catálogo de tenants diz em que célula cada tenant está. O domínio só vê a porta do armazenamento de lançamentos; um roteador escolhe a célula a cada chamada. Um tenant muda de célula por uma ferramenta que congela as escritas dele (503 com Retry-After), copia os lançamentos com os mesmos ids e só vira a alocação quando as duas células dão o mesmo checksum e balancete zero. Qualquer outra coisa aborta e deixa o tenant onde estava.

**Custo.** O tenant não escreve enquanto é copiado, então a mudança pede um momento calmo. Só os lançamentos são separados: os streams dos agregados, a fila de operações e o diretório de alocações continuam compartilhados. A demo roda com uma célula só.

## Uma referência de fechamento decide a reserva {#fund-holds}

Uma reserva precisa terminar uma vez só: capturada antes do prazo, liberada, ou expirada depois dele. A expiração não pode depender de um timer num processo, que some num reinício e roda duas vezes com duas réplicas, e o razão posta o lançamento antes de gravar o evento, então dois fechamentos diferentes poderiam lançar dinheiro antes de um perder no stream.

Por isso as reservas moram no razão, onde o saldo da carteira já é o saldo disponível. A hora de vencimento é uma linha no Postgres gravada antes de qualquer dinheiro se mover, e um worker em cada réplica toma as linhas vencidas com `FOR UPDATE SKIP LOCKED` e um arrendamento. Capturar, liberar e expirar lançam na mesma referência de fechamento, então a referência única do livro escolhe exatamente um vencedor e a revisão esperada do stream resolve o evento.

O preço é que a expiração atrasa até um intervalo de leitura, e uma réplica com o relógio atrasado pode aceitar uma captura com esse atraso. A agenda é mais uma tabela para manter, e o worker precisa reconstruir uma reserva, ou gravar uma captura, a partir do livro depois de uma queda no meio.
