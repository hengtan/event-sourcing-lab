# Índice da documentação

Use esta página para achar qualquer documento de `docs/` por tema, com uma nota curta sobre o que cada um cobre. Os documentos em português ficam nesta pasta e os em inglês em `docs/en/`, por isso cada linha traz primeiro a versão em português e, quando existe, a versão em inglês ao lado, marcada com EN. Se preferir ler num site, a documentação pública está em https://lab.mocktstudio.com/docs/pt/.

Versão em inglês: [en/README.md](en/README.md).

## Por onde começar

| Você tem | Leia, nesta ordem |
|---|---|
| **Antes de tudo** | [Requisitos](REQUISITOS.md) ([EN](../docs-site/translations/en/requisitos.md)): requisitos funcionais e não funcionais, escopo e backlog de evolução, cada item com a sua prova ou marcado como meta |
| **5 minutos** | A [matriz de prova](MATRIZ-DE-PROVA.md) e o [diagrama de visão geral](imagens/diagramas/system-overview.pt.png) |
| **12 minutos** | [O roteiro de 12 minutos](https://lab.mocktstudio.com/docs/pt/walkthrough/): cinco paradas pela demo ao vivo, com cada afirmação ligada ao teste que a prova ou a um número medido |
| **30 minutos** | [Arquitetura](ARQUITETURA.md), [Razão](LEDGER.md), [Saga de transferência](SAGA-CHECKOUT.md), [Multi-tenancy](MULTITENANCY.md), e rode `make demo-product` ([Demo](DEMO.md)) |
| **Mergulho** | [Demo de 10 minutos](DEMO.md), depois os documentos por tema logo abaixo e os testes citados em cada um |
| **Termos para iniciantes** | [Glossário PT/EN](en/GLOSSARY.md) e os dois fluxogramas simples: [um depósito, passo a passo](imagens/diagramas/a-deposit-step-by-step.pt.png) e [uma transferência e o que acontece quando falha](imagens/diagramas/a-transfer-and-what-happens-when-it-fails.pt.png) |

![Um depósito, passo a passo](imagens/diagramas/a-deposit-step-by-step.pt.png)

## Arquitetura

| Documento | O que cobre |
|---|---|
| [Arquitetura](ARQUITETURA.md) ([EN](en/ARCHITECTURE.md)) | O quadro geral: escrita, leitura, projeções, sagas e outbox |
| [Conceitos](CONCEITOS.md) | As ideias de event sourcing, CQRS e saga, em passos simples |
| [Orquestração vs coreografia](ORQUESTRACAO-VS-COREOGRAFIA.md) ([EN](en/ORCHESTRATION-VS-CHOREOGRAPHY.md)) | Duas formas de conduzir uma saga, comparadas com evidência |
| [Hardening](HARDENING.md) | Versionamento de evento, destruição de dado pessoal, dead letter, correlation id |
| [Replay de eventos contra arquivos aprovados](REPLAY-DE-EVENTOS.md) ([EN](en/EVENT-REPLAY.md)) | Um corpus gravado e anonimizado de 88 eventos e 29 lançamentos, reprocessado no CI por todo projetor, dobra de agregado e upcaster, e comparado com arquivos aprovados |
| [Versionamento de eventos com dinheiro em unidade menor](VERSIONAMENTO-DE-EVENTOS.md) ([EN](en/EVENT-VERSIONING.md)) | Eventos de dinheiro do Accounts em `long` com moeda, upcaster que busca a moeda na abertura do stream e falha fechado quando o valor antigo não tem conversão exata |
| [Falha fechada](FALHA-FECHADA.md) ([EN](en/FAIL-CLOSED.md)) | Cada ponto que traduz resposta de banco, provedor ou rede, o que uma resposta incerta faz agora e como as somas do razão recusam estouro de 64 bits |
| [Cache stampede](CACHE-STAMPEDE.md) ([EN](en/CACHE-STAMPEDE.md)) | Cada leitura cache-aside, como falhas simultâneas da mesma chave dividem uma única carga por processo e como o TTL com jitter evita que chaves escritas juntas expirem juntas |
| [Níveis de isolamento](NIVEIS-DE-ISOLAMENTO.md) ([EN](en/ISOLATION-LEVELS.md)) | Atualização perdida, write skew, leitura não repetível e o último ingresso vendido duas vezes reproduzidos no Postgres, a correção de cada um e como o razão e as reservas mantêm suas garantias sob transações concorrentes |
| [Concorrência e paralelismo](CONCORRENCIA-E-PARALELISMO.md) ([EN](en/CONCURRENCY-AND-PARALLELISM.md)) | I/O bound contra CPU bound no código: a cotação de câmbio que espera três provedores juntos e o portão que limita quantos hashes Argon2id rodam ao mesmo tempo no Identity |
| [Achados de organização do código](ORGANIZACAO-DO-CODIGO.md) | Auditoria somente leitura de como o repositório está organizado |
| [Consistência por operação](CONSISTENCIA-POR-OPERACAO.md) ([EN](en/CONSISTENCY-PER-OPERATION.md)) | O que cada leitura e cada escrita promete: forte ou eventual, de qual armazenamento vem a resposta, quanto atraso é aceito e de que lado do CAP e do PACELC ela fica, com cada linha apontando o código |
| [Decisão do monolito modular](MONOLITO-MODULAR.md) ([EN](en/MODULAR-MONOLITH.md)) | Por que o lab é um conjunto de serviços distribuídos e por que um time pequeno que começasse o mesmo produto deveria partir de um monolito modular, com critérios explícitos para extrair um serviço |
| [Dinheiro num tipo só](DINHEIRO.md) ([EN](en/MONEY.md)) | A decisão de representar dinheiro com um único tipo `Money`, que carrega a moeda e o expoente, os defeitos que a motivaram e o que continua como dívida |
| [O motor de saga contra o Temporal](SAGA-VS-TEMPORAL.md) ([EN](en/SAGA-VS-TEMPORAL.md)) | O que o motor de saga do lab já faz, o que um motor de workflow durável acrescentaria e em que ponto valeria a pena trocar |
| [Strangler Fig](STRANGLER-FIG.md) ([EN](en/STRANGLER-FIG.md)) | Como tirar um pedaço de um monolito legado para um serviço novo atrás do gateway YARP, do modo sombra ao corte total e à aposentadoria, com o botão de rollback |
| [Multi-região e recuperação de desastre](MULTI-REGIAO-E-DR.md) ([EN](en/MULTI-REGION-AND-DR.md)) | O desenho de uma região primária e uma secundária sobre o Bicep que já existe: como cada armazenamento seria replicado, as metas de RPO e RTO do razão e o roteiro de failover |

## Dinheiro e razão

| Documento | O que cobre |
|---|---|
| [Razão](LEDGER.md) ([EN](en/LEDGER.md)) | O razão em Postgres, fonte da verdade do dinheiro, depósitos e cartões |
| [Sharding por tenant](SHARDING-POR-TENANT.md) ([EN](en/TENANT-SHARDING.md)) | Anel de hash consistente com diretório de exceções para tenants grandes, e mudança online entre shards com congelamento curto e conferência por checksum |
| [Razão derivado (RAZAO)](RAZAO.md) | A projeção anterior dos eventos de conta, mantida como referência. Não é a fonte da verdade |
| [Saga de transferência e checkout](SAGA-CHECKOUT.md) ([EN](en/SAGA-CHECKOUT.md)) | Compensação, pivot e a coreografia de seis serviços |
| [Banco simulado](BANCO-SIMULADO.md), [Cartões](CARTOES-REDE.md), [Provedores](PROVEDORES.md) ([EN](en/PROVIDERS.md)) | As portas e o que as simula |
| [Réplica de leitura e read-your-writes](REPLICA-DE-LEITURA.md) ([EN](en/READ-REPLICA.md)) | Leituras de saldo e extrato da carteira numa réplica do Postgres sem que o cliente perca a própria escrita, e como o atraso é medido |
| [Explicar uma divergência com viagem no tempo](EXPLICAR-DIVERGENCIA.md) ([EN](en/EXPLAIN-DIVERGENCE.md)) | A ferramenta de agente `explain_divergence`: como ela reconstrói o estado de uma data a partir dos eventos para dizer por que o razão e o banco discordam, e as barreiras em volta dela |
| [Código de comprovante da transferência](CODIGO-DE-COMPROVANTE.md) ([EN](en/RECEIPT-CODES.md)) | Um código público curto por transferência, fácil de ler em voz alta, que não revela volume e não serve para adivinhar o comprovante de outra pessoa |

## Mensageria

| Documento | O que cobre |
|---|---|
| [Dual write e outbox](DUAL-WRITE.md) ([EN](en/DUAL-WRITE.md)) | Por que duas escritas são perigosas e como o outbox resolve |
| [Eleição de líder](ELEICAO-DE-LIDER.md) ([EN](en/LEADER-ELECTION.md)) | Como as réplicas escolhem um líder de projeção por lease no Postgres, e como um fencing token impede um líder antigo pausado de mover um checkpoint |
| [Mensageria](MENSAGERIA.md), [Atraso Kafka](LAG-KAFKA.md) | Brokers, inbox, dead letter, atraso do consumidor |

## Segurança e acesso

| Documento | O que cobre |
|---|---|
| [Autenticação](AUTENTICACAO.md), [Segurança do Identity](SEGURANCA-IDENTIDADE.md) (inclui cadastro e confirmação de e-mail), [BFF](BFF.md), [Segurança web](SEGURANCA-WEB.md) ([resumo EN](en/AUTH-AND-SECURITY.md)) | Tokens, sessões, navegador só com cookie, CSRF, refresh, o que não foi provado |
| [Multi-tenancy](MULTITENANCY.md) ([EN](en/MULTITENANCY.md)) | Tenant vindo do token, papéis, Keycloak, os limites |
| [Escopo PCI](ESCOPO-PCI.md) ([EN](en/PCI-SCOPE.md)) | Por que nenhum número de cartão, código de segurança ou trilha entra, e os testes que varrem o fluxo de cartão atrás deles |
| [Agentes](AGENTES.md), [Regras de revisão](REVIEW-RULES.md), [AGENTS.md](../AGENTS.md) | Ferramentas para agentes, MCP, auditoria, regras para código escrito por IA |
| [Tokens ES256, JWKS e rotação de chave](ROTACAO-DE-CHAVES-JWT.md) ([EN](en/JWT-KEY-ROTATION.md)) | Assinatura ES256 no Identity, validação pela chave publicada num JWKS e troca da chave de assinatura sem derrubar sessão em andamento |
| [Recuperação de senha e limpeza de contas pendentes](RECUPERACAO-DE-SENHA.md) ([EN](en/PASSWORD-RESET.md)) | Como o cliente volta para a conta sem revelar quais e-mails estão cadastrados, por que a troca de senha derruba todas as sessões e como saem as contas que nunca foram confirmadas |

## Tempo real e leitura

| Documento | O que cobre |
|---|---|
| [Tempo real](TEMPO-REAL.md) ([EN](en/REALTIME.md)) | Streams SSE, retomada, plano B, limites |
| [Cache quente](CACHE-QUENTE.md) | Redis e memória, regra de consistência |
| [Exportação de extrato](EXPORTACAO-EXTRATO.md) ([EN](en/STATEMENT-EXPORT.md)) | CSV assíncrono no MinIO, jobs duráveis, URL pré-assinada, retenção |
| [Upload retomável de KYC](UPLOAD-KYC.md) ([EN](en/KYC-UPLOAD.md)) | Multipart pré-assinado direto no MinIO, retomada pela lista de partes, cota por cliente, verificação que falha fechada |
| [Conta quente](CONTA-QUENTE.md) ([EN](en/HOT-ACCOUNT.md)) | Sub-saldos para uma conta sob uma rajada de créditos, varredura, conferência de conservação, números antes e depois |
| [Carga de SSE](CARGA-SSE.md) ([EN](en/SSE-LOAD.md)) | O teste de carga dos streams de conta: streams abertos, latência de entrega e o que uma execução numa máquina só mostrou |
| [Busca no extrato](BUSCA-NO-EXTRATO.md) ([EN](en/STATEMENT-SEARCH.md)) | Busca de texto e sugestão de estabelecimentos no extrato, por que a busca mora no Postgres enquanto o extrato continua no Mongo e quando um motor dedicado valeria a pena |
| [Gráfico de entradas e saídas](ENTRADAS-E-SAIDAS.md) ([EN](en/CASHFLOW.md)) | Como o console monta o gráfico de entradas e saídas da conta e como o cartão concilia com o razão |
| [Analytics do tenant](ANALYTICS-DO-TENANT.md) ([EN](en/TENANT-ANALYTICS.md)) | Operações e totais por semana e por tipo de movimentação para o administrador de um banco parceiro, servidos por um read model próprio, com o custo do atraso e da reconstrução |

## Operação e entrega

| Documento | O que cobre |
|---|---|
| [Entrega](ENTREGA.md), [Deploy do lab público](DEPLOY.md), [Operações](OPERACOES.md) | Imagens, k3s, a VPS pública, runbooks |
| [Escala dos consumidores pelo atraso do Kafka](ESCALA-KEDA.md) ([EN](en/KEDA-SCALING.md)) | KEDA no k3s local, teto de réplicas no número de partições, uma execução ao vivo de 1 a 6 réplicas e de volta, validação sem cluster no CI |
| [SLOs](SLO.md), [Observabilidade](OBSERVABILIDADE.md), [Alertas e logs](ALERTAS-E-LOGS.md) ([EN](en/ALERTING-AND-LOGS.md)) | Alertas de queima, traces, métricas, rotas do Alertmanager, logs no Loki pelo correlation id |
| [Teste de carga](CARGA.md), [Limites e degradação](LIMITES-E-DEGRADACAO.md) | Uma execução local com ressalvas, contrato 429 e 503 |
| [Cronograma](ROADMAP.md) (histórico), [Roadmap do produto](ROADMAP-PRODUTO.md) | Fases 0 a 11 e 12 a 22 |
| [Pipeline de CI](PIPELINE-DE-CI.md) ([EN](en/CI-PIPELINE.md)) | O que cada job do CI faz, como cada imagem é construída uma vez por commit e promovida pelo digest, e o que já rodou e o que só está escrito |
| [Gateway L7](GATEWAY.md) ([EN](en/GATEWAY.md)) | Duas réplicas do Accounts atrás do YARP: distribuição dos pedidos, retirada da réplica que adoece, repetição só do que é seguro e desligamento sem cortar um pedido ou um stream |
| [Limite de taxa compartilhado entre réplicas](LIMITE-DE-TAXA-DISTRIBUIDO.md) ([EN](en/DISTRIBUTED-RATE-LIMIT.md)) | O limite por chamador compartilhado pelo Redis com GCRA, e o que cada rota faz quando o Redis cai |
| [Sala de espera de transferências](SALA-DE-ESPERA.md) ([EN](en/WAITING-ROOM.md)) | Uma fila justa entre tenants para a transferência que chega com o serviço no limite, em vez de um 503 seco |

## Produto e demo

| Documento | O que cobre |
|---|---|
| [Demo de 10 minutos](DEMO.md), [Demo (EN)](en/DEMO.md), [Demo do ledger (EN)](DEMO-EN.md) | Roteiros, exercícios de falha, o lab público |
| [Códigos de erro](CODIGOS-DE-ERRO.md) ([EN](en/ERROR-CODES.md)) | Todos os códigos de erro estáveis que os serviços respondem, gerados do código-fonte e conferidos no CI |
| [Contrato do front](FRONT-CONTRACT.md), [Design do front](FRONT-DESIGN.md), [Design](DESIGN.md), [Referências de design](DESIGN-REFERENCES.md) | OpenAPI, client tipado, telas |
| [Documentação visual](DOCUMENTACAO-VISUAL.md) | Os diagramas em dois idiomas e como regenerá-los |

## Glossário

| Documento | O que cobre |
|---|---|
| [Glossário PT/EN](en/GLOSSARY.md) | Cada termo, com explicação simples nos dois idiomas |

O cadastro com confirmação de e-mail está explicado em [Segurança do Identity](SEGURANCA-IDENTIDADE.md#5-confirmação-de-e-mail), e o tempo real em [Tempo real](TEMPO-REAL.md). Os diagramas correspondentes são o de [confirmação de e-mail](imagens/diagramas/email-confirmation.pt.png) e o de [Server-Sent Events](imagens/diagramas/realtime-sse.pt.png).

Todo diagrama existe em português (`.pt.png`) e em inglês (`.png`), e a [Documentação visual](DOCUMENTACAO-VISUAL.md) lista todos e explica como regenerá-los.
