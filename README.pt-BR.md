<p align="center"><img src="assets/icon-app.svg" width="120" alt="Event Sourcing Lab"></p>

# Event Sourcing Lab

Uma plataforma de dinheiro multi-tenant e orientada a eventos, em .NET 9, que você pode rodar, ler e quebrar de propósito. Ela existe para estudar e demonstrar **event sourcing, CQRS, sagas, outbox, razão em partidas dobradas, conciliação e ferramentas seguras para agentes de IA**. Tudo o que é externo (banco, rede de cartão, barramento, KYC) é simulado atrás de portas, e este README mostra exatamente onde a simulação deixa de valer.

English version: [README.md](README.md). Os documentos técnicos em inglês ficam em [docs/en/](docs/en/) e o glossário PT/EN em [docs/en/GLOSSARY.md](docs/en/GLOSSARY.md), mas a maior parte dos documentos de `docs/` está em português.

## O que é, em três linhas

1. Os clientes têm contas, e cada mudança numa conta é guardada como um **evento** (event sourcing). Por isso o saldo é a soma desses eventos, nunca uma coluna que alguém edita.
2. O dinheiro fica num **razão em partidas dobradas** no Postgres: todo lançamento soma zero, as tabelas recusam UPDATE e DELETE, e uma conciliação compara os nossos livros com o banco.
3. Tudo o que é externo (banco, rede de cartão, barramento, KYC) é **simulado atrás de portas**, e a matriz abaixo mostra exatamente onde a simulação deixa de valer.

## Por onde começar

| Você tem | Leia, nesta ordem |
|---|---|
| **Antes de tudo** | [Requisitos](docs/REQUISITOS.md) ([EN](docs-site/translations/en/requisitos.md)): requisitos funcionais e não funcionais, escopo e backlog de evolução, cada item com a sua prova ou marcado como meta |
| **5 minutos** | A matriz de prova abaixo e o diagrama de visão geral |
| **12 minutos** | [O roteiro de 12 minutos](https://lab.mocktstudio.com/docs/pt/walkthrough/): cinco paradas pela demo ao vivo, com cada afirmação ligada ao teste que a prova ou a um número medido |
| **30 minutos** | [Arquitetura](docs/ARQUITETURA.md), [Razão](docs/LEDGER.md), [Saga de transferência](docs/SAGA-CHECKOUT.md), [Multi-tenancy](docs/MULTITENANCY.md), e rode `make demo-product` ([Demo](docs/DEMO.md)) |
| **Mergulho** | [Demo de 10 minutos](docs/DEMO.md), depois os documentos por tema no índice abaixo e os testes citados em cada um |
| **Termos para iniciantes** | [Glossário PT/EN](docs/en/GLOSSARY.md) e os dois fluxogramas simples: [um depósito, passo a passo](docs/imagens/diagramas/a-deposit-step-by-step.pt.png) e [uma transferência e o que acontece quando falha](docs/imagens/diagramas/a-transfer-and-what-happens-when-it-fails.pt.png) |

![Um depósito, passo a passo](docs/imagens/diagramas/a-deposit-step-by-step.pt.png)

## O que está provado, simulado e não provado

| Área | Provado por teste ou execução real | Simulado | Não provado |
|---|---|---|---|
| Event sourcing e CQRS | Append com revisão esperada, snapshot, replay, upcasting e projeção reconstruída do stream, contra EventStoreDB e MongoDB reais | | |
| Sagas | Transferência orquestrada com compensação e pivot, reinício no meio sem débito duplo. Coreografia de 6 serviços sobre Kafka | | Comportamento sob carga contínua: medido uma vez, localmente; o executor de sagas conclui cerca de 30 por segundo enquanto o `POST /transfers` aceita cerca de 750, e ainda não há contrapressão ([docs/CARGA.md](docs/CARGA.md)) |
| Mensageria | Outbox, inbox, dead letter, correlation id e propagação de trace, contra Postgres e Kafka reais. No caminho do dinheiro do checkout, o contêiner do Kafka morto por 60 segundos com pedidos chegando sem parar e uma instância de Payments congelada com SIGSTOP no meio de uma cobrança terminam com cada pedido cobrado uma vez e todo outbox vazio ([docs/MENSAGERIA.md](docs/MENSAGERIA.md)) | Azure Service Bus (simulador em processo sob a mesma suíte de contrato) | O Service Bus real. Um cluster de três brokers com replicação, uma partição de rede e um zumbi que fica congelado além das tentativas do consumidor. Uma queda do broker menor que uns 2 minutos não levanta alerta |
| Razão | Lançamentos balanceados, balancete soma zero, depósito a prazo e cartão como máquinas de estado. Dezesseis comandos de dinheiro (autorizar, capturar, liquidar, estornar e devolver no cartão; colocar, capturar, liberar e expirar uma reserva; abrir, avançar, resgatar e cancelar um depósito; pedir e avançar um payout) derrubados ou pausados pela API em cada ponto nomeado do caminho de escrita enquanto um pedido rival roda: o pedido interrompido termina com o sucesso que lhe era devido quando o efeito dele aconteceu e com a recusa quando não aconteceu, toda repetição devolve os mesmos bytes, e o razão e os streams de eventos continuam concordando. Um teste de propriedade roda sequências geradas de cartão, reserva, payout, repetição, reinício e corrida contra um modelo de referência, em memória e no Postgres, a cada push e por 10 minutos por livro toda noite, e encolhe a falha aos poucos passos que a causam ([LEDGER.md](docs/LEDGER.md)) | | Volumes de produção. Com células, a repetição só reconhece o próprio efeito pela chave gravada no evento. Crédito em carteira e eventos de banco ficam fora da matriz de pontos de falha, e ali o crash é simulado dentro do processo. No teste de propriedade, eventos e chaves de idempotência ficam em memória, e nenhum processo morre no meio de um comando |
| Conciliação | Linhas do banco contra o razão, divergência vira item de operação, webhooks idempotentes. Dentro do razão, lançamentos contra streams de eventos: uma captura derrubada entre o lançamento e o evento deixa exatamente um `JournalWithoutEvent`, adotado uma vez depois da carência e com a segunda rodada limpa, e um evento sem lançamento feito à mão vira item de operação, nunca correção automática, contra EventStoreDB e Postgres reais ([LEDGER.md](docs/LEDGER.md#conciliação-interna-entre-o-razão-e-os-streams)) | O banco (FakeBank, com falhas programáveis) | Um provedor BaaS real. A conciliação interna depois de um restore de verdade, e o custo dela com um histórico grande |
| Rede de cartão | Autorização, clearing, liquidação e estorno, clearing órfão e duplicado. Escopo PCI como invariante: nenhum contrato ou tipo nosso tem campo de número de cartão, código de segurança ou trilha, um número de cartão ou dado de trilha no estabelecimento ou na `reference` da compra no cartão, da autorização de cartão ou da reserva recebe 400 `card.data_rejected`, e a varredura das respostas, logs, spans e eventos do fluxo de cartão, mais o stream cru do EventStoreDB, o Mongo e o Kafka no CI, não acha nenhum ([Escopo PCI](docs/ESCOPO-PCI.md)) | A própria rede | Regras e prazos reais das bandeiras. Dado de cartão fora dos campos livres do fluxo de cartão, o Postgres do razão varrido depois de uma tentativa com cartão, os logs da demo, cofre de tokenização e qualquer avaliação PCI DSS |
| Multi-tenant e acesso | Tenant vindo do token em todo comando, evento e consulta. Papéis. Testes de isolamento. Autorização negada por padrão: rota sem política exige token, um host sem autenticação configurada recusa toda rota que não é anônima em vez de rodar aberto, e um teste de arquitetura percorre as rotas dos doze hosts construídos sobre o `Lab.Web` ou o `Lab.Auth` e falha com a que não está protegida nem é uma rota anônima revisada. Nos contêineres, lançamentos, linhas, saldos e fila de operações do razão têm row level security forçada, então o próprio Postgres devolve só o tenant que a transação declara e recusa com 42501 a escrita para outro ([Razão](docs/LEDGER.md)). Em Accounts, Transfers, Identity e BFF, o limite por chamador e os limites por endereço do Identity (login, cadastro e e-mail) são contados uma vez só no Redis para todas as réplicas, cada resposta traz os cabeçalhos `RateLimit-Policy` e `RateLimit` do draft da IETF e, com o Redis fora, cada réplica fica com 1/N de cada regra, então três instâncias ainda deixam passar o limite uma vez ([Limite de taxa distribuído](docs/LIMITE-DE-TAXA-DISTRIBUIDO.md)) | Identidade (emissor interno) | Os testes de Keycloak precisam de um realm no ar e são pulados sem ele. As leituras do checkout (estoque, pagamento, nota, notificação, antifraude) exigem token, mas não conferem de quem é o pedido. A row level security cobre só essas quatro tabelas do razão, não os armazenamentos dos outros serviços, e ainda não rodou na VPS. O limite compartilhado não rodou com réplicas em máquinas diferentes, o N do 1/N vem da configuração e não das réplicas de pé, e o limite por e-mail ainda conta por instância. |
| Ferramentas para agentes | MCP sobre HTTP, tokens curtos com escopo, leitura somente GET, trilha com cadeia de hash, ao vivo em container | | Um cliente MCP de terceiros |
| Observabilidade | Traces em 6 serviços em containers, métricas, alertas de queima de SLO que chegaram ao Alertmanager e resolveram, testes de promtool. Rota, agrupamento, inibição e aviso de resolução testados contra o Alertmanager em execução, e uma requisição achada no Loki pelo correlation id | O plantão (um receptor de webhook de teste) | Paging real, retenção de logs além de 72 horas num disco local |
| Entrega | CI a cada push, varredura de segredo no hook e no CI, onde ela roda com os outros guardrails antes de qualquer imagem ser construída ou publicada, um check agregado por workflow (`ci-ok`, `docs-ok`) que fica vermelho com job falho, cancelado ou pulado, Kubernetes local (k3s) com segurança restrita e políticas de rede, Bicep do Azure compilado e verificado pelo linter no CI, cada imagem construída uma vez por commit, testada pelo digest nos pull requests e promovida no `main`, o console e uma imagem de release (compose, Caddyfile, seed, smoke e `release.json` do commit) construídos no CI e buscados ali sem credencial ([pipeline de CI](docs/PIPELINE-DE-CI.md)). Toda imagem que o CI publica, a de release inclusive, ganha um SBOM SPDX anexado como atestação e uma assinatura keyless do cosign presa ao `ci.yml`, ao ref e ao commit, conferida no mesmo run (o run 49870240253 conferiu os 20 digests), e uma assinatura de outro branch ou de outro commit reprova a conferência ([cadeia de suprimentos](docs/PIPELINE-DE-CI.md#cadeia-de-suprimentos-sbom-assinatura-e-dependabot)). Um guarda obriga todo workflow a prender as actions pelo SHA do commit, a não deixar o token no checkout, a ter tempo máximo em todo job e a pedir cada escopo de escrita pelo nome no job que o usa, nunca para o workflow inteiro nem como `write-all`. Depois do tráfego de ponta a ponta, o CI pergunta à pilha rodando se o razão fecha em cada tenant da demonstração, se sobrou linha presa no outbox e se alguma mensagem foi parar num tópico de dead letter, e um job de pilha que falha guarda o log completo de cada contêiner como artefato. Um pull request que quebra um contrato OpenAPI, como campo removido ou enum estreitado, deixa a checagem de contrato vermelha, a menos que traga o rótulo `api-breaking-change` e uma entrada no [changelog da API](docs/en/API-CHANGELOG.md). Todo erro que o framework responde sozinho (corpo que não casa com a operação, token ausente ou recusado, papel sem permissão, rota inexistente, método errado, tipo de mídia errado) sai com corpo `application/problem+json` e um código estável no `title`, e os contratos declaram isso ([contrato do front](docs/FRONT-CONTRACT.md#erros)). Todo código de erro estável que os serviços respondem está num catálogo gerado do código-fonte (`contracts/errors/catalog.json`, [códigos de erro](docs/CODIGOS-DE-ERRO.md)), para o qual os contratos apontam e que o cliente tipado exporta como tipo, e o CI falha quando um código respondido falta no catálogo ou quando o catálogo lista um código que ninguém responde mais. Uma exceção que nenhum handler previa responde 500 com `server.error`, e não com o título padrão do framework. O compose da VPS roda todo contêiner com raiz somente leitura, sem capacidade do kernel, com no-new-privileges, limites de processos e de memória e usuário que não é root, e as imagens de terceiros ficam presas por digest: uma checagem de política falha em qualquer lacuna, e o CI sobe essa mesma stack, inspeciona cada contêiner e roda o smoke público contra ela. As capturas do console na home da documentação são redesenhadas pelo `make screenshots` com os dados de demonstração que os testes de navegador usam, e a checagem da documentação falha, dizendo qual arquivo, quando o código do console de uma tela capturada, incluindo o shell em volta dela, muda depois da captura ([pipeline de CI](docs/PIPELINE-DE-CI.md)). Um comando, `make lab`, leva um checkout limpo até o console com dados a cada push, com login de verdade de cada um dos três clientes de demonstração, e uma segunda execução mostra que nada é escrito para nenhum deles | O deploy da VPS volta pelo digest quando os health checks ou o smoke falham, e volta sob demanda com `LAB_ROLLBACK=1` para um alvo que só anda depois que uma release passa nos health checks e no smoke (um deploy da documentação o segura por um deploy). Uma execução que falha, perde a conexão ou é interrompida nunca apaga a release que substituiu enquanto ela ou outra provada não estiver no ar, e o `LAB_RESTORE_KEPT=1` a devolve. Cada release vai para um log que só cresce. O deploy roda no servidor a partir do commit promovido exato, por um hook que só aceita `deploy <sha>` e `status`, busca sozinho a imagem de release promovida e recusa commit fora do `main`, commit que o CI nunca promoveu ou mais velho que o do ar, e o smoke público completo dentro do deploy o derruba e aciona o rollback. O `make deploy-test` roda os scripts de deploy e o hook de verdade no CI contra um servidor falso em 63 cenários, com conexões ssh derrubadas e sinais de verdade ([deploy](docs/DEPLOY.md)). No `main`, o `promote` conferiu todas as assinaturas, marcou a imagem de release como `promoted-<commit>` e a buscou de volta só pelo commit no run 49911782714. Um workflow `deploy` que entrega cada `main` verde por esse hook, a partir de um environment `production` com host key fixado, é preso por uma guarda no CI ao seu portão, a permissões só de leitura, a um grupo de concorrência que nunca cancela um deploy e à ausência de expressões dentro do script, e o `make cd-test` roda o script dele contra um ssh falso em 38 cenários ([do commit à produção](docs-public/content/pt/delivery.md)) | O desenho Bicep do Azure nunca foi implantado (sem assinatura, então sem `what-if`). A regra do `main` ainda não exige `ci-ok` nem `docs-ok`, então um pull request vermelho ainda pode ser mesclado. A tag de versão, o caminho de pull request de fork, o deploy da VPS pelo digest, o rollback dele e o hook de deploy estão escritos, mas ainda não rodaram, assim como a busca de uma release feita pelo próprio servidor. O hook não está instalado no servidor, e o deploy automático está pronto, não ligado: o workflow `deploy` fica inerte até a preparação única do dono e nunca rodou. O hook limita o que a chave consegue pedir, não o que um commit no `main` consegue fazer, já que o deploy roda o código desse commit com um usuário que usa o Docker no servidor. Os caminhos vermelho e de exceção do portão de contrato estão provados pelos testes dele e por uma repetição do histórico dos contratos, ainda não por um pull request de quebra real. A checagem não é obrigatória no `main`, então o portão vermelho não impede o merge sozinho, e os cabeçalhos `Deprecation` e `Sunset` não estão ligados. Uma requisição que o Kestrel recusa antes de a aplicação rodar, como um header com caractere de controle, ainda recebe um 400 sem corpo. O Dependabot está configurado para atualizações semanais agrupadas de NuGet, npm, imagens base e actions, mas o GitHub só lê o arquivo depois que ele chega ao `main`, então ainda não abriu nenhum pull request. O deploy da VPS só confere as assinaturas quando a máquina que roda os passos dele (pelo hook, o próprio servidor) tem o cosign, e nenhuma varredura de CVE nem atestação de provenance roda no CI. Os contratos apontam para o catálogo de erros, mas não listam quais códigos cada operação pode devolver, e os hosts auxiliares que não usam o `AddLabWeb` (o gateway, o monólito legado e os simuladores) ainda respondem a uma exceção inesperada com o título padrão do framework. Os contêineres endurecidos chegam ao servidor de verdade no próximo deploy, que roda lá a mesma conferência de contêineres. O tempo do `make lab` num notebook: o CI puxa as imagens pelo digest, enquanto a primeira execução na sua máquina as constrói, e nenhum navegador abre no CI. Um seed que morreu no meio, um e-mail sem confirmar e uma nova execução dentro do atraso da projeção estão provados contra serviços falsos, não contra a pilha real |
| Open banking, PSP, KYC | A suíte de contrato roda contra os simuladores | Adaptadores no estilo Plaid, Stripe e KYC | Os adaptadores de sandbox nunca rodaram, precisam das suas chaves |
| Desempenho e escala | Script de carga reproduzível e uma execução local: leitura, depósito e transferência em degraus de concorrência, com e sem o limitador. Números, pontos de saturação e ressalvas em [docs/CARGA.md](docs/CARGA.md) | | Capacidade. É uma máquina, um nó, Docker, degraus de 10 s, uma execução por modo. Vários nós e carga de produção não foram medidos |
| Conformidade | | | O lab mostra a forma dos controles, não uma certificação |

Na execução de referência, a [execução 49742338893 do CI](https://github.com/hengtan/event-sourcing-lab/actions/runs/49742338893), de 16 de dezembro de 2026, 4.302 execuções de teste passaram, 334 foram puladas e nenhuma falhou, contando todas as etapas do CI que relatam testes um a um. Os [requisitos](docs/REQUISITOS.md#a-execução-de-referência) detalham essa execução por etapa, e a maioria dos pulos é de testes que precisam de infraestrutura e passam num job de integração da mesma execução. Um teste de integração do Accounts falhou uma vez numa execução paralela e depois passou sozinho e na repetição. Ainda não sabemos a causa, e ele está listado aqui de propósito.

![Visão geral: clientes, BFF, serviços, dados e sistemas simulados](docs/imagens/diagramas/system-overview.pt.png)

*Figura: quem fala com quem. Os diagramas existem em português (`.pt.png`) e em inglês (`.png`).*

## Comece rápido

```bash
make lab
```

Esse único comando leva um clone novo até o lab de pé, com dados e o console aberto. Ele grava o `.env` com segredos novos (`make bootstrap`), confere suas ferramentas e esses segredos (`make doctor`), sobe a infraestrutura e todos os serviços que o console chama, cria três bancos de demonstração, sobe o console em segundo plano, faz login dos três clientes de demonstração através dele e abre http://localhost:5173. Entre como `ana@uk.demo.test`, `bruno@us.demo.test` ou `carla@br.demo.test`, com a senha `demo-password-123`. Rodar de novo não estraga nada: ele nunca troca um segredo que você já tem, não escreve nada para um cliente cujos cinco lançamentos já estão no razão, termina um seed que uma execução anterior deixou pela metade e reaproveita o console que já está rodando. O `make lab-stop` para o console e o `make down` para os contêineres. O [pipeline de CI](docs/PIPELINE-DE-CI.md#onboarding-em-um-comando) roda esse comando num checkout limpo a cada push e registra quanto ele leva.

Se você prefere ir passo a passo, a demo do ciclo do dinheiro precisa de uma pilha menor:

```bash
make bootstrap        # .env com todos os segredos obrigatórios; um valor que já existe nunca é trocado
make up-agents        # EventStoreDB, Postgres, FakeBank, Ledger, AgentTools
make demo-product     # carga, depósito a prazo, cartão, conciliação, leitura do agente
make web              # o console em http://localhost:5173
make test
```

Abra o console por `localhost`, e não por `127.0.0.1`, porque o CORS está fixado nele. Se preferir não rodar nada, a demo pública está em https://lab.mocktstudio.com (veja [Demo pública](docs/DEPLOY.md)).

## Serviços e portas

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

![Topologia de implantação: o lab público no ar, compose local, k3s e Azure](docs/imagens/diagramas/deployment.pt.png)

*Figura: o lab público em lab.mocktstudio.com roda uma stack reduzida atrás do Caddy, com só o edge exposto. Compose, k3s e Azure são outros alvos, e o Azure não foi verificado.*

## Índice da documentação

Quando aparece EN, existe uma versão em inglês em `docs/en/`.

### Arquitetura

| Documento | O que cobre |
|---|---|
| [Arquitetura](docs/ARQUITETURA.md) ([EN](docs/en/ARCHITECTURE.md)) | O quadro geral: escrita, leitura, projeções, sagas e outbox |
| [Conceitos](docs/CONCEITOS.md) | As ideias de event sourcing, CQRS e saga, em passos simples |
| [Orquestração vs coreografia](docs/ORQUESTRACAO-VS-COREOGRAFIA.md) ([EN](docs/en/ORCHESTRATION-VS-CHOREOGRAPHY.md)) | Duas formas de conduzir uma saga, comparadas com evidência |
| [Hardening](docs/HARDENING.md) | Versionamento de evento, destruição de dado pessoal, dead letter, correlation id |
| [Replay de eventos contra arquivos aprovados](docs/REPLAY-DE-EVENTOS.md) ([EN](docs/en/EVENT-REPLAY.md)) | Um corpus gravado e anonimizado de 88 eventos e 29 lançamentos, reprocessado no CI por todo projetor, dobra de agregado e upcaster, e comparado com arquivos aprovados |
| [Versionamento de eventos com dinheiro em unidade menor](docs/VERSIONAMENTO-DE-EVENTOS.md) ([EN](docs/en/EVENT-VERSIONING.md)) | Eventos de dinheiro do Accounts em `long` com moeda, upcaster que busca a moeda na abertura do stream e falha fechado quando o valor antigo não tem conversão exata |
| [Falha fechada](docs/FALHA-FECHADA.md) ([EN](docs/en/FAIL-CLOSED.md)) | Cada ponto que traduz resposta de banco, provedor ou rede, o que uma resposta incerta faz agora e como as somas do razão recusam estouro de 64 bits |
| [Cache stampede](docs/CACHE-STAMPEDE.md) ([EN](docs/en/CACHE-STAMPEDE.md)) | Cada leitura cache-aside, como falhas simultâneas da mesma chave dividem uma única carga por processo e como o TTL com jitter evita que chaves escritas juntas expirem juntas |
| [Níveis de isolamento](docs/NIVEIS-DE-ISOLAMENTO.md) ([EN](docs/en/ISOLATION-LEVELS.md)) | Atualização perdida, write skew, leitura não repetível e o último ingresso vendido duas vezes reproduzidos no Postgres, a correção de cada um e como o razão e as reservas mantêm suas garantias sob transações concorrentes |
| [Concorrência e paralelismo](docs/CONCORRENCIA-E-PARALELISMO.md) ([EN](docs/en/CONCURRENCY-AND-PARALLELISM.md)) | I/O bound contra CPU bound no código: a cotação de câmbio que espera três provedores juntos e o portão que limita quantos hashes Argon2id rodam ao mesmo tempo no Identity |
| [Achados de organização do código](docs/ORGANIZACAO-DO-CODIGO.md) | Auditoria somente leitura de como o repositório está organizado |

### Dinheiro e razão

| Documento | O que cobre |
|---|---|
| [Razão](docs/LEDGER.md) ([EN](docs/en/LEDGER.md)) | O razão em Postgres, fonte da verdade do dinheiro, depósitos e cartões |
| [Sharding por tenant](docs/SHARDING-POR-TENANT.md) ([EN](docs/en/TENANT-SHARDING.md)) | Anel de hash consistente com diretório de exceções para tenants grandes, e mudança online entre shards com congelamento curto e conferência por checksum |
| [Razão derivado (RAZAO)](docs/RAZAO.md) | A projeção anterior dos eventos de conta, mantida como referência. Não é a fonte da verdade |
| [Saga de transferência e checkout](docs/SAGA-CHECKOUT.md) ([EN](docs/en/SAGA-CHECKOUT.md)) | Compensação, pivot e a coreografia de seis serviços |
| [Banco simulado](docs/BANCO-SIMULADO.md), [Cartões](docs/CARTOES-REDE.md), [Provedores](docs/PROVEDORES.md) ([EN](docs/en/PROVIDERS.md)) | As portas e o que as simula |

### Mensageria

| Documento | O que cobre |
|---|---|
| [Dual write e outbox](docs/DUAL-WRITE.md) ([EN](docs/en/DUAL-WRITE.md)) | Por que duas escritas são perigosas e como o outbox resolve |
| [Eleição de líder](docs/ELEICAO-DE-LIDER.md) ([EN](docs/en/LEADER-ELECTION.md)) | Como as réplicas escolhem um líder de projeção por lease no Postgres, e como um fencing token impede um líder antigo pausado de mover um checkpoint |
| [Mensageria](docs/MENSAGERIA.md), [Atraso Kafka](docs/LAG-KAFKA.md) | Brokers, inbox, dead letter, atraso do consumidor |

### Segurança e acesso

| Documento | O que cobre |
|---|---|
| [Autenticação](docs/AUTENTICACAO.md), [Segurança do Identity](docs/SEGURANCA-IDENTIDADE.md) (inclui cadastro e confirmação de e-mail), [BFF](docs/BFF.md), [Segurança web](docs/SEGURANCA-WEB.md) ([resumo EN](docs/en/AUTH-AND-SECURITY.md)) | Tokens, sessões, navegador só com cookie, CSRF, refresh, o que não foi provado |
| [Multi-tenancy](docs/MULTITENANCY.md) ([EN](docs/en/MULTITENANCY.md)) | Tenant vindo do token, papéis, Keycloak, os limites |
| [Escopo PCI](docs/ESCOPO-PCI.md) ([EN](docs/en/PCI-SCOPE.md)) | Por que nenhum número de cartão, código de segurança ou trilha entra, e os testes que varrem o fluxo de cartão atrás deles |
| [Agentes](docs/AGENTES.md), [Regras de revisão](docs/REVIEW-RULES.md), [AGENTS.md](AGENTS.md) | Ferramentas para agentes, MCP, auditoria, regras para código escrito por IA |

### Tempo real e leitura

| Documento | O que cobre |
|---|---|
| [Tempo real](docs/TEMPO-REAL.md) ([EN](docs/en/REALTIME.md)) | Streams SSE, retomada, plano B, limites (a seção longa que ficava aqui) |
| [Cache quente](docs/CACHE-QUENTE.md) | Redis e memória, regra de consistência |
| [Exportação de extrato](docs/EXPORTACAO-EXTRATO.md) ([EN](docs/en/STATEMENT-EXPORT.md)) | CSV assíncrono no MinIO, jobs duráveis, URL pré-assinada, retenção |
| [Upload retomável de KYC](docs/UPLOAD-KYC.md) ([EN](docs/en/KYC-UPLOAD.md)) | Multipart pré-assinado direto no MinIO, retomada pela lista de partes, cota por cliente, verificação que falha fechada |
| [Conta quente](docs/CONTA-QUENTE.md) ([EN](docs/en/HOT-ACCOUNT.md)) | Sub-saldos para uma conta sob uma rajada de créditos, varredura, conferência de conservação, números antes e depois |

### Operação e entrega

| Documento | O que cobre |
|---|---|
| [Entrega](docs/ENTREGA.md), [Deploy do lab público](docs/DEPLOY.md), [Operações](docs/OPERACOES.md) | Imagens, k3s, a VPS pública, runbooks |
| [Escala dos consumidores pelo atraso do Kafka](docs/ESCALA-KEDA.md) ([EN](docs/en/KEDA-SCALING.md)) | KEDA no k3s local, teto de réplicas no número de partições, uma execução ao vivo de 1 a 6 réplicas e de volta, validação sem cluster no CI |
| [SLOs](docs/SLO.md), [Observabilidade](docs/OBSERVABILIDADE.md), [Alertas e logs](docs/ALERTAS-E-LOGS.md) | Alertas de queima, traces, métricas, rotas do Alertmanager, logs no Loki pelo correlation id |
| [Teste de carga](docs/CARGA.md), [Limites e degradação](docs/LIMITES-E-DEGRADACAO.md) | Uma execução local com ressalvas, contrato 429 e 503 |
| [Cronograma](docs/ROADMAP.md) (histórico), [Roadmap do produto](docs/ROADMAP-PRODUTO.md) | Fases 0 a 11 e 12 a 22 |

### Produto e demo

| Documento | O que cobre |
|---|---|
| [Demo de 10 minutos](docs/DEMO.md), [Demo (EN)](docs/en/DEMO.md), [Demo do ledger (EN)](docs/DEMO-EN.md) | Roteiros, exercícios de falha, o lab público |
| [Códigos de erro](docs/CODIGOS-DE-ERRO.md) ([EN](docs/en/ERROR-CODES.md)) | Todos os códigos de erro estáveis que os serviços respondem, gerados do código-fonte e conferidos no CI |
| [Contrato do front](docs/FRONT-CONTRACT.md), [Design do front](docs/FRONT-DESIGN.md), [Design](docs/DESIGN.md), [Referências de design](docs/DESIGN-REFERENCES.md) | OpenAPI, client tipado, telas |
| [Documentação visual](docs/DOCUMENTACAO-VISUAL.md) | Os diagramas em dois idiomas e como regenerá-los |

### Glossário

| Documento | O que cobre |
|---|---|
| [Glossário PT/EN](docs/en/GLOSSARY.md) | Cada termo, com explicação simples nos dois idiomas |

O cadastro com confirmação de e-mail está explicado em [Segurança do Identity](docs/SEGURANCA-IDENTIDADE.md#5-confirmação-de-e-mail), e o tempo real em [Tempo real](docs/TEMPO-REAL.md). Os diagramas correspondentes são o de [confirmação de e-mail](docs/imagens/diagramas/email-confirmation.pt.png) e o de [Server-Sent Events](docs/imagens/diagramas/realtime-sse.pt.png).

As afirmações desta página foram conferidas contra o código pela última vez em 11 de dezembro de 2026.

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
