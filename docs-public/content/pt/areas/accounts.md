---
title: Contas
lead: Contas de clientes como streams de eventos. O saldo é a soma dos eventos.
sources:
  - docs/en/ARCHITECTURE.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - docs-site/openapi-examples/accounts.json
  - src/Services/Accounts
---
## Fundamentos

Uma conta é um agregado guardado como stream no EventStoreDB. O agregado decide, e o append só dá certo se o stream ainda estiver na revisão que o agregado leu. Quem escreve ao mesmo tempo recebe um conflito e tenta de novo.

As leituras nunca tocam o stream. Uma subscription monta um modelo de leitura no MongoDB, com um cache quente na frente. A moeda da conta precisa ser a moeda do tenant e um código ISO 4217 suportado. Um valor precisa ser exato nessa moeda: fração de centavo, ou decimal em ienes, é recusado antes de qualquer evento ser gravado.

## Guia de implementação

Abra uma conta e depois faça um depósito. As escritas exigem o cabeçalho `Idempotency-Key`, e toda chamada que altera estado pelo gateway exige `X-Lab-Csrf: 1`.

@example accounts openAccount

@example accounts deposit

@operations

## Eventos

O stream guarda `AccountOpened`, `MoneyDeposited`, `MoneyWithdrawn`, `MoneyTransferred` e `CardPurchaseAuthorized`. O `AccountOpened` leva o tenant. Eventos antigos sem esse campo continuam legíveis, então não foi preciso mudar a versão.

As projeções consomem o stream para montar o modelo de leitura e o diário da conta. Ambos podem ser apagados e reconstruídos por replay.

## Erros e solução de problemas

As recusas de negócio usam códigos estáveis: `account.not_found`, `account.forbidden`, `account.insufficient_funds`, `account.invalid_amount`, `account.currency_not_allowed`, `account.invalid_currency`, `account.currency_mismatch` (uma transferência entre duas moedas) e `account.same_account`. Abrir conta com token de tenant desconhecido ou desligado responde 403 `tenant.unknown` ou `tenant.disabled`. As conferências de valor que o razão também usa respondem `money.too_many_decimals` e `money.out_of_range`.

Uma conta de outro tenant responde `account.not_found`, igual a uma que não existe. Um 429 traz `Retry-After`: o título é `rate_limited` quando este chamador passou do seu limite e `tenant_quota_exceeded` quando o tenant inteiro gastou a sua cota de escrita compartilhada. Um 503 `service_saturated` significa que todas as vagas de escrita ficaram ocupadas por um segundo.

## Escopo e limites

O isolamento entre tenants fica na aplicação e no modelo de leitura. Não há um stream por tenant. Uma projeção que ainda não alcançou o stream é apontada como atrasada pela conciliação, e não como erro.
