---
title: Contas
lead: Contas de clientes guardadas como streams de eventos, em que o saldo é a soma dos eventos.
sources:
  - docs/en/ARCHITECTURE.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs/CACHE-QUENTE.md
  - docs-site/openapi-examples/accounts.json
  - src/Services/Accounts
---
## Fundamentos

Uma conta é um agregado guardado como stream no EventStoreDB. O agregado decide, e o append só dá certo se o stream ainda estiver na revisão que o agregado leu. Se duas escritas disputam a mesma conta, a que chega depois recebe um conflito e tenta de novo.

As leituras nunca tocam o stream: uma subscription monta um modelo de leitura no MongoDB, com um cache quente na frente. Toda escrita devolve a `version` a que o stream chegou, e, se você mandar esse número em `X-Min-Revision` ao ler o saldo ou o extrato, a leitura espera a projeção por até um segundo. Se ela não chegar, a resposta é 409 `projection.behind` com `Retry-After`, nunca um dado velho.

A moeda da conta precisa ser a do tenant e um código ISO 4217 suportado, e todo valor precisa ser exato nessa moeda. Fração de centavo, ou casa decimal em ienes, é recusada antes de qualquer evento ser gravado.

## Guia de implementação

Para começar, abra uma conta e faça um depósito. As escritas exigem o cabeçalho `Idempotency-Key`, e toda chamada que altera estado pelo gateway exige `X-Lab-Csrf: 1`.

@example accounts openAccount

@example accounts deposit

@operations

## Eventos

O stream guarda `AccountOpened`, `MoneyDeposited`, `MoneyWithdrawn`, `MoneyTransferred` e `CardPurchaseAuthorized`. O `AccountOpened` leva o tenant, e os eventos antigos sem esse campo continuam legíveis, por isso não foi preciso mudar a versão.

As projeções consomem o stream para montar o modelo de leitura e o diário da conta, e os dois podem ser apagados e reconstruídos por replay.

Quem integra com um tenant tem `GET /v1/events`, que percorre todos os eventos do tenant do mais antigo para o mais novo, para recuperar entregas perdidas. Cada item é o envelope que o Accounts publica no Kafka mais um cursor; mande o `next` de volta em `after` e descarte repetidos pelo `eventId`, já que a entrega é pelo menos uma vez. Só um token de serviço preso ao tenant, ou alguém da equipe dele, consegue ler.

## Erros e solução de problemas

As recusas de negócio usam códigos estáveis: `account.not_found`, `account.forbidden`, `account.insufficient_funds`, `account.invalid_amount`, `account.currency_not_allowed`, `account.invalid_currency`, `account.currency_mismatch` (uma transferência entre duas moedas) e `account.same_account`. Tentar abrir conta com token de tenant desconhecido ou desligado devolve 403 `tenant.unknown` ou `tenant.disabled`. Já as conferências de valor, que o razão também usa, respondem `money.too_many_decimals` e `money.out_of_range`. No feed de eventos, token de cliente recebe 403 `events.forbidden`, e um cursor malformado, ou emitido para outro tenant, recebe 400 `events.invalid_cursor`.

Uma conta de outro tenant devolve `account.not_found`, igual a uma conta que não existe. Todo 429 traz `Retry-After`, e o título diz a causa: `rate_limited` quando o próprio chamador passou do limite e `tenant_quota_exceeded` quando o tenant inteiro gastou a cota de escrita compartilhada. Um 503 `service_saturated` quer dizer que todas as vagas de escrita ficaram ocupadas por um segundo.

## Escopo e limites

O isolamento entre tenants fica na aplicação e no modelo de leitura, já que não existe um stream por tenant. Quando uma projeção ainda não alcançou o stream, a conciliação a marca como atrasada, e não como erro.
