# Cronograma

Proposta de 8 fases, uma por semana, começando em 9 de dezembro de 2026. O ritmo assume estudo em tempo parcial. Cada fase termina com uma entrega verificável e um commit. Não avance de fase com teste vermelho.

Sem load balance, sem cluster, sem Kubernetes por enquanto. Um nó de cada coisa.

| Fase | Janela | Tema | Entrega que prova |
|------|--------|------|-------------------|
| 0 | 9 a 15 dez | Fundação | `make up` sobe tudo saudável |
| 1 | 16 a 22 dez | Event sourcing básico | Replay do stream `account-123` fecha em 5.650 |
| 2 | 23 a 29 dez | Snapshot, projection, CQRS | Apagar o Mongo e reconstruir pelo replay |
| 3 | 30 dez a 5 jan | Saga orquestrada | Transferência com compensação e retomada após queda |
| 4 | 6 a 12 jan | Dual write e outbox | Derrubar entre as duas escritas e nada se perde |
| 5 | 13 a 19 jan | Coreografia | Checkout em Kafka, mesmo resultado da orquestração |
| 6 | 20 a 26 jan | Hardening | Versionamento, concorrência, LGPD |
| 7 | 27 jan a 2 fev | Documentação e demo | README final, ícones, imagens, roteiro de demo |

Datas são proposta, ajuste conforme sua semana.

## Fase 0. Fundação
- [x] Repositório, `.gitignore`, `.env.example`
- [x] `docker-compose.yml` com perfis `core` e `saga`
- [x] `Makefile` (`up`, `up-all`, `down`, `ps`, `connector`)
- [ ] Subir `make up` e confirmar EventStoreDB em `localhost:2113` e Mongo com replica set
- [ ] Solution .NET 9 em `src/` (Domain, Application, Infrastructure, Api) e `tests/`
- [ ] CI simples: build e teste

## Fase 1. Event sourcing básico
- [ ] Agregado `Account` com `Apply(evento)` e reconstrução por fold
- [ ] Eventos: AccountOpened, MoneyDeposited, MoneyWithdrawn, MoneyTransferred, CardPurchaseAuthorized
- [ ] `POST /accounts` gera o ID e faz append no stream `account-{id}`
- [ ] Regra de saque lê o stream, nunca o read model
- [ ] **Expected revision**: dois saques concorrentes, um deles falha
- [ ] Teste: replay do exemplo canônico dá 5.650

## Fase 2. Snapshot, projection, CQRS
- [ ] Snapshot a cada N eventos (configurável), guarda stream ID, último evento e saldo
- [ ] Leitura: último snapshot mais eventos seguintes
- [ ] Projection como consumer do stream, gravando no Mongo (saldo e statement)
- [ ] Checkpoint atômico com o dado projetado
- [ ] Endpoint de leitura vindo só do Mongo
- [ ] Demonstrar consistência eventual (Pix duplo) e a correção validando no event store
- [ ] Event replay: apagar o Mongo e reconstruir
- [ ] Segunda projection sobre os mesmos eventos (ex.: total gasto por mês)
- [ ] "Time travel": saldo em uma data passada

## Fase 3. Saga orquestrada
- [ ] Máquina de estados da transferência (MassTransit ou implementação própria)
- [ ] Classificar cada passo: débito compensable, crédito pivot, notificação retryable
- [ ] Compensação por evento novo, nunca apagando o original
- [ ] Estado da saga persistido a cada passo
- [ ] Teste de caos: matar o orquestrador no meio e provar a retomada
- [ ] Timeout de saga

## Fase 4. Dual write e outbox
- [ ] Reproduzir o dual write (cai entre INSERT e publish)
- [ ] Outbox em Postgres para o orquestrador
- [ ] Debezium publicando no Kafka (`make connector`)
- [ ] Inbox e idempotência no consumidor por `eventId`
- [ ] Os três pontos de [DUAL-WRITE.md](DUAL-WRITE.md) cobertos

## Fase 5. Coreografia
- [ ] Order, Inventory, Payment, Invoice, Notification via Kafka
- [ ] Fluxo feliz e fluxo `product out of stock`
- [ ] Mesma saga das duas formas, comparar o que dói em cada uma
- [ ] Documentar a saga (diagrama), já que ela é implícita
- [ ] Serviço antifraude entrando sem alterar os demais

## Fase 6. Hardening
- [ ] Versionamento de evento (upcasting) com um campo novo em MoneyDeposited
- [ ] Dead letter e retry com backoff
- [ ] Crypto-shredding para apagar dado pessoal sem reescrever o stream
- [ ] Observabilidade mínima: logs estruturados, trace id passando pela saga

## Fase 7. Documentação e demo
- [ ] README final com diagramas e quickstart
- [ ] Ícones e imagens aplicados (ver [DESIGN.md](DESIGN.md))
- [ ] Roteiro de demo de 10 minutos
- [ ] Perguntas de entrevista respondidas com o que foi construído

## Definição de pronto de cada fase
1. Teste automatizado cobrindo a entrega
2. Documento atualizado
3. Commit com mensagem clara
