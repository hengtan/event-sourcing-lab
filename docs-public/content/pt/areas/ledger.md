---
title: Razão
lead: Um razão em partidas dobradas no Postgres, em que todo lançamento soma zero.
sources:
  - docs/en/LEDGER.md
  - docs/RAZAO.md
  - docs/BANCO-SIMULADO.md
  - src/Services/Ledger
  - docs/en/FAIL-CLOSED.md
  - docs/en/CACHE-STAMPEDE.md
  - docs/en/READ-REPLICA.md
---
## Fundamentos

O dinheiro fica em lançamentos formados por partidas. Em cada lançamento, débitos e créditos são iguais, e as tabelas recusam UPDATE, DELETE e TRUNCATE. Por isso, corrigir um erro significa fazer um lançamento novo, nunca editar um antigo. Nos contêineres, o serviço conecta como `ledger_app`, um papel que só consegue acrescentar lançamentos e mover um saldo, então ele também não consegue desligar essas regras.

Um job de conciliação compara os livros com os extratos do banco, e o balancete sempre soma zero. Para entender uma divergência, a equipe lê `GET /ops/divergence-evidence`, que reconstrói o payout dos próprios eventos numa data ou revisão e nunca abre nem fecha item da fila. Depósitos a prazo, pagamentos de cartão e reservas de fundos são máquinas de estado construídas sobre esses mesmos lançamentos.

## Guia de implementação

Toda partida precisa de uma `reference`, que funciona como chave de idempotência do movimento de dinheiro. O store trava as linhas de saldo que vai alterar com `SELECT ... FOR UPDATE`, sempre na mesma ordem de conta, por isso lançamentos concorrentes não perdem atualização e duas transferências em sentidos opostos não entram em deadlock, e uma rajada de retries com a mesma referência grava uma vez só, sem segurar duas conexões do pool por retry. Um saque passa por `Requested`, `Submitted` e termina em `Settled` ou `Failed`. Quando você pede um saque, o razão primeiro segura o dinheiro e só depois fala com o banco.

O razão só atende um tenant que o catálogo de tenants conhece e mantém ligado. Toda rota confere o tenant do token antes de rodar, e as rotas de financiar carteira, abrir depósito, autorizar cartão e pedir saque conferem também se o tenant pode lançar naquela moeda. Um tenant nunca lê carteira, extrato, depósito, pagamento de cartão, saque nem balancete de outro.

Uma reserva de fundos separa dinheiro da carteira até um prazo, mais ou menos como uma autorização de cartão. O saldo da carteira é o saldo disponível e a conta `hold` guarda o que está reservado, por isso uma reserva nunca deixa o disponível abaixo de zero. Antes do prazo, você pode capturar a reserva inteira ou só uma parte, e o resto volta para a carteira, ou então liberá-la.

Depois do prazo, um worker devolve o dinheiro. A hora de vencimento é uma linha no Postgres gravada antes de qualquer dinheiro se mover e lida por toda réplica depois de todo reinício, nunca um timer em memória nem um TTL do Redis. Capturar, liberar e expirar lançam todos numa mesma referência de fechamento, ou seja, quando dois deles disputam, exatamente um move o dinheiro. O pagamento de cartão fecha do mesmo jeito: captura e estorno dividem a referência `card:{id}:close`, então uma captura disputando com um estorno não consegue liberar outra autorização que o mesmo cliente tenha na conta `hold`.

Os lançamentos também podem ser divididos em células. Cada célula é um banco ou schema Postgres próprio, com pool e bulkhead de escrita próprios, e o catálogo de tenants coloca cada tenant numa delas (`shared` por padrão). Cada instância guarda por alguns segundos onde o tenant mora, e consultas simultâneas do mesmo tenant dividem uma única leitura do diretório de alocação. Quando uma célula trava, as escritas presas ocupam só as vagas dela e as seguintes recebem 503 `ledger.cell_saturated` na hora, enquanto os tenants das outras células seguem escrevendo normalmente.

Para mudar um tenant de célula, use o comando `cells move TENANT CELULA` do binário do Ledger. Ele congela as escritas do tenant, copia os lançamentos e só troca a alocação quando as duas células batem no mesmo checksum, nas mesmas somas por conta e moeda e no balancete zero. A latência e os erros dos lançamentos são medidos por célula.

Para a cauda longa de tenants pequenos existe também um roteador por anel de hash consistente, com 160 nós virtuais por shard e hash SHA-256, que põe cada tenant num shard sem escolha manual. Um diretório versionado guarda as exceções, como o tenant grande fixado num shard dedicado fora do anel, e toda mudança nele só entra a partir da versão lida. A mudança online de shard deixa o tenant escrevendo na origem durante o snapshot e as rodadas de catch-up, congela só no fim para copiar a cauda e os lançamentos que commitaram tarde, e troca de shard quando os dois lados dão o mesmo checksum.

O schema tem um dono próprio. Um job `migrate` de uma vez só roda antes do serviço como dono, aplica o schema numa transação, mantém todas as linhas que já existem e concede ao `ledger_app` exatamente o que o serviço usa: inserir e ler lançamentos e linhas, e atualizar só a coluna `balance` de um saldo. Rodar de novo converge para as mesmas permissões. Uma vez por dia, às 03:00 UTC, uma conferência recalcula cada saldo a partir das linhas e a soma de cada lançamento num snapshot somente leitura, e abre um item de operação para cada conta divergente e para cada lançamento que deixou de somar zero. `make ledger-verify` roda a mesma conferência na hora e imprime uma linha por tenant, com a diferença e nunca o saldo.

O saldo e o extrato da carteira também podem vir de uma réplica do Postgres por streaming, ligada por `Postgres:ReplicaConnectionString`. Com ela ligada, toda escrita bem-sucedida responde com `X-Commit-Position`, a posição do WAL do primário depois do commit. Uma leitura sem token vem da réplica e aceita o atraso dela, enquanto uma leitura que devolve a posição em `X-Min-Position` espera a réplica reaplicar até ali, por até 500 ms, e cai no primário se ela não chegar, falhar ou não estiver em recuperação. Os cabeçalhos `X-Read-Source` e `X-Read-Reason` dizem de onde veio a resposta, e o atraso da réplica em bytes de WAL é publicado na métrica `lab.ledger.replica.lag_bytes`.

@operations

## Eventos

O razão publica os seus eventos no Kafka ou no Service Bus simulado, atrás do mesmo contrato. Os webhooks do banco voltam assinados e são aplicados uma única vez, mesmo quando chegam repetidos ou fora de ordem.

## Erros e solução de problemas

As recusas usam códigos como `ledger.unbalanced`, `ledger.reference_required`, `ledger.reference_reused`, `ledger.insufficient_funds`, `ledger.invalid_currency` (um código fora da tabela ISO 4217, cujo expoente não se conhece) e `payout.amount_mismatch`. Uma captura feita no prazo ou depois dele recebe 422 `fund_hold.expired`, mesmo que o worker ainda não tenha rodado, e uma reserva que outra requisição fechou antes recebe 409 `fund_hold.already_closed` ou `fund_hold.wrong_state`. Uma captura ou um estorno de cartão que perde para o outro recebe 409 `card.already_closed`. Um token de tenant desconhecido recebe 403 `tenant.unknown`, um tenant desligado recebe 403 `tenant.disabled` e uma moeda fora da lista do tenant recebe 422 `tenant.currency_not_allowed`, sempre em problem+json.

Se o tenant está mudando de célula, as escritas dele recebem 503 `ledger.tenant_migrating` com `Retry-After`. Como nada foi lançado, repetir a mesma `Idempotency-Key` é seguro. Uma célula mal configurada, ou um tenant alocado numa célula que não existe, impede o serviço de subir. E um webhook assinado que contradiz um estado final, informa outro valor ou traz um tipo que o razão não conhece não move dinheiro e abre um item `bank.event_unapplied` na fila de operações.

Quando o banco responde algo que não dá para ler como resultado definitivo, como um timeout depois do envio, um corpo que não é JSON, um status desconhecido ou uma transferência que não é a que mandamos, o payout fica em `Requested` com o dinheiro retido e abre um item `bank.outcome_unknown`, que fecha sozinho quando o banco der a resposta definitiva. Um `advance` nesse estado recebe 409 `payout.bank_outcome_unknown`, e um extrato ilegível para a conciliação com 502 `bank.statement_unreadable` antes de comparar ou fechar qualquer coisa. Um lançamento que levaria um saldo além do que cabe em 64 bits é recusado inteiro com `ledger.amount_overflow`, antes de gravar. Um razão configurado para o job `migrate` se recusa a subir se o papel dele no banco for superusuário ou puder mudar o livro, e a conferência do livro abre itens `ledger.balance_drift` e `ledger.unbalanced_journal` com prazo de 4 horas, que nunca fecham sozinhos.

## Escopo e limites

Toda rota que move dinheiro guarda a `Idempotency-Key` no Postgres, ao lado do razão: a chave é reservada antes de a rota rodar, cada lançamento entra nela dentro da transação do próprio lançamento, e a resposta inteira fica guardada, por isso uma repetição que chega a um processo novo recebe os mesmos bytes com `Idempotency-Replayed: true`, nunca um 409. A chave de um processo que morreu responde 409 `idempotency.in_progress` com `Retry-After` até o prazo de 30 segundos vencer, e aí a repetição termina o trabalho uma vez só. Um pedido lento, mas vivo, continua renovando esse prazo, então a repetição recebe 409 em vez de rodar ao lado dele, e um pedido que mesmo assim perdeu a chave responde com a resposta guardada, nunca com a própria. As chaves ficam 30 dias, e uma varredura apaga só as concluídas depois disso, nunca uma em andamento. Reusar a chave depois disso ainda não vira operação nova, porque as referências dos lançamentos e os ids tirados da chave a reconhecem, então um crédito em carteira repetido depois da varredura credita uma vez só. Com células, a chave e o lançamento moram em bancos diferentes e não ficam na mesma transação, e os testes simulam a morte do processo em vez de matar um processo de verdade. A autorização de cartão, o payout, o depósito a prazo e a reserva tiram o id do tenant e da chave, então o mesmo pedido depois de um reinício devolve o mesmo id em vez de reter o dinheiro de novo, e a mesma chave com outro corpo recebe 422 `idempotency.key_reuse`. Um depósito a prazo que não conseguiu travar o principal é cancelado, e repetir a abertura com a mesma chave responde 422 `deposit.cancelled`, já que a primeira tentativa também falhou; para abrir de novo, use uma chave nova. Um saque preso em `Requested` espera uma chamada `advance` ou a conciliação. O limite por operação e a exigência de KYC do catálogo ainda não são aplicados pelo razão.

As células cobrem só os lançamentos, foram testadas como bancos de um mesmo servidor Postgres e não estão ligadas na demo. Além disso, uma mudança de célula congela o tenant durante toda a cópia e ainda não foi medida com um tenant grande. O roteador por anel e a mudança online existem como biblioteca testada contra dois bancos de shard num mesmo servidor, ainda não estão ligados no serviço nem no comando `cells`, e o congelamento delas foi medido só com até 2.100 lançamentos.

A réplica de leitura foi testada com primário e réplica na mesma máquina, não funciona junto com as células, não tem failover e não está ligada na demo. O contrato OpenAPI ainda não anuncia os cabeçalhos do token.

A expiração das reservas foi testada com duas instâncias num mesmo processo, contra EventStoreDB e Postgres reais, e não com réplicas em máquinas diferentes, relógios atrasados ou carga. A corrida entre captura e estorno do cartão rodou 300 vezes em memória e 300 vezes contra EventStoreDB e Postgres reais sem nenhum vazamento, mas nenhum teste força o caminho em que o perdedor grava primeiro o evento do vencedor. O papel mínimo cobre o razão só no Compose: os outros serviços ainda chegam ao mesmo banco como superusuário, o Kubernetes, o Azure e as células ainda criam o schema na subida, e a divisão de papéis ainda não rodou na demo pública. A conferência acha uma linha ou um saldo editado, mas não uma edição que mantém o lançamento balanceado, que depende do encadeamento por hash que vem depois. Volumes de produção não estão provados.
