# Escopo PCI como invariante

Esta página mostra por que a plataforma fica fora do escopo de dados de cartão, como cada camada recusa um número de cartão, um código de segurança ou dados de trilha, e quais testes provam que nada disso aparece em evento, mensagem, log ou trace do fluxo de cartão. Ela também diz, no fim, o que continua sem prova.

English version: [en/PCI-SCOPE.md](en/PCI-SCOPE.md)

## Por que ficar fora do escopo

O PCI DSS chama de dado do portador o número do cartão (PAN) e de dado sensível de autenticação o código de segurança (CVV, CVC), a trilha da tarja e o bloco de PIN. O dado sensível nunca pode ser guardado depois da autorização, nem cifrado, e todo sistema que guarda, processa ou transmite o PAN entra no ambiente de dados do portador, com tudo o que a norma exige dele. Por isso a decisão mais barata é a que a indústria usa: a plataforma recebe só um token de pagamento, quem tokeniza é o provedor, e o número nunca toca o código.

Essa decisão já existia no desenho. O `PaymentRequest` dos provedores leva um `PaymentMethod` que é um token, como o `pm_card_visa` do Stripe em modo de teste, a rede simulada autoriza um `CardToken`, e a compra no cartão do Accounts e a autorização do Ledger recebem o cliente e o estabelecimento, nunca o cartão. Só que uma decisão sem teste se perde no primeiro campo novo, e um campo de texto livre, como o estabelecimento ou a `reference`, aceita qualquer coisa que o cliente mandar. O que esta página descreve é a regra virando invariante, conferida em quatro lugares.

## Como a regra é conferida

### 1. Nenhum contrato pede o cartão

O `scripts/pci-scope.py` percorre todos os contratos em `contracts/openapi` e falha quando um schema tem uma propriedade, ou uma operação tem um parâmetro, com nome de dado de cartão: `pan`, `cardNumber`, `cvv`, `cvc`, `securityCode`, `track1`, `track2`, `trackData`, `pinBlock` e as variações em qualquer caixa, com `_` ou `-`, ou terminadas nesses nomes, como `customerCardNumber`. Ele também falha quando um exemplo ou um valor padrão traz um número de cartão. A checagem roda no job de guardrails do CI (`make pci-scope`) e também dentro do `scripts/audit-contracts.py`, que confere os contratos regerados com a pilha de pé.

O `tests/Scripts/test_pci_scope.py` prova que ela falha quando deve: copia os contratos reais para um diretório temporário, semeia `cardNumber` no `CardPurchaseRequest` e roda o script de verdade, que sai com 1, e faz o mesmo com cada grafia, com um parâmetro `cvv` e com um exemplo `4111 1111 1111 1111`. Nomes parecidos, como `span`, `company`, `panel` e `cardToken`, continuam passando.

### 2. Nenhum tipo pode guardar o cartão

O teste de arquitetura `CardDataRules` carrega todos os assemblies `Lab.*` da saída de build (mais de 40, entre eles o `Lab.CardNetwork`) e lista toda propriedade, campo ou parâmetro de construtor de qualquer tipo, seja evento, comando, contrato, mensagem, entidade ou opção, cujo nome é dado de cartão pela mesma regra do script. A lista precisa sair vazia. Um segundo teste semeia um record com `CardNumber`, `Cvv` e `Track2` e confere que a regra acha os três e deixa `CardToken` em paz.

### 3. Nenhum campo livre aceita o cartão

O `CardData` (`src/BuildingBlocks/Lab.SharedKernel/CardData.cs`) diz o que é dado de cartão num texto qualquer. Conta como número de cartão uma sequência de 13 a 19 dígitos, juntos ou separados por um espaço ou hífen, que passa no Luhn e começa com um prefixo que uma bandeira emite (a heurística de BIN): Visa, Mastercard nas faixas 51 a 55 e 2221 a 2720, American Express, Diners, Discover, JCB, UnionPay e Maestro. Os layouts de trilha 1 (`%B...^`) e trilha 2 (`;...=`) contam sozinhos.

A regra está ligada nos três campos livres do fluxo de cartão:

| Onde | Campo | Quem recusa |
|---|---|---|
| Compra no cartão do Accounts (`POST /accounts/{id}/card-purchases`) | `merchant` e `reference` | o `AuthorizeCardPurchaseHandler`, antes de abrir o span que marca o estabelecimento, e de novo o `Account.AuthorizeCardPurchase`, para quem chamar o domínio direto |
| Autorização de cartão do Ledger (`POST /card-payments`) | `merchant` | o `CardPayment.Authorize`, antes de existir agregado ou lançamento |
| Reserva de saldo do Ledger (`POST /fund-holds`) | `merchant` | o `FundHold.Place` |

A recusa é 400 `card.data_rejected`, e a mensagem não repete o valor nem traz um dígito. O handler do Accounts confere antes do domínio porque o executor marca o span com `command.merchant` antes de chamar o agregado: se só o domínio recusasse, o número já estaria no trace.

### 4. Nada sai do fluxo de cartão com o cartão

Os testes rodam o fluxo de cartão e varrem tudo o que ele produziu com o mesmo `CardData`:

| Teste | O que roda | O que varre |
|---|---|---|
| `PciScopeTests` (Accounts) | handler e domínio em memória, com o número no estabelecimento, na `reference` e nos dois layouts de trilha, depois um fluxo comum | os eventos do stream serializados com os metadados, as mensagens de integração que iriam para o Kafka e os spans com tags e eventos |
| `PciScopeTests` (Ledger) | autorização e reserva com o número no estabelecimento | a carteira e a conta de reserva (nada lançado), o agregado (não existe), o balancete e as tags de todos os spans |
| `PciScopeApiTests`, em memória | o host do Accounts por HTTP: quatro tentativas recusadas e uma compra aceita | as respostas, o extrato e o razão, todo registro de log com o estado e os escopos, todo span com tags, eventos e baggage, e os eventos da conta |
| `PciScopeApiTests`, contra a infraestrutura real | o mesmo fluxo com EventStoreDB, Mongo e Kafka | além do anterior, o stream cru no EventStoreDB (dados e metadados), todas as coleções do banco Mongo do teste e as mensagens do tópico Kafka com os cabeçalhos |
| passo do CI depois do tráfego do job de contratos e front | o smoke do cliente tipado, que chama toda operação, o front e o tour | o log de todos os contêineres da pilha, por `python3 scripts/pci-scope.py scan -` |

Para a varredura não passar vazia, cada teste exige que a compra comum, com "Padaria Central", esteja no que foi varrido, e o teste contra a infraestrutura real exige os três eventos no stream cru e os três no Kafka. O teste de integração contra EventStoreDB, Mongo e Kafka se pula sem a infraestrutura e roda no job de integração do CI.

## Provas de mutação

Cada regra foi quebrada de propósito, o teste ficou vermelho, e o código voltou ao que era, com build de novo antes de repetir:

| Quebra | Teste que falhou |
|---|---|
| tirar a checagem do `AuthorizeCardPurchaseHandler` | `PciScopeTests` do Accounts, nos quatro casos com o número no estabelecimento, porque o span ganhou `command.merchant` com o cartão |
| tirar a checagem do `Account.AuthorizeCardPurchase` | `The_domain_rejects_card_data_even_when_a_caller_skips_the_handler` |
| tirar as quatro checagens (Accounts e Ledger) | `PciScopeApiTests` (a tentativa respondeu 200) e cinco dos seis `PciScopeTests` do Ledger |
| manter a recusa mas marcar o estabelecimento no span antes de recusar | `PciScopeApiTests`, que achou o vazamento nos spans |
| acrescentar `CardNumber` ao `CardPurchaseRequest` | `CardDataRules`, que apontou a propriedade e o campo de apoio |
| `forbidden_name` sempre falso no script | 12 casos de `test_pci_scope.py` |
| Luhn sempre verdadeiro, no script e no `CardData` | o caso `4111111111111112`, que deixou de ser recusado como não cartão |
| não separar GUIDs e ids de trace antes de procurar | quatro casos de `CardDataTests` com GUID, `traceparent`, `SpanId` e `span_id` |
| não separar os nomes que o MongoDB dá às coleções e aos índices | dois casos de `CardDataTests` e três de `test_pci_scope.py`, com `index-1-`, `collection-0-` e o número negativo |

## Os limites da heurística

Um detector de número de cartão sempre erra para algum lado, por isso as escolhas ficam escritas aqui.

- Ids hexadecimais estão cheios de dígitos. Um span id de 16 caracteres só com dígitos decimais passa no Luhn e no BIN de vez em quando, e um GUID também, quando juntamos dois grupos. O primeiro rascunho, que não separava esses ids, falhou uma vez numa rodada da suíte do Accounts e não repetiu a falha nas rodadas seguintes, o que bate com esse tipo de falso positivo. Por isso a busca ignora uma sequência colada a letra ou dígito, porque ela faz parte de um token maior, e antes de procurar separa os GUIDs, o cabeçalho `traceparent` e os valores de `TraceId`, `SpanId` e `ParentId` (em qualquer caixa, com `_` ou `-`). O custo é que um número escrito dentro de um desses campos, ou colado a uma palavra, como `Padaria4111111111111111`, passa.
- O MongoDB dá a cada coleção e a cada índice um nome interno com um número aleatório de até 19 dígitos, como `collection-0-<número>` e `index-1-<número>`, e escreve esse nome no log a cada subida. De tempos em tempos o número sorteado começa com prefixo de bandeira e passa no Luhn: foi assim que a varredura dos logs no CI falhou num commit do `main` que não mexia em nada disso, com 124 achados que eram o mesmo nome repetido no log do MongoDB. Por isso esses dois formatos também são separados antes da busca, inclusive quando o número sai negativo e o nome fica com dois hifens. O custo é o mesmo dos ids: um número escrito exatamente depois de `index-1-` ou `collection-0-` passa, enquanto um cartão ao lado do nome, na mesma linha, continua sendo achado.
- Maestro nas faixas 63 e 67 fica de fora, porque os ticks do .NET começam com 63 e virariam cartão em qualquer log.
- Um número com dígitos a mais grudados por espaço, como `4111 1111 1111 1111 5`, é lido como uma sequência só de 17 dígitos e pode não ser achado.
- Um número de 13 a 19 dígitos que passa no Luhn e tem prefixo de bandeira é recusado no estabelecimento e na `reference` mesmo que não seja um cartão. Num campo de estabelecimento isso é raro, e o cliente recebe um código estável para mudar o texto.

## O que não está provado

- Os campos livres fora do fluxo de cartão não passam pela regra: a `reference` de depósito, saque e transferência, o estabelecimento do depósito a prazo e o `Description` e o `PaymentMethod` do `PaymentRequest` dos provedores, que o adaptador do Stripe repassa como recebe.
- No Ledger, a varredura roda em memória. Ninguém varreu o Postgres do razão nem o stream do Ledger no EventStoreDB depois de uma tentativa com cartão. A recusa acontece no domínio, antes de existir agregado ou lançamento, mas isso é argumento, não teste contra o banco real.
- O passo do CI que varre os logs da pilha só vê o tráfego comum do job de contratos e front, que não manda número de cartão. Ele pega um log que começar a imprimir um número, não prova a recusa.
- A demo na VPS não foi varrida.
- Não há cofre de tokenização: o token da rede simulada é um texto opaco que o teste escolhe.
- Nada disso é uma avaliação PCI DSS. É a forma do controle que mantém o código fora do escopo, com testes que falham quando ela quebra.
