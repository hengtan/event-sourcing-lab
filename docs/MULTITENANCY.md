# Multi-tenancy e Keycloak

Cada banco parceiro é um tenant. O tenant viaja do token até a projeção, e cruzar a fronteira nunca revela que o dado existe.

## O que é um tenant aqui

| Tenant | Moeda | Fuso | Idioma |
|---|---|---|---|
| `default` | BRL | America/Sao_Paulo | pt-BR |
| `uk` | GBP | Europe/London | en-GB |
| `us` | USD | America/New_York | en-US |
| `br` | BRL | America/Sao_Paulo | pt-BR |

A configuração é hierárquica: plataforma, depois tenant, depois produto (`TenantCatalog`, projeto `Lab.Tenancy`). Moeda, fuso, idioma, limite por operação e exigência de KYC saem daí.

O catálogo também diz se o tenant está ligado e em que moedas ele lança:

- `Disabled: true` desliga o tenant. Os dados ficam, mas quem honra o catálogo recusa tudo dele.
- `AllowedCurrencies` é a lista de moedas em que o tenant pode lançar. Sem lista, não há restrição de moeda. Na demo, `uk` lança só em GBP, `us` só em USD e `br` só em BRL; `default` não tem lista.
- `TenantCatalog.Admit(tenant, moeda)` é a porta única e falha fechada: tenant desconhecido dá 403 `tenant.unknown`, desligado dá 403 `tenant.disabled`, moeda fora da lista dá 422 `tenant.currency_not_allowed`. Sempre em `application/problem+json`, com o código no `title`.

Por que um campo novo em vez de usar `Currency`: `Currency` é a moeda de casa do banco, usada para exibir e para abrir conta. A lista é a licença de lançamento. Separar as duas deixa um banco com carteira em mais de uma moeda ser configurado sem mudar o significado de `Currency`, e um tenant sem lista continua como era antes.

## Por onde o tenant passa

1. **Token:** claim `tenant`. O Keycloak o emite por atributo do usuário, e o emissor interno o grava no JWT.
2. **Comando e evento:** `AccountOpened` carrega `TenantId`. Eventos antigos sem o campo continuam legíveis (leitor tolerante), então não houve bump de versão.
3. **Read model:** `AccountView.TenantId`, filtrado em toda consulta.
4. **Chamadas entre serviços:** o `ServiceTokenHandler` usa o tenant do contexto (`TenantContext`, AsyncLocal), então um passo de saga do tenant `uk` não alcança uma conta do `us`.

## Regras de acesso

- Conta de outro tenant devolve **404 idêntico ao de conta inexistente**, com o mesmo código `aggregate.not_found`. Adivinhar um id não confirma nada.
- Dentro do tenant, cliente só age sobre a própria conta (403 `account.forbidden`). Operador e administrador veem o tenant inteiro. O serviço de plataforma não tem claim de tenant.
- A moeda da conta precisa ser a do tenant (422 `account.currency_not_allowed`).
- `GET /tenants/{id}/settings` é só para equipe (401 sem token, 403 para cliente). Um operador lê só o próprio tenant: outro tenant responde 404 `tenant.not_found`, igual a um tenant que não existe. Um administrador de plataforma, sem claim de tenant, lê qualquer um.

## Razão e catálogo

O `Lab.Ledger` admite o tenant em duas camadas:

1. **Toda rota do razão** (carteira, extrato, depósito a prazo, cartão, pagamento ao banco, operações e balancete) passa por um filtro que admite o tenant do token antes de rodar. Token de tenant desconhecido ou desligado recebe 403, na leitura e na escrita.
2. **Todo comando que abre movimento de dinheiro** (`FundWalletCommand`, `OpenDepositCommand`, `AuthorizeCardCommand`, `RequestPayoutCommand`) chama `Admit(tenant, moeda)` antes de qualquer lançamento. Isso cobre também a autorização que chega pela rede de cartão, que não passa por HTTP.

Um recurso lido pelo id (depósito, cartão, pagamento) continua respondendo 404 `aggregate.not_found` para outro tenant. Quando quem lê é um serviço de plataforma, o tenant do próprio recurso também é admitido, então um recurso de tenant desligado responde 403.

## Células: o razão do tenant baleia em outro banco

Isolamento de aplicação não resolve o vizinho barulhento: se todos os tenants gravam no mesmo Postgres, um tenant grande que trava uma tabela ou enche o pool atrasa todo mundo. A resposta aqui é colocar o razão em **células**. Uma célula é um armazenamento de lançamentos próprio (um banco Postgres, ou um schema), com pool de conexões próprio e bulkhead de escrita próprio. Cada tenant mora em uma célula.

- **Mapa de alocação no catálogo.** `Tenants:{id}:Settings:Cell` diz onde o tenant começa; sem o campo, ele fica na célula `shared`. As células vêm de `Ledger:Cells:{nome}:ConnectionString`, com `Schema` e `MaxConcurrentWrites` (padrão 64) opcionais. Sem `Ledger:Cells`, o razão roda com um armazenamento só, como antes.
- **Falha fechada na subida.** Tenant numa célula que não existe, célula sem connection string, nome inválido, duas células apontando para o mesmo banco e schema, células sem o banco de controle (`Postgres:ConnectionString`) ou uma alocação gravada que aponta para célula removida: o serviço não sobe, e a mensagem diz qual tenant e qual célula.
- **O domínio não sabe.** Os handlers continuam falando com `IJournalStore`. O `CellRoutedJournalStore` acha o tenant (no lançamento, no nome da conta ou no argumento), resolve a célula e fala só com o armazenamento dela. Não existe caminho de leitura que junte duas células.
- **Bulkhead por célula.** A capacidade de escrita do processo (`Capacity:WriteConcurrency`) é uma só para todos os tenants. Sem o bulkhead da célula, escritas presas numa célula travada ocupariam todas as vagas e o vizinho receberia 503 `service_saturated`; o teste mostra isso acontecendo. Com ele, a célula travada segura no máximo `MaxConcurrentWrites` vagas, e as escritas seguintes dela recebem 503 `ledger.cell_saturated` na hora, com `Retry-After`.
- **Alocação gravada.** Uma migração grava a nova célula no diretório de alocações (`ledger_placements`, no banco de controle, com histórico só de inserção). A resposta fica em cache por `Ledger:Placement:CacheSeconds` (padrão 2). Cache velho não põe dinheiro no lugar errado: a célula antiga guarda uma cerca que recusa o tenant, e o roteador pergunta de novo.

### Migração entre células

`dotnet Lab.Ledger.Api.dll cells move TENANT CELULA` roda com a mesma configuração do serviço (também `cells list`, `cells checksum TENANT` e `cells abort TENANT`):

1. Marca o tenant como `migrating` no diretório. Toda escrita dele passa a receber 503 `ledger.tenant_migrating` com `Retry-After: 2`; leituras continuam na célula de origem.
2. Congela o tenant nas duas células. A cerca é uma linha em `ledger_tenant_fences` gravada sob um advisory lock exclusivo do tenant; toda escrita pega o mesmo lock em modo compartilhado e lê a cerca na própria transação. Então o congelamento espera as escritas em voo terminarem, e nenhuma escrita nova entra depois dele, nem a de uma réplica com cache velho.
3. Copia os lançamentos com os mesmos ids, em uma transação. Lançamento que já está no destino com as mesmas linhas é pulado; diferente, ou com a mesma referência sob outro id, recusa a cópia inteira.
4. Compara as duas células pela soma: número de lançamentos e de linhas, soma e número de linhas por conta e moeda, tabela de saldos, balancete por moeda (precisa dar zero) e um SHA-256 de tudo isso. Qualquer diferença aborta.
5. Vira a alocação: abre o destino, deixa na origem uma cerca `moved` permanente e grava a célula nova.

Abortar (por diferença, por cópia recusada ou por `cells abort`) descongela o tenant na origem e o deixa lá, sem mudança nenhuma. As cópias que ficaram no destino não podem ser apagadas (o livro só cresce), ficam cercadas e sem uso, e uma nova tentativa só acrescenta o que falta. Rodar a migração de novo continua uma migração interrompida ou responde que o tenant já está na célula.

## Keycloak

`make up-identity` sobe o Keycloak 26 com o realm `lab` importado de `infra/keycloak/lab-realm.json`.

- Cliente `lab-web`, mapeadores de protocolo para `tenant`, `role` (lista plana) e `aud=lab`, mais o escopo `basic` para o `sub`.
- Usuários de demonstração (senha `demo-password-123`): `ana-uk`, `bruno-us`, `carla-br` (clientes), `ops-uk` (operador), `admin`.
- Os serviços aceitam os dois emissores ao mesmo tempo. Um esquema de política escolhe o validador pelo `iss` do token: Keycloak (JWKS) ou o interno (HS256, usado entre serviços). Token malformado cai no interno e recebe 401, nunca 500.
- Ligar nos containers: preencher `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` e `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` no `.env`.

## Como foi provado

- Teste de isolamento por tenant em Accounts, Identity e Transfers (`TenantIsolationTests`, `IdentityTenantTests`, `TransferTenantTests`).
- Razão: `LedgerTenantCatalogTests` (integração) prova 403 para tenant desconhecido e desligado em toda rota de escrita e de leitura, 422 para moeda fora da lista sem mover dinheiro, um tenant conhecido funcionando como antes, e que o tenant `us` não lê carteira, extrato, depósito, cartão nem balancete do `uk`. `TenantBankTests` prova o mesmo para o pagamento ao banco. `TenantCatalogTests` (unitário) prova a recusa nos quatro comandos e na rede de cartão.
- Configurações do tenant: `TenantSettingsAccessTests` prova que o operador do `uk` recebe 404 ao pedir o `us`.
- Células, contra o Postgres real com um banco por célula (`LedgerCellTests`, 13 testes): `uk` na `shared` e `whale` na `whale-1` gravam em bancos diferentes; com a tabela de lançamentos da `whale-1` travada, 20 escritas do `uk` passam (a mais lenta levou 13 ms na rodada local, o limite do teste é 2 s) enquanto 2 escritas da baleia esperam e 8 recebem 503 `ledger.cell_saturated`; sem o bulkhead da célula, a mesma trava faz o vizinho receber 503 `service_saturated`; uma célula com timeout curto falha só as próprias escritas e conta o erro com `cell=whale-1`; nenhum tenant lê lançamentos de outra célula; escrita de tenant em migração recebe 503 com `Retry-After`, e a cerca da célula recusa a escrita mesmo quando o roteador ainda acha o tenant ativo; a migração copia tudo e as duas células dão o mesmo digest; com 4 escritores concorrentes durante a migração, cada escrita foi lançada uma vez na célula nova ou recebeu 503, e o saldo final bate com a soma das aceitas; uma cópia que não fecha aborta e deixa o tenant na origem com o mesmo digest; uma migração interrompida no meio da cópia continua e copia só o que falta; uma alocação gravada em célula removida impede a subida; duas células como dois schemas do mesmo banco também ficam separadas.
- `CellPlacementTests` (unitário, 16 casos): configurações que impedem a subida, tenant sem célula na `shared`, roteamento por célula, recusa de escrita em migração com leitura mantida, métrica com a célula e as regras de dinheiro intactas rodando sobre células.
- 5 testes contra o Keycloak real (`KeycloakTests`) e 1 de papéis de equipe (`KeycloakStaffTests`), ativados por `LAB_KEYCLOAK_URL`.
- Nos containers: um token do Keycloak abre uma conta GBP (201) e um token lixo recebe 401.

## O que não está provado

- Checkout e Orders continuam isolados por dono do cliente, não por tenant.
- Não há stream por tenant. Fora do razão, o isolamento é de aplicação e de read model, não de armazenamento.
- Células isolam só os lançamentos do razão. Os streams de depósito, cartão e pagamento, a fila de operações, a idempotência e o diretório de alocações continuam compartilhados, então um tenant movido ainda depende do banco de controle e do EventStoreDB comuns.
- O Compose, o Kubernetes e a demo pública rodam sem `Ledger:Cells`: um armazenamento só. As células foram provadas em teste, com bancos no mesmo servidor Postgres. Servidores separados, credenciais separadas por célula e réplicas em máquinas diferentes não foram testados.
- A migração lê o tenant inteiro em memória e copia em uma transação. Não foi medida com um tenant grande de verdade, e o tenant fica sem escrever durante toda a cópia.
- Leitura durante a migração vem da origem; depois da virada, uma réplica com cache velho pode ler a origem congelada por até `Ledger:Placement:CacheSeconds`. A escrita é sempre recusada nesse caso; a leitura velha não foi medida.
- O bulkhead por célula vale para escrita. Leitura numa célula travada fica presa até o timeout de comando dela, usando só o pool daquela célula; isso não tem teste próprio.
- `Disabled` só é honrado pelo razão e pela abertura de conta em Accounts. Login no Identity, transferências e as outras rotas de Accounts não consultam o campo.
- O razão não aplica `MaxOperation` nem `KycRequired` do catálogo.
- Um recurso de tenant desligado lido por serviço de plataforma: o caminho existe no código, mas nenhum teste cria o recurso antes de desligar o tenant.
- Os usuários e o realm são de demonstração. Não houve rotação de chave, MFA no Keycloak nem federação.
