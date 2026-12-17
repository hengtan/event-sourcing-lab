<p align="center"><img src="assets/icon-app.svg" width="96" alt=""></p>

<h1 align="center">Event Sourcing Lab</h1>

<p align="center">Uma plataforma de dinheiro multi-tenant e orientada a eventos, em .NET 9, que você pode rodar, ler e quebrar de propósito.</p>

<p align="center"><a href="https://github.com/hengtan/event-sourcing-lab/actions/workflows/ci.yml"><img src="https://github.com/hengtan/event-sourcing-lab/actions/workflows/ci.yml/badge.svg?branch=main" alt="ci"></a> <a href="https://github.com/hengtan/event-sourcing-lab/actions/workflows/docs.yml"><img src="https://github.com/hengtan/event-sourcing-lab/actions/workflows/docs.yml/badge.svg?branch=main" alt="docs"></a></p>

<p align="center"><a href="https://lab.mocktstudio.com/docs/pt/">Documentação</a> &nbsp;·&nbsp; <a href="https://lab.mocktstudio.com">Demo ao vivo</a> &nbsp;·&nbsp; <a href="#comece-rápido">Comece rápido</a> &nbsp;·&nbsp; <a href="docs/ARQUITETURA.md">Arquitetura</a> &nbsp;·&nbsp; <a href="docs/MATRIZ-DE-PROVA.md">Matriz de prova</a> &nbsp;·&nbsp; <a href="README.md">English</a></p>

<br>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/imagens/live-console-dark.png">
    <img src="docs/imagens/live-console-light.png" alt="A página de contas do console web: o saldo total, duas contas correntes com a tendência de cada uma e as ações de transferir e depositar" width="820">
  </picture>
</p>

<p align="center"><sub>A página de contas do console web, como ela roda na demo ao vivo, com dados de demonstração. <a href="https://lab.mocktstudio.com">Abra a demo</a> ou <a href="https://lab.mocktstudio.com/docs/pt/">leia a documentação</a>.</sub></p>

<br>

O Event Sourcing Lab é um sistema rodando de verdade para estudar e demonstrar event sourcing, CQRS, sagas, outbox, razão em partidas dobradas, conciliação e ferramentas seguras para agentes de IA. Os clientes têm contas, o dinheiro passa por um razão, e tudo o que é externo (banco, rede de cartão, barramento, KYC) é simulado atrás de portas, então dá para exercitar todos os caminhos na sua máquina, inclusive aqueles em que o banco se comporta mal. A [matriz de prova](docs/MATRIZ-DE-PROVA.md) mostra exatamente onde a simulação deixa de valer.

## O que ele garante

- Cada mudança numa conta é guardada como um evento, por isso o saldo é a soma desses eventos, nunca uma coluna que alguém edita, e qualquer estado pode ser reconstruído a partir do stream.
- O dinheiro fica num razão em partidas dobradas no Postgres: todo lançamento soma zero, as tabelas recusam `UPDATE`, `DELETE` e `TRUNCATE`, o serviço conecta com um papel que não consegue mudar essas regras, e a conciliação compara os nossos livros com o extrato do banco.
- Repetir uma requisição não move o dinheiro duas vezes, porque o razão guarda cada `Idempotency-Key` no Postgres junto com os lançamentos que ela gerou e responde à repetição, mesmo num processo novo, com a resposta original, byte a byte. A [matriz](docs/MATRIZ-DE-PROVA.md) aponta o único arranjo em que isso ainda não está provado, o que usa células do razão.
- Uma transferência que falha no meio devolve o dinheiro sozinha: a saga compensa o que já tinha feito, e um reinício no meio do caminho nunca debita duas vezes.
- Os tenants não se misturam, já que o tenant vem do token em todo comando, evento e consulta, e os testes de isolamento garantem que continue assim.
- Os eventos chegam ao broker por um outbox e são aplicados por um inbox, com uma dead letter para os que insistem em falhar, tudo testado contra Postgres e Kafka reais.
- Um agente de IA só recebe ferramentas de leitura: MCP sobre HTTP, tokens curtos com escopo e uma trilha de auditoria com cadeia de hash.

## Comece rápido

Você precisa de Docker com Compose, `make`, `openssl`, `curl` e `python3`. O SDK do .NET 9 só entra para rodar os testes, e o Node.js para rodar o console.

```bash
make lab
```

Esse único comando leva um clone novo até o lab de pé, com dados, e abre o console em http://localhost:5173. Ele grava o `.env` com segredos novos (`make bootstrap`), confere tudo (`make doctor`), sobe os serviços e cria três bancos de demonstração. Entre como `ana@uk.demo.test`, `bruno@us.demo.test` ou `carla@br.demo.test`, com a senha `demo-password-123`. Rodar de novo é seguro e nunca troca um segredo que você já tem; o `make lab-stop` para o console e o `make down`, os contêineres. O [pipeline de CI](docs/PIPELINE-DE-CI.md#onboarding-em-um-comando) roda esse comando num checkout limpo a cada push.

Para ver o console no navegador, o `make up-transfers` sobe os mesmos serviços que a demo ao vivo roda (Identity, Accounts, Transfers e o BFF) e o `make web` o serve em `http://localhost:5173`, depois de um `npm ci` em `clients/typescript` e em `clients/web`. Abra por `localhost`, e não por `127.0.0.1`, porque o CORS está fixado nele. O `make test` roda a suíte, e o [roteiro de demo](docs/DEMO.md) traz o passo a passo de dez minutos e os exercícios de falha. Se preferir não rodar nada, o mesmo console está no ar em https://lab.mocktstudio.com.

## Visão geral

![Visão geral: clientes, BFF, serviços, dados e sistemas simulados](docs/imagens/diagramas/system-overview.pt.png)

*Figura: quem fala com quem. Fonte: docs/diagramas/fontes/system-overview.json, gerada em português (`.pt.png`) e em inglês (`.png`).*

## Continue lendo

| Leia | Para |
|---|---|
| [Requisitos](docs/REQUISITOS.md) | Requisitos funcionais e não funcionais, escopo e backlog de evolução, cada item com a sua prova ou marcado como meta |
| [Arquitetura](docs/ARQUITETURA.md) | O quadro geral: escrita, leitura, projeções, sagas e outbox |
| [Razão](docs/LEDGER.md) e [Saga de transferência](docs/SAGA-CHECKOUT.md) | A fonte da verdade do dinheiro, e o que acontece quando uma transferência falha no meio |
| [Matriz de prova](docs/MATRIZ-DE-PROVA.md) | Área por área, o que um teste ou uma execução real prova, o que é simulado e o que nunca foi conferido |
| [Índice da documentação](docs/README.md) | Todos os documentos por tema, em português e em inglês, com o glossário e os fluxogramas para iniciantes |
| [Site de documentação](https://lab.mocktstudio.com/docs/pt/) | Um tour de nove passos, as decisões, um conjunto de páginas por módulo e uma referência da API que você chama da própria página |

<details>
<summary>Serviços e portas</summary>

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

![Topologia de implantação: o lab público no ar, compose local, k3s e Azure](docs/imagens/diagramas/deployment.pt.png)

*Figura: o lab público em lab.mocktstudio.com roda uma stack reduzida atrás do Caddy, com só o edge exposto. Compose, k3s e Azure são outros alvos, e o Azure não foi verificado.*

</details>

<details>
<summary>Estrutura do repositório</summary>

```
src/BuildingBlocks/    peças reutilizáveis: event store, idempotência, outbox, sagas, brokers, auth, tenancy, agentes
src/Services/          Accounts, Transfers, Checkout (6 serviços), Identity, Bff, Ledger, FakeBank, FakeServiceBus, AgentTools, AlertSink
tests/                 Unit, Architecture, Integration, Support
contracts/openapi/     um documento OpenAPI por serviço
clients/typescript/    client tipado gerado dos contratos
clients/web/           console React (Vite, TypeScript)
infra/                 docker-compose, conector Debezium, regras de observabilidade
deploy/                manifestos Kubernetes e o desenho Bicep para o Azure
scripts/               demo, varredura de segredo, auditoria de contrato, k3s
docs/  assets/         documentação, ícones, prompts de imagem
```

Os testes de arquitetura travam as regras de dependência: o domínio não conhece a infraestrutura, os building blocks não conhecem os serviços e os contratos não dependem de nada.

</details>

## O que está provado

| Situação | O quê |
|---|---|
| Provado por teste ou execução real | Event sourcing e CQRS contra EventStoreDB e MongoDB reais, a saga de transferência e a coreografia de seis serviços sobre Kafka, outbox, inbox e dead letter contra Postgres e Kafka reais, o razão em partidas dobradas com conciliação e mensagens de cartão, o isolamento entre tenants, as ferramentas para agentes sobre MCP, traces, métricas e alertas de SLO, e um CI que constrói cada imagem uma vez por commit |
| Simulado | O banco (FakeBank, com falhas programáveis), a rede de cartão, o Azure Service Bus, os adaptadores de open banking, de pagamento e de KYC, o emissor de identidade (do próprio lab) e o plantão |
| Não provado | Um banco, uma bandeira ou um Service Bus de verdade, volumes de produção e capacidade além de uma execução local de carga num nó só, o desenho do Azure (nunca implantado), as partes do pipeline de entrega que estão escritas mas ainda não rodaram, e qualquer certificação de conformidade |

Na execução de referência, a [execução 49742338893 do CI](https://github.com/hengtan/event-sourcing-lab/actions/runs/49742338893), de 16 de dezembro de 2026, 4.302 execuções de teste passaram, 334 foram puladas e nenhuma falhou. A [matriz completa](docs/MATRIZ-DE-PROVA.md) vai área por área, com todas as ressalvas e a única falha de teste que ainda não conseguimos explicar.

Engineering by [MocktStudio](https://mocktstudio.com).
