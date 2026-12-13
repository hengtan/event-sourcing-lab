<img src="../assets/icons/event.svg" width="56" align="right" alt="">

# Conceitos

Tudo o que foi ensinado nos dois vídeos de Renato Augusto, organizado para estudo. Cada bloco marca o tempo aproximado no vídeo. O que **não** foi coberto está na última seção, para a gente não fingir que sabe.

- Vídeo A: Event Sourcing, aprenda a construir sistemas que vão além do CRUD (34 min)
- Vídeo B: Orquestração e Coreografia de microsserviços, guia completo (30 min)

## Parte 1. Event Sourcing (Vídeo A)

### Por que existe
- CRUD faz INSERT e depois UPDATE. Cada update sobrescreve o estado anterior, então você só sabe o estado atual, nunca como chegou nele (4:28).
- Ideia central: nunca sobrescrever, sempre acrescentar. "Não existe saldo, o saldo é só o reflexo de uma timeline" (8:07).
- Uma tabela de histórico com FK funciona no dia a dia. Em alto volume de leitura e escrita ela vira joins e agregações, e o banco vira gargalo. Índice atrapalha a escrita (5:41 a 7:00).
- Casos de uso: extrato bancário, histórico de preço (PS5 de R$ 2.000 para R$ 4.000 em dois anos), rastreio de pedido.

### Os 5 elementos
1. Eventos imutáveis
2. Snapshots
3. Projections
4. CQRS
5. Um banco próprio para eventos (event store)

### Event store
- Opções de mercado: EventStoreDB ou Kafka (Kafka não é banco, mas persiste). O vídeo usa EventStoreDB (11:48).
- Eventos são JSON, sem tabelas. Ficam em **streams**, um por entidade.
- Convenção de nome: `entidade-ID`, por exemplo `account-123` (17:20).
- Todos os eventos da conta, mesmo de regras diferentes, ficam no mesmo stream: AccountOpened, depósito, saque, Pix, compra no débito.
- O ID da conta é decisão de negócio, normalmente o próprio número da conta.

### Reconstruir estado
- Para validar regra (ter saldo antes de sacar) o serviço consulta o **event store**, que é a fonte da verdade (25:56).
- Ler todos os eventos a cada requisição pesa. A resposta é o snapshot.

### Snapshot
- Fotografia temporal do estado até o evento N. Frequência configurável (a cada 10, 50, 100, 1000 eventos) (26:44).
- Guarda o stream ID, o número do último evento contabilizado e o saldo. O resto é desnecessário.
- Como eventos são imutáveis, o saldo até o evento 4 nunca muda.
- Leitura: último snapshot mais os eventos depois dele. No exemplo: snapshot (5.650) mais o evento 5, só 2 itens lidos.

### Projection e read model
- Projection é "nada mais que um consumer" (19:23). Escuta o event store e monta uma visão boa para leitura.
- Banco de leitura: MongoDB no vídeo, mas pode ser Postgres, MySQL etc.
- A regra de projeção mora no código da projection: AccountOpened cria a conta com saldo 0 e a linha "account opening"; cada evento seguinte recalcula o saldo e acrescenta uma linha no statement.
- O front lê só desse banco, sem joins nem agregações (22:49).
- Podem existir várias projections sobre os mesmos eventos.

### CQRS junto
- Escrita no event store (otimizado para escrita, imutável). Leitura no banco de leitura (otimizado para leitura).
- "A implementação mais genuína de CQRS" (23:56).
- Leitura para exibir vai ao read DB. Leitura para validar regra vai ao event store.

### Consistência eventual
- Escreve num banco, lê de outro: existe atraso entre o evento e a projeção (24:32).
- Risco do vídeo: ter R$ 1.000, fazer Pix de R$ 1.000 e a tela ainda mostrar o saldo antigo antes da projeção atualizar.
- Resposta dele: o read model só exibe. Quem valida a regra é o event store.

### Event replay e time travel
- Voltar ao evento zero e refazer a timeline para corrigir, aplicar regra nova ou criar uma projeção nova (30:18).
- Exemplo: tarifa de R$ 2,50 no cheque especial proibida pelo Banco Central um ano depois. Reprocessa a timeline, acha cada cobrança e devolve o valor.
- Também serve para corrigir bug que gerou saque errado.

### Exemplo canônico (stream account-123)
| # | Evento | Valor | Saldo |
|---|--------|-------|-------|
| 0 | AccountOpened | | 0 |
| 1 | MoneyDeposited | + 10.000 | 10.000 |
| 2 | MoneyWithdrawn | - 1.500 | 8.500 |
| 3 | MoneyTransferred (Pix) | - 2.000 | 6.500 |
| 4 | CardPurchaseAuthorized | - 850 | 5.650 |

Esses são os números do diagrama que você mandou. A transcrição automática do vídeo troca alguns valores, então usamos os do diagrama.

### Dinheiro no código
- Os valores do exemplo estão em reais. No código, dinheiro é um `Money`: um `long` em unidade menor (centavos) mais a moeda ISO 4217, que diz quantas casas ela tem (BRL 2, JPY 0).
- Os eventos de conta guardam o valor em reais (`decimal`) e continuam assim, para o replay não mudar. O comando é que converte para `Money` e recusa fração de centavo ou mistura de moedas. Decisão completa em [DINHEIRO.md](DINHEIRO.md).

## Parte 2. Saga (Vídeo B)

### O problema
- Monolito: checkout numa transação ACID. Falhou, rollback. "Ou tudo acontece ou nada acontece" (3:24).
- Microsserviços: o checkout toca vários bancos. Se o pagamento falha, pedido e estoque já foram commitados. Não dá rollback, precisa de **ação compensatória** (6:03).
- O API Gateway só roteia, não coordena. Falta um cérebro.
- Saga é o padrão que leva o sistema de volta a um estado consistente.

### Compensable, pivot e retryable (12:18 a 15:53)
| Tipo | Posição | Regra | Exemplo |
|------|---------|-------|---------|
| Compensable | antes do pivot | pode ser desfeita | Order, Inventory |
| Pivot | o ponto sem volta | concluída, a saga não volta mais | Payment |
| Retryable | depois do pivot | tenta de novo, escala para manual, nunca desfaz | Invoice, Notification |

Raciocínio: pagou, então não se perde a venda por causa de nota fiscal ou notificação. Se a prefeitura estiver fora do ar, emite-se na mão.

### Orquestração (8:08 e 24:49)
- Um orquestrador conduz o processo e emite as compensações.
- Ferramentas citadas: Temporal (o mais usado), Cadence, Zeebe, Netflix Conductor, Kestra, AWS Step Functions, Azure Durable Functions, Google Workflows.
- Se o orquestrador cai: ele tem banco próprio, grava cada passo concluído e retoma de onde parou (16:15). Pergunta clássica de entrevista.
- Vantagens: rastreabilidade, visibilidade, fluxos complexos centralizados, testabilidade, debug mais simples.
- Desvantagens: **SPOF**, **alto acoplamento** (mudou contrato, mexe no orquestrador), risco de **god service**.

### Coreografia (17:27 a 29:29)
- Sem cérebro. Os serviços falam por um broker (Kafka, RabbitMQ, SQS) e cada um sabe o que fazer.
- "Saga coreografada nada mais é do que arquitetura orientada a eventos" (18:19).
- Fluxo do vídeo: Order cria o pedido e publica `order created`. Inventory e Notification consomem. Inventory reserva e publica `stock reserved`, ou `product out of stock`. Order escuta, cancela e publica `order canceled`. Notification avisa o cliente.
- Vantagens: baixo acoplamento técnico, baixo acoplamento temporal (Inventory offline, a fila acumula), facilidade de crescer (entra o antifraude sem mexer nos outros), times independentes.
- Desvantagens: **dual write problem**, **saga implícita** (exige documentação, um diagrama imenso), debug e teste mais difíceis.

### Dual write e outbox
No Vídeo B ele só cita ("vou falar no final", e remete ao vídeo "Dual Write, o problema que mais reprova em entrevistas"). Veja [DUAL-WRITE.md](DUAL-WRITE.md).

## O que os vídeos NÃO cobrem

Estes pontos são necessários para um sistema real e vieram de outras fontes. Fazem parte do laboratório de propósito.

- Expected revision (lock otimista) ao gravar no stream
- Versionamento e evolução de eventos (upcasting)
- Idempotência de consumidor e de projection
- Checkpoint e subscription do event store
- Falha e retry de projection
- Ordem de mensagens
- Apagar dado (LGPD) em stream append-only
- Dead letter queue
- Timeout de saga
- Quando NÃO usar event sourcing além de "app comum de baixo volume serve com CRUD"
