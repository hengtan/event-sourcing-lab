# Versionamento de eventos: dinheiro em unidade menor com upcasting

> Inglês: [en/EVENT-VERSIONING.md](en/EVENT-VERSIONING.md). Última verificação contra o código: 15 de dezembro de 2026.

Aqui você entende como os eventos de dinheiro do Accounts passaram de `decimal` em unidade maior para `long` em unidade menor sem reescrever uma linha do EventStoreDB, o que acontece quando um evento antigo não tem conversão exata e o que os testes provam (e o que não provam) sobre isso.

## O problema

O stream de eventos só cresce, e ninguém edita o que já foi gravado. Por isso o mesmo `account.money-withdrawn.v1` gravado em 2025, com `"amount": 50.25`, vai ser lido por todas as versões futuras do código. O [DINHEIRO.md](DINHEIRO.md) já tinha resolvido a entrada (nada novo com fração de centavo), mas os eventos continuavam carregando `decimal`, o que deixava o Accounts fora da regra do `AGENTS.md` de que dinheiro é `long` em unidade menor.

Mudar o formato pede duas coisas ao mesmo tempo. Primeiro, o código novo só escreve o formato novo. Segundo, todo evento velho precisa ser lido como se fosse do formato novo, e aí aparece a dificuldade real: o evento antigo de saque não diz em que moeda está. Só o `AccountOpened`, o primeiro evento do stream, sabe disso, e sem a moeda não dá para saber se `50.25` vira `5025` (BRL), `50250` (KWD) ou é inválido (JPY).

## As versões novas

| Evento | Versão antiga (decimal) | Versão nova (unidade menor) | Campos novos |
|---|---|---|---|
| Depósito | `account.money-deposited.v1` e `v2` | `account.money-deposited.v3` | `amountMinor`, `currency` |
| Saque | `account.money-withdrawn.v1` | `account.money-withdrawn.v2` | `amountMinor`, `currency` |
| Transferência | `account.money-transferred.v1` | `account.money-transferred.v2` | `amountMinor`, `currency` |
| Compra no cartão | `account.card-purchase-authorized.v1` | `account.card-purchase-authorized.v2` | `amountMinor`, `currency` |
| Varredura de shard | `account.shard-swept.v1` | `account.shard-swept.v2` | `creditedMinor`, `amountMinor`, `currency` |
| Crédito no shard | `account-shard.credited.v1` | `account-shard.credited.v2` | `amountMinor`, `totalMinor`, `currency` |

As classes estão em `src/Services/Accounts/Lab.Accounts.Domain/Events.cs` e guardam só os inteiros e o código da moeda. A propriedade `Amount` de cada evento devolve um `Money` montado a partir desses campos, e ela não é serializada, então o JSON gravado tem exatamente `amountMinor` e `currency`. O agregado (`Account.cs`, `AccountShard.cs`) converte o `decimal` do comando em `Money` exato na moeda da conta e grava o evento novo com esse valor; nenhum caminho de escrita produz mais as versões antigas.

Como cada evento novo carrega a moeda, ele se descreve sozinho. Isso só não vale para os eventos que já estavam gravados, e é por isso que o upcaster precisa de ajuda.

## O upcaster que lê o começo do stream

O building block de upcasting (`src/BuildingBlocks/Lab.EventSourcing/Upcasting.cs`) ganhou uma interface a mais, `IStreamHeadUpcaster`. Um upcaster desse tipo recebe, além do payload antigo, o payload cru da revisão 0 do mesmo stream. O primeiro evento de um stream nunca muda depois de gravado, por isso ele é a fonte segura para um fato imutável como a moeda.

Quem entrega essa cabeça é o adaptador do store, e só quando precisa:

- `EventStoreDbEventStore.ReadStreamAsync` usa o próprio evento 0 quando a leitura começa do início. Quando começa no meio, o que acontece depois de um snapshot, ele lê a revisão 0 uma única vez, e só se algum evento lido precisar dela.
- `ReadLastAsync`, que a conta quente usa para saber o total de um shard, faz o mesmo para o evento mais novo.
- `EventStoreDbSubscriptionSource`, que alimenta todas as projeções, guarda a cabeça de cada stream que já viu passar e busca as que faltam.

A cópia em cache (`StreamHeads`) nunca fica velha, porque a revisão 0 não muda, e é limitada a 10 mil streams por instância. O `EventSerializer.NeedsStreamHead` diz se um tipo precisa da cabeça, de modo que um stream só com eventos novos nunca faz a leitura extra. Se a revisão 0 não pode mais ser lida, por exemplo depois de um truncate-before, o adaptador não usa o primeiro evento que sobrou no lugar dela: a cabeça volta vazia e o upcaster falha fechado, porque um evento posterior também pode ter um campo `currency` e não é a abertura do stream.

O upcaster concreto é o `MinorUnitsUpcaster` (`src/Services/Accounts/Lab.Accounts.Domain/Upcasters.cs`). Ele lê `currency` da cabeça, converte cada campo decimal com `Money.FromMajor(valor, moeda)`, que é exato ou falha, troca `amount` por `amountMinor` (e `credited` e `total` pelos equivalentes) e acrescenta `currency`. Os upcasters se encadeiam: um depósito v1 passa primeiro pelo upcaster antigo, que preenche o canal `legacy`, e depois pelo de unidade menor, até chegar na v3.

## Falha fechada: nada é arredondado

Um evento antigo pode não ter conversão exata. Antes da decisão do [DINHEIRO.md](DINHEIRO.md), o Accounts aceitava `0.005` BRL, e nenhum número inteiro de centavos representa isso. Arredondar na leitura mudaria um saldo que o cliente já viu, e cada versão do código poderia arredondar diferente, por isso o upcaster faz o mesmo que o resto do lab faz com resposta incerta ([FALHA-FECHADA.md](FALHA-FECHADA.md)): recusa, sem adivinhar.

O `MinorUnitsUpcaster` lança `EventUpcastException` quando:

- o valor tem mais casas do que a moeda permite (`money.too_many_decimals`);
- o valor não cabe num `long` em unidade menor (`money.out_of_range`);
- o campo falta ou não é número;
- a cabeça do stream não tem uma moeda da tabela, ou não foi entregue.

A consequência é deliberada e precisa ser entendida por quem opera. Um agregado com um evento desses não carrega quando o evento está entre os que precisam ser lidos, então qualquer comando naquela conta falha. A exceção é a conta com um snapshot tirado depois do evento ilegível: o repositório começa do snapshot, o evento antigo não é lido de novo e o saldo do snapshot, que pode carregar a fração, continua valendo. Uma projeção que encontra o evento também para: o `ProjectionHost` registra o erro e se inscreve de novo a partir do checkpoint, a cada segundo, sem pular o evento. Como as projeções do Accounts seguem a categoria inteira (`$ce-account`), um único evento ilegível segura todas as contas daquela projeção até alguém corrigir. Vimos isso acontecer de verdade durante este trabalho: um teste de integração que gravava o evento ilegível na categoria `account` travou as projeções de todos os outros testes que rodaram depois no mesmo EventStoreDB, e por isso os testes de falha fechada usam uma categoria que nenhuma projeção segue.

A saída para um evento desses não é editar o stream. É decidir o valor certo com o dono do dado e gravar um evento novo que compense, o que este repositório ainda não automatiza (veja abaixo).

## O que ficou igual de propósito

O contrato público não mudou. A API HTTP, o evento de integração no Kafka (`account.money-deposited.v1` e companhia), o feed do tenant, o snapshot (`AccountState`) e os modelos de leitura continuam em `decimal` de unidade maior. Eles agora derivam esse `decimal` do `Money` com `Money.ToMajor`, que passou a devolver o número com exatamente as casas da moeda (`1050` BRL vira `10.50`, não `10.5`). Assim o JSON que sai para fora é o mesmo de antes, byte a byte, quando o valor gravado já tinha as casas da moeda.

O analytics do tenant passou a usar o `amountMinor` do evento direto, sem reconverter, e deixa de fora um movimento cuja moeda não é a do stream.

## Como os testes provam

| O que | Onde |
|---|---|
| Cada tipo antigo vira a versão nova, com o expoente certo (BRL 2, JPY 0, KWD 3, CLF 4) | `tests/Unit/Lab.Accounts.Tests/MinorUnitsUpcasterTests.cs` |
| Fração, estouro, campo ausente, moeda desconhecida e cabeça ausente falham fechado | `MinorUnitsUpcasterTests.cs`, `AccountMoneyTests.cs` |
| Um stream inteiro em decimal reconstrói o mesmo saldo; com `0.005` a leitura falha | `AccountMoneyTests.cs` |
| Evento novo grava `amountMinor` e `currency`, sem `amount` | `AccountMoneyTests.cs`, `EventVersioningTests.cs` |
| Upcaster que precisa da cabeça falha sem ela e só pede a cabeça quando precisa | `tests/Unit/Lab.BuildingBlocks.Tests/UpcastingTests.cs` |
| Contra um EventStoreDB real: leitura no meio do stream busca a revisão 0, `ReadLastAsync` do shard converte o total, a fração falha fechado e, com a revisão 0 truncada, nenhum outro evento é usado como cabeça | `tests/Integration/Lab.Accounts.IntegrationTests/MinorUnitsUpcastingTests.cs` |
| Contra EventStoreDB e MongoDB reais: stream decimal gravado cru responde o saldo certo pela API e o modelo de leitura converge | `RealInfraTests.A_stream_written_with_decimal_amounts_replays_from_eventstoredb_through_the_upcasters_and_only_exact_amounts_get_in_afterwards` |
| Corpus com os dois formatos lado a lado reproduz todos os goldens de leitura | `tests/Unit/Lab.Replay.Tests` |

O corpus do replay ([REPLAY-DE-EVENTOS.md](REPLAY-DE-EVENTOS.md)) foi gravado de novo com metade dos eventos de dinheiro de cada tipo no formato antigo e a outra metade no novo, alternando dentro dos mesmos streams. Todos os goldens de modelo de leitura, diário, busca no extrato, analytics, feed e envelopes de integração ficaram idênticos byte a byte. Só o `accounts-upcast-events.json` mudou, e por um motivo esperado: ele lista os eventos lidos pelos upcasters, que agora saem com `amountMinor` e `currency`.

Dois testes antigos mudaram de sentido, e de propósito. O que afirmava que um stream com depósito de `0.005` BRL era lido com a fração agora afirma que a leitura falha fechado, e o par dele com valor exato continua provando que o saldo reconstruído é o mesmo (em memória e contra o EventStoreDB). O teste do analytics que deixava a fração de fora e avançava o checkpoint agora prova que o evento nem chega à projeção, porque a leitura para antes.

## O que ainda não foi provado

- Ninguém conferiu se o EventStoreDB da demo pública tem algum evento com fração de centavo. Se tiver, a projeção daquela categoria para no primeiro deploy desta mudança, e o saldo da conta deixa de carregar. Antes de publicar, vale rodar uma leitura completa da categoria com o código novo.
- Não existe ferramenta para corrigir um evento que falha fechado. O caminho seria um evento de compensação decidido por uma pessoa, e isso não foi construído nem testado.
- O deploy em etapas não foi testado. Uma instância com o código antigo não entende `account.money-deposited.v3`, então, se as duas versões rodarem juntas, a antiga quebra ao ler o que a nova escreveu. O caminho seguro é trocar todas as instâncias de uma vez, e isso não é verificado por nenhum teste.
- O snapshot (`AccountState`), o saldo do agregado, os comandos, a API, o Kafka e os modelos de leitura continuam em `decimal`. Mudá-los pede versionar o snapshot e o contrato público, e isso ficou fora.
- Um snapshot do `AccountState` gravado antes desta mudança, com fração no saldo, continua sendo carregado: a falha fechada só pega o evento antigo quando ele é lido, e nenhum teste nem ferramenta procura snapshots com fração.
- O cache de cabeças tem limite por contagem, não por memória, e o custo da leitura extra da revisão 0 em produção não foi medido.
- A projeção travada por um evento ilegível só aparece no log e na falta de avanço do checkpoint. Não existe métrica nem item de operação dedicado a isso.
- O corpus alterna os formatos por tipo de evento, o que é mais difícil que um corte único no tempo, mas não foi produzido por um binário antigo de verdade: os eventos antigos são os novos convertidos de volta pelo gravador do corpus.
