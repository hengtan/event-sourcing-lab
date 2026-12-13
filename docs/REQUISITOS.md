# Requisitos: funcionais, não funcionais e escopo

Este é o documento com que um desenho de sistema começa: o que o sistema faz, com que qualidade, o que fica de fora e o que vem depois. Cada requisito aponta o arquivo que o prova. Cada número tem fonte no repositório ou está marcado como **meta** (um alvo razoável para uma fintech pequena, não uma medida) ou **estimativa** (uma conta de ordem de grandeza, não uma medida).

> **Como ler.** "Hoje" é o que existe e foi medido ou testado, com o arquivo de prova. "Meta" é um alvo, nunca uma afirmação. "Evolução" é o caminho de um para o outro, e os itens dela estão no backlog da seção 5. Onde algo não foi medido, está escrito "não medido".

## 1. Contexto e problema

O lab é um núcleo bancário orientado a eventos, multi-tenant, em .NET 9. Ele existe para estudar e demonstrar, com testes, as partes difíceis de um sistema que move dinheiro: escrita concorrente sem perder evento, transferência entre contas sem débito duplo, contabilidade que sempre fecha, conciliação com um banco que falha e isolamento entre clientes institucionais.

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

**Quem usa.**

| Ator | O que precisa | Como entra |
|---|---|---|
| Cliente | Ver saldo e extrato, depositar, sacar, transferir, acompanhar em tempo real | Console web pelo BFF (cookie), ou token Bearer na API |
| Operador | Fila de conciliação, itens com dono e prazo, balancete do tenant | Console com papel `operator`, ou API |
| Integrador | Contratos estáveis, idempotência, erros com código, webhooks assinados | Os onze contratos em `contracts/openapi/` e o cliente TypeScript gerado |
| Banco parceiro (tenant) | Moeda, fuso, idioma e limites próprios, sem enxergar outro tenant | Claim `tenant` no token, catálogo em `Lab.Tenancy` |
| Agente de IA | Ler saldo, extrato e conciliação sem poder escrever | Token de agente com escopo, em `POST /mcp` |

## 2. Requisitos funcionais

Cada requisito vem dos contratos em `contracts/openapi/*.json`, do código dos serviços e dos testes. Nada aqui é recurso planejado; o planejado está na seção 5.

| Id | Ator | Comportamento | Critério de aceite | Evidência |
|---|---|---|---|---|
| RF-01 | Cliente | Cadastrar-se e confirmar o e-mail antes de entrar (`POST /customers`, `POST /customers/confirm`, `POST /customers/confirmation`) | Cadastro responde 202 igual para e-mail novo, pendente e existente. Login antes de confirmar responde como e-mail desconhecido. Token de confirmação é de uso único | `tests/Integration/Lab.Identity.IntegrationTests/EmailConfirmationHttpTests.cs` |
| RF-02 | Cliente | Entrar, renovar e sair (`POST /sessions`, `POST /sessions/refresh`, `DELETE /sessions/current`), com segundo fator TOTP (`POST /me/totp`, `POST /me/totp/confirm`) | Access token de 5 minutos. Refresh rotativo: reusar um refresh gasto revoga a família. Refresh concorrente tem um só vencedor | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs`, `tests/Unit/Lab.Identity.Tests/IdentityTests.cs` |
| RF-03 | Cliente (navegador) | Sessão por cookie no BFF (`POST`, `GET` e `DELETE /bff/session`) e proxy `/api/{serviço}` | O corpo do login nunca traz token. Escrita sem o cabeçalho CSRF e sem origem permitida é recusada. Logout mata o cookie antigo | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs`, `tests/Integration/Lab.Bff.IntegrationTests/CsrfTests.cs` |
| RF-04 | Cliente | Abrir e listar contas (`POST /accounts`, `GET /accounts`) | A moeda precisa ser a do tenant (422 `account.currency_not_allowed`). Conta de outro tenant responde 404 igual ao de conta inexistente | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs`, `tests/Integration/Lab.Accounts.IntegrationTests/TenantIsolationTests.cs` |
| RF-05 | Cliente | Depositar, sacar e comprar no cartão (`POST /accounts/{id}/deposits`, `/withdrawals`, `/card-purchases`) | Saque acima do saldo responde 422 com problem details. Repetir com a mesma `Idempotency-Key` não repete o efeito. A mesma chave com outro corpo responde 422 | `AccountsApiTests.cs` (`Overdraft_is_422_with_a_problem_document`, `Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect`) |
| RF-06 | Cliente | Consultar saldo, extrato, gasto do mês, saldo numa data e diário (`GET /accounts/{id}`, `/statement`, `/spending/{month}`, `/balance-at`, `/journal`, `/ledger`) | Tudo é lido dos eventos. Extrato e diário trazem contraparte, tipo de evento e correlação com o mesmo id estável. Na demo pública, o saldo bateu com a soma das linhas do extrato e o `balance-at` com a soma até aquele instante, nas oito contas | `AccountsApiTests.cs` (`Statement_spending_and_time_travel_are_served`), `tests/Unit/Lab.Accounts.Tests/StatementTraceabilityTests.cs`, [DEPLOY.md](DEPLOY.md) |
| RF-07 | Cliente | Acompanhar saldo e transferência em tempo real (`GET /accounts/{id}/stream`, `GET /transfers/{id}/stream`) | O estado atual chega primeiro, depois cada mudança com a revisão como id. Reconexão com `Last-Event-ID`. Teto de streams por cliente com 429, e o console cai para polling | `tests/Integration/Lab.Accounts.IntegrationTests/AccountStreamTests.cs`, `tests/Integration/Lab.Transfers.IntegrationTests/TransferStreamTests.cs` |
| RF-08 | Cliente | Transferir entre contas (`POST /transfers`, `GET /transfers/{id}`) | Débito na origem e crédito no destino. Saldo insuficiente é recusado no primeiro passo. Destino inexistente compensa o débito. Reiniciar o serviço no meio não debita duas vezes | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs`, `tests/Unit/Lab.Transfers.Tests/TransferSagaTests.cs` |
| RF-09 | Banco e cliente | Financiar carteira (`POST /wallets/fund`, só o banco), ler carteira e extrato (`GET /wallets/{customerId}/{currency}`, `/statement`) | Cliente não credita a própria carteira nem lê a de outro. Recurso de outro banco responde 404 | `tests/Integration/Lab.Ledger.IntegrationTests/LedgerApiTests.cs` |
| RF-10 | Operador | Ler o balancete do tenant (`GET /ledger/trial-balance`) | Só equipe. A soma de todos os lançamentos é zero | `LedgerApiTests.cs` (`The_trial_balance_is_staff_only_and_balanced`), `tests/Unit/Lab.Ledger.Tests/LedgerPropertyTests.cs` |
| RF-11 | Cliente | Depósito a prazo (`POST /deposits`, `/{id}/advance`, `/{id}/redeem`, `/{id}/cancel`) | Máquina de estados do financiamento ao resgate, com recompensa antecipada do comerciante. Cada transição é um lançamento balanceado | `LedgerApiTests.cs` (`A_deposit_runs_from_fund_to_redeem_over_http`), `tests/Unit/Lab.Ledger.Tests/DepositTests.cs` |
| RF-12 | Cliente, rede de cartão | Pagamento com cartão (`POST /card-payments`, `/{id}/capture`, `/settle`, `/reverse`, `/refund`) | Autorizar reserva sem gastar. Só o banco ou a rede capturam, liquidam e estornam. O valor liquidado pode diferir do autorizado e o razão fecha | `LedgerApiTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardTests.cs`, `tests/Unit/Lab.Ledger.Tests/CardNetworkTests.cs` |
| RF-13 | Cliente, banco | Payout para fora e webhook do banco (`POST /payouts`, `/{id}/advance`, `/webhooks/bank`) | Com todas as falhas do banco ligadas nenhum dinheiro some nem é pago duas vezes. Webhook sem assinatura válida é recusado | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs`, `tests/Unit/Lab.Ledger.Tests/PayoutTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs` |
| RF-14 | Operador | Conciliar com o banco e trabalhar a fila (`POST /ops/reconciliations`, `GET /ops/items`, `/assign`, `/resolve`, `GET /ops/summary`) | Webhook perdido vira item, ganha dono e fecha sozinho quando chega. Banco fora do ar responde 503 e não abre item | `tests/Integration/Lab.Ledger.IntegrationTests/ReconciliationApiTests.cs`, `tests/Integration/Lab.Ledger.IntegrationTests/OpsInfraTests.cs`, `clients/web/e2e/operations.spec.ts` |
| RF-15 | Cliente | Fazer um pedido no checkout (`POST /orders`, `GET /orders/{id}` e as leituras de estoque, pagamento, nota, notificação e antifraude) | Fluxo feliz até pedido concluído. Sem estoque cancela sem cobrar. Pagamento recusado compensa a reserva. Dois pedidos pela última unidade: só um conclui | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` |
| RF-16 | Cliente | Apagar os dados pessoais (`DELETE /customers/{customerId}/personal-data`) | O e-mail fica ilegível no tópico, nas tabelas e na API, porque a chave do cliente é destruída | `CheckoutChoreographyTests.cs` (`Erasing_a_customer_makes_the_email_unreadable_in_the_topic_the_tables_and_the_api`), `tests/Integration/Lab.Messaging.IntegrationTests/PersonalDataTests.cs` |
| RF-17 | Agente de IA, equipe | Ler o razão por MCP (`POST /mcp`), emitir token de agente (`POST /agent-tokens`) e ler a auditoria (`GET /agent-audit`) | As ferramentas só emitem GET. Agente sem escopo é recusado antes de chamar o razão. Agente de outro tenant não vê o dinheiro deste. Toda chamada fica na auditoria | `tests/Integration/Lab.AgentTools.IntegrationTests/AgentToolsApiTests.cs`, `tests/Unit/Lab.AgentTools.Tests/AuditAndTokenTests.cs` |
| RF-18 | Equipe, cliente | Ler configuração do tenant e a lista de bancos (`GET /tenants/{id}/settings`, `GET /banks`) | Configuração só para equipe (401 sem token, 403 para cliente) | `tests/Integration/Lab.Identity.IntegrationTests/KeycloakStaffTests.cs` (pula sem Keycloak), [MULTITENANCY.md](MULTITENANCY.md) |
| RF-19 | Operador da plataforma | Reconstruir uma projeção e conciliar contas com o stream (`POST /admin/projections/{name}/rebuild`, `GET /admin/reconciliation`) | Sem chave de administração configurada, o endpoint fica desligado | `AccountsApiTests.cs` (`Admin_rebuild_is_disabled_without_a_configured_key`) |
| RF-20 | Cliente, operador | Usar o console web em pt-BR e en, com navegação por papel | Fluxos de conta, transferência e operações passam ponta a ponta com axe | `clients/web/e2e/console.spec.ts`, `clients/web/e2e/operations.spec.ts` |
| RF-21 | Plataforma | Onboarding de KYC e KYB como máquina de estados atrás de uma porta | Resultados aprovado, recusado e pendente, com revisão manual. Sem endpoint HTTP: existe como biblioteca e testes | `tests/Unit/Lab.Providers.Tests/OnboardingTests.cs` |

Divergências conhecidas entre contrato e código estão em `docs-site/CONTRACT-FINDINGS.md` (por exemplo, `GET /tenants/{id}/settings` não confere o tenant do operador, e as leituras de estoque, pagamento, nota, notificação e antifraude não exigem token). Elas aparecem também como dívida na seção 5.

## 3. Requisitos não funcionais

Os números de "Hoje" que vêm do teste de carga foram medidos **uma vez, numa máquina local, um nó, Docker, gerador na mesma máquina** ([CARGA.md](CARGA.md)). Servem para achar gargalo e comparar antes e depois, não para prever produção.

### 3.1 Volume, latência e disponibilidade

| Id | Tema | Hoje (medido, com fonte) | Meta (alvo, não medida) | Evolução |
|---|---|---|---|---|
| RNF-01 | Volume de leitura | `GET /accounts/{id}` com acerto de cache: cerca de 5.250 req/s com 128 clientes (cerca de 315 mil por minuto), sem erro. Não se sabe se o gargalo era o serviço ou o gerador ([CARGA.md](CARGA.md)) | Estimativa de demanda: 100 mil clientes ativos, 20 leituras por cliente por dia, dá cerca de 23 req/s de média; pico de 10 vezes a média, cerca de 230 req/s (cerca de 14 mil por minuto). Meta: aguentar 3 vezes esse pico, cerca de 700 req/s, com p95 abaixo de 300 ms | Medir em vários nós com gerador separado; separar leitura de escrita por réplica; cache compartilhado (já existe Redis) |
| RNF-02 | Volume de escrita | Depósito satura perto de 575 req/s (cerca de 34 mil por minuto). `POST /transfers` aceita cerca de 750 req/s (758 no melhor degrau) | Estimativa: 1 transferência e 2 escritas de conta por cliente por dia, cerca de 3,5 escritas/s de média; dia de folha de pagamento estimado em 50 vezes, cerca de 175/s. Meta: 500 escritas/s sustentadas com p95 abaixo de 500 ms | Perfil do caminho de escrita (não foi feito); partição de streams; célula por tenant grande (backlog) |
| RNF-03 | Vazão ponta a ponta da saga | Antes: executor serial, cerca de 30 sagas/s (30,56) contra 758 aceites/s, fila de minutos. Depois da correção (32 em paralelo e teto de admissão): 129,6 sagas/s num degrau pequeno, fila esvaziou em 2,8 s ([CARGA.md](CARGA.md)) | Meta: p95 de uma transferência de ponta a ponta abaixo de 5 s no pico estimado; vazão da saga maior ou igual à vazão de aceite sustentada | Escalar o executor por partição de saga e KEDA pelo atraso (backlog); medir de novo os backlogs grandes, que não foram reproduzidos |
| RNF-04 | Latência | Leitura p50 de 1,86 ms com 1 cliente e 22,42 ms com 128. Depósito p95 de 183 ms com 64 clientes. Aceite de transferência p95 de 151 ms com 64. Leitura em processo: Redis p50 de 0,28 a 0,30 ms, Mongo de 0,96 a 1,13 ms ([CACHE-QUENTE.md](CACHE-QUENTE.md), `HotReadLatencyTests`) | SLO do lab: 95% das requisições abaixo de 500 ms em 30 dias ([SLO.md](SLO.md)). Meta para produto: p95 de leitura abaixo de 300 ms e de escrita abaixo de 500 ms, por rota | Separar o indicador por rota (hoje olha o servidor todo); traços com amostragem; teste de carga recorrente no CI |
| RNF-05 | Disponibilidade e orçamento de erro | SLO do lab de 99,5% em 30 dias (orçamento de 0,5%), alertas de queima em duas janelas (14,4, 6 e 3 vezes), testados por `make slo-test` com 6 cenários e uma vez ao vivo ([SLO.md](SLO.md)). Não há 30 dias de dados: o Prometheus guarda 2 dias. A demo pública é um nó, sem alta disponibilidade ([DEPLOY.md](DEPLOY.md)) | Meta: 99,9% por mês no caminho de dinheiro (cerca de 43 minutos de orçamento), 99,5% no resto. RPO zero para o razão e os eventos, RTO abaixo de 1 hora | Réplicas por serviço, bancos com réplica síncrona, retenção de métricas de 13 meses, paging real |

### 3.2 Dados, consistência e retenção

| Id | Tema | Hoje (medido, com fonte) | Meta (alvo, não medida) | Evolução |
|---|---|---|---|---|
| RNF-06 | Consistência | ACID dentro de um stream (append com revisão esperada) e dentro de um lançamento do razão (uma transação Postgres que soma zero). Eventual entre serviços, com compensação na saga, e entre o EventStoreDB e a projeção no Mongo ([ARQUITETURA.md](ARQUITETURA.md)). Leitura do saldo pelo cache tem no máximo 5 s de defasagem; leitura forte por `GET /accounts/{id}/ledger`, que lê o stream e devolve `version` ([CACHE-QUENTE.md](CACHE-QUENTE.md)) | Meta: read-your-writes para quem escreveu, sem obrigar a ler do stream | `X-Min-Revision` na leitura: a resposta espera a projeção chegar à revisão pedida ou responde que ainda não chegou (backlog) |
| RNF-07 | Idempotência | Toda escrita que move dinheiro exige `Idempotency-Key`, descoberto pelo marcador do contrato. Repetir devolve a resposta original; mesma chave com outro corpo é 422; a recusa por capacidade (503) não grava nada e pode ser repetida. Webhooks deduplicados pelo id do provedor. As chaves de Accounts ficam no Mongo sem expiração (`src/BuildingBlocks/Lab.Mongo/MongoIdempotencyStore.cs` não cria índice TTL) | Meta: a mesma garantia em todas as escritas, com janela de retenção declarada da chave (por exemplo 30 dias) e contrato igual ao código | Corrigir a divergência do `POST /transfers` sem chave (dívida na seção 5); TTL documentado nas chaves |
| RNF-08 | Durabilidade e retenção | Eventos e lançamentos do razão só crescem, para sempre (regra em `AGENTS.md`). Projeções são descartáveis e reconstruídas do stream. Métricas: 2 dias (`--storage.tsdb.retention.time=2d` em `infra/docker-compose.yml`). Traces: memória do Jaeger, somem no reinício. Logs: no contêiner; na VPS, 3 arquivos de 10 MB por serviço (`deploy/vps/docker-compose.yml`). Kafka: retenção padrão do broker, não configurada no repositório. Tokens revogados: até o vencimento do token mais 30 s, por índice TTL ([SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)). A demo não tem backup ([DEPLOY.md](DEPLOY.md)) | Meta: eventos e razão por pelo menos 5 anos (a confirmar com a regra do regulador de cada país), backup diário com restauração testada, logs 30 dias quentes e 1 ano frios, traces 7 dias, métricas 13 meses | Backup e restauração ensaiada; armazenamento frio para logs; política de retenção por tipo de dado; o backup precisa respeitar o apagamento por chave ([HARDENING.md](HARDENING.md)) |
| RNF-09 | Bancos de dados e por quê | EventStoreDB para os eventos de conta (stream por agregado, revisão esperada, assinatura). MongoDB para projeções e documentos de leitura, identidade e revogação. Postgres para o que precisa de transação e restrição: razão, estado da saga, outbox, inbox. Kafka para eventos entre serviços. Redis para cache quente, sessões do BFF e avisos entre instâncias | Meta: cada armazenamento com um dono, um motivo e um plano de backup | Revisar o motivo de cada um quando a carga real aparecer; ver o texto abaixo da tabela |
| RNF-10 | Cache e Redis | Cache quente do saldo com TTL de 5 s, escrita só se a revisão for maior (script Lua), timeout de 250 ms e disjuntor de 3 falhas por 5 s; Redis fora do ar cai para o Mongo sem erro. Sessões do BFF no Redis falham fechado (503) ([CACHE-QUENTE.md](CACHE-QUENTE.md), [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)) | Meta: taxa de acerto acima de 90% nas leituras de saldo, Redis com réplica para as sessões | Redis com réplica ou gerenciado; cota por tenant no Redis (backlog) |
| RNF-11 | Banco vetorial | Não existe e não é necessário hoje: nenhum requisito funcional pede busca por semelhança. As ferramentas de agente leem dados estruturados do razão por GET | Meta: só adotar com um requisito que peça (por exemplo, busca semântica em atendimento) | Se aparecer, começar por `pgvector` no Postgres que já existe antes de um serviço dedicado |

**SQL ou NoSQL, e por quê.** O razão está em Postgres porque dinheiro precisa de transação, restrição e consulta relacional: um lançamento grava várias linhas que somam zero, ou nenhuma. Os eventos de conta estão no EventStoreDB porque o modelo é um log por agregado com controle de concorrência otimista nativo (revisão esperada) e assinatura para projetar. As projeções estão no Mongo porque são documentos de leitura descartáveis, com o formato da tela, e podem ser reconstruídas. Kafka carrega eventos entre serviços com ordem por chave. Nenhuma dessas escolhas foi comparada sob carga com uma alternativa; elas seguem o modelo de dados, não um benchmark.

### 3.3 Mensageria, escala e proteção contra sobrecarga

| Id | Tema | Hoje (medido, com fonte) | Meta (alvo, não medida) | Evolução |
|---|---|---|---|---|
| RNF-12 | Mensageria | Outbox na mesma transação do dado, inbox para consumo idempotente, dead letter depois de `MaxAttempts`, entrega pelo menos uma vez. Tópicos com 6 partições, fator de replicação 1, chave igual ao id do agregado. A mesma suíte de contrato roda em Kafka e no Service Bus simulado ([MENSAGERIA.md](MENSAGERIA.md)) | Meta: fator de replicação 3 com `min.insync.replicas` 2, atraso de consumo abaixo de 10 s no pico | Teste de ordem por conta com rebalance provocado (backlog); escala dos consumidores pelo atraso |
| RNF-13 | Balanceamento e escala horizontal | Uma réplica de cada serviço (`deploy/k8s/*.yaml` com `replicas: 1`; VPS de um nó). O executor de sagas roda 32 em paralelo por processo e confere a versão entre processos. O SSE avisa outras instâncias pelo Redis. Vários nós não foram medidos | Meta: pelo menos 2 réplicas de cada serviço sem estado atrás de um balanceador, escala automática | KEDA pelo atraso do Kafka (backlog); limitador compartilhado; teste de carga em vários nós |
| RNF-14 | Multi-tenancy e vizinho barulhento | Isolamento de aplicação e de read model: tenant do token em todo comando, evento e consulta, 404 igual entre tenants, testes de isolamento ([MULTITENANCY.md](MULTITENANCY.md)). Armazenamento compartilhado. Contra o vizinho barulhento hoje: teto de 2.000 sagas em andamento por tenant (100 na demo) e limite por chamador | Meta: nenhum tenant consome mais que a sua cota; um tenant grande pode ir para uma célula própria sem parar | Cota por tenant no Redis; razão por tenant com célula dedicada e migração provada pela soma do razão (backlog) |
| RNF-15 | Limite de taxa e cotas | Por chamador, em janela deslizante: 600 por minuto global e 120 por minuto de escrita; no Identity, por endereço: login 10, cadastro 5, refresh 30 por minuto. Na demo é mais apertado (login 6, escrita 60). O estado fica na memória de cada instância, então com N réplicas o limite é N vezes maior ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md), [DEPLOY.md](DEPLOY.md)). Medido: o orçamento é exato por cliente, 598 de 600 leituras e 120 de 120 escritas ([CARGA.md](CARGA.md)) | Meta: cota por tenant e por plano, compartilhada entre réplicas, com cabeçalhos de cota restante | Contador compartilhado no Redis (backlog); limite por e-mail compartilhado (dívida) |
| RNF-16 | Proteção contra sobrecarga e sala de espera virtual | Existe: 429 com `Retry-After`, teto de escritas simultâneas (128 por padrão, 503 rápido em até 1 s), admissão de transferências (503 acima de 5.000 sagas em andamento) e degradação de leitura ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)). Não existe sala de espera virtual | Meta: num pico previsível (dia de folha, campanha), absorver a fila na borda em vez de recusar, sem perder a ordem de chegada | Ver o desenho da sala de espera abaixo da tabela. Só desenho |

**Sala de espera virtual (só desenho, não construída).** É a fila de entrada que bilheterias usam em vendas de ingresso: em vez de 503 para todos no pico, a borda coloca o excedente numa fila e deixa entrar a uma taxa que o sistema aguenta. Como funcionaria aqui: (1) o BFF mede a taxa de admissão por tenant contra uma meta (por exemplo, a vazão sustentada da saga); (2) acima dela, a sessão recebe um bilhete assinado com posição e validade curta, guardado no Redis, e o console mostra a posição; (3) a cada segundo o BFF admite os N bilhetes mais antigos; (4) a `Idempotency-Key` continua valendo, então quem sai da fila repete a mesma intenção sem duplicar; (5) chamadas de serviço e leituras não entram na fila. O que já existe e seria reaproveitado: o 503 com `Retry-After`, o teto por tenant e as sessões no Redis.

### 3.4 Região, segurança, operação e custo

| Id | Tema | Hoje (medido, com fonte) | Meta (alvo, não medida) | Evolução |
|---|---|---|---|---|
| RNF-17 | Restrição geográfica e residência de dados | Não existe. Uma região, um nó na demo. O tenant tem moeda, fuso e idioma, não região. Nenhuma regra de "quem acessa de onde" | Meta: cada tenant declara a região dos seus dados e de onde aceita acesso; dado de um tenant do Reino Unido fica no Reino Unido | Campo `region` no catálogo de tenants; uma célula por região; regra de país na borda a partir do cabeçalho de país do CDN, com lista permitida por tenant, no mesmo estilo das regras de região de serviços de streaming |
| RNF-18 | Segurança: autenticação e autorização | JWT com access token de 5 minutos, refresh rotativo com detecção de reuso, TOTP, Keycloak opcional por JWKS. Papéis cliente, operador, administrador e serviço, mais o tenant. Navegador nunca vê token (BFF, cookie `__Host-`, `HttpOnly`, `SameSite=Strict`). CSRF por cabeçalho próprio e lista de origens ([SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md)) | Meta: MFA obrigatório para equipe, rotação de chaves de assinatura, revisão de acesso periódica | Rotação de chave e federação no Keycloak; fechar as divergências de autorização do `CONTRACT-FINDINGS.md` |
| RNF-19 | Segredos e auditoria | Segredos só por variável de ambiente; varredura de 14 padrões no gancho de pré-commit e no CI (`scripts/secret-scan.sh`). Auditoria dos agentes em cadeia de hash, que detecta alteração, remoção e troca de ordem. Itens de operação guardam o histórico. Nenhum e-mail, documento, token ou saldo em log ou trace | Meta: cofre de segredos com rotação, trilha de auditoria de toda ação de equipe, retenção definida | Cofre gerenciado; auditoria de equipe no mesmo formato da dos agentes |
| RNF-20 | Observabilidade | Local: Grafana em http://localhost:3100, Prometheus em http://localhost:9091, Jaeger em http://localhost:16687, com `make up-tracing`. Sete alertas de falha silenciosa e cinco de SLO, versionados em `infra/observability/`. Traces em 6 serviços num só trace de 18 spans. Sem logs centralizados, sem paging real, e a demo pública não tem observabilidade ([OBSERVABILIDADE.md](OBSERVABILIDADE.md)) | Meta: logs, métricas e traces num só lugar, com retenção de produção e alerta que chega a uma pessoa | Coletor OpenTelemetry exportando para uma plataforma gerenciada de logs e APM (da classe de Datadog ou Splunk) ou para Grafana com Loki e Tempo; amostragem de traces |
| RNF-21 | Forma de conformidade | Não certificado. O lab mostra a forma dos controles: razão que só cresce, apagamento por destruição da chave (crypto-shredding), dado pessoal fora de log e trace, menor privilégio para agentes, auditoria em cadeia ([HARDENING.md](HARDENING.md)) | Meta: controles prontos para uma auditoria externa, não uma certificação afirmada | Mapear cada controle para a norma aplicável quando houver um produto real; ver a matriz do README |
| RNF-22 | Custo | Memória: os tetos da demo somam cerca de 2,8 GB e o consumo medido logo depois do deploy foi de cerca de 1 GB ([DEPLOY.md](DEPLOY.md)). Custo em dinheiro: não medido. O custo do desenho Azure nunca foi calculado | Meta: custo por tenant visível e custo por transação conhecido | Etiqueta de tenant nos recursos; custo por célula; medir antes de decidir por réplicas |

## 4. Escopo

**Dentro do escopo.** Os requisitos funcionais da seção 2: contas com event sourcing, transferência por saga, razão em partidas dobradas, depósito a prazo, cartão, payout, conciliação e fila de operações, checkout por coreografia, identidade com BFF, multi-tenant e ferramentas de agente somente leitura.

**Fora do escopo.** Banco real e liquidação real, rede de cartão real e certificação com as bandeiras, KYC real, aprovação regulatória e autenticação forte de cliente, alta disponibilidade, vários nós, várias regiões, recuperação de senha, nuvem implantada.

**Premissas e restrições.**

- Uma região e um nó de cada coisa. A demo pública é uma VPS própria, com parte da pilha ([DEPLOY.md](DEPLOY.md)).
- Tudo o que é externo é simulado atrás de portas: FakeBank, rede de cartão, Service Bus, KYC e os adaptadores no estilo Plaid e Stripe.
- Os números são de uma máquina local, uma execução por modo ([CARGA.md](CARGA.md)).
- O que está provado, simulado e não provado é a matriz do README, que este documento não contradiz: [README.pt-BR.md](../README.pt-BR.md).

## 5. Backlog e roadmap de evolução

Esforço: P (poucos dias), M (cerca de uma semana), G (mais de uma semana), no mesmo critério do [ROADMAP-PRODUTO.md](ROADMAP-PRODUTO.md). Estado: **construído**, **em parte** ou **só desenho**.

| Ordem | Item | Requisito que move | Esforço | Estado |
|---|---|---|---|---|
| 1 | Objeto de valor `Money` em unidade menor, com moeda ISO 4217 e aritmética verificada ([DINHEIRO.md](DINHEIRO.md)) | RNF-06, RNF-07 | M | Em parte: construído e aplicado nas bordas de Accounts, Transfers e Ledger; Accounts ainda usa `decimal` na API, nos eventos, nas projeções e no Kafka |
| 2 | Cota por tenant no Redis, compartilhada entre réplicas | RNF-14, RNF-15 | M | Só desenho |
| 3 | Provedor de banco por tenant (escolher o adaptador de `IBankingProvider` pelo tenant) ([PROVEDORES.md](PROVEDORES.md)) | RNF-14, RF-13 | M | Em parte: construído e testado (rota por tenant que falha fechada, dois adaptadores, cliente, disjuntor e bulkhead por provedor, webhook por provedor, contrato da porta nos dois adaptadores); a demo e os contêineres seguem com um banco só, sem métricas por provedor e sem banco real |
| 4 | Razão respeitando o catálogo de tenants (moeda, limites e regras do `TenantCatalog`) | RNF-14, RF-09 | M | Só desenho |
| 5 | Bicep compilado no CI (`deploy/azure/main.bicep` nunca foi compilado) | RNF-13 | P | Só desenho |
| 6 | Razão por tenant com célula dedicada para um tenant grande, e migração provada pela soma do razão (vizinho barulhento) | RNF-14 | G | Só desenho |
| 7 | Conta quente com subcontas conciliadas, para espalhar a contenção de uma conta muito movimentada | RNF-02, RNF-06 | G | Só desenho |
| 8 | Reservas de saldo com expiração durável | RF-12, RNF-08 | M | Só desenho |
| 9 | Feed de eventos por tenant, `/v1/events?after=cursor` | RNF-12, RNF-14 | M | Só desenho |
| 10 | Escala por KEDA a partir do atraso do Kafka | RNF-03, RNF-13 | M | Só desenho |
| 11 | Teste de ordem por conta mais ensaio de rebalance | RNF-12 | M | Em parte (a ordem por chave está no contrato de broker; o rebalance não foi ensaiado) |
| 12 | Read-your-writes com `X-Min-Revision` | RNF-06 | M | Só desenho (o `version` já vem na resposta) |
| 13 | Exportação assíncrona de extrato com MinIO | RF-06, RNF-08 | M | Só desenho |

**Dívidas conhecidas.**

| Dívida | Onde está documentada | Esforço | Estado |
|---|---|---|---|
| Os serviços da demo pública são publicados à mão por `scripts/deploy-vps.sh`; não há pipeline que leve uma mudança dos serviços à VPS, então a demo pode ficar atrás do `main` | [DEPLOY.md](DEPLOY.md) | M | Em parte |
| `POST /transfers` sem `Idempotency-Key` responde 401 (a autenticação roda antes) em vez do erro de cabeçalho que o contrato declara | `docs-site/CONTRACT-FINDINGS.md` | P | Em parte |
| O teto de e-mails por endereço é por processo e em memória; com N réplicas vale N vezes | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | P | Em parte |
| Contas pendentes nunca expiram; não há limpeza das nunca confirmadas | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | P | Só desenho |

## O que este documento não prova

- As metas e as estimativas de demanda não foram medidas. Elas são alvos para guiar a evolução.
- Os números de "Hoje" vêm de uma execução local, um nó, sem repetição. Nenhum é capacidade de produção.
- Nenhum item do backlog marcado "só desenho" tem código ou teste.
