# Explicar uma divergência com viagem no tempo

Aqui você aprende a pedir a um agente de IA que explique por que o razão e o banco discordam sobre um payout, e entende por que essa ferramenta pode ler o passado do sistema sem nunca conseguir alterá-lo. A página mostra o desenho da ferramenta `explain_divergence`, como ela reconstrói o estado de uma data a partir dos eventos e quais barreiras limitam o estrago que um agente mal comportado poderia fazer.

English version: [en/EXPLAIN-DIVERGENCE.md](en/EXPLAIN-DIVERGENCE.md).

## O problema que ela resolve

A conciliação compara o extrato do banco com o que o razão diz que liquidou e abre um item na fila de operações para cada diferença ([LEDGER.md](LEDGER.md)). O item diz o tipo da divergência, mas não conta a história. Para entender um `StatusMismatch`, o operador precisa saber em que estado o payout estava quando a divergência apareceu, se o lançamento de liquidação existia, quanto havia na conta de liquidação naquele momento e o que o banco listou. Juntar isso à mão significa abrir o stream, o razão e o extrato, e é exatamente o tipo de leitura que um agente faz bem, desde que não possa fazer mais nada.

## Como chamar

A ferramenta faz parte do servidor MCP do `Lab.AgentTools.Api` e exige o escopo `ledger:reconciliation:read`. Ela aceita duas formas de entrada:

| Forma | Argumentos | Quando usar |
|---|---|---|
| Por item | `itemId` | Você tem o item da fila. A data padrão é o momento em que ele foi aberto |
| Por referência | `currency`, `reference`, `asOf` | Você tem a referência do banco e a data, sem item aberto. A conta é a de liquidação do tenant naquela moeda |

Os dois modos aceitam ainda `revision`, que para a reconstrução do payout numa revisão do stream, `maxEvents` (de 1 a 50, padrão 20) e `windowHours` (de 1 a 72, padrão 24). O tenant nunca é argumento de verdade: ele vem do token. Se o agente mandar `tenant` com outro valor, a chamada é negada e fica registrada como `denied`.

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"explain_divergence","arguments":{"itemId":"<id do item>","maxEvents":10}}}
```

A resposta é um JSON com blocos fixos: `target`, `asOf`, `window`, `balanceAsOf` (o saldo da conta de liquidação reconstruído), `payoutAsOf` (o payout reconstruído), `events`, `ledgerEntry` (o lançamento de liquidação ou a falta dele), `bankLine`, `truncated` e `explanation`, com `likelyCause`, `summary`, `differenceMinor`, `checks` e `basis`.

## Viagem no tempo com event sourcing

Num sistema orientado a eventos o estado atual é uma dobra de todos os eventos, e por isso o estado de qualquer momento passado é a mesma dobra parada mais cedo. A ferramenta usa isso em dois lugares:

- **O payout** é lido do próprio stream (`payout-<id>`). O Ledger aplica só os eventos com `OccurredAt` até a data pedida e, se houver `revision`, só até aquela revisão, e entrega o estado que `Payout.FromHistory` devolve. A lista de eventos marca cada um como `applied` ou não, então o agente vê o que aconteceu depois da data sem que isso contamine o estado reconstruído.
- **O saldo da conta de liquidação** é a soma das linhas dos lançamentos com data até o momento pedido. O razão só cresce, então somar até uma data dá o saldo daquela data, do mesmo jeito que `GET /accounts/{id}/balance-at` faz no Accounts.

O caso que justifica a ideia está em `DivergenceEvidenceTests`: o banco liquida um payout sem avisar, a conciliação abre o item, e duas horas depois o webhook chega e o razão se acerta. Pedir a evidência pelo item devolve o payout como `Submitted` e a conta sem o lançamento, porque foi assim que a divergência nasceu. Pedir com a data de agora devolve `Settled` e o lançamento. Sem a viagem no tempo, o agente olharia o estado curado e concluiria que nunca houve problema.

O lado do banco não tem viagem no tempo. Um extrato bancário não tem histórico para reproduzir, por isso a linha do banco é lida como está agora, e a resposta diz isso em `bankLine.readAsOf`.

## Como a causa provável é escolhida

A explicação sai de regras puras em `DivergenceExplainer`, aplicadas sobre a evidência:

| Situação | `likelyCause` |
|---|---|
| O banco liquidou menos do que o razão levou à liquidação | `fee_deducted_by_bank`, com a diferença negativa |
| O banco liquidou mais | `bank_settled_more` |
| O banco liquidou e, na data, o payout ainda estava pedido ou enviado | `settlement_not_applied` |
| O banco liquidou um payout que já tinha falhado | `settled_after_failure`, com o alerta de dinheiro saindo duas vezes |
| O stream diz liquidado e falta o lançamento | `settled_event_without_journal` |
| O banco lista uma transferência que nenhum payout do tenant tem | `transfer_unknown_to_ledger` |
| O razão liquidou e o banco não lista | `missing_from_bank_statement` |
| O extrato não pôde ser lido | `bank_statement_unavailable`, sem palpite |

Toda explicação leva `basis` dizendo que é uma hipótese baseada em regras, não uma causa verificada. A ferramenta organiza os fatos e aponta o suspeito mais comum, e a decisão continua com uma pessoa.

## Por que ferramentas de IA recebem escopos somente leitura

Um agente recebe texto de fora, e esse texto pode tentar mandar nele. Um item da fila, um memo de lançamento ou uma descrição de transferência viram contexto do modelo, e um texto malicioso ali dentro pode pedir "estorne este payout". Se a ferramenta só consegue ler, o pior resultado de uma injeção é uma leitura errada, nunca um movimento de dinheiro. Por isso a regra do `AGENTS.md` é que ferramenta de agente só lê, e uma que escreva exige decisão explícita do dono.

Neste repositório a garantia não depende de boa vontade, ela tem três camadas:

1. O endpoint do Ledger (`GET /ops/divergence-evidence`) só lê. O `DivergenceEvidenceService` não abre, não converge e não fecha item, mesmo quando o banco devolve um extrato ilegível, que na conciliação abriria um item. Um teste confere que saldos, stream, fila e chamadas ao banco ficam iguais depois da consulta.
2. O leitor HTTP do AgentTools passa por um filtro que lança exceção em qualquer método diferente de GET antes de a requisição sair do processo.
3. `ReadOnlyRules`, nos testes de arquitetura, lê o IL compilado do serviço de evidência, da ferramenta, do explicador, do leitor HTTP e do servidor MCP, segue toda chamada para código do lab, inclusive as máquinas de estado de `async` e as lambdas, e falha se alguma alcançar um método que escreve: `PostAsync` do razão, `AppendAsync` do event store, as escritas da fila, `CreateTransferAsync` do banco, qualquer `ICommandHandler` ou `HttpMethod.Post`, `Put`, `Patch` e `Delete`. Para provar que o scanner enxerga uma escrita quando ela existe, o mesmo teste aponta para o `ReconciliationService` e precisa achar escritas. Colocar uma escrita na fila dentro do serviço de evidência e trocar o GET do leitor por POST derrubou os dois testes, e as duas mutações foram revertidas.

## Como auditoria e limites diminuem o raio de estrago

Ler sem escrever ainda pode vazar dado ou sair caro, e por isso a ferramenta tem mais três barreiras:

- O **escopo de tenant** vem do token. O Ledger filtra item, payout e lançamentos pelo tenant de quem chama, e um item de outro tenant responde 404. Se a resposta do Ledger mesmo assim vier com outro tenant, a ferramenta descarta tudo e registra `denied`.
- Os **limites** são de até 50 eventos e janela de até 72 horas na ferramenta, e até 200 eventos e 168 horas no Ledger, que é o teto. Valor fora da faixa é recusado antes de qualquer leitura, e não cortado em silêncio. O que voltar acima do limite é cortado de novo na ferramenta e marcado em `truncated`.
- A **máscara** deixa o id do cliente e o id da transferência só com os quatro últimos caracteres e o destino só com os dois primeiros e os dois últimos, e o texto livre do item fica de fora, já que é escrito por pessoas e sistemas e pode carregar qualquer coisa.
- A **auditoria** recebe uma entrada por chamada, na cadeia de hash que já existia ([AGENTES.md](AGENTES.md)), com agente, tenant, ferramenta, argumentos e desfecho. A resposta não é gravada, só o tamanho dela, para o registro não virar uma segunda cópia do dado.

Juntas, essas barreiras fazem com que um agente comprometido consiga, no máximo, ler a evidência de divergências do próprio tenant, em pedaços pequenos, mascarada e deixando rastro de cada pergunta.

## O que os testes provam

- `tests/Unit/Lab.AgentTools.Tests/DivergenceToolTests.cs`: a taxa do banco vira `fee_deducted_by_bank` com a diferença certa; a transferência que o razão não tem vira `transfer_unknown_to_ledger`; o status na data e os eventos posteriores aparecem na liquidação não aplicada; a liquidação depois de falha avisa do risco; banco ilegível não gera palpite; cliente, destino e id da transferência não saem inteiros; outro tenant é negado antes do Ledger; resposta de outro tenant é descartada; limites fora da faixa são recusados antes do Ledger; os limites chegam ao Ledger e valem de novo na saída; a chamada fica auditada sem a resposta.
- `tests/Unit/Lab.Ledger.Tests/DivergenceEvidenceTests.cs`: a reconstrução na data do item contra a data de agora, a parada por revisão, a divergência de valor, o tipo derivado sem item, o isolamento de tenant, os limites, o corte com `truncated` e a ausência de qualquer escrita, inclusive com o banco ilegível.
- `tests/Architecture/Lab.ArchitectureTests/ReadOnlyRules.cs`: a prova pelo IL descrita acima.
- `tests/Integration/Lab.AgentTools.IntegrationTests/AgentToolsApiTests.cs`: a ferramenta lê um Ledger real em processo, com autenticação ligada, só por GET, e a chamada aparece na auditoria.

## O que não está provado

- A explicação é feita por regras e cobre só divergências de payout. Ela não lê taxa contratada, câmbio nem histórico do banco, então `fee_deducted_by_bank` é o suspeito mais comum, não a causa confirmada.
- O teste de ponta a ponta roda com o banco desligado, então só prova o caminho `bank_statement_unavailable` com Ledger real. Os casos com linha do banco foram provados com o banco roteirizado dos testes do Ledger, não com o FakeBank nem com um banco de verdade.
- A prova pelo IL segue só o código do lab. Ela não entra em bibliotecas de terceiros e não vê chamadas feitas por reflexão ou por `dynamic`, e ninguém tentou derrotá-la de propósito com isso.
- A soma do saldo na data lê todos os lançamentos da conta de liquidação e soma em memória. Não foi medida com volume grande, e uma conta com milhões de linhas pediria um saldo por período guardado.
- O id do payout e a referência do banco saem inteiros, porque são o assunto da pergunta. A máscara foi escrita para esta ferramenta, e as outras ferramentas de agente continuam devolvendo o JSON do Ledger sem máscara.
- Continuam valendo os limites do [AGENTES.md](AGENTES.md): não há teste com um cliente MCP de terceiros, o token não é revogável, não há limite de taxa e o serviço lê com um token de operador de um minuto por chamada.
