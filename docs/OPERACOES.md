# Conciliação e fila de operações

Dinheiro que mexe em dois lugares (o nosso razão e o banco) precisa de alguém conferindo se os dois contam a mesma história. Aqui isso é um serviço, não um cron esquecido: a conciliação compara, cada diferença vira um item com **dono** e **prazo**, e o que se resolve sozinho fecha sozinho.

## O que é comparado

| Lado | Fonte | O que entra |
|---|---|---|
| Banco | `GET /statement` do banco simulado | Toda transferência que ele liquidou, na moeda pedida |
| Razão | Diários da conta de compensação (`clearing`) do tenant | Os diários `payout:{id}:settle`, com o valor que chegou à compensação |

A comparação (`Reconciler.Compare`) é uma função pura: recebe as duas listas e diz onde discordam. Por isso cada tipo de divergência tem teste sem banco, sem Postgres e sem relógio.

| Divergência | Quando acontece | Prazo |
|---|---|---|
| `StatusMismatch` | O banco liquidou e o nosso razão ainda retém o dinheiro (o webhook se perdeu) | 4 h |
| `MissingAtBank` | Liquidamos aqui e o banco não tem essa transferência | 4 h |
| `AmountMismatch` | Os dois liquidaram, com valores diferentes | 4 h |
| `UnknownAtLedger` | O banco liquidou algo que nenhum payout nosso explica | 8 h |
| `dead_letter` | Uma mensagem desistiu e foi para a fila de mortas | 24 h |

A conciliação **nunca move dinheiro**. Ela só lê e abre itens. Corrigir é decisão de uma pessoa.

## A fila

Um item nasce `Open`, vira `InProgress` quando alguém o assume e `Resolved` quando alguém diz o que fez. Regras que o domínio garante:

- **Ninguém fecha o que ninguém assumiu** (`ops.needs_owner`), e ninguém fecha sem escrever o motivo (`ops.resolution_required`).
- **O mesmo problema nunca abre duas vezes.** O id do item é um hash de `tenant|tipo|assunto`, então conciliar de novo encontra o item que já existe.
- **Voltou depois de fechado, reabre o mesmo item**, com prazo novo, dono e histórico preservados.
- **Se a diferença sumiu** (o webhook atrasado chegou), o item fecha sozinho como `converged`, sem passar por ninguém.
- **Assumir e fechar são idempotentes.** Assumir de novo como o mesmo dono, ou fechar de novo com as mesmas palavras, não acrescenta nada ao histórico.
- **Duas pessoas no mesmo item não se sobrescrevem.** Toda escrita é compare-and-set pela versão; quem perde recebe `ops.concurrent_update` e a lista recarrega.

O armazenamento tem duas implementações atrás da mesma porta: memória (padrão e testes) e Postgres (`ledger_ops_items`, documento `jsonb` com as colunas que a lista precisa ao lado).

## Mensagens mortas

O consumidor Kafka já manda a mensagem que esgotou as tentativas para `<tópico>.dlq`. O `DeadLetterOpsHandler` assina esses tópicos e abre um item por mensagem.

```
Ops__DeadLetterTopics=orders.events.dlq,payments.events.dlq
Kafka__BootstrapServers=kafka:9092
```

O item guarda **de onde veio, que tipo era e o correlation id**, e nunca o conteúdo. O payload pode ter dado pessoal, e a fila é lida por gente. O mesmo id de mensagem não abre dois itens.

## API (só equipe: `operator` ou `admin`)

| Operação | Rota |
|---|---|
| `runReconciliation` | `POST /ops/reconciliations` com `{ currency }` |
| `getOpsSummary` | `GET /ops/summary` |
| `listOpsItems` | `GET /ops/items?status=Open|InProgress|Resolved` |
| `getOpsItem` | `GET /ops/items/{id}` |
| `assignOpsItem` | `POST /ops/items/{id}/assign` com `{ owner }` |
| `resolveOpsItem` | `POST /ops/items/{id}/resolve` com `{ resolution }` |

Toda escrita exige `Idempotency-Key`. Banco fora do ar responde 503 com `bank.unavailable` e não abre nada. Um item de outro tenant responde 404.

## No console

A tela **Operações** (só para a equipe) mostra quatro contadores, o botão **Comparar com o banco** e a lista. Cada item diz em palavras comuns o que aconteceu, quanto falta para o prazo (ou quanto passou), quem é o dono e, se você abrir o detalhe técnico, o histórico completo. Assumir é um clique e leva o seu e-mail como dono.

## O que está provado

- Cada tipo de divergência, pela função pura.
- O ciclo de vida do item, o prazo de cada tipo e as regras de dono e motivo, com relógio controlado.
- A conciliação sobre o razão de verdade: acha, não duplica, cura sozinha, ignora outra moeda e outro tenant, e deixa o razão idêntico antes e depois.
- Dois hosts reais por HTTP: um webhook perdido (o banco liquida, o webhook falha) vira `StatusMismatch`, ganha dono, e **fecha sozinho quando o webhook finalmente chega**; uma transferência que ninguém pediu vira `UnknownAtLedger` e uma pessoa a fecha com motivo.
- Postgres de verdade: ida e volta com o histórico inteiro, escrita com versão velha recusada, 12 escritores disputando a mesma versão com exatamente 1 vencedor.
- Kafka de verdade: uma mensagem posta num `.dlq` vira item em 24 h, sem o payload.
- Tela: testes de unidade e 4 cenários no Chrome (fluxo completo, papel do usuário, e axe WCAG AA nos temas claro e escuro).
- Mutação: tirar a comparação de valor, ou tornar o id do item aleatório, derruba os testes.

## O que não está provado

- **O banco é falso.** O extrato real traz atraso de liquidação, fusos, tarifas e lançamentos de outras naturezas. O formato aqui é o mínimo para provar o desenho.
- **Banco por tenant só nos testes.** Com `Bank:Providers` e `Bank:Tenants` a conciliação de cada tenant lê o extrato do banco desse tenant ([PROVEDORES](PROVEDORES.md)). No modo de um banco só, o extrato não distingue tenants, e a demo continua nesse modo.
- **Sem agendamento.** A conciliação roda quando alguém clica ou chama a API. Um job periódico é trivial de acrescentar, e o que precisa de decisão é a frequência.
- **Sem notificação.** Um item atrasado aparece no contador, mas ninguém é avisado fora do console.
- **Só pagamentos (payouts).** Depósitos e cartões ainda não têm contrapartida externa para conciliar.
