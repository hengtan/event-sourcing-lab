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
- [ ] CI: build e teste

## Fase 1. Event sourcing no Accounts
- [x] Agregado `Account` com eventos AccountOpened, MoneyDeposited, MoneyWithdrawn, MoneyTransferred, CardPurchaseAuthorized
- [x] Reconstrução por replay (teste do exemplo canônico, 5.650)
- [x] Expected revision com retry no executor reutilizável
- [x] Idempotência por `Idempotency-Key` e por `reference` dentro do agregado
- [x] API: abrir, depositar, sacar, consultar
- [x] Validado contra o EventStoreDB real: persistência após restart e saques concorrentes sem estourar o saldo
- [ ] Caso de transferência exposto pela API

## Fase 2. Snapshot, projection, CQRS
- [ ] Snapshot a cada N eventos (stream ID, último evento, saldo)
- [ ] Projection como consumer por subscription, gravando no Mongo
- [ ] Checkpoint atômico com o dado projetado
- [ ] `IAccountReader` trocado do event store para o Mongo, mesmo contrato
- [ ] Consistência eventual demonstrada (Pix duplo) e a regra validada no event store
- [ ] Event replay: apagar o Mongo e reconstruir
- [ ] Segunda projection e "time travel" (saldo em uma data)
- [ ] **Idempotência durável.** Hoje o registro de `Idempotency-Key` fica em memória: após reiniciar a API, repetir uma chave antiga executaria de novo. Persistir em Mongo ou Postgres, com o mesmo `IIdempotencyStore`

## Fase 3. Outbox, Kafka e dual write
- [ ] Reproduzir o dual write (cai entre as duas escritas)
- [ ] Accounts publica eventos de integração a partir do stream, sem publicar direto
- [ ] Outbox em Postgres com Debezium para os serviços que usam banco relacional
- [ ] Inbox e idempotência no consumidor por `eventId`
- [ ] Os três pontos de [DUAL-WRITE.md](DUAL-WRITE.md) cobertos

## Fase 4. Coreografia do checkout
Cada serviço é um projeto próprio, com banco próprio, sem referência entre eles. Só os contratos de evento são compartilhados.
- [ ] Orders, Inventory, Payments, Invoices, Notifications
- [ ] Fluxo feliz: `order created`, `stock reserved`, `payment approved`, `invoice issued`
- [ ] Fluxo de falha: `product out of stock` cancela o pedido por evento
- [ ] Classificação de cada passo: compensable, pivot (Payment), retryable (Invoice, Notification)
- [ ] Antifraude entra sem alterar nenhum outro serviço
- [ ] Documentar a saga em diagrama, já que ela é implícita

## Fase 5. Orquestração (comparação)
- [x] Motor de saga reutilizável (compensable, pivot, retryable, estado persistido, retomada após queda)
- [x] Saga de transferência com compensação (testes)
- [ ] Ligar o orquestrador de transferência ao Accounts de verdade
- [ ] Comparar com a coreografia: rastreabilidade, acoplamento, SPOF, debug

## Fase 6. Hardening
- [ ] Versionamento de evento (upcasting)
- [ ] Dead letter e retry com backoff
- [ ] Crypto-shredding para dado pessoal
- [ ] Trace id atravessando os serviços e a saga
- [ ] Hash do payload junto da `Idempotency-Key`

## Fase 7. Docs, demo e contrato do front
- [ ] README final e diagramas
- [ ] Ícones e imagens aplicados
- [ ] OpenAPI de cada serviço publicado para gerar o client React
- [ ] Roteiro de demo de 10 minutos
- [ ] Perguntas de entrevista respondidas com o que foi construído

## Definição de pronto
1. Teste automatizado cobrindo a entrega
2. Documento atualizado
3. Commit com mensagem clara
