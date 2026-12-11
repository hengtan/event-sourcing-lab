<p align="center"><img src="assets/icon-app.svg" width="120" alt="Event Sourcing Lab"></p>

# Event Sourcing Lab

Plataforma de dinheiro multi-tenant e orientada a eventos, construída para estudar e demonstrar **event sourcing, CQRS, sagas, outbox, razão em partidas dobradas, conciliação e ferramentas seguras para agentes de IA** em .NET 9. Tudo o que é externo (banco, rede de cartão, barramento, KYC) é simulado atrás de portas, e este README diz exatamente onde a simulação deixa de valer.

English version: [README.md](README.md).

## O que está provado, simulado e não provado

| Área | Provado por teste ou execução real | Simulado | Não provado |
|---|---|---|---|
| Event sourcing e CQRS | Append com revisão esperada, snapshot, replay, upcasting e projeção reconstruída do stream, contra EventStoreDB e MongoDB reais | | |
| Sagas | Transferência orquestrada com compensação e pivot, reinício no meio sem débito duplo. Coreografia de 6 serviços sobre Kafka | | Comportamento sob carga contínua: medido uma vez, localmente; o executor de sagas conclui cerca de 30 por segundo enquanto o `POST /transfers` aceita cerca de 750, e ainda não há contrapressão ([docs/CARGA.md](docs/CARGA.md)) |
| Mensageria | Outbox, inbox, dead letter, correlation id e propagação de trace, contra Postgres e Kafka reais | Azure Service Bus (simulador em processo sob a mesma suíte de contrato) | O Service Bus real |
| Razão | Lançamentos balanceados, balancete soma zero, depósito a prazo e cartão como máquinas de estado | | Volumes de produção |
| Conciliação | Linhas do banco contra o razão, divergência vira item de operação, webhooks idempotentes | O banco (FakeBank, com falhas programáveis) | Um provedor BaaS real |
| Rede de cartão | Autorização, clearing, liquidação e estorno, clearing órfão e duplicado | A própria rede | Regras e prazos reais das bandeiras |
| Multi-tenant e acesso | Tenant vindo do token em todo comando, evento e consulta. Papéis. Testes de isolamento | Identidade (emissor interno) | Os testes de Keycloak precisam de um realm no ar e são pulados sem ele |
| Ferramentas para agentes | MCP sobre HTTP, tokens curtos com escopo, leitura somente GET, trilha com cadeia de hash, ao vivo em container | | Um cliente MCP de terceiros |
| Observabilidade | Traces em 6 serviços em containers, métricas, alertas de queima de SLO que chegaram ao Alertmanager e resolveram, testes de promtool | | Paging real, logs centralizados |
| Entrega | CI a cada push, varredura de segredo no hook e no CI, Kubernetes local (k3s) com segurança restrita e políticas de rede | | O desenho Bicep do Azure nunca foi compilado nem implantado. Imagens só publicam em tag de versão |
| Open banking, PSP, KYC | A suíte de contrato roda contra os simuladores | Adaptadores no estilo Plaid, Stripe e KYC | Os adaptadores de sandbox nunca rodaram, precisam das suas chaves |
| Desempenho e escala | Script de carga reproduzível e uma execução local: leitura, depósito e transferência em degraus de concorrência, com e sem o limitador. Números, pontos de saturação e ressalvas em [docs/CARGA.md](docs/CARGA.md) | | Capacidade. É uma máquina, um nó, Docker, degraus de 10 s, uma execução por modo. Vários nós e carga de produção não foram medidos |
| Conformidade | | | O lab mostra a forma dos controles, não uma certificação |

Última execução completa: cerca de 600 testes passaram, 17 foram pulados (Keycloak fora do ar, sandboxes sem chave, casos específicos de broker) e um teste de integração do Accounts falhou uma vez numa execução paralela e passou sozinho e em repetição. A causa é desconhecida e está aqui de propósito.

![Visão geral: clientes, BFF, serviços, dados e sistemas simulados](docs/imagens/diagramas/system-overview.png)

*Figura: quem fala com quem. Os rótulos dos diagramas estão em inglês, como os nomes no código.*

## Comece rápido

```bash
cp .env.example .env
make key              # cole em PRIVACY_MASTER_KEY
openssl rand -base64 48   # cole em AUTH_SIGNING_KEY
make up-agents        # EventStoreDB, Postgres, FakeBank, Ledger, AgentTools
make demo-product     # carga, depósito a prazo, cartão, conciliação, leitura do agente
make web              # o console em http://localhost:5173
make test
```

Abra o console por `localhost`, nunca por `127.0.0.1`, porque o CORS está fixado nele.

## Serviços

| Serviço | Porta | Papel |
|---|---|---|
| Accounts | 5080 | Contas event-sourced, read model no MongoDB |
| Orders, Inventory, Payments, Invoices, Notifications, Antifraud | 5081 a 5086 | Coreografia do checkout |
| Transfers | 5087 | Saga orquestrada de transferência |
| Identity | 5088 | Clientes, confirmação de e-mail, sessões e tokens |
| Mailpit | 8025 | Caixa de entrada local que recebe os e-mails de confirmação (SMTP 1025 dentro da rede do compose) |
| BFF | 5094 | Gateway da mesma origem do console: sessão em cookie HttpOnly, tokens só no servidor, proxy `/api/{serviço}`, proteção contra CSRF |
| Ledger | 5089 | Razão, depósitos, cartões, repasses, conciliação e itens de operação |
| FakeBank | 5090 | Banco simulado com falhas programáveis |
| FakeServiceBus | 5091 | Service Bus simulado |
| AgentTools | 5092 | Servidor MCP e trilha de auditoria dos agentes |
| AlertSink | 5093 | Recebe as rotas do Alertmanager na demo |

![Topologia de implantação: o lab público no ar, compose local, k3s e Azure](docs/imagens/diagramas/deployment.png)

*Figura: o lab público em lab.mocktstudio.com roda uma stack reduzida atrás do Caddy, com só o edge exposto. Compose, k3s e Azure são outros alvos, e o Azure não foi verificado.*

## Cadastro e confirmação de e-mail

`POST /customers` cria uma conta pendente e manda o link de confirmação por e-mail; a resposta é o mesmo 202 para endereço novo, pendente ou já cadastrado, e o dono de um endereço já cadastrado recebe um aviso de "você já tem uma conta". O token tem 256 bits, só o SHA-256 é guardado, vale uma vez e expira em `AUTH_EMAIL_CONFIRMATION_HOURS` (24 por padrão). O login recusa conta pendente com a mesma resposta de e-mail inexistente, então o cadastro deixou de dizer quais endereços existem. Localmente o e-mail vai para o Mailpit (`make up-bff`, depois http://localhost:8025); `make seed`, `make smoke`, a demo e os testes de navegador leem o token nele. Os provedores são `smtp` (configurado por ambiente, sem segredo em código nem em log) e um `fake` em memória que se recusa a subir em produção. O que é garantido e o que não foi provado está em [Segurança do Identity](docs/SEGURANCA-IDENTIDADE.md#5-confirmação-de-e-mail).

![Sequência da confirmação de e-mail](docs/imagens/diagramas/email-confirmation.png)

*Figura: cadastro, token de uso único e confirmação.*

## Tempo real

O console recebe push por Server-Sent Events: `GET /accounts/{id}/stream` (saldo e revisão a cada mudança do read model) e `GET /transfers/{id}/stream` (transições da saga até o estado terminal). Mesma autenticação, checagem de tenant e lista de revogação das leituras comuns, 5 streams abertos por cliente, heartbeat a cada 15 s, retomada por `Last-Event-ID`, e o stream fecha quando o token expira. O navegador abre com `fetch`, porque `EventSource` não manda `Authorization`, e volta ao polling antigo se o stream falhar. O notificador é em memória por padrão e tem adaptador de Redis Pub/Sub para várias instâncias (provado no nível do notificador, não com duas réplicas reais da API). Detalhes e limites em [Tempo real](docs/TEMPO-REAL.md).

![Sequência de Server-Sent Events com Last-Event-ID](docs/imagens/diagramas/realtime-sse.png)

*Figura: stream, heartbeat e retomada.*

## Documentação

| Documento | O que cobre |
|---|---|
| [Guia de entrevista (EN)](docs/INTERVIEW-EN.md) e [Demo de 10 minutos (EN)](docs/DEMO-EN.md) | A vaga mapeada para evidência, o roteiro e os exercícios de falha |
| [Aderência à vaga](docs/VAGA-FINTECH.md), [Roadmap do produto](docs/ROADMAP-PRODUTO.md) | O que falta, requisito por requisito, e as fases 12 a 22 |
| [Razão](docs/LEDGER.md), [Banco simulado](docs/BANCO-SIMULADO.md), [Cartões](docs/CARTOES-REDE.md), [Provedores](docs/PROVEDORES.md) | Lançamentos, portas e simuladores |
| [Multi-tenancy](docs/MULTITENANCY.md), [Autenticação](docs/AUTENTICACAO.md) | Isolamento por tenant, papéis, Keycloak |
| [Mensageria](docs/MENSAGERIA.md), [Dual write](docs/DUAL-WRITE.md) | Outbox, inbox, brokers |
| [Agentes](docs/AGENTES.md), [Regras de revisão](docs/REVIEW-RULES.md) | AGENTS.md, varredura de segredo, MCP, auditoria |
| [Entrega](docs/ENTREGA.md), [SLOs](docs/SLO.md), [Observabilidade](docs/OBSERVABILIDADE.md) | Imagens, k3s, Alertmanager, queima de orçamento, traces |
| [Conceitos](docs/CONCEITOS.md), [Arquitetura](docs/ARQUITETURA.md) | As ideias dos dois vídeos de origem |
| [Documentação visual](docs/DOCUMENTACAO-VISUAL.md) | Os diagramas, o conjunto de ícones e como regenerá-los |
| [Contrato do front](docs/FRONT-CONTRACT.md), [Design do front](docs/FRONT-DESIGN.md) | OpenAPI, client tipado, telas |
| [Tempo real](docs/TEMPO-REAL.md) | Streams SSE, autenticação, plano B e o que não está provado |
| [Cache quente e Redis](docs/CACHE-QUENTE.md) | Porta com adaptadores em memória e Redis, regra de consistência, falha aberta, latência medida |
| [Limites e degradação](docs/LIMITES-E-DEGRADACAO.md) | Um limitador para todos os serviços, contrato 429 e 503, teto de escritas, o que degrada e como |
| [Teste de carga](docs/CARGA.md) | Script reproduzível, números locais de um nó com ressalvas, onde saturou |
| [Atraso Kafka](docs/LAG-KAFKA.md) | Gauge de atraso, alerta, painel e limites |

## Estrutura

```
src/BuildingBlocks/    peças reutilizáveis: event store, idempotência, outbox, sagas, brokers, auth, tenancy, agentes
src/Services/          Accounts, Transfers, Checkout (6 serviços), Identity, Bff, Ledger, FakeBank, FakeServiceBus, AgentTools, AlertSink
tests/                 Unit, Architecture, Integration, Support
contracts/openapi/     um documento OpenAPI por serviço
clients/typescript/    client tipado gerado dos contratos
clients/web/           console React (Vite, TypeScript)
infra/ deploy/         docker-compose, Debezium, regras de observabilidade, Kubernetes e o desenho Bicep
scripts/               demo, varredura de segredo, auditoria de contrato, k3s
```

Engineering by MocktStudio.
