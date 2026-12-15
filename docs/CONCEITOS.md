<img src="../assets/icons/event.svg" width="56" align="right" alt="">

# Conceitos

Aqui está, organizado para estudo, tudo o que os dois vídeos de Renato Augusto ensinam, com o tempo aproximado de cada trecho para você voltar ao vídeo quando quiser. O que **não** foi coberto fica na última seção, para a gente não fingir que sabe.

- Vídeo A: Event Sourcing, aprenda a construir sistemas que vão além do CRUD (34 min)
- Vídeo B: Orquestração e Coreografia de microsserviços, guia completo (30 min)

## Parte 1. Event Sourcing (Vídeo A)

### Por que existe
- CRUD faz INSERT e depois UPDATE. Cada update sobrescreve o estado anterior, então você só sabe o estado atual, nunca como chegou nele (4:28).
- Ideia central: nunca sobrescrever, sempre acrescentar. "Não existe saldo, o saldo é só o reflexo de uma timeline" (8:07).
- Uma tabela de histórico com FK funciona no dia a dia, mas com alto volume de leitura e escrita ela vira joins e agregações, e o banco vira gargalo. E índice, que ajudaria a leitura, atrapalha a escrita (5:41 a 7:00).
- Casos de uso: extrato bancário, histórico de preço (PS5 de R$ 2.000 para R$ 4.000 em dois anos), rastreio de pedido.

### Os 5 elementos
1. Eventos imutáveis
2. Snapshots
3. Projections
4. CQRS
5. Um banco próprio para eventos (event store)

### Event store
- Opções de mercado: EventStoreDB ou Kafka (Kafka não é banco, mas persiste). O vídeo usa EventStoreDB (11:48).
- Eventos são JSON, sem tabelas, e ficam em **streams**, um por entidade.
- Convenção de nome: `entidade-ID`, por exemplo `account-123` (17:20).
- Todos os eventos da conta, mesmo de regras diferentes, ficam no mesmo stream: AccountOpened, depósito, saque, Pix, compra no débito.
- O ID da conta é decisão de negócio, normalmente o próprio número da conta.

### Reconstruir estado
- Para validar regra (ter saldo antes de sacar) o serviço consulta o **event store**, que é a fonte da verdade (25:56).
- Só que ler todos os eventos a cada requisição pesa, e é aí que entra o snapshot.

### Snapshot
- É uma fotografia do estado até o evento N, tirada numa frequência configurável (a cada 10, 50, 100, 1000 eventos) (26:44).
- Ele guarda o stream ID, o número do último evento contabilizado e o saldo, e nada mais é necessário.
- Como eventos são imutáveis, o saldo até o evento 4 nunca muda.
- Para ler, você pega o último snapshot e soma os eventos depois dele. No exemplo, são o snapshot (5.650) e o evento 5, ou seja, só 2 itens lidos.

### Projection e read model
- Projection é "nada mais que um consumer" (19:23): ela escuta o event store e monta uma visão boa para leitura.
- Banco de leitura: MongoDB no vídeo, mas pode ser Postgres, MySQL etc.
- A regra de projeção mora no código da projection: AccountOpened cria a conta com saldo 0 e a linha "account opening"; cada evento seguinte recalcula o saldo e acrescenta uma linha no statement.
- O front lê só desse banco, sem joins nem agregações (22:49).
- Podem existir várias projections sobre os mesmos eventos.

### CQRS junto
- A escrita vai para o event store (otimizado para escrita, imutável) e a leitura vem do banco de leitura (otimizado para leitura).
- "A implementação mais genuína de CQRS" (23:56).
- Leitura para exibir vai ao read DB, enquanto leitura para validar regra vai ao event store.

### Consistência eventual
- Como você escreve num banco e lê de outro, existe um atraso entre o evento e a projeção (24:32).
- Risco do vídeo: ter R$ 1.000, fazer Pix de R$ 1.000 e a tela ainda mostrar o saldo antigo antes da projeção atualizar.
- A resposta dele é que o read model só exibe, e quem valida a regra é o event store.

### Event replay e time travel
- Voltar ao evento zero e refazer a timeline para corrigir, aplicar regra nova ou criar uma projeção nova (30:18).
- Por exemplo, o Banco Central proíbe, um ano depois, uma tarifa de R$ 2,50 no cheque especial. Você reprocessa a timeline, acha cada cobrança e devolve o valor.
- Também serve para corrigir bug que gerou saque errado.

### Exemplo canônico (stream account-123)
| # | Evento | Valor | Saldo |
|---|--------|-------|-------|
| 0 | AccountOpened | | 0 |
| 1 | MoneyDeposited | + 10.000 | 10.000 |
| 2 | MoneyWithdrawn | - 1.500 | 8.500 |
| 3 | MoneyTransferred (Pix) | - 2.000 | 6.500 |
| 4 | CardPurchaseAuthorized | - 850 | 5.650 |

Esses são os números do diagrama que você mandou. Como a transcrição automática do vídeo troca alguns valores, ficamos com os do diagrama.

### Dinheiro no código
- Os valores do exemplo estão em reais. No código, dinheiro é um `Money`: um `long` em unidade menor (centavos) mais a moeda ISO 4217, que diz quantas casas ela tem (BRL 2, JPY 0).
- Os eventos de conta guardam o valor em unidade menor (`amountMinor`) junto com a moeda. O comando ainda recebe reais em `decimal` e converte para `Money`, recusando fração de centavo ou mistura de moedas, e os eventos antigos em `decimal` são convertidos na leitura por um upcaster. A decisão está em [DINHEIRO.md](DINHEIRO.md) e o versionamento em [VERSIONAMENTO-DE-EVENTOS.md](VERSIONAMENTO-DE-EVENTOS.md).

## Parte 2. Saga (Vídeo B)

### O problema
- No monolito, o checkout roda numa transação ACID: se falhou, é rollback. "Ou tudo acontece ou nada acontece" (3:24).
- Em microsserviços, o checkout toca vários bancos. Se o pagamento falha, pedido e estoque já foram commitados, então não dá para fazer rollback e é preciso uma **ação compensatória** (6:03).
- O API Gateway só roteia e não coordena, ou seja, falta um cérebro.
- Saga é o padrão que leva o sistema de volta a um estado consistente.

### Compensable, pivot e retryable (12:18 a 15:53)
| Tipo | Posição | Regra | Exemplo |
|------|---------|-------|---------|
| Compensable | antes do pivot | pode ser desfeita | Order, Inventory |
| Pivot | o ponto sem volta | concluída, a saga não volta mais | Payment |
| Retryable | depois do pivot | tenta de novo, escala para manual, nunca desfaz | Invoice, Notification |

O raciocínio é que, se o cliente pagou, não se perde a venda por causa de nota fiscal ou notificação. Se a prefeitura estiver fora do ar, a nota é emitida na mão.

### Orquestração (8:08 e 24:49)
- Um orquestrador conduz o processo e emite as compensações.
- Ferramentas citadas: Temporal (o mais usado), Cadence, Zeebe, Netflix Conductor, Kestra, AWS Step Functions, Azure Durable Functions, Google Workflows.
- E se o orquestrador cair? Ele tem banco próprio, grava cada passo concluído e retoma de onde parou (16:15). É uma pergunta clássica sobre sagas.
- Vantagens: rastreabilidade, visibilidade, fluxos complexos centralizados, testabilidade, debug mais simples.
- Desvantagens: **SPOF**, **alto acoplamento** (mudou contrato, mexe no orquestrador), risco de **god service**.

### Coreografia (17:27 a 29:29)
- Aqui não há cérebro: os serviços falam por um broker (Kafka, RabbitMQ, SQS) e cada um sabe o que fazer.
- "Saga coreografada nada mais é do que arquitetura orientada a eventos" (18:19).
- No fluxo do vídeo, Order cria o pedido e publica `order created`, que Inventory e Notification consomem. Inventory reserva e publica `stock reserved`, ou então `product out of stock`; nesse caso Order escuta, cancela e publica `order canceled`, e Notification avisa o cliente.
- Vantagens: baixo acoplamento técnico, baixo acoplamento temporal (Inventory offline, a fila acumula), facilidade de crescer (entra o antifraude sem mexer nos outros), times independentes.
- Desvantagens: **dual write problem**, **saga implícita** (exige documentação, um diagrama imenso), debug e teste mais difíceis.

### Dual write e outbox
O Vídeo B só cita o assunto ("vou falar no final") e remete a um vídeo à parte sobre Dual Write. Aqui o tema está em [DUAL-WRITE.md](DUAL-WRITE.md).

## O que os vídeos NÃO cobrem

Estes pontos são necessários num sistema real e vieram de outras fontes, por isso entraram no laboratório de propósito.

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
