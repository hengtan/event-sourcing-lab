# Dinheiro: um tipo só, com moeda (decisão)

> Registro de decisão. Inglês: [en/MONEY.md](en/MONEY.md). Última verificação contra o código: 13 de dezembro de 2026.

Este registro explica como o repositório passou a representar dinheiro com um único tipo, `Money`, que carrega a moeda e o expoente dela. Você vê aqui os defeitos que motivaram a mudança, onde o tipo entra, por que os eventos gravados ficaram como estavam e o que continua como dívida.

## Contexto

O repositório tinha duas representações de dinheiro que não conversavam entre si:

- O **Accounts** guarda valores como `decimal` em unidade maior (reais, libras). Isso vale para os eventos (`src/Services/Accounts/Lab.Accounts.Domain/Events.cs`), para o saldo do agregado e do snapshot (`Account.cs`), para os comandos (`Lab.Accounts.Application/Commands.cs`), para a API (`Lab.Accounts.Contracts/AccountContracts.cs`), para o evento de integração no Kafka (`IntegrationEvents.cs`) e para a transferência (`Lab.Transfers.Contracts/TransferContracts.cs`, `TransferSaga.cs`).
- O **Ledger** guarda `long` em unidade menor (centavos, pence) em todo lugar (`src/Services/Ledger/Lab.Ledger.Domain/Journal.cs`, `Lab.Ledger.Contracts/LedgerContracts.cs`).

Como não havia um tipo `Money` nem uma tabela de moedas, três defeitos passavam sem ninguém perceber:

1. Frações menores que o centavo eram aceitas. O Accounts gravava `0.001` BRL e `1.5` JPY num evento, mesmo que nenhuma unidade menor consiga representar esses valores.
2. Moedas se misturavam. Uma transferência de uma conta BRL para uma conta JPY debitava 10 reais e creditava 10 ienes, porque a moeda era só uma etiqueta de 3 letras e nada comparava as duas pontas.
3. Contas transbordavam em silêncio. No Ledger, `principal * pontos-base / 10_000` (a recompensa do depósito a prazo) e o teto de captura do cartão podiam estourar o `long` e virar outro número sem erro nenhum. Já a soma das linhas em `Journal.Create` lançava exceção, ou seja, respondia 500 em vez de recusar o lançamento.

O `AGENTS.md` diz que dinheiro é `long` em unidade menor e nunca `decimal` para saldo, e hoje o Accounts não cumpre essa regra. Esta decisão não esconde isso: ela diz o que muda agora e o que fica registrado como dívida.

## Decisão

Criamos um tipo `Money` em `src/BuildingBlocks/Lab.SharedKernel/Money.cs`, com a tabela de moedas em `Currency.cs`. O tipo se comporta assim:

- Guarda o valor em unidade menor (`long Minor`) junto com uma moeda ISO 4217 e o expoente dela: BRL, USD, EUR e GBP têm 2 casas, JPY e CLP têm 0, KWD e BHD têm 3 e CLF tem 4. Um código fora da tabela é recusado com `money.unknown_currency`, já que sem o expoente não dá para guardar o valor sem adivinhar.
- A aritmética é verificada. Somar, subtrair, negar e multiplicar lançam `OverflowException` em vez de dar a volta, e qualquer operação que junte duas moedas diferentes, comparação incluída, lança `CurrencyMismatchException`.
- O cálculo com pontos-base (`ApplyBasisPoints`) passa por `Int128` e trunca em direção a zero, que é o mesmo arredondamento que o código já usava. Por isso o resultado só muda nos casos que antes estouravam.
- O rateio é determinístico (`Allocate(n)` e `Allocate(razões)`). Cada parte recebe o piso da sua fração exata, e as unidades que sobram vão, uma para cada, às partes com o maior resto; no empate, ganha a parte que vem antes. Assim a soma das partes é sempre o total, e nenhum centavo some nem aparece do nada.
- Na borda da API, `FromMajor(decimal, moeda)` converte de forma exata e recusa valores com mais casas do que a moeda tem (`money.too_many_decimals`) ou fora do alcance do `long` (`money.out_of_range`). O arredondamento só acontece quando quem chama pede um modo explicitamente (`FromMajor(valor, moeda, MidpointRounding)`). `Parse` lê texto invariável (`1234.56`, `-0.5`) e recusa sinal `+`, expoente, separador de milhar, espaço e dígito não ASCII (`money.invalid_format`), enquanto `Format` escreve exatamente as casas da moeda (`10.50` em BRL, `1500` em JPY).

### Onde o tipo entra (a menor mudança segura)

A conversão acontece **nas bordas**, não nos eventos:

| Borda | O que mudou |
|---|---|
| Abrir conta | A moeda precisa estar na tabela ISO. `xyz` era aceito e agora recebe 400 `account.invalid_currency`. |
| Comandos do agregado `Account` | Depósito, saque, compra no cartão e transferência convertem o `decimal` em `Money` da moeda da conta antes de gerar o evento. Uma fração menor que a unidade recebe 400 `money.too_many_decimals`, e um depósito que levaria o saldo para fora do alcance do `long` recebe 400 `money.out_of_range`. |
| Transferência entre contas | O handler lê a moeda da conta de destino (no mesmo tenant). Se ela for outra, o débito é recusado com 422 `account.currency_mismatch` e nenhum dinheiro sai, então a saga termina `Compensated` sem nada a desfazer. |
| Lançamento do Ledger | `Journal.Create` exige uma moeda da tabela e soma as linhas com `Int128`. Com isso, linhas enormes viram `ledger.unbalanced` ou passam exatas, mas nunca geram 500. Depósito a prazo, cartão e saque fazem a mesma checagem de moeda. |
| Recompensa e teto de captura | `TermDeposit.RewardFor` e `CardPayment.MaxCapture` usam `Money.ApplyBasisPoints`. |

### Por que os eventos não mudaram (naquele momento)

> Atualização de 15 de dezembro de 2026: os eventos de dinheiro do Accounts passaram a gravar `amountMinor` e `currency`, e os eventos antigos em `decimal` são lidos por um upcaster que falha fechado quando não há conversão exata. Os três parágrafos abaixo registram a decisão como ela foi tomada; o que vale hoje está em [VERSIONAMENTO-DE-EVENTOS.md](VERSIONAMENTO-DE-EVENTOS.md).

Os eventos do Accounts continuam com `amount` em `decimal` de unidade maior, com o mesmo nome e a mesma versão. Nenhum upcaster foi necessário, porque o formato gravado não mudou. O que mudou foi o que entra: daqui para a frente, todo valor novo é um `Money` exato na moeda da conta, de modo que o `decimal` de cada evento novo cabe sem perda em unidade menor.

Reescrever os eventos para `long` pediria uma nova versão de cada evento, um upcaster que multiplica por 10 elevado ao expoente e uma regra para os eventos antigos com fração de centavo, que não têm conversão exata. O problema é que um replay que arredonda muda um saldo que o cliente já viu. Converter nas bordas evita esse risco e entrega a garantia que importa (nada novo fora da unidade menor) sem tocar no histórico.

O snapshot (`AccountState`) também ficou igual, e um evento antigo com fração continua sendo lido e somado como antes. Quem prova isso é o teste unitário `A_stream_recorded_in_the_current_format_replays_unchanged_including_an_amount_finer_than_a_cent` e o seu par contra o EventStoreDB real: os dois gravam um stream no formato atual, com depósito v1, depósito v2 de `0.005` e as outras três operações, e conferem que o replay dá o mesmo saldo e que, a partir dali, só entra valor exato.

### Contrato público

Nenhum campo mudou de tipo nem de significado. Os `POST` de depósito, saque e transferência do Accounts passaram a declarar a resposta 400, que já existia na prática para valor zero ou negativo e agora cobre também a fração. É uma adição ao `contracts/openapi/accounts.json`, compatível com os clientes atuais: quem mandava fração de centavo passa a receber 400 em vez de gravar um valor que não existe.

## Consequências

- Os dois serviços passam a ter uma só definição de moeda e expoente, então o Ledger e o Accounts recusam a mesma moeda desconhecida com a mesma regra.
- Os eventos do Accounts já estão em unidade menor ([VERSIONAMENTO-DE-EVENTOS.md](VERSIONAMENTO-DE-EVENTOS.md)), mas a API, o snapshot, as projeções e o Kafka ainda falam `decimal`. Levar o contrato público para unidade menor é um passo separado, que pede um campo novo e versionado na API (por exemplo `amountMinor`).
- Uma conta aberta antes desta mudança com um código fora da tabela continua sendo lida, mas não move dinheiro até que a moeda dela entre na tabela.
- Uma conta que já tinha fração no saldo deixa de carregar quando o evento com a fração é lido, porque o upcaster de unidade menor falha fechado ([VERSIONAMENTO-DE-EVENTOS.md](VERSIONAMENTO-DE-EVENTOS.md)). Só uma conta carregada a partir de um snapshot tirado depois desse evento continua com a fração, e para ela a conferência de transbordo arredonda o saldo em direção a zero, apenas para fazer a checagem.

## O que não está provado

- Não há conta com moeda desconhecida nem com fração no ambiente público, mas isso não foi conferido nos dados da VPS.
- A tabela de moedas não é a lista ISO completa. Uma moeda nova precisa entrar na tabela com o seu expoente, e só depois disso dá para abrir conta nela.
- O `PlaidAggregator` (`Lab.Providers`) ainda converte com `* 100` fixo. Como ele não move dinheiro do razão, ficou fora desta mudança.
