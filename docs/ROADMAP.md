<img src="../assets/icons/stream.svg" width="56" align="right" alt="">

# Cronograma

Proposta de 8 fases, uma por semana, a partir de 9 de dezembro de 2026. O ritmo assume estudo em tempo parcial, e as datas se ajustam à sua semana. Cada fase termina com algo que se prova em teste ou em demonstração.

Decisão de rumo: o sistema é feito de **vários microsserviços**, cada um com o seu banco, falando por **eventos** (coreografia). A orquestração entra depois, como comparação. Sem load balance, sem cluster, sem Kubernetes por enquanto: um nó de cada coisa. Só backend. O front em React vem depois e consome os contratos OpenAPI.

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
- [x] CI: build e teste em `.github/workflows/ci.yml` (validado como YAML, ainda nao executado no GitHub)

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
- [x] Debezium CDC validado à mão contra a mesma tabela `outbox`
- [x] Inbox e idempotência no consumidor por `eventId`, inclusive a versão transacional em Postgres
- [x] Retry e dead-letter topic no consumidor Kafka
- [x] Os três pontos de [DUAL-WRITE.md](DUAL-WRITE.md) cobertos

## Fase 4. Coreografia do checkout
Cada serviço é um projeto próprio, com banco próprio, sem referência entre eles. Só os contratos de evento são compartilhados.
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
- [x] Ícones aplicados nos documentos. As imagens ficam por sua conta: os prompts estão prontos em `assets/prompts/IMAGENS.md`
- [x] OpenAPI de cada serviço publicado em `contracts/openapi/`, com teste de drift (a geração do client TypeScript não foi executada)
- [x] Roteiro de demo de 10 minutos: [DEMO.md](DEMO.md) e `make demo`
- [x] Perguntas de entrevista respondidas com o que foi construído: [ENTREVISTA.md](ENTREVISTA.md)

## Fase 8. Console React
- [x] F1 a F4: contas, transferência e pedido ao vivo, privacidade e oficina, acessibilidade AA e testes de ponta a ponta
- [x] Entrada com e-mail e senha, verificação em duas etapas e sessão
- [x] Redesenho no estilo Apple: menu lateral, cartão de saldo, extrato de banco, temas claro e escuro

## Fase 9. Idempotência durável e sinal de repetição
- [x] Registro da chave em Mongo, sobrevive ao reinício
- [x] Cabeçalho `Idempotency-Replayed` na resposta repetida

## Fase 10. Razão em partidas dobradas
- [x] Projeção do diário com plano de contas e reconciliação ao vivo. Detalhes em [RAZAO.md](RAZAO.md)

## Fase 11. Identidade e autenticação
- [x] Serviço de identidade, JWT, posse por agregado e TOTP. Detalhes em [AUTENTICACAO.md](AUTENTICACAO.md)

## Próximas fases, a partir da vaga
O mapa completo está em [VAGA-FINTECH.md](VAGA-FINTECH.md).

## Fase 12. Multi-tenant e Keycloak
- [ ] Tenant no token, no comando, no evento, no stream e na projeção
- [ ] Configuração hierárquica por tenant (moeda, fuso, regras de KYC)
- [ ] Teste de isolamento: um tenant nunca lê nem escreve no outro
- [ ] Keycloak em container, validação por JWKS, papéis de cliente, operação e administração

## Fase 13. Razão como fonte da verdade e depósito a prazo
- [ ] Serviço de razão em Postgres, lançamentos append-only com invariante de partidas dobradas
- [ ] Depósito a prazo como agregado com máquina de estado e recompensa antecipada de comerciante
- [ ] Autorização, captura, liquidação e estorno do cartão como estados explícitos

## Fase 14. Provedor, webhooks e conciliação externa
- [ ] Porta neutra de provedor e adaptador simulado, com retry e circuit breaker
- [ ] Webhook com assinatura, deduplicação e reentrega fora de ordem
- [ ] Importação de extrato externo, casamento e fila de operações com dono e prazo

## Fase 15. Azure Service Bus
- [ ] Adaptador atrás da interface de mensageria, validado contra o emulador

## Fase 16. KYC, Open Banking e PSP
- [ ] Onboarding como máquina de estado com porta de verificação
- [ ] Adaptador de agregação de contas simulado e adaptador Stripe em modo de teste

## Fase 17. Agentes de IA
- [ ] `AGENTS.md`, regras de revisão, varredura de segredos no CI e gancho de pré-commit
- [ ] Servidor MCP somente leitura, com token de escopo restrito e registro de auditoria

## Fase 18. Console de operações e entrevista
- [ ] Tela da fila de divergências, explorador do razão e troca de tenant
- [ ] Roteiro de entrevista em inglês

## Definição de pronto
1. Teste automatizado cobrindo a entrega
2. Documento atualizado
3. Commit com mensagem clara
