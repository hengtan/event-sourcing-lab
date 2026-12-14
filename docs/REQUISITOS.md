# Requisitos: do problema ao roadmap

Aqui você acompanha o desenho do sistema do jeito que uma boa conversa de arquitetura acontece: primeiro o problema e os requisitos, depois as contas de guardanapo, o desenho de alto nível, os pontos críticos e, por fim, os gargalos e o caminho de evolução. Cada requisito aponta o arquivo que o prova, e cada número tem fonte no repositório ou aparece como **meta**, um alvo razoável para uma fintech pequena, ou como **estimativa**, uma conta de ordem de grandeza. Nenhum dos dois é medida.

Quando o texto diz "hoje", fala do que existe e foi medido ou testado, com o arquivo de prova. Quando diz "meta", fala de um alvo, nunca de uma afirmação, e o caminho entre os dois está no backlog da etapa 5. Onde algo não foi medido, está escrito "não medido".

## Etapa 1: entenda o problema e estabeleça os requisitos

O lab é um núcleo bancário orientado a eventos, multi-tenant, em .NET 9. Ele existe para estudar e demonstrar, com testes, as partes difíceis de um sistema que move dinheiro: escrita concorrente sem perder evento, transferência entre contas sem débito duplo, contabilidade que sempre fecha, conciliação com um banco que falha e isolamento entre clientes institucionais.

### Quem usa

| Ator | O que precisa | Como entra |
|---|---|---|
| Cliente | Ver saldo e extrato, depositar, sacar, transferir, acompanhar em tempo real | Console web pelo BFF (cookie), ou token Bearer na API |
| Operador | Fila de conciliação, itens com dono e prazo, balancete do tenant | Console com papel `operator`, ou API |
| Integrador | Contratos estáveis, idempotência, erros com código, webhooks assinados | Os onze contratos em `contracts/openapi/` e o cliente TypeScript gerado |
| Banco parceiro (tenant) | Moeda, fuso, idioma e limites próprios, sem enxergar outro tenant | Claim `tenant` no token, catálogo em `Lab.Tenancy` |
| Agente de IA | Ler saldo, extrato e conciliação sem poder escrever | Token de agente com escopo, em `POST /mcp` |

### Requisitos funcionais

Tudo o que está nesta caixa vem dos contratos em `contracts/openapi/*.json`, do código dos serviços e dos testes, ou seja, já existe. O que ainda é plano fica na etapa 5.

> **REQUISITOS FUNCIONAIS**
>
> 1. **Cadastro com confirmação de e-mail:** O cliente cria o acesso e só consegue entrar depois de confirmar o e-mail.
> 2. **Login com segundo fator:** O cliente entra, renova e encerra a sessão, e pode proteger o acesso com TOTP.
> 3. **Sessão do navegador pelo BFF:** O console web trabalha com uma sessão por cookie e nunca recebe um token.
> 4. **Contas na moeda do tenant:** O cliente abre e lista contas, sempre na moeda que o seu tenant permite.
> 5. **Depósito, saque e compra no cartão:** O cliente movimenta a conta, e repetir a mesma operação nunca repete o efeito.
> 6. **Saldo, extrato e viagem no tempo:** O cliente consulta saldo, extrato, gasto do mês e o saldo em qualquer data, tudo lido dos eventos.
> 7. **Acompanhamento em tempo real:** O cliente vê o saldo e a transferência mudarem na hora, sem recarregar a página.
> 8. **Transferência entre contas:** O cliente transfere para outra conta, e nenhuma falha no meio do caminho debita duas vezes.
> 9. **Carteiras:** O banco financia a carteira do cliente, e o cliente lê a própria carteira e o extrato dela.
> 10. **Balancete do tenant:** O operador lê o balancete do seu tenant, que sempre soma zero.
> 11. **Depósito a prazo:** O cliente aplica, acompanha, resgata ou cancela um depósito a prazo.
> 12. **Cartão e reserva de saldo:** A rede de cartão autoriza, captura, liquida e estorna pagamentos, uma captura e um estorno que disputam o mesmo pagamento têm um só vencedor, e uma reserva de saldo vence sozinha no prazo.
> 13. **Payout e webhook do banco:** O dinheiro sai para o banco e a confirmação volta por webhook assinado, sem sumir nem ser pago duas vezes.
> 14. **Conciliação e fila de operações:** O operador concilia com o banco e trabalha uma fila de itens com dono e prazo.
> 15. **Pedido no checkout:** O cliente faz um pedido que passa por estoque, pagamento, nota, notificação e antifraude.
> 16. **Apagamento de dados pessoais:** O cliente pede para apagar os seus dados, e o e-mail fica ilegível em todo lugar.
> 17. **Razão lido por agentes de IA:** Um agente lê saldos e conciliação por MCP sem poder escrever, e toda chamada fica auditada.
> 18. **Configuração do tenant:** A equipe lê a configuração do próprio tenant, e o cliente lê a lista de bancos.
> 19. **Ferramentas de administração:** O operador da plataforma reconstrói uma projeção e confere as contas contra o stream.
> 20. **Console bilíngue:** Cliente e operador usam o console em pt-BR e em inglês, com navegação por papel.
> 21. **Onboarding de KYC e KYB:** A plataforma conduz a verificação de pessoa e de empresa como uma máquina de estados atrás de uma porta.

#### Como provamos os requisitos funcionais

O número de cada linha é o mesmo da caixa. A coluna do meio diz o que o teste exige para o requisito valer.

| # | Endpoints | O que precisa valer | Onde está provado |
|---|---|---|---|
| 1 | `POST /customers`, `POST /customers/confirm`, `POST /customers/confirmation` | Cadastro responde 202 igual para e-mail novo, pendente e existente. Login antes de confirmar responde como e-mail desconhecido. Token de confirmação é de uso único | `tests/Integration/Lab.Identity.IntegrationTests/EmailConfirmationHttpTests.cs` |
| 2 | `POST /sessions`, `POST /sessions/refresh`, `DELETE /sessions/current`, `POST /me/totp`, `POST /me/totp/confirm` | Access token de 5 minutos. Refresh rotativo: reusar um refresh gasto revoga a família. Refresh concorrente tem um só vencedor | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs`, `tests/Unit/Lab.Identity.Tests/IdentityTests.cs`, `tests/Unit/Lab.Identity.Tests/PasswordHashingTests.cs` |
| 3 | `POST`, `GET` e `DELETE /bff/session`, proxy `/api/{serviço}` | O corpo do login nunca traz token. Escrita sem o cabeçalho CSRF e sem origem permitida é recusada. Logout mata o cookie antigo | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs`, `tests/Integration/Lab.Bff.IntegrationTests/CsrfTests.cs` |
| 4 | `POST /accounts`, `GET /accounts` | A moeda precisa ser a do tenant (422 `account.currency_not_allowed`). Conta de outro tenant responde 404 igual ao de conta inexistente | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs`, `tests/Integration/Lab.Accounts.IntegrationTests/TenantIsolationTests.cs` |
| 5 | `POST /accounts/{id}/deposits`, `/withdrawals`, `/card-purchases` | Saque acima do saldo responde 422 com problem details. Repetir com a mesma `Idempotency-Key` não repete o efeito. A mesma chave com outro corpo responde 422 | `AccountsApiTests.cs` (`Overdraft_is_422_with_a_problem_document`, `Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect`) |
| 6 | `GET /accounts/{id}`, `/statement`, `/statement/search`, `/spending/{month}`, `/balance-at`, `/journal`, `/ledger`, `POST /accounts/{id}/statement-exports`, `GET /statement-exports/{id}` | Tudo é lido dos eventos. Extrato e diário trazem contraparte, tipo de evento e correlação com o mesmo id estável. Na demo pública, o saldo bateu com a soma das linhas do extrato e o `balance-at` com a soma até aquele instante, nas oito contas. O extrato também sai como CSV por um job assíncrono que grava no MinIO e entrega uma URL pré-assinada; fora do Compose não há armazenamento de objetos e a exportação responde 503 ([EXPORTACAO-EXTRATO.md](EXPORTACAO-EXTRATO.md)). A busca textual no extrato roda numa projeção própria no Postgres, com o idioma do tenant, pesos para estabelecimento e referência e um GIN composto por tenant e conta; sem `Search:ConnectionString` ela responde 503, e hoje não está ligada no Compose nem na demo ([BUSCA-NO-EXTRATO.md](BUSCA-NO-EXTRATO.md)) | `AccountsApiTests.cs` (`Statement_spending_and_time_travel_are_served`), `tests/Unit/Lab.Accounts.Tests/StatementTraceabilityTests.cs`, `tests/Integration/Lab.Accounts.IntegrationTests/StatementExportTests.cs`, `tests/Integration/Lab.Accounts.IntegrationTests/StatementSearchTests.cs`, [DEPLOY.md](DEPLOY.md) |
| 7 | `GET /accounts/{id}/stream`, `GET /transfers/{id}/stream` | O estado atual chega primeiro, depois cada mudança com a revisão como id. Reconexão com `Last-Event-ID`. Teto de streams por cliente com 429, e o console cai para polling | `tests/Integration/Lab.Accounts.IntegrationTests/AccountStreamTests.cs`, `tests/Integration/Lab.Transfers.IntegrationTests/TransferStreamTests.cs` |
| 8 | `POST /transfers`, `GET /transfers/{id}` | Débito na origem e crédito no destino. Saldo insuficiente é recusado no primeiro passo. Destino inexistente compensa o débito. Reiniciar o serviço no meio não debita duas vezes | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs`, `tests/Unit/Lab.Transfers.Tests/TransferSagaTests.cs` |
| 9 | `POST /wallets/fund` (só o banco), `GET /wallets/{customerId}/{currency}`, `/statement` | Cliente não credita a própria carteira nem lê a de outro. Recurso de outro banco responde 404. Tenant desconhecido ou desligado no catálogo recebe 403 (`tenant.unknown`, `tenant.disabled`); moeda fora da lista do tenant, 422 `tenant.currency_not_allowed` | `tests/Integration/Lab.Ledger.IntegrationTests/LedgerApiTests.cs`, `LedgerTenantCatalogTests.cs` |
| 10 | `GET /ledger/trial-balance` | Só equipe. A soma de todos os lançamentos é zero | `LedgerApiTests.cs` (`The_trial_balance_is_staff_only_and_balanced`), `tests/Unit/Lab.Ledger.Tests/LedgerPropertyTests.cs` |
| 11 | `POST /deposits`, `/{id}/advance`, `/{id}/redeem`, `/{id}/cancel` | Máquina de estados do financiamento ao resgate, com recompensa antecipada do comerciante. Cada transição é um lançamento balanceado | `LedgerApiTests.cs` (`A_deposit_runs_from_fund_to_redeem_over_http`), `tests/Unit/Lab.Ledger.Tests/DepositTests.cs` |
| 12 | `POST /card-payments`, `/{id}/capture`, `/settle`, `/reverse`, `/refund`, `POST /fund-holds`, `/{id}/capture`, `/{id}/release` | Autorizar reserva sem gastar. Só o banco ou a rede capturam, liquidam e estornam. O valor liquidado pode diferir do autorizado e o razão fecha. Uma reserva vencida volta à carteira sozinha e não pode mais ser capturada. Captura e estorno do mesmo pagamento lançam na mesma referência de fechamento, `card:{id}:close`, por isso uma corrida entre os dois tem um só vencedor e o outro recebe 409 `card.already_closed`, sem vazar dinheiro em 300 corridas unitárias e 300 de integração | `LedgerApiTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardNetworkTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardRaceTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/CardRaceTests.cs`, `tests/Unit/Lab.Ledger.Tests/FundHoldTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/FundHoldTests.cs` |
| 13 | `POST /payouts`, `/{id}/advance`, `/webhooks/bank` | Com todas as falhas do banco ligadas nenhum dinheiro some nem é pago duas vezes. Webhook sem assinatura válida é recusado. Resposta incerta do banco (timeout depois do envio, corpo ilegível, status desconhecido, transferência que não é a nossa, webhook que não dá para aplicar) deixa o dinheiro retido e abre item na fila de operações ([FALHA-FECHADA.md](FALHA-FECHADA.md)) | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs`, `tests/Unit/Lab.Ledger.Tests/PayoutTests.cs`, `tests/Unit/Lab.Ledger.Tests/FailClosedTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs` |
| 14 | `POST /ops/reconciliations`, `GET /ops/items`, `/assign`, `/resolve`, `GET /ops/summary` | Webhook perdido vira item, ganha dono e fecha sozinho quando chega. Banco fora do ar responde 503 e não abre item | `tests/Integration/Lab.Ledger.IntegrationTests/ReconciliationApiTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/OpsInfraTests.cs`, `clients/web/e2e/operations.spec.ts` |
| 15 | `POST /orders`, `GET /orders/{id}` e as leituras de estoque, pagamento, nota, notificação e antifraude | Fluxo feliz até pedido concluído. Sem estoque cancela sem cobrar. Pagamento recusado compensa a reserva. Dois pedidos pela última unidade: só um conclui | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` |
| 16 | `DELETE /customers/{customerId}/personal-data` | O e-mail fica ilegível no tópico, nas tabelas e na API, porque a chave do cliente é destruída | `CheckoutChoreographyTests.cs` (`Erasing_a_customer_makes_the_email_unreadable_in_the_topic_the_tables_and_the_api`), `tests/Integration/Lab.Messaging.IntegrationTests/PersonalDataTests.cs` |
| 17 | `POST /mcp`, `POST /agent-tokens`, `GET /agent-audit` | As ferramentas só emitem GET. Agente sem escopo é recusado antes de chamar o razão. Agente de outro tenant não vê o dinheiro deste. Toda chamada fica na auditoria | `tests/Integration/Lab.AgentTools.IntegrationTests/AgentToolsApiTests.cs`, `tests/Unit/Lab.AgentTools.Tests/AuditAndTokenTests.cs` |
| 18 | `GET /tenants/{id}/settings`, `GET /banks` | Configuração só para equipe (401 sem token, 403 para cliente). Operador lê só o próprio tenant; outro tenant responde 404 `tenant.not_found` | `tests/Integration/Lab.Identity.IntegrationTests/KeycloakStaffTests.cs` (pula sem Keycloak), `TenantSettingsAccessTests.cs`, [MULTITENANCY.md](MULTITENANCY.md) |
| 19 | `POST /admin/projections/{name}/rebuild`, `GET /admin/reconciliation` | Sem chave de administração configurada, o endpoint fica desligado | `AccountsApiTests.cs` (`Admin_rebuild_is_disabled_without_a_configured_key`) |
| 20 | Console web | Fluxos de conta, transferência e operações passam ponta a ponta com axe | `clients/web/e2e/console.spec.ts`, `clients/web/e2e/operations.spec.ts` |
| 21 | Sem endpoint HTTP: existe como biblioteca e testes | Resultados aprovado, recusado e pendente, com revisão manual | `tests/Unit/Lab.Providers.Tests/OnboardingTests.cs` |

As divergências conhecidas entre contrato e código estão em `docs-site/CONTRACT-FINDINGS.md`. Por exemplo, as leituras de estoque, pagamento, nota, notificação e antifraude não exigem token, e por isso elas também aparecem como dívida na etapa 5.

### Requisitos não funcionais

Os números de "hoje" que vêm do teste de carga foram medidos **uma vez, numa máquina local, um nó, Docker, com o gerador na mesma máquina** ([CARGA.md](CARGA.md)). Eles servem para achar gargalo e comparar antes e depois, não para prever produção.

> **REQUISITOS NÃO FUNCIONAIS**
>
> 1. O sistema deve servir leituras de saldo em volume: hoje medimos **cerca de 5.250 leituras/s** com cache numa máquina local, e a meta é aguentar **cerca de 700 req/s**, três vezes o pico estimado, com p95 abaixo de 300 ms.
> 2. O sistema deve absorver escritas num dia de pico: hoje o depósito satura perto de **575 req/s** e o `POST /transfers` aceita cerca de 750 req/s, e a meta é **500 escritas/s sustentadas** com p95 abaixo de 500 ms.
> 3. A saga precisa concluir transferências no ritmo em que elas são aceitas (**VAZÃO PONTA A PONTA**): eram cerca de 30 sagas/s antes da correção e **129,6 sagas/s** depois, num degrau pequeno, e a meta é uma vazão da saga pelo menos igual à de aceite, com p95 de ponta a ponta abaixo de 5 s no pico estimado.
> 4. As respostas devem ser rápidas: hoje a leitura tem p50 de **1,86 ms** com 1 cliente e o SLO do lab pede 95% das requisições abaixo de 500 ms em 30 dias, e a meta de produto é **p95 abaixo de 300 ms na leitura e de 500 ms na escrita**, por rota.
> 5. O caminho do dinheiro deve ficar de pé (**DISPONIBILIDADE**): hoje o SLO do lab é de 99,5% em 30 dias, num nó só, e a meta é **99,9% por mês** no caminho de dinheiro, cerca de 43 minutos de orçamento, 99,5% no resto, **RPO zero** para o razão e os eventos e RTO abaixo de 1 hora.
> 6. O sistema deve ser **ACID dentro de um stream e dentro de um lançamento**, e eventual entre serviços (**CONSISTÊNCIA**), e a meta é que quem escreveu leia o que escreveu sem ser obrigado a ler do stream.
> 7. Nenhuma escrita que move dinheiro pode ter efeito duplo (**IDEMPOTÊNCIA**): hoje toda escrita desse tipo exige `Idempotency-Key`, e a meta é a mesma garantia em todas as escritas, com uma **janela de retenção declarada** da chave (por exemplo 30 dias) e contrato igual ao código.
> 8. Eventos e lançamentos **só crescem e nunca são editados** (**DURABILIDADE**), mas a demo não tem backup, e a meta é guardar eventos e razão por **pelo menos 5 anos** (a confirmar com a regra do regulador de cada país), com backup diário e restauração testada, logs 30 dias quentes e 1 ano frios, traces por 7 dias e métricas por 13 meses.
> 9. Cada armazenamento deve ter **um dono, um motivo e um plano de backup**: hoje são EventStoreDB, MongoDB, Postgres, Kafka e Redis, cada um com o papel explicado na etapa 3.
> 10. O cache deve acelerar sem mentir sobre o saldo: hoje o TTL é de **5 s** e o Redis fora do ar cai para o Mongo sem erro, e a meta é uma **taxa de acerto acima de 90%** nas leituras de saldo, com Redis em réplica para as sessões.
> 11. Banco vetorial **não existe e não é necessário hoje**, já que nenhum requisito funcional pede busca por semelhança, e a meta é só adotar quando um requisito pedir, por exemplo busca semântica no atendimento.
> 12. As mensagens entre serviços devem chegar **pelo menos uma vez e sem efeito duplo**, com outbox e inbox, e a meta é **fator de replicação 3** com `min.insync.replicas` 2 e atraso de consumo abaixo de 10 s no pico.
> 13. O sistema deve escalar na horizontal: hoje roda **uma réplica de cada serviço** na demo, e na stack local o perfil `gateway` põe duas réplicas do Accounts atrás de um gateway L7. A meta é ter **pelo menos 2 réplicas** de cada serviço sem estado atrás de um balanceador, com escala automática.
> 14. Um tenant não pode degradar os outros (**VIZINHO BARULHENTO**): hoje há isolamento de aplicação, **cota de escrita por tenant** e teto de sagas por tenant, e a meta é que nenhum tenant consuma mais que a sua cota e que um tenant grande possa ir para **uma célula própria sem parar**.
> 15. Cada chamador e cada tenant tem um limite (**LIMITE DE TAXA**): hoje são **600 requisições por minuto** no total e 120 de escrita por chamador, mais 3.000 escritas por minuto por tenant, e a meta é uma cota por tenant e por plano, compartilhada entre réplicas, com cabeçalhos de cota restante.
> 16. Sob sobrecarga, o sistema deve recusar rápido e dizer quando tentar de novo (**SOBRECARGA**): hoje responde **429 com `Retry-After`** e 503 rápido, e a meta é, num pico previsível, **absorver a fila na borda** sem perder a ordem de chegada.
> 17. Cada tenant deve declarar **a região dos seus dados e de onde aceita acesso** (**RESIDÊNCIA DE DADOS**): hoje isso não existe, e a meta é que o dado de um tenant do Reino Unido fique no Reino Unido.
> 18. Só entra quem prova quem é (**AUTENTICAÇÃO**): hoje há access token de **5 minutos**, refresh rotativo e TOTP, e a meta é **MFA obrigatório para a equipe**, rotação das chaves de assinatura e revisão de acesso periódica.
> 19. Nenhum segredo fica no código e toda ação sensível deixa rastro (**AUDITORIA**): hoje há varredura de 14 padrões e auditoria dos agentes em cadeia de hash, e a meta é um **cofre de segredos com rotação**, trilha de auditoria de toda ação de equipe e retenção definida.
> 20. Quem opera precisa ver o que acontece (**OBSERVABILIDADE**): hoje há métricas, traces e alertas locais, sem logs centralizados, e a meta é ter **logs, métricas e traces num só lugar**, com retenção de produção e alerta que chega a uma pessoa.
> 21. O sistema deve mostrar **a forma dos controles** de conformidade sem afirmar certificação: hoje não é certificado, e a meta é ter controles prontos para uma auditoria externa.
> 22. O custo deve ficar visível: hoje os tetos de memória da demo somam **cerca de 2,8 GB** e o custo em dinheiro não foi medido, e a meta é ter **custo por tenant visível e custo por transação conhecido**.

#### Como provamos os requisitos não funcionais

A caixa traz o número que importa e a meta. Esta tabela guarda o detalhe do que existe hoje, com a fonte, e o caminho de evolução de cada item.

| # | Tema | O que existe hoje, com fonte | Evolução |
|---|---|---|---|
| 1 | Volume de leitura | `GET /accounts/{id}` com acerto de cache: cerca de 5.250 req/s com 128 clientes (cerca de 315 mil por minuto), sem erro. Não se sabe se o gargalo era o serviço ou o gerador ([CARGA.md](CARGA.md)). A meta vem da estimativa da etapa 2 | Medir em vários nós com gerador separado; separar leitura de escrita por réplica; cache compartilhado (já existe Redis) |
| 2 | Volume de escrita | Depósito satura perto de 575 req/s (cerca de 34 mil por minuto). `POST /transfers` aceita cerca de 750 req/s (758 no melhor degrau). A meta vem da estimativa da etapa 2 | Perfil do caminho de escrita (não foi feito); partição de streams (construída só para a conta quente, [CONTA-QUENTE.md](CONTA-QUENTE.md)); célula por tenant grande (construída para os lançamentos do razão, sem medida de vazão por célula) |
| 3 | Vazão ponta a ponta da saga | Antes: executor serial, cerca de 30 sagas/s (30,56) contra 758 aceites/s, fila de minutos. Depois da correção (32 em paralelo e teto de admissão): 129,6 sagas/s num degrau pequeno, fila esvaziou em 2,8 s ([CARGA.md](CARGA.md)) | Escalar o executor por partição de saga (backlog); KEDA pelo atraso já escala dois consumidores do checkout no k3s local ([ESCALA-KEDA.md](ESCALA-KEDA.md)), mas não o executor; medir de novo os backlogs grandes, que não foram reproduzidos |
| 4 | Latência | Leitura p50 de 1,86 ms com 1 cliente e 22,42 ms com 128. Depósito p95 de 183 ms com 64 clientes. Aceite de transferência p95 de 151 ms com 64. Leitura em processo: Redis p50 de 0,28 a 0,30 ms, Mongo de 0,96 a 1,13 ms ([CACHE-QUENTE.md](CACHE-QUENTE.md), `HotReadLatencyTests`). SLO do lab: 95% das requisições abaixo de 500 ms em 30 dias ([SLO.md](SLO.md)) | Separar o indicador por rota (hoje olha o servidor todo); traços com amostragem; teste de carga recorrente no CI |
| 5 | Disponibilidade e orçamento de erro | SLO do lab de 99,5% em 30 dias (orçamento de 0,5%), alertas de queima em duas janelas (14,4, 6 e 3 vezes), testados por `make slo-test` com 6 cenários e uma vez ao vivo ([SLO.md](SLO.md)). Não há 30 dias de dados: o Prometheus guarda 2 dias. A demo pública é um nó, sem alta disponibilidade ([DEPLOY.md](DEPLOY.md)) | Réplicas por serviço, bancos com réplica síncrona, retenção de métricas de 13 meses, paging real |
| 6 | Consistência | ACID dentro de um stream (append com revisão esperada) e dentro de um lançamento do razão (uma transação Postgres que soma zero). Eventual entre serviços, com compensação na saga, e entre o EventStoreDB e a projeção no Mongo ([ARQUITETURA.md](ARQUITETURA.md)). Leitura do saldo pelo cache tem no máximo 6 s de defasagem (TTL de 5 s com jitter de ±20%); leitura forte por `GET /accounts/{id}/ledger`, que lê o stream e devolve `version` ([CACHE-QUENTE.md](CACHE-QUENTE.md)). Para ler a própria escrita no read model, o cliente manda essa `version` em `X-Min-Revision` no saldo ou no extrato, e a leitura espera a projeção por no máximo 1 s ou responde 409 `projection.behind` com `Retry-After`. Um lançamento que levaria um saldo além de 64 bits é recusado inteiro com `ledger.amount_overflow`, antes de gravar, e o razão compila com aritmética verificada ([FALHA-FECHADA.md](FALHA-FECHADA.md)) | Ler a própria escrita entre réplicas e nas outras projeções (diário, gasto mensal) |
| 7 | Idempotência | Toda escrita que move dinheiro exige `Idempotency-Key`, descoberto pelo marcador do contrato. Repetir devolve a resposta original; mesma chave com outro corpo é 422; a recusa por capacidade (503) não grava nada e pode ser repetida. Webhooks deduplicados pelo id do provedor. As chaves de Accounts ficam no Mongo sem expiração (`src/BuildingBlocks/Lab.Mongo/MongoIdempotencyStore.cs` não cria índice TTL). Uma chave reservada por um processo que caiu antes de gravar o resultado responde 409 `idempotency.in_progress` por 30 s e depois executa o comando de novo, o que só deixa de repetir o efeito quando a escrita tem `reference` ([GATEWAY.md](GATEWAY.md)) | Corrigir a divergência do `POST /transfers` sem chave (dívida na etapa 5); TTL documentado nas chaves; gravar o resultado na mesma unidade do evento ou usar a chave como referência no agregado |
| 8 | Durabilidade e retenção | Eventos e lançamentos do razão só crescem, para sempre (regra em `AGENTS.md`). Projeções são descartáveis e reconstruídas do stream, e o CI confere essa reconstrução: um corpus gravado e anonimizado, com uma conta no formato v1, passa por todo projetor, pelas dobras dos agregados e pelo upcaster, e o resultado precisa bater com arquivos aprovados, sem infraestrutura ([REPLAY-DE-EVENTOS.md](REPLAY-DE-EVENTOS.md)). Métricas: 2 dias (`--storage.tsdb.retention.time=2d` em `infra/docker-compose.yml`). Traces: memória do Jaeger, somem no reinício. Logs: no contêiner; na VPS, 3 arquivos de 10 MB por serviço (`deploy/vps/docker-compose.yml`). Kafka: retenção padrão do broker, não configurada no repositório. Tokens revogados: até o vencimento do token mais 30 s, por índice TTL ([SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)). A demo não tem backup ([DEPLOY.md](DEPLOY.md)) | Backup e restauração ensaiada; replay também contra Mongo e Postgres reais e com streams capturados de um EventStoreDB; armazenamento frio para logs; política de retenção por tipo de dado; o backup precisa respeitar o apagamento por chave ([HARDENING.md](HARDENING.md)) |
| 9 | Bancos de dados e por quê | EventStoreDB para os eventos de conta (stream por agregado, revisão esperada, assinatura). MongoDB para projeções e documentos de leitura, identidade e revogação. Postgres para o que precisa de transação e restrição: razão, estado da saga, outbox, inbox. Kafka para eventos entre serviços. Redis para cache quente, sessões do BFF e avisos entre instâncias | Revisar o motivo de cada um quando a carga real aparecer; o porquê de cada escolha está na etapa 3 |
| 10 | Cache e Redis | Cache quente do saldo com TTL de 5 s espalhado em ±20% para as chaves não expirarem juntas, escrita só se a revisão for maior (script Lua), timeout de 250 ms e disjuntor de 3 falhas por 5 s; Redis fora do ar cai para o Mongo sem erro. Falhas simultâneas da mesma conta ou do mesmo tenant num processo fazem uma leitura só (single-flight), o que evita o cache stampede dentro de cada réplica, mas não entre réplicas. Sessões do BFF no Redis falham fechado (503) ([CACHE-QUENTE.md](CACHE-QUENTE.md), [CACHE-STAMPEDE.md](CACHE-STAMPEDE.md), [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)) | Redis com réplica ou gerenciado; coalescência entre réplicas, se a carga pedir; um Redis só para a cota por tenant, com `noeviction` |
| 11 | Banco vetorial | Não existe e não é necessário hoje: nenhum requisito funcional pede busca por semelhança. As ferramentas de agente leem dados estruturados do razão por GET. A busca no extrato é textual (`tsvector` e `pg_trgm` no Postgres), não vetorial | Se aparecer, começar por `pgvector` no Postgres que já existe antes de um serviço dedicado |
| 12 | Mensageria | Outbox na mesma transação do dado, inbox para consumo idempotente, dead letter depois de `MaxAttempts`, entrega pelo menos uma vez. Tópicos com 6 partições, fator de replicação 1, chave igual ao id do agregado. A mesma suíte de contrato roda em Kafka e no Service Bus simulado ([MENSAGERIA.md](MENSAGERIA.md)). A ordem por conta vale pelo caminho inteiro (outbox, relay, 6 partições, inbox transacional) e sobrevive a membro entrando, saindo de forma limpa e morto com SIGKILL no meio de um backlog, com cada efeito aplicado uma vez (`KafkaOrderingAndRebalanceTests.cs`). Quem perdeu entregas busca os eventos do próprio tenant em `GET /v1/events`, paginado por cursor ([MULTITENANCY.md](MULTITENANCY.md)) | Queda do broker e membro zumbi (não ensaiados); escala pelo atraso nos outros consumidores e fora do k3s local |
| 13 | Balanceamento e escala horizontal | Uma réplica de cada serviço na demo e no Compose padrão (VPS de um nó). Na stack local, o perfil `gateway` (`make up-gateway`) põe duas réplicas do Accounts atrás de um gateway YARP com `PowerOfTwoChoices`, sonda ativa em `/health/ready`, ejeção depois de 3 falhas de transporte seguidas, repetição de leituras e de escritas com chave em outra réplica e drenagem no desligamento, que encerra o SSE com `end` `draining`. Provado por 8 testes com réplicas de mentira e exercitado à mão com as réplicas reais: nenhuma leitura falhou ao matar uma réplica sob carga, e as escritas com chave em voo voltaram, no pior caso, 409 `idempotency.in_progress` ([GATEWAY.md](GATEWAY.md)). No k3s local, o KEDA escala os consumidores `antifraud` e `invoices` de 1 a 6 réplicas pelo atraso do grupo, com teto igual às 6 partições do tópico; ao vivo, o `antifraud` subiu a 6 e voltou a 1 com 150.000 mensagens, sem efeito perdido nem repetido ([ESCALA-KEDA.md](ESCALA-KEDA.md)). O executor de sagas roda 32 em paralelo por processo e confere a versão entre processos. O SSE avisa outras instâncias pelo Redis. Vários nós não foram medidos | KEDA nos outros consumidores e fora do k3s local; limitador por chamador compartilhado (a cota por tenant já é); teste de carga em vários nós |
| 14 | Multi-tenancy e vizinho barulhento | Isolamento de aplicação e de read model: tenant do token em todo comando, evento e consulta, 404 igual entre tenants, testes de isolamento ([MULTITENANCY.md](MULTITENANCY.md)). Armazenamento compartilhado, menos os lançamentos do razão quando há células. Contra o vizinho barulhento hoje: cota de escrita por tenant no Redis, compartilhada entre réplicas (3.000 por minuto por padrão, ligada no Compose em Accounts e Transfers, 429 `tenant_quota_exceeded`), teto de 2.000 sagas em andamento por tenant (100 na demo) e limite por chamador ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)). Os lançamentos do razão podem morar em células (um Postgres por célula, com pool e bulkhead próprios), e um tenant muda de célula por uma migração que compara as duas pela soma ([MULTITENANCY.md](MULTITENANCY.md)); não ligado no Compose nem na demo | Cota também para leituras; migração sem congelar a escrita durante a cópia inteira; células para os streams dos agregados e para a fila de operações |
| 15 | Limite de taxa e cotas | Por chamador, em janela deslizante: 600 por minuto global e 120 por minuto de escrita; no Identity, por endereço: login 10, cadastro 5, refresh 30 por minuto. Na demo é mais apertado (login 6, escrita 60). O estado fica na memória de cada instância, então com N réplicas o limite por chamador é N vezes maior ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md), [DEPLOY.md](DEPLOY.md)). Medido: o orçamento é exato por cliente, 598 de 600 leituras e 120 de 120 escritas ([CARGA.md](CARGA.md)). Por tenant: cota de escrita num balde de fichas no Redis (script Lua atômico), com o limite no catálogo de tenants e padrão de 3.000 por minuto; duas instâncias tiram do mesmo orçamento e um tenant sem cota não afeta outro (`TenantQuotaTests`). Redis fora do ar: falha aberta, por decisão | Cabeçalhos de cota restante; cota por plano; limite por chamador compartilhado; limite por e-mail compartilhado (dívida) |
| 16 | Proteção contra sobrecarga e sala de espera virtual | Existe: 429 com `Retry-After`, teto de escritas simultâneas (128 por padrão, 503 rápido em até 1 s), admissão de transferências (teto de 5.000 sagas em andamento) e degradação de leitura ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)). Acima do teto, o `POST /transfers` entra numa sala de espera: 503 `transfer_queued` com token assinado e posição, `GET /transfers/waiting-room` para acompanhar, liberação em lotes justa entre tenants e envio com a mesma `Idempotency-Key` ([SALA-DE-ESPERA.md](SALA-DE-ESPERA.md)). Ligada no Compose, fora da demo; fila na memória do processo, para uma réplica | Fila no Redis para várias réplicas, com falha aberta para o teto do Postgres; teste de carga passando pela fila; sala de espera para outras escritas |
| 17 | Restrição geográfica e residência de dados | Não existe. Uma região, um nó na demo. O tenant tem moeda, fuso e idioma, não região. Nenhuma regra de "quem acessa de onde" | Campo `region` no catálogo de tenants; uma célula por região; regra de país na borda a partir do cabeçalho de país do CDN, com lista permitida por tenant, no mesmo estilo das regras de região de serviços de streaming |
| 18 | Segurança: autenticação e autorização | JWT com access token de 5 minutos, refresh rotativo com detecção de reuso, TOTP, Keycloak opcional por JWKS. Papéis cliente, operador, administrador e serviço, mais o tenant. Navegador nunca vê token (BFF, cookie `__Host-`, `HttpOnly`, `SameSite=Strict`). CSRF por cabeçalho próprio e lista de origens ([SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)). Senhas com Argon2id (64 MiB, 3 passes, 4 lanes por padrão) sobre HMAC-SHA256 com pepper rotacionável por id, formato versionado e rehash no login; o PBKDF2 de 600 mil iterações, que já atendia o OWASP, ainda é aceito e migra no próximo login bom. O serviço não sobe fora de Development sem o pepper (`PasswordHashingTests`, `PasswordHashingConfigurationTests`, seção 6 de [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)) | Pepper num cofre com HMAC remoto; prazo e redefinição para contas que nunca migraram do PBKDF2; rotação de chave e federação no Keycloak; fechar as divergências de autorização do `CONTRACT-FINDINGS.md` |
| 19 | Segredos e auditoria | Segredos só por variável de ambiente; varredura de 14 padrões no gancho de pré-commit e no CI (`scripts/secret-scan.sh`). Auditoria dos agentes em cadeia de hash, que detecta alteração, remoção e troca de ordem. Itens de operação guardam o histórico. Nenhum e-mail, documento, token ou saldo em log ou trace | Cofre gerenciado; auditoria de equipe no mesmo formato da dos agentes |
| 20 | Observabilidade | Local: Grafana em http://localhost:3100, Prometheus em http://localhost:9091, Jaeger em http://localhost:16687, com `make up-tracing`. Sete alertas de falha silenciosa e cinco de SLO, versionados em `infra/observability/`. Traces em 6 serviços num só trace de 18 spans. Sem logs centralizados, sem paging real, e a demo pública não tem observabilidade ([OBSERVABILIDADE.md](OBSERVABILIDADE.md)) | Coletor OpenTelemetry exportando para uma plataforma gerenciada de logs e APM (da classe de Datadog ou Splunk) ou para Grafana com Loki e Tempo; amostragem de traces |
| 21 | Forma de conformidade | Não certificado. O lab mostra a forma dos controles: razão que só cresce, apagamento por destruição da chave (crypto-shredding), dado pessoal fora de log e trace, menor privilégio para agentes, auditoria em cadeia ([HARDENING.md](HARDENING.md)) | Mapear cada controle para a norma aplicável quando houver um produto real; ver a matriz do README |
| 22 | Custo | Memória: os tetos da demo somam cerca de 2,8 GB e o consumo medido logo depois do deploy foi de cerca de 1 GB ([DEPLOY.md](DEPLOY.md)). Custo em dinheiro: não medido. O custo do desenho Azure nunca foi calculado | Etiqueta de tenant nos recursos; custo por célula; medir antes de decidir por réplicas |

### Escopo

O escopo cabe em duas listas curtas, e as premissas logo abaixo explicam por que tanta coisa é simulada.

#### Dentro do escopo

- Os requisitos funcionais da caixa acima: contas com event sourcing, transferência por saga, razão em partidas dobradas, depósito a prazo, cartão, payout, conciliação e fila de operações.
- Checkout por coreografia, identidade com BFF, multi-tenant e ferramentas de agente somente leitura.

#### Fora do escopo

- Banco real e liquidação real, rede de cartão real e certificação com as bandeiras, KYC real.
- Aprovação regulatória e autenticação forte de cliente, alta disponibilidade, vários nós, várias regiões, recuperação de senha e nuvem implantada.

#### Premissas e restrições

- Uma região e um nó de cada coisa. A demo pública é uma VPS própria, com parte da pilha ([DEPLOY.md](DEPLOY.md)).
- Tudo o que é externo é simulado atrás de portas: FakeBank, rede de cartão, Service Bus, KYC e os adaptadores no estilo Plaid e Stripe.
- Os números são de uma máquina local, uma execução por modo ([CARGA.md](CARGA.md)).
- O que está provado, simulado e não provado é a matriz do README, que este documento não contradiz: [README.pt-BR.md](../README.pt-BR.md).

## Etapa 2: estimativas de guardanapo

As metas de volume não saíram do nada. Elas partem de uma conta de ordem de grandeza para um banco parceiro pequeno, com premissas escritas para que qualquer um possa trocá-las e refazer a conta. Nenhuma dessas premissas foi medida.

```text
Leituras
  100.000 clientes ativos x 20 leituras por dia  = 2.000.000 leituras/dia
  2.000.000 / 86.400 s                           ≈ 23 req/s de média
  pico de 10 vezes a média                       ≈ 230 req/s (cerca de 14 mil por minuto)
  meta: 3 vezes esse pico                        ≈ 700 req/s, com p95 abaixo de 300 ms

Escritas
  100.000 clientes x (1 transferência + 2 escritas de conta) por dia = 300.000 escritas/dia
  300.000 / 86.400 s                             ≈ 3,5 escritas/s de média
  dia de folha de pagamento, 50 vezes a média    ≈ 175 escritas/s
  meta: 500 escritas/s sustentadas, com p95 abaixo de 500 ms

Disponibilidade
  30 dias x 24 h x 60 min                        = 43.200 min por mês
  99,9% deixa 0,1% de 43.200 min                 ≈ 43 min de orçamento de erro
```

Colocar a estimativa ao lado do que foi medido mostra onde olhar primeiro, sem provar capacidade. A leitura com cache, a cerca de 5.250 req/s numa máquina, já passa da meta de 700. Já as transferências são uma das três escritas diárias de cada cliente, o que dá cerca de 58 por segundo no dia de folha, e a saga concluiu 129,6 por segundo num degrau pequeno depois da correção, ou seja, a folga existe no papel, mas veio de uma execução só e precisa ser medida de novo com volume grande.

## Etapa 3: desenho de alto nível

O desenho abaixo é o quadro branco do sistema: quem entra, qual serviço é dono de quê e onde cada dado mora. O que é externo, como o banco, fica atrás de uma porta e é simulado.

![O sistema inteiro num quadro branco](imagens/diagramas/requirements-high-level.pt.png)

| Peça | O que faz | Onde |
|---|---|---|
| Contas (Accounts) | Contas com event sourcing no EventStoreDB, saldo como soma de eventos, projeções no MongoDB | `src/Services/Accounts` |
| Transferências (Transfers) | Transferência entre contas por saga orquestrada, com compensação e estado no Postgres | `src/Services/Transfers` |
| Razão (Ledger) | Razão em partidas dobradas no Postgres, carteiras, depósito a prazo, cartão, payout e conciliação | `src/Services/Ledger`, [LEDGER.md](LEDGER.md) |
| Banco simulado (FakeBank) | Core bancário falso com falhas programáveis e webhooks assinados | `src/Services/FakeBank` |
| Identidade (Identity) | Cadastro com confirmação de e-mail, login, refresh rotativo, TOTP, tenant no token | `src/Services/Identity` |
| BFF | Sessão por cookie para o console, tokens só no servidor, proxy `/api/{serviço}`, CSRF | `src/Services/Bff` |
| Checkout | Seis serviços em coreografia sobre Kafka, com outbox e inbox | `src/Services/Checkout` |
| Ferramentas de agente (AgentTools) | Servidor MCP somente leitura sobre o razão, com auditoria em cadeia de hash | `src/Services/AgentTools` |

### Onde cada dado mora, e por quê

O razão está no Postgres porque dinheiro precisa de transação, restrição e consulta relacional: um lançamento grava várias linhas que somam zero, ou nenhuma. Os eventos de conta estão no EventStoreDB porque o modelo é um log por agregado, com controle de concorrência otimista nativo (revisão esperada) e assinatura para projetar. As projeções ficam no Mongo porque são documentos de leitura descartáveis, já no formato da tela, que podem ser reconstruídos a qualquer momento, e o Kafka carrega os eventos entre serviços com ordem por chave. Vale dizer que nenhuma dessas escolhas foi comparada sob carga com uma alternativa, então elas seguem o modelo de dados, não um benchmark. Também vale dizer que a distribuição em serviços é o objeto de estudo: um time pequeno começando este produto partiria de um monolito modular com um schema por módulo, e a decisão, com os critérios para extrair um serviço, está em [MONOLITO-MODULAR.md](MONOLITO-MODULAR.md).

## Etapa 4: aprofundando nos pontos críticos

Num sistema que move dinheiro, dois pontos decidem se o desenho se sustenta: a consistência quando tudo acontece ao mesmo tempo e o isolamento quando muitos bancos parceiros dividem a mesma plataforma. Um terceiro, o pico previsível, ainda está só no papel.

### Consistência e concorrência

Uma transferência atravessa duas contas e pode falhar em qualquer ponto, por isso a garantia não vem de uma transação gigante. Ela vem de três peças que se completam: a `Idempotency-Key` impede que uma repetição gere um segundo efeito, a revisão esperada no stream impede que dois escritores ganhem ao mesmo tempo, e a saga orquestrada debita, credita e, se algo der errado, compensa com um evento novo. No razão, cada lançamento é uma transação Postgres que soma zero ou é recusada, de modo que o balancete sempre fecha.

O que cada leitura promete, forte ou eventual, de que armazenamento e com quanto atraso, está numa tabela por operação em [CONSISTENCIA-POR-OPERACAO.md](CONSISTENCIA-POR-OPERACAO.md), que também explica por que o saldo exibido é cacheado sem que o débito leia o cache. Já a comparação entre o motor de saga do lab e um motor de workflow durável fica em [SAGA-VS-TEMPORAL.md](SAGA-VS-TEMPORAL.md).

![Dinheiro não anda duas vezes, e a conta sempre fecha](imagens/diagramas/requirements-consistency.pt.png)

O que ainda falta provar está na própria figura: ler o que acabou de escrever com `X-Min-Revision` já funciona, mas só foi provado com um processo, e o `POST /transfers` sem chave responde 401 em vez do erro de cabeçalho que o contrato declara.

### Multi-tenancy e vizinho barulhento

Cada banco parceiro é um tenant, e o risco clássico é um deles consumir a capacidade de todos. A defesa começa no token, que leva o tenant para cada comando, evento e consulta, e segue por camadas: uma cota de escrita por tenant no Redis, compartilhada entre réplicas, um teto de sagas em andamento por tenant, células para os lançamentos do razão e um adaptador de banco por tenant, cada um com disjuntor e bulkhead próprios.

![Um tenant barulhento não atrasa os outros](imagens/diagramas/requirements-tenancy.pt.png)

Quase tudo isso está construído e testado, mas não ligado em todo lugar. A cota roda no Compose em Accounts e Transfers, fora da demo pública e do Kubernetes, enquanto as células e o banco por tenant ainda não estão ligados no Compose nem na demo.

### Picos previsíveis e a sala de espera virtual

A ideia é a fila de entrada que bilheterias usam em vendas de ingresso: em vez de responder 503 para todo mundo no pico, o serviço coloca o excedente numa fila e deixa entrar a uma taxa que ele aguenta. No lab ela está construída para as transferências, que são a escrita que acumula trabalho em segundo plano, e funciona em cinco passos:

1. Acima do teto de sagas em andamento, ou com gente já esperando, o `POST /transfers` responde 503 `transfer_queued` com um token assinado por HMAC, preso ao tenant, ao cliente e à `Idempotency-Key`, e com a posição.
2. O cliente acompanha a posição em `GET /transfers/waiting-room`, e o console mostra a posição numa região `aria-live`, com um botão para sair da fila.
3. A cada segundo, o serviço libera um lote na ordem de um enfileiramento justo ponderado pela cota de escrita de cada tenant, sem passar do teto global nem do teto do tenant.
4. A `Idempotency-Key` continua valendo, então quem sai da fila repete a mesma intenção sem duplicar, e o token liberado só admite aquela transferência.
5. Chamadas de serviço, leituras e as outras escritas nunca entram na fila.

A fila mora na memória do processo de Transfers, que roda com uma réplica, e perder a fila custa só as posições, nunca uma transferência. Para várias réplicas, o passo seguinte é a fila no Redis, com falha aberta para o teto do Postgres. O desenho, os testes e o que falta provar estão em [SALA-DE-ESPERA.md](SALA-DE-ESPERA.md).

## Etapa 5: gargalos e evolução

O primeiro gargalo real apareceu no teste de carga: o `POST /transfers` aceitava cerca de 758 pedidos por segundo enquanto o executor serial da saga concluía cerca de 30, e a fila crescia por minutos. A correção, com 32 sagas em paralelo e um teto de admissão, levou a vazão a 129,6 por segundo num degrau pequeno. Os próximos suspeitos são o caminho de escrita, que ainda não teve perfil, e o fato de tudo rodar num nó só. O caminho para sair de um nó e de uma região, com réplicas, metas de RPO e RTO e o roteiro de failover, está desenhado, mas não implantado, em [MULTI-REGIAO-E-DR.md](MULTI-REGIAO-E-DR.md).

![Para onde o backlog vai](imagens/diagramas/requirements-roadmap.pt.png)

A faixa "agora" reúne, na ordem do backlog, os itens que já têm código. Com a escala por KEDA construída em parte, nenhum dos 13 itens é mais só desenho.

### Backlog em ordem

Esforço: P (poucos dias), M (cerca de uma semana), G (mais de uma semana), no mesmo critério do [ROADMAP-PRODUTO.md](ROADMAP-PRODUTO.md). Estado: **construído**, **em parte** ou **só desenho**.

| Ordem | Item | Requisito que move | Esforço | Estado |
|---|---|---|---|---|
| 1 | Objeto de valor `Money` em unidade menor, com moeda ISO 4217 e aritmética verificada ([DINHEIRO.md](DINHEIRO.md)) | Consistência, idempotência | M | Em parte: construído e aplicado nas bordas de Accounts, Transfers e Ledger; Accounts ainda usa `decimal` na API, nos eventos, nas projeções e no Kafka |
| 2 | Cota por tenant no Redis, compartilhada entre réplicas ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)) | Vizinho barulhento, limite de taxa | M | Construído para escritas: balde de fichas em Lua, limite no catálogo, 429 `tenant_quota_exceeded`, falha aberta com o Redis fora do ar, métrica por tenant. Ligada no Compose em Accounts e Transfers, não na demo pública nem no Kubernetes. Provado com duas instâncias no mesmo processo e um Redis real, não com réplicas em máquinas diferentes nem sob carga |
| 3 | Provedor de banco por tenant (escolher o adaptador de `IBankingProvider` pelo tenant) ([PROVEDORES.md](PROVEDORES.md)) | Vizinho barulhento, payout e webhook do banco | M | Em parte: construído e testado (rota por tenant que falha fechada, dois adaptadores, cliente, disjuntor e bulkhead por provedor, webhook por provedor, contrato da porta nos dois adaptadores); a demo e os contêineres seguem com um banco só, sem métricas por provedor e sem banco real |
| 4 | Razão respeitando o catálogo de tenants (moeda, limites e regras do `TenantCatalog`) ([MULTITENANCY.md](MULTITENANCY.md), [LEDGER.md](LEDGER.md)) | Vizinho barulhento, carteiras | M | Em parte: toda rota do razão admite o tenant do token pelo catálogo e falha fechada (403 `tenant.unknown` e `tenant.disabled`), os quatro comandos que abrem movimento de dinheiro conferem a moeda contra `AllowedCurrencies` (422 `tenant.currency_not_allowed`), e um tenant não lê carteira, extrato, depósito, cartão, pagamento nem balancete de outro. Provado por testes unitários e de integração em memória. Falta: `MaxOperation` e `KycRequired` no razão, e `Disabled` no login e nas transferências |
| 5 | Bicep compilado no CI (`deploy/azure/main.bicep`, [ENTREGA.md](ENTREGA.md)) | Escala horizontal | P | Construído: `make bicep-check` roda `bicep build` e `bicep lint` (CLI 0.49.2, binário conferido por hash) em todo `.bicep` do repositório a cada push; qualquer erro e qualquer aviso derrubam o CI, menos a idade da versão de API, que só avisa. A primeira compilação achou um erro real, corrigido. Não implantado e sem `what-if`, que exige uma assinatura do Azure |
| 6 | Razão por tenant com célula dedicada para um tenant grande, e migração provada pela soma do razão (vizinho barulhento) ([MULTITENANCY.md](MULTITENANCY.md), [LEDGER.md](LEDGER.md)) | Vizinho barulhento | G | Em parte: mapa de alocação no catálogo (`Cell`, padrão `shared`), uma célula por banco ou schema com pool e bulkhead de escrita próprios, roteamento por tenant sem o domínio saber, falha fechada na subida, métricas de latência e erro por célula, e a ferramenta `cells move` que congela, copia, compara por checksum e balancete e só então vira a alocação, com aborto que deixa o tenant na origem e nova execução idempotente. Provado contra o Postgres real com bancos do mesmo servidor (13 testes de integração, 16 casos unitários). Falta: ligar no Compose, na demo e no Kubernetes; servidores e credenciais separados por célula; células para streams, fila de operações e idempotência; migração medida com volume grande e sem congelar a escrita durante a cópia |
| 7 | Conta quente com subcontas conciliadas, para espalhar a contenção de uma conta muito movimentada ([CONTA-QUENTE.md](CONTA-QUENTE.md)) | Volume de escrita, consistência | G | Em parte: construído no Accounts e ligado por conta pela configuração (`HotAccounts:Accounts`, nenhuma por padrão). Os créditos vão para K streams de sub-saldo escolhidos pelo hash da `reference` ou da `Idempotency-Key`, com fila por shard dentro do processo; uma varredura, um append só na principal com marca d'água por shard, move o dinheiro com efeito exatamente uma vez; o débito só gasta a principal e varre antes quando falta saldo. Medido contra o EventStoreDB real numa máquina local: com 1000 créditos simultâneos numa conta comum entram cerca de 2%, e com 16 shards entraram todos em três de quatro execuções (985 na quarta, com a máquina sobrecarregada), com vazão aceita de 25 a 64 vezes a da conta comum na mesma execução; o p95 não melhorou, porque vira tempo de fila. A conservação é provada por 13 casos de unidade (25 rodadas concorrentes, com e sem fila) e por testes de integração com reconciliação contínua. Falta: réplicas de verdade escrevendo nos mesmos shards, endpoint para ligar a conta, diário por crédito e não por varredura, e implantar na demo |
| 8 | Reservas de saldo com expiração durável ([LEDGER.md](LEDGER.md)) | Cartão e reserva de saldo, durabilidade | M | Em parte: construído no razão (`/fund-holds`: reservar, capturar tudo ou parte antes do prazo, liberar, e expiração por um worker que lê uma agenda no Postgres, sem timer em memória nem TTL do Redis). Capturar, liberar e expirar postam numa referência de fechamento só, então uma corrida tem exatamente um vencedor. Provado por 30 casos unitários e 7 testes de integração, 4 deles contra EventStoreDB e Postgres reais (expiração depois de descartar o processo, duas instâncias no mesmo processo, 40 corridas). Falta: réplicas em máquinas diferentes, relógios com atraso, carga, e implantar na demo |
| 9 | Feed de eventos por tenant, `/v1/events?after=cursor` ([MULTITENANCY.md](MULTITENANCY.md)) | Mensageria, vizinho barulhento | M | Em parte: construído no Accounts como uma projeção própria no Mongo, com índice por tenant e posição, cursor opaco que recusa o de outro tenant (400), limite de 1 a 500 e entrega pelo menos uma vez com o id do evento de domínio. O item é o mesmo envelope que vai para o Kafka. Provado por 20 casos de unidade e 4 testes de integração contra EventStoreDB e Mongo reais (paginação com escrita concorrente sem buraco nem repetição, isolamento entre dois tenants, cursores iguais depois de reconstruir a projeção). Falta: retenção, Transfers e Ledger no feed, teste de volume e duas réplicas projetando no mesmo Mongo |
| 10 | Escala por KEDA a partir do atraso do Kafka ([ESCALA-KEDA.md](ESCALA-KEDA.md)) | Vazão da saga, escala horizontal | M | Em parte: `ScaledObject` com gatilho Kafka para `antifraud` e `invoices` no k3s local (`deploy/k8s/scaling/`, `make k8s-keda`), de 1 a 6 réplicas com `lagThreshold` 500 e teto igual às 6 partições, conferido no CI por kubeconform contra os esquemas do Kubernetes e do KEDA 2.16.1 (`make k8s-check`). Observado ao vivo num nó: com 150.000 mensagens o `antifraud` foi a 5 réplicas 11 s depois do início da produção e a 6 em 27 s, consumiu cerca de 2.100 mensagens por segundo com 6 prontas contra cerca de 950 com uma, e voltou a 1 réplica 85 s depois de zerar a fila; `fraud_flags` e a caixa de entrada cresceram exatamente 150.000. Falta: backlog no `invoices`, o executor de sagas, os outros consumidores, vários nós e um limiar calibrado |
| 11 | Teste de ordem por conta mais ensaio de rebalance | Mensageria | M | Construído: ordem por conta pelo outbox e rebalance com entrada, saída limpa e SIGKILL de um membro, efeito uma vez e em ordem, repetido localmente ([MENSAGERIA.md](MENSAGERIA.md)). Falta: queda do broker, membro zumbi e mais de um relay por serviço |
| 12 | Read-your-writes com `X-Min-Revision` ([CACHE-QUENTE.md](CACHE-QUENTE.md)) | Consistência | M | Em parte: construído no saldo e no extrato do Accounts. A leitura confere o stream, espera o sinal que a projeção já publica, sem polling e por no máximo `ReadYourWrites:MaxWaitMilliseconds` (1 s por padrão), e responde 200 com o dado novo ou 409 `projection.behind` com `Retry-After`. Provado por 5 casos de unidade e 4 testes de integração contra EventStoreDB e Mongo reais, com atraso injetado e com a projeção parada. Falta: diário e gasto mensal, réplicas diferentes para a projeção e para a leitura, e uma métrica dos 409 |
| 13 | Exportação assíncrona de extrato com MinIO ([EXPORTACAO-EXTRATO.md](EXPORTACAO-EXTRATO.md)) | Saldo e extrato, durabilidade | M | Em parte: construído no Accounts. O pedido grava o job no Mongo e responde 202; um worker com lease monta o CSV a partir da projeção do extrato, com `Money` no expoente da moeda e células neutralizadas contra fórmula, grava no MinIO com chave fixa pelo id e entrega uma URL pré-assinada de 5 minutos. Retenção de 7 dias por regra de ciclo de vida do bucket, limite de 10.000 linhas e 5 MiB, 404 para outro tenant e outro cliente. Provado por 30 casos de unidade e 5 testes de integração contra EventStoreDB, Mongo e MinIO reais (fluxo inteiro, URL vencida, restart com um job pela metade, isolamento, limites). Falta: ver o bucket apagar um arquivo, duas réplicas disputando a fila ao mesmo tempo, volume, PDF, e armazenamento de objetos na demo e no Kubernetes |

### Dívidas conhecidas

| Dívida | Onde está documentada | Esforço | Estado |
|---|---|---|---|
| Os serviços da demo pública são publicados à mão por `scripts/deploy-vps.sh`; não há pipeline que leve uma mudança dos serviços à VPS, então a demo pode ficar atrás do `main` | [DEPLOY.md](DEPLOY.md) | M | Em parte |
| `POST /transfers` sem `Idempotency-Key` responde 401 (a autenticação roda antes) em vez do erro de cabeçalho que o contrato declara | `docs-site/CONTRACT-FINDINGS.md` | P | Em parte |
| O teto de e-mails por endereço é por processo e em memória; com N réplicas vale N vezes | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | P | Em parte |
| Contas pendentes nunca expiram; não há limpeza das nunca confirmadas | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | P | Só desenho |
| Um processo que cai entre gravar o evento e gravar o resultado da `Idempotency-Key` deixa a chave reservada; 30 s depois a mesma chave executa de novo, e uma escrita sem `reference` repetiria o efeito (lido no código, não reproduzido) | [GATEWAY.md](GATEWAY.md) | M | Só desenho |
| As projeções do Accounts rodam numa réplica só, sem eleição de líder; se ela cai, o read model e o SSE param até ela voltar | [GATEWAY.md](GATEWAY.md) | M | Só desenho |

## O que este documento não prova

- As metas e as estimativas de demanda não foram medidas. Elas são alvos para guiar a evolução.
- Os números de "hoje" vêm de uma execução local, um nó, sem repetição, e nenhum deles é capacidade de produção.
- Nenhum item do backlog marcado "só desenho" tem código ou teste.
