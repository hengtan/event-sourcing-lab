---
title: Contas
lead: Contas de clientes guardadas como streams de eventos, em que o saldo é a soma dos eventos.
sources:
  - docs/en/ARCHITECTURE.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/CACHE-QUENTE.md
  - docs/en/CACHE-STAMPEDE.md
  - docs/en/STATEMENT-EXPORT.md
  - docs/en/STATEMENT-SEARCH.md
  - docs/en/TENANT-ANALYTICS.md
  - docs/en/KYC-UPLOAD.md
  - docs/CONTA-QUENTE.md
  - docs/en/HOT-ACCOUNT.md
  - docs-site/openapi-examples/accounts.json
  - src/Services/Accounts
  - docs/GATEWAY.md
  - docs/en/LEADER-ELECTION.md
---
## Fundamentos

Uma conta é um agregado guardado como stream no EventStoreDB. O agregado decide, e o append só dá certo se o stream ainda estiver na revisão que o agregado leu. Se duas escritas disputam a mesma conta, a que chega depois recebe um conflito e tenta de novo.

As leituras nunca tocam o stream: uma subscription monta um modelo de leitura no MongoDB, com um cache quente na frente. Quando muitas requisições da mesma conta encontram esse cache vazio ao mesmo tempo, cada instância lê o MongoDB uma vez só e divide a resposta, e cada entrada vive 5 segundos, 20% para mais ou para menos, para que entradas gravadas juntas não expirem no mesmo instante. Toda escrita devolve a `version` a que o stream chegou, e, se você mandar esse número em `X-Min-Revision` ao ler o saldo ou o extrato, a leitura espera a projeção por até um segundo. Se ela não chegar, a resposta é 409 `projection.behind` com `Retry-After`, nunca um dado velho.

Uma conta de lojista que recebe centenas de créditos ao mesmo tempo pode virar quente. Os créditos dela passam a cair em um de K streams de sub-saldo, escolhido pelo hash da `reference` ou da `Idempotency-Key`, de modo que uma repetição sempre chega ao mesmo shard, e uma varredura leva esse dinheiro para o stream da própria conta num append só, com efeito exatamente uma vez. O débito continua gastando só o stream da conta, que varre antes quando falta saldo, por isso ela nunca fica a descoberto. O saldo que você lê é o da conta mais o que os shards têm e ainda não foi varrido. Nenhuma conta é quente se a operação não a listar em `HotAccounts:Accounts`, e, depois de ligada, a marca fica no stream.

A moeda da conta precisa ser a do tenant e um código ISO 4217 suportado, e todo valor precisa ser exato nessa moeda. Fração de centavo, ou casa decimal em ienes, é recusada antes de qualquer evento ser gravado.

## Guia de implementação

Para começar, abra uma conta e faça um depósito. As escritas exigem o cabeçalho `Idempotency-Key`, e toda chamada que altera estado pelo gateway exige `X-Lab-Csrf: 1`. Repetir um depósito, um saque, uma compra no cartão ou uma perna de transferência com a mesma chave aplica o efeito uma vez, com ou sem `reference`, mesmo quando a réplica que recebeu a primeira tentativa morreu depois de gravar o evento. Nesse caso, a chave responde 409 `idempotency.in_progress` até a reserva de 30 segundos vencer, e o cabeçalho `Retry-After` diz quanto falta, então repita com a mesma chave depois disso. A abertura de conta segue a mesma regra: o id vem do seu tenant, do cliente e da chave, por isso a repetição devolve a conta que a primeira tentativa abriu. A chave pertence ao seu tenant e a quem a enviou, ou seja, outro tenant ou outro cliente que use a mesma chave nunca recebe o seu resultado nem bloqueia a sua escrita.

@example accounts openAccount

@example accounts deposit

@operations

## Eventos

O stream guarda `AccountOpened`, `MoneyDeposited`, `MoneyWithdrawn`, `MoneyTransferred` e `CardPurchaseAuthorized`, mais `HotAccountEnabled` e `ShardSwept` numa conta quente, cujos streams de shard guardam `AccountShardOpened` e `AccountShardCredited`. O `AccountOpened` leva o tenant, e os eventos antigos sem esse campo continuam legíveis, por isso não foi preciso mudar a versão.

Todo evento que move dinheiro guarda o valor como um número inteiro na unidade menor da moeda (`amountMinor`), junto com a `currency`, de modo que 10,50 BRL fica gravado como `1050`. Os eventos gravados antes dessa mudança têm valor decimal e não têm moeda, e continuam no store exatamente como estão: a cada leitura, um upcaster busca a moeda no evento de abertura do stream e converte o valor sem arredondar. Se um valor gravado tiver mais casas do que a moeda permite, a leitura para com erro em vez de arredondar. A API e os eventos de integração continuam mostrando valores em unidade maior, então nada muda para quem integra.

As projeções consomem o stream para montar o modelo de leitura e o diário da conta, e os dois podem ser apagados e reconstruídos por replay.

Quem integra com um tenant tem `GET /v1/events`, que percorre todos os eventos do tenant do mais antigo para o mais novo, para recuperar entregas perdidas. Cada item é o envelope que o Accounts publica no Kafka mais um cursor; mande o `next` de volta em `after` e descarte repetidos pelo `eventId`, já que a entrega é pelo menos uma vez. Só um token de serviço preso ao tenant, ou alguém da equipe dele, consegue ler.

Para ter o extrato em arquivo, mande `POST /accounts/{id}/statement-exports` com `Idempotency-Key`, o intervalo em `from` e `to` e `format: csv`. A resposta é um 202 na hora, e um worker monta o CSV em segundo plano e grava num bucket compatível com S3. Consulte `GET /statement-exports/{exportId}` até aparecer `ready` e baixe pelo `downloadUrl`, uma URL pré-assinada que vale 5 minutos; leia o job de novo sempre que precisar de outra. Os valores saem com exatamente as casas da moeda, toda célula de texto que uma planilha leria como fórmula começa com apóstrofo, e o bucket apaga o arquivo depois de 7 dias.

Para enviar um documento de KYC, mande `POST /kyc-documents` com `Idempotency-Key`, o `holderId`, o `kind`, o nome do arquivo, o tipo de conteúdo e o `sizeBytes` exato. A resposta é um 201 com uma URL pré-assinada de `PUT` para cada parte de 5 MiB, com o tamanho da parte assinado na URL para que o bucket recuse um corpo de outro tamanho, e você manda cada parte direto para um bucket compatível com S3, de modo que os bytes não passam pelo serviço e as credenciais dele nunca chegam até você. Se a conexão cair, `GET /kyc-documents/{id}/upload` lista as partes que o bucket já tem e assina URLs novas só para as que faltam. Quando não faltar nada, `POST /kyc-documents/{id}/complete` junta as partes e responde 202, e um worker leva o documento por `pending` e `scanning` até `verified` ou `rejected`. Só o documento verificado traz `downloadUrl`, que vale 60 segundos, e o arquivo de um documento recusado é apagado do bucket. A verificação deste laboratório é um substituto que confere os bytes iniciais contra o tipo e marca a assinatura de teste EICAR, ou seja, ela prova a máquina de estados e as novas tentativas que falham fechadas, não a detecção de malware de verdade.

Para achar uma linha, mande `GET /accounts/{id}/statement/search?q=...`. A busca usa o full text do Postgres no idioma do seu tenant, por isso `farmacias` acha "farmácia" num tenant em português e `run` acha "running" num tenant em inglês, e a palavra no estabelecimento pesa mais que a mesma palavra na referência. Pagine com `limit` (até 50) e `offset` (até 1000) e siga o `nextOffset` até ele vir nulo. Quando nenhuma palavra casa, uma busca por trigramas ainda acha o estabelecimento digitado com erro, e o `match` volta como `fuzzy`. O índice é uma projeção própria, alimentada pelos mesmos eventos do extrato, então dá para reconstruí-lo por replay, e, como o extrato, ele tem consistência eventual. Para sugerir estabelecimentos enquanto o cliente digita, mande `GET /accounts/{id}/statement/merchants?prefix=...`: os nomes que começam com o prefixo vêm primeiro, os mais usados no topo, e a partir de 3 caracteres a busca por trigramas completa a lista, por isso um erro de digitação ainda acha o estabelecimento. As sugestões cobrem todo o histórico da conta, inclusive as linhas indexadas antes de a rota existir.

Quem administra o tenant tem `GET /tenant-admin/analytics`, que devolve, por semana ISO, quantos movimentos de cada tipo houve e quanto somaram em unidades mínimas da moeda, ao lado da mesma semana um ano antes e da diferença entre as duas. A semana vai de segunda a domingo no relógio do próprio banco, no fuso que o catálogo de tenants define e que a resposta informa em `timeZone`, e por isso uma movimentação de domingo à noite em São Paulo fica naquela semana. Os valores voltam como strings com um inteiro, para que um cliente em JavaScript nunca arredonde um total acima de 2^53. O tenant vem sempre do token, e só quem tem o papel de admin consegue ler; um token de cliente recebe 403. Cada moeda é uma série separada, escolhida em `currency`, e o padrão são as últimas 12 semanas, com no máximo 53. Os números vêm de uma projeção própria no Postgres, alimentada pelos eventos das contas e dos shards e reconstruível por replay, então têm a mesma consistência eventual do extrato, e `lastMovementAt` diz até onde ela chegou.

## Erros e solução de problemas

As recusas de negócio usam códigos estáveis: `account.not_found`, `account.forbidden`, `account.insufficient_funds`, `account.invalid_amount`, `account.currency_not_allowed`, `account.invalid_currency`, `account.currency_mismatch` (uma transferência entre duas moedas) e `account.same_account`. Tentar abrir conta com token de tenant desconhecido ou desligado devolve 403 `tenant.unknown` ou `tenant.disabled`. Já as conferências de valor, que o razão também usa, respondem `money.too_many_decimals` e `money.out_of_range`. No feed de eventos, token de cliente recebe 403 `events.forbidden`, e um cursor malformado, ou emitido para outro tenant, recebe 400 `events.invalid_cursor`. Uma exportação de extrato com mais de 10.000 linhas recebe 422 `export.too_many_rows`, qualquer formato que não seja `csv` recebe 400 `export.unsupported_format`, e a mesma `Idempotency-Key` com outro intervalo recebe 409 `export.idempotency_key_reused`. Onde não há armazenamento de objetos, como na demo pública, as duas rotas de exportação respondem 503 `export.unavailable`. A busca responde 400 `search.invalid_query`, `search.invalid_limit` ou `search.invalid_offset` para entradas fora da faixa, e 503 `search.unavailable` onde não há banco de busca configurado. As sugestões de estabelecimento respondem 400 `search.invalid_prefix` ou `search.invalid_limit`, e 503 `search.suggest_timeout` quando a consulta passa do orçamento de tempo no banco, o que é diferente de não achar nada. A demo pública roda a busca no mesmo Postgres das transferências. O analytics responde 400 `analytics.invalid_currency`, `analytics.invalid_range` ou `analytics.range_too_long`. Um upload de KYC acima de 20 MiB recebe 400 `kyc.too_large`, um tipo que não seja PDF, JPEG ou PNG recebe 400 `kyc.unsupported_content_type`, um cliente acima de 10 documentos ou 100 MiB recebe 422 `kyc.quota_exceeded`, completar com uma parte faltando recebe 409 `kyc.upload_incomplete`, e um upload deixado aberto por 24 horas é abortado e vira `expired`. Onde não há armazenamento de objetos, como na demo pública, as rotas de KYC respondem 503 `kyc.unavailable`.

Uma conta de outro tenant devolve `account.not_found`, igual a uma conta que não existe. A exportação, a busca e os documentos de KYC vão um passo além: a conta de outro cliente, a exportação de outra pessoa e o documento de outra pessoa também respondem 404, então um id adivinhado não confirma nada. Todo 429 traz `Retry-After`, e o título diz a causa: `rate_limited` quando o próprio chamador passou do limite e `tenant_quota_exceeded` quando o tenant inteiro gastou a cota de escrita compartilhada. Um 503 `service_saturated` quer dizer que todas as vagas de escrita ficaram ocupadas por um segundo. Na pilha local, o limite por chamador mora no Redis e vale para todas as réplicas; com o Redis fora do ar, a criação de exportação de extrato responde 503 `rate_limit_unavailable` sem fazer nada, e as outras rotas voltam para o limite da réplica.

## Escopo e limites

O isolamento entre tenants fica na aplicação e no modelo de leitura, já que não existe um stream por tenant. Numa conta quente, o extrato, o diário e o stream ao vivo mostram cada varredura, e não cada crédito, e não existe endpoint para ligar a conta. Quando uma projeção ainda não alcançou o stream, a conciliação a marca como atrasada, e não como erro.

Toda réplica responde em `/health/ready`, que vira 503 assim que o desligamento começa, e drena antes de parar: continua atendendo durante `Shutdown:DrainSeconds` e depois encerra os streams de eventos abertos com um `end` cujo motivo é `draining`, para o cliente reconectar com `Last-Event-ID`. Cada réplica também informa quantos streams de eventos mantém abertos, por tenant, em `lab.sse.open_streams`, e quanto um evento ao vivo leva até sair no fio, em `lab.sse.delivery_latency`. Na pilha local, uma segunda réplica pode rodar atrás do gateway YARP com `Projections:Run=false`, para que as projeções rodem numa réplica só. Com `Leadership:ConnectionString` apontando para um Postgres, as réplicas elegem um líder por lease para as projeções, a varredura de contas quentes e o worker de exportação, e cada escrita de checkpoint leva um fencing token que só cresce, de modo que um líder antigo que acorda depois de uma pausa tem a escrita recusada. Os testes provam a troca de líder e a recusa com dois candidatos num mesmo processo; a pilha local e a demo pública ainda não ligam a eleição, e a demo roda uma réplica.
