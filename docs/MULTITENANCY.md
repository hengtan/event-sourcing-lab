# Multi-tenancy e Keycloak

Aqui você vê como cada banco parceiro vira um tenant isolado: o tenant viaja do token até a projeção, e cruzar essa fronteira nunca revela que o dado do outro existe. A página também mostra como o razão de um tenant grande vai para um banco próprio e como o Keycloak entra como emissor de token.

## O que é um tenant aqui

| Tenant | Moeda | Fuso | Idioma |
|---|---|---|---|
| `default` | BRL | America/Sao_Paulo | pt-BR |
| `uk` | GBP | Europe/London | en-GB |
| `us` | USD | America/New_York | en-US |
| `br` | BRL | America/Sao_Paulo | pt-BR |

A configuração é hierárquica, da plataforma para o tenant e do tenant para o produto (`TenantCatalog`, projeto `Lab.Tenancy`), e é dela que saem moeda, fuso, idioma, limite por operação e exigência de KYC.

O fuso é um id IANA, como `America/Sao_Paulo`, e o catálogo o resolve assim que carrega. Se um tenant aponta para um fuso que o host não conhece, o serviço nem sobe, porque é melhor falhar na partida do que agrupar os números do banco no calendário errado depois. `TenantCatalog.TimeZoneOf(tenant)` devolve o fuso resolvido e, para um tenant desconhecido, cai no fuso da plataforma, do mesmo jeito que a moeda. Hoje quem usa o fuso é o analytics do tenant, que corta as semanas no relógio do banco ([ANALYTICS-DO-TENANT.md](ANALYTICS-DO-TENANT.md)).

O catálogo também diz se o tenant está ligado e em que moedas ele pode lançar:

- `Disabled: true` desliga o tenant. Os dados continuam lá, mas quem honra o catálogo recusa tudo o que vem dele.
- `AllowedCurrencies` é a lista de moedas em que o tenant pode lançar, e sem lista não há restrição de moeda. Na demo, `uk` lança só em GBP, `us` só em USD e `br` só em BRL, enquanto `default` não tem lista.
- `TenantCatalog.Admit(tenant, moeda)` é a porta única e falha fechada: tenant desconhecido recebe 403 `tenant.unknown`, tenant desligado recebe 403 `tenant.disabled` e moeda fora da lista recebe 422 `tenant.currency_not_allowed`. A resposta é sempre `application/problem+json`, com o código no `title`.

O campo é novo, em vez de reaproveitar `Currency`, porque os dois dizem coisas diferentes. `Currency` é a moeda de casa do banco, usada para exibir valores e abrir conta, enquanto a lista é a licença de lançamento. Separando as duas, dá para configurar um banco com carteira em mais de uma moeda sem mudar o significado de `Currency`, e um tenant sem lista continua funcionando como antes.

## Por onde o tenant passa

1. **Token:** o claim `tenant`. O Keycloak o emite a partir de um atributo do usuário, e o emissor interno o grava no JWT.
2. **Comando e evento:** `AccountOpened` carrega `TenantId`. Eventos antigos sem o campo continuam legíveis (leitor tolerante), por isso não houve bump de versão.
3. **Read model:** `AccountView.TenantId`, filtrado em toda consulta.
4. **Chamadas entre serviços:** o `ServiceTokenHandler` usa o tenant do contexto (`TenantContext`, AsyncLocal), de modo que um passo de saga do tenant `uk` não alcança uma conta do `us`.

## Regras de acesso

- A conta de outro tenant devolve um **404 idêntico ao de conta inexistente**, com o mesmo código `aggregate.not_found`, ou seja, adivinhar um id não confirma nada.
- Dentro do tenant, o cliente só age sobre a própria conta (403 `account.forbidden`), enquanto operador e administrador veem o tenant inteiro. O serviço de plataforma não tem claim de tenant.
- A moeda da conta precisa ser a do tenant (422 `account.currency_not_allowed`).
- A `Idempotency-Key` vale por tenant e por quem chama. Dois tenants, ou dois clientes do mesmo tenant, que escolham a mesma chave fazem duas escritas independentes: nenhum recebe o resultado guardado do outro nem o 422 `idempotency.key_reuse` por causa dele ([GATEWAY.md](GATEWAY.md#chaves-por-tenant-e-por-quem-chama)).
- `GET /tenants/{id}/settings` é só para a equipe (401 sem token, 403 para cliente). Um operador lê apenas o próprio tenant, e pedir outro responde 404 `tenant.not_found`, igual a um tenant que não existe. Já um administrador de plataforma, sem claim de tenant, lê qualquer um.

## Transferências: a chave não cruza tenant nem cliente

Até esta correção, o id da saga de transferência era a própria `Idempotency-Key`, sem escopo nenhum. Por isso um `POST /transfers` que repetia a chave de outro tenant, ou de outro cliente do mesmo tenant, recebia de volta a saga existente, com contas, valor e status, e ainda travava a chave do dono, já que a transferência dele nunca chegava a começar. O `GET /transfers/{id}` e o stream checavam só o tenant, então qualquer cliente do tenant lia a transferência de outro se soubesse o id. O teste `TransferKeyScopeTests` foi escrito antes da correção e falhava nos dois cenários, porque o segundo chamador recebia o mesmo `transferId` do primeiro.

Agora o id sai de `DerivedId.For("transfer", "<tenant>/<quem chama>", chave)`, o mesmo desenho da abertura de conta no Accounts. Ou seja:

- O retry de quem mandou a chave cai no mesmo id e devolve a mesma transferência e o mesmo comprovante, inclusive pela sala de espera, cujo bilhete fica preso ao id derivado.
- Outro tenant, ou outro cliente do mesmo tenant, com a mesma chave chega a outro id e ganha uma transferência independente, com código de comprovante próprio.
- O id deixou de ser igual à chave, então quem chama lê o `transferId` da resposta (e o header `Location`), nunca da chave. O console, o `scripts/seed-demo.py` e o `scripts/smoke-public.py` já liam da resposta; o `scripts/demo.sh`, o teste de carga e um teste de ponta a ponta do console foram ajustados.
- `GET /transfers/{id}` e `GET /transfers/{id}/stream` mostram a transferência só para quem a iniciou, para um serviço do mesmo tenant e para um serviço de plataforma. Qualquer outro recebe o mesmo `404 transfer.not_found` de um id que não existe. O dono fica gravado no contexto da saga (`TransferContext.Owner`), e `GET /receipts/{code}` também confere esse dono.

### Sagas gravadas antes da correção

Não há migração de dados. As sagas antigas continuam com o id igual à chave e sem o campo de dono, e o serviço lida com elas na leitura:

- O dono de uma saga antiga é o que está no comprovante dela (`transfer_receipts`). O retry desse dono com a mesma chave encontra a saga antiga e a devolve, então uma repetição que atravesse a implantação não abre uma segunda transferência. Qualquer outro chamador com a mesma chave ganha uma transferência nova, sob o id derivado.
- Uma saga antiga sem comprovante, ou seja, anterior aos códigos de comprovante, não tem dono conhecido. Ela fica visível só para serviços do tenant e da plataforma, e um retry da chave dela abre uma transferência nova.

## Razão e catálogo

O `Lab.Ledger` admite o tenant em duas camadas:

1. **Toda rota do razão** (carteira, extrato, depósito a prazo, cartão, pagamento ao banco, operações e balancete) passa por um filtro que admite o tenant do token antes de rodar. Um token de tenant desconhecido ou desligado recebe 403, na leitura e na escrita.
2. **Todo comando que abre movimento de dinheiro** (`FundWalletCommand`, `OpenDepositCommand`, `AuthorizeCardCommand`, `RequestPayoutCommand`) chama `Admit(tenant, moeda)` antes de qualquer lançamento. Isso cobre também a autorização que chega pela rede de cartão, que não passa por HTTP.

Um recurso lido pelo id (depósito, cartão, pagamento) continua respondendo 404 `aggregate.not_found` para outro tenant. Quando quem lê é um serviço de plataforma, o tenant do próprio recurso também é admitido, então o recurso de um tenant desligado responde 403.

## Células: o razão do tenant baleia em outro banco

Isolar na aplicação não resolve o vizinho barulhento. Se todos os tenants gravam no mesmo Postgres, um tenant grande que trava uma tabela ou enche o pool atrasa todo mundo. Por isso o razão é dividido em **células**: cada célula é um armazenamento de lançamentos próprio (um banco Postgres ou um schema), com pool de conexões e bulkhead de escrita próprios, e cada tenant mora em uma delas.

- O mapa de alocação fica no catálogo. `Tenants:{id}:Settings:Cell` diz onde o tenant começa, e sem o campo ele fica na célula `shared`. As células vêm de `Ledger:Cells:{nome}:ConnectionString`, com `Schema` e `MaxConcurrentWrites` (padrão 64) opcionais. Sem `Ledger:Cells`, o razão roda com um armazenamento só, como antes.
- A subida falha fechada. Se um tenant aponta para uma célula que não existe, se falta connection string, se o nome é inválido, se duas células apontam para o mesmo banco e schema, se as células estão sem o banco de controle (`Postgres:ConnectionString`) ou se uma alocação gravada aponta para uma célula removida, o serviço não sobe, e a mensagem diz qual tenant e qual célula.
- O domínio não fica sabendo. Os handlers continuam falando com `IJournalStore`, e o `CellRoutedJournalStore` descobre o tenant (no lançamento, no nome da conta ou no argumento), resolve a célula e fala só com o armazenamento dela. Não existe caminho de leitura que junte duas células.
- Cada célula tem seu bulkhead. A capacidade de escrita do processo (`Capacity:WriteConcurrency`) é uma só para todos os tenants, então, sem o bulkhead da célula, as escritas presas numa célula travada ocupariam todas as vagas e o vizinho receberia 503 `service_saturated`, como o teste mostra. Com ele, a célula travada segura no máximo `MaxConcurrentWrites` vagas, e as escritas seguintes dela recebem 503 `ledger.cell_saturated` na hora, com `Retry-After`.
- A alocação fica gravada. Uma migração grava a nova célula no diretório de alocações (`ledger_placements`, no banco de controle, com histórico só de inserção), e a resposta fica em cache por `Ledger:Placement:CacheSeconds` (padrão 2). Um cache velho não põe dinheiro no lugar errado, porque a célula antiga guarda uma cerca que recusa o tenant e o roteador pergunta de novo.

### Migração entre células

`dotnet Lab.Ledger.Api.dll cells move TENANT CELULA` roda com a mesma configuração do serviço, assim como `cells list`, `cells checksum TENANT` e `cells abort TENANT`. A migração segue cinco passos:

1. Marca o tenant como `migrating` no diretório. A partir daí, toda escrita dele recebe 503 `ledger.tenant_migrating` com `Retry-After: 2`, e as leituras continuam na célula de origem.
2. Congela o tenant nas duas células. A cerca é uma linha em `ledger_tenant_fences` gravada sob um advisory lock exclusivo do tenant, e toda escrita pega o mesmo lock em modo compartilhado e lê a cerca na própria transação. Assim, o congelamento espera as escritas em voo terminarem, e nenhuma escrita nova entra depois dele, nem mesmo a de uma réplica com cache velho.
3. Copia os lançamentos com os mesmos ids, numa transação. Um lançamento que já está no destino com as mesmas linhas é pulado, mas um diferente, ou com a mesma referência sob outro id, faz a cópia inteira ser recusada.
4. Compara as duas células pela soma: número de lançamentos e de linhas, soma e número de linhas por conta e moeda, tabela de saldos, balancete por moeda (que precisa dar zero) e um SHA-256 de tudo isso. Qualquer diferença aborta.
5. Vira a alocação: abre o destino, deixa na origem uma cerca `moved` permanente e grava a célula nova.

Abortar, seja por diferença, por cópia recusada ou por `cells abort`, descongela o tenant na origem e o deixa lá sem mudança nenhuma. As cópias que ficaram no destino não podem ser apagadas (o livro só cresce), então ficam cercadas e sem uso, e uma nova tentativa só acrescenta o que falta. Rodar a migração de novo continua uma migração interrompida ou responde que o tenant já está na célula.

## Feed de eventos por tenant

Um integrador que perdeu entregas do broker, ou que acabou de chegar, precisa de um jeito de buscar de novo o que aconteceu no tenant dele. Para isso existe `GET /v1/events?after=<cursor>&limit=<n>` no Accounts, que devolve os eventos de todas as contas do tenant em ordem, uma página por vez.

- Quem lê é um token de serviço preso ao tenant ou alguém da equipe do tenant. Um cliente recebe 403 `events.forbidden`, porque veria o dinheiro dos outros clientes, e um token de plataforma também, já que não diz de que tenant é o feed. Tenant desconhecido ou desligado recebe o 403 do catálogo.
- Cada item é o mesmo envelope que o Accounts publica no tópico `accounts.events`, montado pelo mesmo `AccountIntegrationMapper`, com o `cursor` dele ao lado. O `eventId` é o id do evento de domínio, estável entre entregas, e é ele que o integrador usa para descartar repetidos. O feed não acrescenta nenhum campo ao que o broker já leva, e o payload do evento continua com os campos escolhidos a dedo (`holderId` e `currency` na abertura; valor, referência e estabelecimento nas movimentações).
- A entrega é pelo menos uma vez. Retomar de um cursor antigo traz de novo os eventos seguintes, com os mesmos ids, e uma página vazia devolve o mesmo cursor, por isso o integrador pode perguntar de novo dali.
- `limit` vai de 1 a 500, com 100 por padrão; fora disso a resposta é 400 `events.invalid_limit`. A resposta traz `next` e `hasMore`.
- O cursor é opaco: base64url de uma versão, um hash curto do tenant e a última posição vista. Um cursor malformado e um cursor emitido para outro tenant recebem o mesmo 400 `events.invalid_cursor`, e o cursor não carrega o nome do tenant em claro.

### De onde o feed lê

Havia três fontes possíveis, e a escolhida foi uma projeção própria no Mongo.

1. Ler o `$ce-account` do EventStoreDB e filtrar pelo tenant na hora. O problema é que só `AccountOpened` carrega o tenant, então cada evento exigiria descobrir de quem é a conta, e uma página do tenant pequeno pagaria pela leitura de todos os eventos dos tenants grandes que vieram antes. O custo cresce com o tráfego total, não com o do tenant, que é o caso clássico de vizinho barulhento.
2. Uma tabela de outbox. O Accounts não tem uma, porque o próprio EventStoreDB faz esse papel (veja [DUAL-WRITE.md](DUAL-WRITE.md)), e criar uma só para o feed seria uma segunda escrita para manter em dia.
3. Uma projeção, `TenantEventFeedProjection`, que assina o `$ce-account` como as outras e grava cada evento integrado na coleção `event_feed`, com chave `{tenant}:{posição}` e índice único em `(TenantId, Position)`. Como só `AccountOpened` diz o tenant, a projeção guarda o mapa conta para tenant em `event_feed_accounts`, e o mapa, a entrada e o checkpoint entram na mesma transação do Mongo.

Com a terceira opção, uma página custa uma varredura de faixa no índice, limitada ao tenant de quem pede, seja qual for o volume dos outros. A posição do evento no `$ce-account` nunca muda, então reaplicar ou reconstruir a projeção regrava as mesmas entradas com os mesmos cursores, em vez de criar novas. A ordem é a do `$ce-account`, e a projeção aplica em ordem, por isso uma página nunca pula um evento que apareceria depois com posição menor.

O preço aparece na escrita e no espaço. Cada evento custa mais uma transação no Mongo, além das quatro projeções que já existiam, e mais uma consulta ao mapa de contas. O feed também guarda uma cópia de cada evento integrado para sempre, já que nada o apaga. Em escala, o próximo passo seria um prazo de retenção e uma coleção, ou um banco, por tenant grande, como as células do razão. Nenhum dos dois existe.

## Keycloak

`make up-identity` sobe o Keycloak 26 com o realm `lab` importado de `infra/keycloak/lab-realm.json`.

- O cliente é `lab-web`, com mapeadores de protocolo para `tenant`, `role` (lista plana) e `aud=lab`, além do escopo `basic` para o `sub`.
- Os usuários de demonstração (senha `demo-password-123`) são `ana-uk`, `bruno-us` e `carla-br` (clientes), `ops-uk` (operador) e `admin`.
- Os serviços aceitam os dois emissores ao mesmo tempo, porque um esquema de política escolhe o validador pelo `iss` do token: Keycloak (JWKS) ou o interno (HS256, usado entre serviços). Um token malformado cai no interno e recebe 401, nunca 500.
- Para ligar nos containers, preencha `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` e `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` no `.env`.

## Como foi provado

- O isolamento por tenant tem teste em Accounts, Identity e Transfers (`TenantIsolationTests`, `IdentityTenantTests`, `TransferTenantTests`).
- Nas transferências, `TransferKeyScopeTests` (integração, Postgres real) prova que a mesma chave mandada por outro tenant e por outro cliente do mesmo tenant abre uma transferência independente, com contas, valor e código próprios, que o retry de cada um devolve a sua, que o outro cliente recebe 404 no `GET`, no stream e no comprovante, e que o dinheiro se move uma vez para cada um. O mesmo teste prova o caminho das sagas antigas: o retry do dono do comprovante devolve a saga gravada sob a chave, outro cliente ganha a própria e uma saga antiga sem comprovante só aparece para serviço do tenant. `TransferStreamTests` e `TransferReceiptTests` passaram a exigir 404 para outro cliente do mesmo tenant.
- No razão, `LedgerTenantCatalogTests` (integração) prova 403 para tenant desconhecido e desligado em toda rota de escrita e de leitura, 422 para moeda fora da lista sem mover dinheiro, que um tenant conhecido funciona como antes e que o tenant `us` não lê carteira, extrato, depósito, cartão nem balancete do `uk`. `TenantBankTests` prova o mesmo para o pagamento ao banco, e `TenantCatalogTests` (unitário) prova a recusa nos quatro comandos e na rede de cartão.
- Nas configurações do tenant, `TenantSettingsAccessTests` prova que o operador do `uk` recebe 404 ao pedir o `us`.
- As células foram provadas contra o Postgres real, com um banco por célula, em `LedgerCellTests` (13 testes):
  - `uk` na `shared` e `whale` na `whale-1` gravam em bancos diferentes.
  - Com a tabela de lançamentos da `whale-1` travada, 20 escritas do `uk` passam (a mais lenta levou 13 ms na rodada local, e o limite do teste é 2 s), enquanto 2 escritas da baleia esperam e 8 recebem 503 `ledger.cell_saturated`. Sem o bulkhead da célula, a mesma trava faz o vizinho receber 503 `service_saturated`.
  - Uma célula com timeout curto falha só as próprias escritas e conta o erro com `cell=whale-1`.
  - Nenhum tenant lê lançamentos de outra célula.
  - A escrita de um tenant em migração recebe 503 com `Retry-After`, e a cerca da célula recusa a escrita mesmo quando o roteador ainda acha que o tenant está ativo.
  - A migração copia tudo e as duas células dão o mesmo digest. Com 4 escritores concorrentes durante a migração, cada escrita foi lançada uma vez na célula nova ou recebeu 503, e o saldo final bate com a soma das aceitas.
  - Uma cópia que não fecha aborta e deixa o tenant na origem com o mesmo digest, e uma migração interrompida no meio da cópia continua copiando só o que falta.
  - Uma alocação gravada numa célula removida impede a subida, e duas células como dois schemas do mesmo banco também ficam separadas.
- `CellPlacementTests` (unitário, 16 casos) cobre as configurações que impedem a subida, o tenant sem célula indo para a `shared`, o roteamento por célula, a recusa de escrita em migração com a leitura mantida, a métrica com a célula e as regras de dinheiro intactas rodando sobre células.
- O feed de eventos por tenant foi provado em `TenantEventFeedTests`, com 20 casos de unidade e 4 testes de integração contra EventStoreDB e Mongo reais. Lendo de 5 em 5 enquanto 60 depósitos entram no tenant A e 60 no tenant B, o leitor do A recebe os 62 eventos do A exatamente na ordem em que foram escritos, sem repetir nenhum, e nada do B. Retomar do décimo cursor devolve o resto igual, e depois de reconstruir a projeção os cursores e os ids continuam os mesmos. Cursor de outro tenant e cursor malformado recebem 400 `events.invalid_cursor`, `limit` 0 e 501 recebem 400, cliente e token de plataforma recebem 403, e o item traz só os campos do envelope do broker.
- Há 5 testes contra o Keycloak real (`KeycloakTests`) e 1 de papéis de equipe (`KeycloakStaffTests`), ativados por `LAB_KEYCLOAK_URL`.
- Nos containers, um token do Keycloak abre uma conta GBP (201) e um token lixo recebe 401.

## O que não está provado

- Checkout e Orders continuam isolados pelo dono do cliente, não por tenant.
- Nas transferências, um serviço preso ao tenant lê qualquer transferência do tenant. Isso segue o `MayActFor` do Accounts, mas não foi revisto caso a caso.
- Uma saga antiga sem comprovante não responde ao retry do dono depois da implantação: a repetição abre uma transferência nova. Nenhum teste mede se ainda existe saga assim em andamento num ambiente real.
- O teste de ponta a ponta do console e o `scripts/demo.sh` foram ajustados para ler o id da resposta, mas não rodaram nesta mudança.
- O feed de eventos cobre só o Accounts. Transfers, Ledger e Checkout não publicam nada nele, e não há envio de webhook para o integrador: o feed é a forma de buscar, não de receber.
- O feed não tem retenção nem teste de volume. As páginas foram provadas com algumas centenas de eventos por tenant, não com milhões, e duas réplicas do Accounts projetando no mesmo Mongo não foram testadas.
- Não há stream por tenant. Fora do razão, o isolamento é de aplicação e de read model, não de armazenamento.
- As células isolam só os lançamentos do razão. Os streams de depósito, cartão e pagamento, a fila de operações, a idempotência e o diretório de alocações continuam compartilhados, por isso um tenant movido ainda depende do banco de controle e do EventStoreDB comuns.
- O Compose, o Kubernetes e a demo pública rodam sem `Ledger:Cells`, com um armazenamento só. As células foram provadas em teste, com bancos no mesmo servidor Postgres, e ainda não foram testados servidores separados, credenciais separadas por célula nem réplicas em máquinas diferentes.
- A migração lê o tenant inteiro em memória e copia numa transação. Ela não foi medida com um tenant grande de verdade, e o tenant fica sem escrever durante toda a cópia.
- Durante a migração, a leitura vem da origem. Depois da virada, uma réplica com cache velho pode ler a origem congelada por até `Ledger:Placement:CacheSeconds`. A escrita é sempre recusada nesse caso, mas a leitura velha não foi medida.
- O bulkhead por célula vale para escrita. Uma leitura numa célula travada fica presa até o timeout de comando dela, usando só o pool daquela célula, e isso não tem teste próprio.
- `Disabled` só é honrado pelo razão e pela abertura de conta em Accounts. O login no Identity, as transferências e as outras rotas de Accounts não consultam o campo.
- O razão não aplica `MaxOperation` nem `KycRequired` do catálogo.
- O caminho de um recurso de tenant desligado lido por serviço de plataforma existe no código, mas nenhum teste cria o recurso antes de desligar o tenant.
- Os usuários e o realm são de demonstração, sem rotação de chave, MFA no Keycloak nem federação.
