# Replay de eventos contra arquivos aprovados

Aqui você entende como o lab garante que uma mudança num projetor ou num upcaster não altera, sem ninguém perceber, o que os eventos já gravados viram na leitura. Um corpus pequeno de streams gravados passa por todos os projetores, pelas dobras dos agregados e pela cadeia de upcasters, e o resultado precisa bater byte a byte com arquivos aprovados no repositório. Qualquer diferença derruba o build com um diff legível.

Versão em inglês: [en/EVENT-REPLAY.md](en/EVENT-REPLAY.md).

## Por que isso importa num sistema orientado a eventos

O stream só cresce e nunca é reescrito, por isso o mesmo evento gravado hoje vai ser lido por todas as versões futuras do código. Uma projeção reconstruída do zero, um upcaster que muda um padrão ou uma dobra de agregado que passa a ignorar um tipo de evento mudam o saldo, o extrato ou o diário de contas antigas, e os testes unitários quase nunca pegam isso, já que eles montam eventos novos com o código novo. O replay faz o caminho contrário: parte do que está armazenado e confere o que sai.

## O que a suíte compara

O projeto é `tests/Unit/Lab.Replay.Tests` e não depende de infraestrutura. Os projetores rodam sobre os stores em memória que eles já suportam, e o serializador é o que o próprio serviço registra, com os upcasters de `AddAccountsApplication`. Assim, tirar o registro do upcaster também quebra o replay.

| Arquivo aprovado (`golden/`) | De onde vem |
|---|---|
| `accounts-read-model.json` | `AccountReadModelProjection`: saldo, versão, extrato e o que cada shard já varreu |
| `accounts-monthly-spending.json` | `MonthlySpendingProjection` |
| `accounts-by-holder.json` | `HolderAccountsProjection` |
| `accounts-journal.json` | `JournalProjection`, o diário de partidas dobradas do Accounts |
| `accounts-hot-shards.json` | `HotShardProjection`, o total de cada shard de conta quente |
| `accounts-tenant-feed.json` | `TenantEventFeedProjection`, o feed por tenant com o envelope de integração |
| `accounts-integration-envelopes.json` | `AccountIntegrationMapper`, o que o publicador manda para o Kafka |
| `accounts-reconciliation.json` | `Reconciler` sobre o diário e o read model projetados, que também precisa sair saudável |
| `accounts-aggregates.json` | `Account` e `AccountShard` reconstruídos dos streams, pelo snapshot de estado |
| `accounts-upcast-events.json` | Cada evento gravado numa versão antiga, como ele sai depois da cadeia de upcasters |
| `ledger-aggregates.json` | `FundHold`, `CardPayment`, `Payout` e `TermDeposit` reconstruídos dos streams |
| `ledger-cells.json` | Os lançamentos do razão passados pelo `CellRoutedJournalStore` real com duas células, com o saldo de cada conta por célula, e cada tenant somando zero |

Um teste à parte confere que a lista de projeções registradas no Accounts é exatamente a que a suíte cobre, então uma projeção nova sem arquivo aprovado faz o teste falhar.

A serialização é determinística: chaves em ordem ordinal, enums pelo nome, recuo de dois espaços e fim de linha LF. Coleções que vêm de `HashSet` (referências e tokens) são ordenadas antes, e nenhum horário da execução entra no arquivo. Os horários que aparecem são os dos eventos, e a conciliação usa como "agora" o último horário do corpus.

## O corpus

São três arquivos em `tests/Unit/Lab.Replay.Tests/corpus/`, que somam cerca de 44 KB:

- `accounts.jsonl`, com 56 eventos das categorias `account` e `accountshard`;
- `ledger.jsonl`, com 32 eventos de `fund-hold`, `card-payment`, `payout` e `term-deposit`;
- `ledger-journals.jsonl`, com os 29 lançamentos que o razão aceitou nas mesmas histórias.

Cada linha guarda o evento como o store guarda: o nome do tipo com que foi escrito e o payload JSON cru, nunca a classe. As histórias cobrem salário, compras no cartão e saque; transferências pela saga real, inclusive uma para conta inexistente que debita, falha no crédito e devolve com `:refund`, e uma recusada por saldo; uma conta quente de marketplace com 4 shards, 16 vendas, um saque do saldo principal e duas varreduras; no razão, captura parcial e reembolso de cartão, estorno, captura acima do autorizado com gorjeta e liquidação, reservas de saldo capturada, liberada e vencida pelo worker de expiração, payout liquidado por webhook, liquidado na hora e recusado pelo banco, e depósitos a prazo resgatado no vencimento, resgatado antes com a recompensa devolvida e cancelado por falta de saldo. Há dois tenants no razão, `uk` na célula compartilhada e `us` numa célula própria.

Uma conta inteira foi gravada no formato antigo: os depósitos dela estão como `account.money-deposited.v1`, sem `channel` nem `counterpartyAccountId`, que é o formato de antes desses campos existirem. O upcaster precisa devolvê-los com o canal `legacy`.

Além disso, metade dos eventos de dinheiro de cada tipo está no formato de antes da unidade menor, com `amount` em `decimal` e sem `currency`, e a outra metade no formato novo, alternando dentro dos mesmos streams. Assim o replay lê cada evento antigo com a cabeça do stream, como o store faz, e passa pelos upcasters de unidade menor descritos em [VERSIONAMENTO-DE-EVENTOS.md](VERSIONAMENTO-DE-EVENTOS.md).

O corpus é anônimo por construção. Os nomes de comerciante e de destino são inventados (`merchant-grocer-01`, `dest-uk-0001`), não há e-mail nem nome de pessoa, e todo id, com hífen ou no formato de 32 dígitos, é trocado por um id estável na ordem em que aparece (`00000000-0000-4000-8000-000000000001` e assim por diante). Os testes de `CorpusTests` conferem isso a cada execução: nenhum `@`, nenhum id fora do formato estável, todo tipo de evento que os serviços escrevem presente no corpus, todo upcaster com o tipo de origem presente e o tamanho total abaixo de 2 MB. A única exceção à cobertura de tipos é `deposit.matured.v1`, porque nenhum handler o emite hoje, e ela está listada no teste para que um produtor novo a tire de lá.

## Como o corpus é gravado

O corpus vem de `Scenarios.cs`, que roda as histórias pelos handlers de comando, agregados e sagas reais, sobre o store em memória e um relógio congelado. Um store com escuta guarda cada append na ordem em que foi aceito, e um book com escuta guarda cada lançamento postado. Por isso o que está no corpus é o que o código de produção escreve, e gravar duas vezes produz arquivos idênticos.

Gravar de novo é uma decisão, não um passo do build: o corpus é fixture e só muda com `make replay-record`, revisado como código e seguido de `make replay-approve`.

## Como rodar e como aprovar

```bash
make replay-test     # compara com os arquivos aprovados, falha em qualquer diferença
make replay-approve  # REPLAY_APPROVE=1: reescreve golden/ e mostra o que mudou no git
make replay-record   # REPLAY_RECORD=1: grava o corpus de novo a partir dos cenários
```

No modo padrão a suíte só lê. Quando um arquivo diverge, a mensagem traz o arquivo, a primeira linha que mudou, até 40 linhas de diff com `-` para o aprovado e `+` para o atual, e o caminho do `*.received.json` completo deixado nos binários do teste. Aprovar no CI é recusado: com `CI=true`, `REPLAY_APPROVE=1` falha, já que a aprovação acontece numa estação e passa pela revisão do diff.

No CI, a suíte roda no job `build-and-unit` num passo próprio, logo depois do build, e de novo dentro do `dotnet test` da solução.

## A prova de que pega regressão

Duas quebras de propósito, cada uma desfeita em seguida.

Na primeira, o upcaster de depósito passou a preencher o canal com `api` em vez de `legacy`. Só `accounts-upcast-events` falhou, com este diff:

```text
--- golden (approved)  +++ replay (now), first change at line 5:
-     5 |       "channel": "legacy",
+     5 |       "channel": "api",
```

e o mesmo par nas linhas 19 e 33, uma para cada depósito antigo.

Na segunda, `SpendingProjector` deixou de contar compras no cartão como gasto. `accounts-monthly-spending` falhou, com o gasto de janeiro da primeira conta caindo de 527,55 para 465,00, o mês de fevereiro dessa conta sumindo, porque só tinha compra no cartão, e o gasto de fevereiro da segunda conta caindo de 32,99 para 20,00.

Nos dois casos os outros 17 testes passaram, ou seja, a falha apontou o arquivo certo.

## O que não está provado

- O corpus foi gravado de cenários em memória, não capturado de um EventStoreDB real nem da demo. O seed da demo (`scripts/seed-demo.py`) fala HTTP com os serviços no ar e não foi usado, e os cenários de caos do banco (`BankChaosTests`) não foram gravados: as falhas do corpus são roteirizadas.
- Os eventos no formato antigo (o depósito v1 e as versões em `decimal`) foram produzidos convertendo de volta eventos novos, não por um binário antigo.
- Os projetores rodam sobre os stores em memória. O mapeamento para BSON no Mongo e o `PostgresJournalStore` não passam pelo replay, e o replay das células usa um `InMemoryJournalStore` por célula atrás do roteador real.
- O razão não tem projeções de eventos: o replay confere as dobras dos agregados e repassa os lançamentos gravados pelas células, sem derivá-los dos eventos.
- As posições do corpus são as do log global do store em memória, não as posições de categoria do EventStoreDB.
- Um arquivo aprovado fixa o comportamento atual. Ele detecta mudança, mas só prova correção onde há asserção própria: a conciliação saudável e cada tenant somando zero em cada célula.
