<img src="../assets/icons/stream.svg" width="56" align="right" alt="">

# Cronograma

> Esta página é histórica: ela guarda o plano original de 8 semanas do estudo inicial (fases 0 a 11) e não descreve mais o estado atual. O roteiro vigente, com as fases 12 a 22, está no [ROADMAP-PRODUTO.md](ROADMAP-PRODUTO.md). Nas últimas verificações, o Kubernetes local (k3s com Pod Security restrita e políticas de rede) e o CI rodando no GitHub já existiam, como mostra o [ENTREGA.md](ENTREGA.md). Por isso, onde um item abaixo diz o contrário, ele descreve a decisão daquela época.

O plano tinha 8 fases, uma por semana, a partir de 9 de dezembro de 2026. O ritmo supunha estudo em tempo parcial, então as datas se ajustam à sua semana, e cada fase termina com algo que dá para provar em teste ou em demonstração.

O rumo escolhido foi um sistema de **vários microsserviços**, cada um com o seu banco, conversando por **eventos** (coreografia), com a orquestração entrando depois só como comparação. Naquela época não havia load balance, cluster nem Kubernetes, só um nó de cada coisa (hoje há k3s local, ver ENTREGA.md). O escopo era só backend, e o front em React viria depois, consumindo os contratos OpenAPI.

| Fase | Janela | Tema | Prova |
|------|--------|------|-------|
| 0 | 9 a 15 dez | Fundação | `make up` saudável, solution compila, testes verdes |
| 1 | 16 a 22 dez | Event sourcing no Accounts | Replay do stream fecha em 5.650, concorrência barrada |
| 2 | 23 a 29 dez | Snapshot, projection, CQRS | Apagar o Mongo e reconstruir pelo replay |
| 3 | 30 dez a 5 jan | Outbox, Kafka e dual write | Derrubar entre as duas escritas e nada se perde |
| 4 | 6 a 12 jan | Coreografia do checkout | Order, Inventory, Payment, Invoice e Notification só por eventos |
| 5 | 13 a 19 jan | Orquestração (comparação) | Mesma saga das duas formas, com o que dói em cada |
| 6 | 20 a 26 jan | Hardening | Versionamento, LGPD, DLQ, trace entre serviços |
| 7 | 27 jan a 2 fev | Docs, demo e contrato do front | README final, imagens, OpenAPI pronto para o React |

## Fase 0. Fundação
- [x] Repositório, `.gitignore`, `.env.example`, `Makefile`
- [x] Docker Compose com perfis `core`, `saga` e `services`
- [x] Solution .NET 9 com build central, analyzers estritos e pacotes centralizados
- [x] Building blocks reutilizáveis (SharedKernel, EventSourcing, Application, Messaging, Sagas, InMemory, EventStoreDb, Web)
- [x] Testes de arquitetura que quebram o build se uma camada violar a dependência
- [x] `make up`: EventStoreDB em `localhost:2113` e Mongo com replica set ativo
- [x] Adapter do EventStoreDB validado contra o servidor real (3 testes)
- [x] API em container (`make up-services`) persistindo no EventStoreDB, sobrevive a restart
- [x] CI: build e teste em `.github/workflows/ci.yml` (na época só validado como YAML; hoje roda a cada push no GitHub Actions, inclusive um job de integração com infraestrutura real)

## Fase 1. Event sourcing no Accounts
- [x] Agregado `Account` com eventos AccountOpened, MoneyDeposited, MoneyWithdrawn, MoneyTransferred, CardPurchaseAuthorized
- [x] Reconstrução por replay (teste do exemplo canônico, 5.650)
- [x] Expected revision com retry no executor reutilizável
- [x] Idempotência por `Idempotency-Key` e por `reference` dentro do agregado
- [x] API: abrir, depositar, sacar, consultar
- [x] Validado contra o EventStoreDB real: persistência após restart e saques concorrentes sem estourar o saldo
- [x] Caso de transferência exposto pela API (`POST /transfers` no `Lab.Transfers.Host`, Fase 3)

## Fase 2. Snapshot, projection, CQRS
- [x] Snapshot a cada N eventos (stream ID, último evento, saldo)
- [x] Projection como consumer por subscription, gravando no Mongo
- [x] Checkpoint atômico com o dado projetado
- [x] `IAccountReader` trocado do event store para o Mongo, mesmo contrato
- [x] Consistência eventual demonstrada (Pix duplo) e a regra validada no event store
- [x] Event replay: apagar o Mongo e reconstruir
- [x] Segunda projection e "time travel" (saldo em uma data)
- [x] **Idempotência durável** em Mongo, mesmo `IIdempotencyStore`, com hash do payload (mesma chave com corpo diferente devolve 422)

## Fase 3. Outbox, Kafka e dual write
- [x] Reproduzir o dual write (cai entre as duas escritas) e o fantasma (publica antes, a escrita falha)
- [x] Accounts publica eventos de integração a partir do stream, sem publicar direto
- [x] Outbox em Postgres (`PostgresUnitOfWork`, `PostgresOutboxStore`) com relay por polling
- [x] Debezium CDC contra a mesma tabela `outbox`, com teste automatizado em Testcontainers (`DebeziumOutboxTests`)
- [x] Inbox e idempotência no consumidor por `eventId`, inclusive a versão transacional em Postgres
- [x] Retry e dead-letter topic no consumidor Kafka
- [x] Os três pontos de [DUAL-WRITE.md](DUAL-WRITE.md) cobertos

## Fase 4. Coreografia do checkout
Cada serviço é um projeto próprio, com banco próprio e sem referência aos outros, de modo que só os contratos de evento são compartilhados.
- [x] Orders, Inventory, Payments, Invoices, Notifications, cada um com biblioteca de domínio e host
- [x] Bloco reutilizável `Lab.Choreography`: banco próprio, outbox, relay, consumer transacional com inbox e dead letter em uma chamada
- [x] Fluxo feliz: `order created`, `stock reserved`, `payment approved`, `invoice issued`, `order completed`
- [x] Fluxo de falha: sem estoque cancela o pedido por evento
- [x] Compensação: pagamento recusado cancela o pedido e devolve a reserva
- [x] Classificação de cada passo: compensable, pivot (Payments), retryable (Invoices, Notifications), validada por teste
- [x] Antifraude entra depois, sem alterar nenhum outro serviço, e reprocessa o histórico
- [x] Idempotência na borda (chave vira o id do pedido) e corrida pelo último item
- [x] Regras de arquitetura: nenhum serviço referencia outro, bibliotecas sem infraestrutura
- [x] `make up-checkout` com os 6 serviços em containers, validado de ponta a ponta
- [x] Saga documentada em diagrama: [SAGA-CHECKOUT.md](SAGA-CHECKOUT.md)

## Fase 5. Orquestração (comparação)
- [x] Motor de saga reutilizável (compensable, pivot, retryable, estado persistido, retomada após queda)
- [x] Saga de transferência com compensação (testes unitários)
- [x] `StartAsync`, `ResumeAsync` e `ListOpenAsync`: iniciar sem executar, retomar do último passo, listar o que está aberto
- [x] Estado da saga em Postgres com versão otimista (`Lab.Sagas.Postgres`)
- [x] `Lab.Transfers.Host`: `POST /transfers` (a chave de idempotência é o id), `GET /transfers/{id}`, runner que retoma sagas abertas
- [x] `HttpAccountsGateway` ligado ao Accounts de verdade, separando recusa de negócio de erro de infraestrutura
- [x] Compensação real: destino inexistente reembolsa a origem, visível no extrato
- [x] Queda no meio da saga: o serviço reinicia e conclui sem debitar duas vezes
- [x] `make up-transfers` validado de ponta a ponta com EventStoreDB real
- [x] Comparação com a coreografia, com evidência dos testes: [ORQUESTRACAO-VS-COREOGRAFIA.md](ORQUESTRACAO-VS-COREOGRAFIA.md)

## Fase 6. Hardening
- [x] Versionamento de evento (upcasting), com cadeia validada na partida
- [x] Dead letter e retry (feito na Fase 3 no consumidor Kafka)
- [x] Crypto-shredding para dado pessoal (e-mail do cliente), chave por cliente embrulhada por chave mestra
- [x] Correlation id atravessando HTTP, evento, outbox, Kafka, consumidor, saga e chamada entre serviços. Detalhes em [HARDENING](HARDENING.md)
- [x] Hash do payload junto da `Idempotency-Key`

## Fase 7. Docs, demo e contrato do front
- [x] README final e diagramas
- [x] Ícones aplicados nos documentos. As imagens ficam por sua conta, e os prompts já estão prontos em `assets/prompts/IMAGENS.md`
- [x] OpenAPI de cada serviço publicado em `contracts/openapi/`, com teste de drift (a geração do client TypeScript não foi executada)
- [x] Roteiro de demo de 10 minutos: [DEMO.md](DEMO.md) e `make demo`

## Fase 8. Console React
- [x] F1 a F4: contas, transferência e pedido ao vivo, privacidade e oficina, acessibilidade AA e testes de ponta a ponta
- [x] Entrada com e-mail e senha, verificação em duas etapas e sessão
- [x] Redesenho no estilo Apple: menu lateral, cartão de saldo, extrato de banco, temas claro e escuro

## Fase 9. Idempotência durável e sinal de repetição
- [x] Registro da chave em Mongo, sobrevive ao reinício
- [x] Cabeçalho `Idempotency-Replayed` na resposta repetida
- [x] Id do evento derivado da chave: repetir depois de uma queda entre o evento e a chave não repete o efeito. Detalhes em [GATEWAY.md](GATEWAY.md)

## Fase 10. Razão em partidas dobradas
- [x] Projeção do diário com plano de contas e reconciliação ao vivo. Detalhes em [RAZAO.md](RAZAO.md)

## Fase 11. Identidade e autenticação
- [x] Serviço de identidade, JWT, posse por agregado e TOTP. Detalhes em [AUTENTICACAO.md](AUTENTICACAO.md)

## Próximas fases
As fases 12 a 22 estão no [ROADMAP-PRODUTO.md](ROADMAP-PRODUTO.md), que separa o que é simulado, o que roda de verdade e o que não dá para provar.

## Definição de pronto
1. Teste automatizado cobrindo a entrega
2. Documento atualizado
3. Commit com mensagem clara
