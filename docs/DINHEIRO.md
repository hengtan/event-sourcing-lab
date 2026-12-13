# Dinheiro: um tipo só, com moeda (decisão)

> Registro de decisão. Inglês: [en/MONEY.md](en/MONEY.md). Última verificação contra o código: 13 de dezembro de 2026.

## Contexto

O repositório tinha duas representações de dinheiro que não conversavam:

- **Accounts** guarda valores como `decimal` em unidade maior (reais, libras). Estão em `decimal` os eventos (`src/Services/Accounts/Lab.Accounts.Domain/Events.cs`), o saldo do agregado e do snapshot (`Account.cs`), os comandos (`Lab.Accounts.Application/Commands.cs`), a API (`Lab.Accounts.Contracts/AccountContracts.cs`), o evento de integração no Kafka (`IntegrationEvents.cs`) e a transferência (`Lab.Transfers.Contracts/TransferContracts.cs`, `TransferSaga.cs`).
- **Ledger** guarda `long` em unidade menor (centavos, pence) em todo lugar (`src/Services/Ledger/Lab.Ledger.Domain/Journal.cs`, `Lab.Ledger.Contracts/LedgerContracts.cs`).

Não havia um tipo `Money` nem uma tabela de moedas. Na prática isso deixava passar três defeitos:

1. **Fração menor que o centavo.** Accounts aceitava `0.001` BRL e `1.5` JPY. O valor era gravado num evento e nenhuma unidade menor consegue representá-lo.
2. **Moedas misturadas.** Uma transferência de uma conta BRL para uma conta JPY debitava 10 reais e creditava 10 ienes. A moeda era só uma etiqueta de 3 letras e nada comparava as duas pontas.
3. **Conta que transborda em silêncio.** No Ledger, `principal * pontos-base / 10_000` (recompensa do depósito a prazo) e o teto de captura do cartão podiam estourar o `long` e virar outro número sem erro. A soma das linhas em `Journal.Create` lançava exceção (resposta 500) em vez de recusar.

O `AGENTS.md` diz que dinheiro é `long` em unidade menor e nunca `decimal` para saldo. Accounts não cumpre essa regra hoje. Esta decisão não esconde isso: diz o que muda agora e o que fica como dívida.

## Decisão

Um tipo `Money` em `src/BuildingBlocks/Lab.SharedKernel/Money.cs`, com a tabela de moedas em `Currency.cs`.

- **Valor em unidade menor** (`long Minor`) e uma **moeda ISO 4217 com o seu expoente**: BRL, USD, EUR e GBP têm 2 casas, JPY e CLP têm 0, KWD e BHD têm 3, CLF tem 4. Código fora da tabela é recusado (`money.unknown_currency`): sem o expoente não dá para guardar sem adivinhar.
- **Aritmética verificada.** Somar, subtrair, negar e multiplicar lançam `OverflowException` em vez de dar a volta, e lançam `CurrencyMismatchException` quando duas moedas se encontram. Comparar também.
- **Pontos-base** (`ApplyBasisPoints`) calculam com `Int128` no meio e truncam em direção a zero, o mesmo arredondamento que o código já usava. O resultado só muda onde antes estourava.
- **Rateio determinístico** (`Allocate(n)` e `Allocate(razões)`): cada parte recebe o piso da sua fração exata, e as unidades que sobram vão uma para cada parte com o maior resto, empate para a parte que vem antes. A soma das partes é sempre o total. Nenhum centavo some e nenhum aparece.
- **Na borda da API.** `FromMajor(decimal, moeda)` converte de forma exata e recusa valor com mais casas do que a moeda tem (`money.too_many_decimals`) ou fora do alcance do `long` (`money.out_of_range`). Arredondar só acontece quando quem chama pede um modo (`FromMajor(valor, moeda, MidpointRounding)`). `Parse` lê texto invariável (`1234.56`, `-0.5`) e recusa sinal `+`, expoente, separador de milhar, espaço e dígito não ASCII (`money.invalid_format`). `Format` escreve exatamente as casas da moeda (`10.50` em BRL, `1500` em JPY).

### Onde o tipo entra (a menor mudança segura)

A conversão acontece **nas bordas**, não nos eventos:

| Borda | O que mudou |
|---|---|
| Abrir conta | A moeda precisa estar na tabela ISO. `xyz` era aceito, agora é 400 `account.invalid_currency`. |
| Comandos do agregado `Account` | Depósito, saque, compra no cartão e transferência convertem o `decimal` em `Money` da moeda da conta antes de gerar o evento. Fração menor que a unidade é 400 `money.too_many_decimals`. Um depósito que levaria o saldo para fora do alcance do `long` é 400 `money.out_of_range`. |
| Transferência entre contas | O handler lê a moeda da conta de destino (mesmo tenant). Se for outra, o débito é recusado com 422 `account.currency_mismatch` e nenhum dinheiro sai. A saga termina `Compensated` sem nada a desfazer. |
| Lançamento do Ledger | `Journal.Create` exige moeda da tabela e soma as linhas com `Int128`, então linhas enormes viram `ledger.unbalanced` ou passam exatas, nunca 500. Depósito a prazo, cartão e saque fazem a mesma checagem de moeda. |
| Recompensa e teto de captura | `TermDeposit.RewardFor` e `CardPayment.MaxCapture` usam `Money.ApplyBasisPoints`. |

### Por que os eventos não mudaram

Os eventos de Accounts continuam com `amount` em `decimal` de unidade maior, com o mesmo nome e a mesma versão. Nenhum upcaster foi necessário, porque nada no formato gravado mudou. O que mudou é quem entra: a partir de agora todo valor novo é um `Money` exato da moeda da conta, então o `decimal` de cada evento novo cabe sem perda em unidade menor.

Reescrever os eventos para `long` exigiria uma nova versão de cada evento, um upcaster que multiplica por 10 elevado ao expoente e uma regra para eventos antigos com fração de centavo, que não têm conversão exata. Um replay que arredonda muda o saldo que o cliente já viu. Converter nas bordas evita esse risco e entrega a garantia que importa (nada novo fora da unidade menor) sem tocar no histórico.

O snapshot (`AccountState`) também ficou igual. Um evento antigo com fração continua sendo lido e somado como antes: o teste `A_stream_recorded_in_the_current_format_replays_unchanged_including_an_amount_finer_than_a_cent` (unitário) e o seu par contra o EventStoreDB real gravam um stream no formato atual, com depósito v1, depósito v2 de `0.005` e as outras três operações, e conferem que o replay dá o mesmo saldo e que depois disso só entra valor exato.

### Contrato público

Nenhum campo mudou de tipo nem de significado. Os `POST` de depósito, saque e transferência de Accounts passaram a declarar a resposta 400, que já existia na prática (valor zero ou negativo) e agora também cobre a fração. É uma adição ao `contracts/openapi/accounts.json`, compatível com clientes atuais. Quem mandava fração de centavo recebe 400 em vez de gravar um valor que não existe.

## Consequências

- Uma só definição de moeda e expoente para os dois serviços. O Ledger e o Accounts recusam a mesma moeda desconhecida com a mesma regra.
- Accounts ainda fala `decimal` na API, nos eventos, no snapshot, nas projeções e no Kafka. Unificar o formato de fio em unidade menor é um passo separado: um campo novo versionado na API (por exemplo `amountMinor`) e novas versões dos eventos com upcaster.
- Uma conta aberta antes desta mudança com um código fora da tabela continua sendo lida, mas não move dinheiro até que a moeda dela entre na tabela.
- Uma conta com fração antiga no saldo continua com ela. A conferência de transbordo arredonda esse saldo em direção a zero, só para a checagem.

## O que não está provado

- Não há conta com moeda desconhecida nem fração no ambiente público; isso não foi verificado nos dados da VPS.
- A tabela de moedas não é a lista ISO completa. Moeda nova entra na tabela com o seu expoente, e só depois disso uma conta pode ser aberta nela.
- O `PlaidAggregator` (`Lab.Providers`) ainda converte com `* 100` fixo. Ele não move dinheiro do razão e ficou fora desta mudança.
