# Catálogo de códigos de erro

Com esta página você descobre todos os códigos de erro estáveis que os serviços podem devolver, o status HTTP de cada um e o arquivo onde ele nasce, para tratar cada erro pelo código em vez de depender do texto da mensagem. A tabela abaixo não é escrita à mão: um script lê o código-fonte e gera a tabela, o catálogo em JSON e o tipo do cliente TypeScript, e o CI falha quando qualquer um deles sai de sincronia com o código.

Versão em inglês: [en/ERROR-CODES.md](en/ERROR-CODES.md).

## Onde o código aparece

Todo erro sai como `application/problem+json` (RFC 9457), e o campo `title` carrega o código estável. É nele que o cliente deve se basear; o `detail` é texto para gente ler e pode mudar a qualquer momento. Isso vale também para os erros que o próprio framework responde, como token ausente, rota desconhecida ou corpo que não desserializa, que ganham os códigos `request.*`, `auth.*` e `route.not_found` do `FrameworkProblems` (`src/BuildingBlocks/Lab.Web/FrameworkProblems.cs`).

Uma exceção que nenhum handler previa (uma referência nula, um erro de driver que nenhum serviço mapeia) também ganha código. O `UnhandledExceptionHandler`, último handler de exceção que o `AddLabWeb` registra, responde com 500 e o título `server.error`, por isso o título padrão do framework ("An error occurred while processing your request.") nunca chega ao cliente de um serviço construído sobre o `Lab.Web`. A exceção continua indo para o log, e nada dela vai para o corpo da resposta. O `FrameworkProblemsTests` lança uma exceção num endpoint, em Production e em Development, e confere que o título é `server.error`.

Um código tem a forma `dominio.motivo`: palavras minúsculas unidas por `_`, segmentos unidos por `.`, como `account.insufficient_funds`. Oito códigos são mais antigos que essa convenção e não têm domínio (`rate_limited`, `service_saturated`, `tenant_quota_exceeded`, `tenant_quota_unavailable`, `rate_limit_unavailable`, `transfer_queued`, `queue_token_invalid` e `queue_token_expired`). Eles continuam iguais porque o console e outros clientes já dependem deles, e o script os mantém numa lista congelada, de modo que um código novo sem domínio faz o CI falhar.

O código `http.{status}` é um modelo, não um valor fixo: é o que o framework responde para um status sem código próprio, por exemplo `http.408` quando o Kestrel interrompe um corpo de requisição que demorou demais, ou `http.410`. O catálogo o marca com `"template": true`, e o cliente TypeScript nunca o trata como literal: o `ErrorCode` o inclui como `` `http.${number}` `` e o `isErrorCode` o reconhece pela expressão `/^http\.\d{3}$/`, ou seja, `isErrorCode("http.408")` é verdadeiro e `isErrorCode("http.{status}")` é falso.

## Como o catálogo é gerado

O `scripts/error-catalog.py` percorre todos os `.cs` de `src/` e encontra cada ponto que define o código de uma resposta de erro:

- o primeiro argumento de `Error.Validation(...)`, `Error.NotFound(...)` e das outras fábricas de `Error`, e de `new Error(...)`;
- o `title` de `Results.Problem(...)` e o código passado a `LabRateLimiting.Retryable(status, código, ...)`;
- a entrada `code` nas extensões de um problem;
- toda constante chamada `Code` ou `*Code` cujo valor tem a forma de código e que o restante do código usa.

Quando o argumento é uma constante, o script resolve o valor dela, e quando é uma chamada de método do mesmo arquivo, como `FrameworkProblems.CodeFor`, junta todos os códigos que o método devolve. Já um argumento que não é literal, constante nem método local precisa constar da lista `RELAYS`, com o motivo e o número de pontos do arquivo em que aparece, porque só repassa um código definido em outro lugar (o `error.Code` dentro do `ToProblem`, por exemplo). Assim, um código montado em tempo de execução não entra sem que alguém o veja, nem mesmo num arquivo que já repassa outro: um uso novo muda a contagem e faz o CI falhar até alguém revisá-lo. O leitor também pula strings e literais de caractere antes de tirar os comentários, então um `'"'` no código não transforma um comentário mais adiante em código vivo. Pelo mesmo raciocínio, os quatro títulos que ainda são frases em vez de códigos ficam na lista `LEGACY_TITLES`, e um título novo em forma de frase faz o CI falhar.

O script grava três saídas, todas geradas:

- `contracts/errors/catalog.json`, o catálogo em si, com código, status, serviços e arquivos de origem, além de `"legacy": true` nos códigos sem domínio congelados e `"template": true` no `http.{status}`;
- `clients/typescript/src/error-codes.ts`, com o tipo `ErrorCode`, as listas `errorCodes` e `errorCodeTemplates` e o guard `isErrorCode`, exportados pelo cliente tipado;
- a tabela desta página e a da versão em inglês, entre os marcadores `error-catalog`.

Rode `make error-catalog` depois de criar, renomear ou apagar um código, e faça commit do resultado.

## O que o CI confere

O job de guardrails roda `python3 scripts/error-catalog.py --check`, que falha nestes casos:

- um código que o código-fonte responde e que não está no catálogo;
- um código que está no catálogo e que nenhum código responde mais (código morto);
- o catálogo, o tipo TypeScript ou uma das tabelas diferentes do que o código-fonte produz;
- um código fora do formato, um código novo sem domínio, um título em forma de frase fora da lista, ou um repasse dinâmico não declarado ou usado em mais pontos do que o `RELAYS` permite;
- uma entrada de `RELAYS`, `LEGACY_TITLES` ou `LEGACY_FLAT` que não existe mais no código, para a lista de exceções não apodrecer.

Os testes do script (`tests/Scripts/test_error_catalog.py`) rodam no mesmo job e montam um `src/` de mentira para provar cada um desses casos. No console, um teste do Vitest (`clients/web/src/lib/errors.test.ts`) confere que toda chave `error.*` das traduções em português e em inglês aponta para um código do catálogo, então uma tradução de um código que deixou de existir quebra o teste. O mesmo arquivo confere que o `isErrorCode` aceita `http.408` e recusa o próprio modelo. Do lado do .NET, o `ErrorCatalogTests` lê as marcas `legacy` e `template` do catálogo, de modo que a lista congelada de códigos sem domínio mora só no script.

## Como o contrato aponta para o catálogo

O schema de problem que os contratos publicam (`ProblemSchema` em `src/BuildingBlocks/Lab.Web/OpenApiConventions.cs`) descreve o campo `title` como o código estável e indica `contracts/errors/catalog.json` como a lista completa. Essa descrição aparece em todos os contratos de `contracts/openapi/` e no cliente gerado.

## A coluna HTTP

O status vem do ponto em que o código nasce: a fábrica de `Error` define o status padrão (`Validation` é 400, `NotFound` é 404, `Conflict` é 409, `BusinessRule` é 422, `Unauthorized` é 401, `Forbidden` é 403, `TooManyRequests` é 429, `Unavailable` é 503 e `Failure` é 500), e um `.ToProblem(StatusCodes.StatusNNN)` logo em seguida, um `statusCode:` explícito ou o `switch` do `FrameworkProblems` substituem esse padrão. A coluna fica vazia quando o código só chega à resposta por um repasse, como `store.unavailable`, que o `StoreOutcomeUnknownHandler` responde com 503. Ela também fica vazia em `accounts.refused`, e com razão: o gateway de Transfers usa esse código como reserva quando o Accounts responde sem um problem legível, e a saga guarda só a mensagem desse erro, então o código nunca sai do Transfers como título de uma resposta.

## O que ainda não está provado

- O contrato não lista, operação por operação, quais códigos cada endpoint pode devolver. Ele descreve o `title` e aponta para o catálogo, mas não traz um `enum` por resposta.
- Quando um endpoint repassa um `Error` vindo de outra camada com um status próprio (`result.Error.ToProblem(503)`, por exemplo), a coluna HTTP mostra o status de onde o código nasceu, não o desse repasse.
- A resposta `server.error` para uma exceção inesperada vale para os hosts construídos sobre o `Lab.Web` (`AddLabWeb` e `UseLabWeb`), que são os onze serviços de `contracts/openapi/`. Os hosts auxiliares que não o usam (o gateway, o monólito legado, Movements, AgentTools, AlertSink e os simuladores de banco e de service bus) ainda respondem a uma exceção inesperada com o título padrão do framework. Uma requisição que o Kestrel recusa antes do pipeline, como uma linha de requisição malformada, sai com corpo vazio e sem código, e uma exceção lançada depois que a resposta começou não consegue mudá-la.
- A extração é feita por análise de texto do C#, não pelo compilador. As listas de exceção e os testes do script cobrem as formas que o código usa hoje, mas uma forma nova de montar um erro precisa ser ensinada ao script.

## Catálogo

<!-- error-catalog:start -->
| Código | HTTP | Serviços | Onde nasce |
|---|---|---|---|
| `account.currency_mismatch` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.currency_not_allowed` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `account.forbidden` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/AccountOwnerFilter.cs` |
| `account.insufficient_funds` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.invalid_amount` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.invalid_currency` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.invalid_id` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.invalid_shard_count` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.not_found` | 404 | transfers | `src/Services/Transfers/Lab.Transfers.Host/HttpAccountDirectory.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `account.not_hot` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.route_to_shard` | 500 | accounts | `src/Services/Accounts/Lab.Accounts.Application/Handlers.cs` |
| `account.same_account` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `account.shard_went_backwards` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs` |
| `accounts.refused` | - | transfers | `src/Services/Transfers/Lab.Transfers.Host/HttpAccountsGateway.cs` |
| `accounts.unavailable` | 503 | transfers | `src/Services/Transfers/Lab.Transfers.Host/HttpAccountDirectory.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `agent_token.invalid` | 400 | agenttools | `src/Services/AgentTools/Lab.AgentTools.Api/Program.cs` |
| `aggregate.already_exists` | 409 | ledger, shared | `src/BuildingBlocks/Lab.EventSourcing/AggregateExecutor.cs`<br>`src/Services/Ledger/Lab.Ledger.Application/LedgerExecutor.cs` |
| `aggregate.concurrency` | 409 | ledger, shared, transfers | `src/BuildingBlocks/Lab.EventSourcing/AggregateExecutor.cs`<br>`src/Services/Ledger/Lab.Ledger.Application/LedgerExecutor.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/HttpAccountsGateway.cs` |
| `aggregate.not_found` | 404 | accounts, ledger, shared | `src/BuildingBlocks/Lab.EventSourcing/AggregateExecutor.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/AccountOwnerFilter.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/StatementExportEndpoints.cs`<br>`src/Services/Accounts/Lab.Accounts.Api/StatementSearchEndpoints.cs`<br>`src/Services/Accounts/Lab.Accounts.Application/HotAccounts.cs`<br>`src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs`<br>`src/Services/Ledger/Lab.Ledger.Application/LedgerExecutor.cs`<br>`src/Services/Ledger/Lab.Ledger.Application/PayoutHandlers.cs` |
| `analytics.invalid_currency` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantAnalytics.cs` |
| `analytics.invalid_range` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantAnalytics.cs` |
| `analytics.range_too_long` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantAnalytics.cs` |
| `analytics.tenant_required` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AnalyticsEndpoints.cs` |
| `auth.forbidden` | 403 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `auth.unauthenticated` | 401 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `bank.not_configured` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs` |
| `bank.statement_unreadable` | 502 | ledger | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs` |
| `bank.unavailable` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs` |
| `bff.body_too_large` | 413 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.identity_unavailable` | 500, 503 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff/SessionService.cs` |
| `bff.invalid_path` | 400 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.invalid_request` | 400 | bff | `src/Services/Bff/Lab.Bff.Host/BffHost.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProblems.cs` |
| `bff.method_not_allowed` | 405 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.session_store_unavailable` | 503 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs` |
| `bff.unknown_route` | 404 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.upstream_timeout` | 504 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `bff.upstream_unreachable` | 502 | bff | `src/Services/Bff/Lab.Bff.Host/BffProblems.cs`<br>`src/Services/Bff/Lab.Bff.Host/BffProxy.cs` |
| `card.already_closed` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/CardPayment.cs` |
| `card.capture_too_large` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/CardPayment.cs` |
| `card.data_rejected` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/CardData.cs` |
| `card.invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/CardPayment.cs` |
| `card.merchant_required` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Domain/Account.cs` |
| `card.wrong_state` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/CardPayment.cs` |
| `csrf.rejected` | 403 | bff | `src/Services/Bff/Lab.Bff.Host/BffHost.cs`<br>`src/Services/Bff/Lab.Bff/CsrfPolicy.cs` |
| `deposit.cancelled` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/TermDeposit.cs` |
| `deposit.counterparty_forbidden` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `deposit.invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/TermDeposit.cs` |
| `deposit.not_yet_mature` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/TermDeposit.cs` |
| `deposit.wrong_state` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/TermDeposit.cs` |
| `events.forbidden` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/EventFeedEndpoints.cs` |
| `events.invalid_cursor` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantEventFeed.cs` |
| `events.invalid_limit` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/TenantEventFeed.cs` |
| `evidence.as_of_out_of_range` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `evidence.bounds_exceeded` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `evidence.currency_invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `evidence.revision_invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `evidence.target_required` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Application/DivergenceEvidence.cs` |
| `export.gave_up` | 500 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.idempotency_key_reused` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.invalid_range` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.not_found` | 404 | accounts | `src/Services/Accounts/Lab.Accounts.Api/StatementExportEndpoints.cs` |
| `export.projection_behind` | 500 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.range_too_long` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.too_large` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.too_many_rows` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.unavailable` | 503 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `export.unsupported_format` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementExports.cs` |
| `fraud_flag.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Antifraud.Host/AntifraudService.cs` |
| `fund_hold.already_closed` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.capture_too_large` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.expired` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.invalid_amount` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.invalid_expiry` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.not_due` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fund_hold.wrong_state` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/FundHold.cs` |
| `fx.amount_too_large` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Fx/FxQuoteBroker.cs` |
| `fx.invalid_amount` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Fx/FxQuoteBroker.cs` |
| `fx.invalid_pair` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Fx/FxQuoteBroker.cs` |
| `fx.no_quote` | 503 | shared | `src/BuildingBlocks/Lab.Providers/Fx/FxQuoteBroker.cs` |
| `http.{status}` | - | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `idempotency.in_progress` | 409 | ledger, shared, transfers | `src/BuildingBlocks/Lab.Application/IdempotentCommandHandler.cs`<br>`src/Services/Ledger/Lab.Ledger.Api/DurableIdempotency.cs`<br>`src/Services/Ledger/Lab.Ledger.Infrastructure/PostgresJournalStore.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/HttpAccountsGateway.cs` |
| `idempotency.key_reuse` | 422 | accounts, ledger, shared, transfers | `src/BuildingBlocks/Lab.Application/IdempotentCommandHandler.cs`<br>`src/Services/Accounts/Lab.Accounts.Application/Handlers.cs`<br>`src/Services/Ledger/Lab.Ledger.Api/DurableIdempotency.cs`<br>`src/Services/Ledger/Lab.Ledger.Domain/Journal.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransferOpsStore.cs` |
| `identity.confirmation_rate_limited` | 429 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.email_taken` | 409 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.hashing_saturated` | 503 | identity | `src/Services/Identity/Lab.Identity/HashingGate.cs` |
| `identity.invalid_confirmation_token` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.invalid_credentials` | 401 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.invalid_email` | 422 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.invalid_refresh_token` | 401 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.invalid_reset_token` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.locked` | 429 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.not_found` | 404 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.password_reset_rate_limited` | 429 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.totp_already_enabled` | 409 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.totp_invalid` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.totp_not_started` | 422 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.totp_required` | 401 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.unknown_tenant` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `identity.weak_password` | 400 | identity | `src/Services/Identity/Lab.Identity/IdentityService.cs` |
| `invoice.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Invoices.Host/InvoicesService.cs` |
| `kyc.empty` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.forbidden` | 403 | accounts | `src/Services/Accounts/Lab.Accounts.Api/KycDocumentEndpoints.cs` |
| `kyc.idempotency_key_reused` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.invalid_file_name` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.not_found` | 404 | accounts | `src/Services/Accounts/Lab.Accounts.Api/KycDocumentEndpoints.cs` |
| `kyc.not_uploading` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.quota_exceeded` | 422 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.scan_gave_up` | 500 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.size_mismatch` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.too_large` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.unavailable` | 503 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.unsupported_content_type` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.unsupported_kind` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.upload_expired` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `kyc.upload_incomplete` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Application/KycDocuments.cs` |
| `ledger.amount_overflow` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.cell_copy_conflict` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.cell_saturated` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs`<br>`src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.forbidden` | 403 | ledger | `src/Services/Ledger/Lab.Ledger.Api/FundHoldEndpoints.cs`<br>`src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs` |
| `ledger.insufficient_funds` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.invalid_account` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.invalid_currency` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.no_placement` | 403 | ledger | `src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.reference_required` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.reference_reused` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.tenant_migrating` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs`<br>`src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.tenant_moved` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Infrastructure/LedgerCells.cs` |
| `ledger.too_few_postings` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.unbalanced` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `ledger.zero_amount` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Journal.cs` |
| `money.invalid_format` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| `money.out_of_range` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| `money.too_many_decimals` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| `money.unknown_currency` | 400 | shared | `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| `onboarding.beneficial_owners_required` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
| `onboarding.incomplete` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
| `onboarding.not_approved` | 422 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
| `onboarding.wrong_state` | 422 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
| `ops.already_resolved` | 409 | ledger, transfers | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs`<br>`src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `ops.concurrent_update` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs` |
| `ops.currency_invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs` |
| `ops.needs_owner` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs` |
| `ops.not_found` | 404 | ledger, transfers | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs`<br>`src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `ops.owner_required` | 400 | ledger, transfers | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs`<br>`src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `ops.reason_required` | 400 | transfers | `src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `ops.resolution_required` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/OpsItem.cs` |
| `ops.status_invalid` | 400 | ledger, transfers | `src/Services/Ledger/Lab.Ledger.Api/OpsEndpoints.cs`<br>`src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs` |
| `order.customer_email_required` | 400 | checkout | `src/Services/Checkout/Lab.Orders/Orders.cs` |
| `order.empty` | 400 | checkout | `src/Services/Checkout/Lab.Orders/Orders.cs` |
| `order.forbidden` | 403 | checkout | `src/Services/Checkout/Lab.Orders.Host/OrdersService.cs` |
| `order.invalid_customer_email` | 400 | checkout | `src/Services/Checkout/Lab.Orders/Orders.cs` |
| `order.invalid_line` | 400 | checkout | `src/Services/Checkout/Lab.Orders/Orders.cs` |
| `order.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Orders.Host/OrdersService.cs` |
| `payment.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Payments.Host/PaymentsService.cs` |
| `payout.amount_mismatch` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.bank_not_configured` | 422 | ledger | `src/Services/Ledger/Lab.Ledger.Application/PayoutHandlers.cs` |
| `payout.bank_outcome_unknown` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.bank_unavailable` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.conflicting_outcome` | 409 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.invalid` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.unknown_event_type` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.unknown_reference` | 404 | ledger | `src/Services/Ledger/Lab.Ledger.Domain/Payout.cs` |
| `payout.wrong_bank` | 403 | ledger | `src/Services/Ledger/Lab.Ledger.Application/PayoutHandlers.cs` |
| `projection.behind` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `projection.not_found` | 404 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `projection.not_leader` | 409 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `queue_token_expired` | 410 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransferGate.cs` |
| `queue_token_invalid` | 403 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransferGate.cs` |
| `rate_limit_unavailable` | 503 | shared | `src/BuildingBlocks/Lab.Web/DistributedRateLimiting.cs` |
| `rate_limited` | 429 | shared, transfers | `src/BuildingBlocks/Lab.Web/RateLimiting.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `read.invalid_min_position` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Api/ReplicaReadEndpoints.cs` |
| `read.invalid_min_revision` | 400 | shared | `src/BuildingBlocks/Lab.Web/LabWebExtensions.cs` |
| `read.revision_not_written` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `receipt.not_found` | 404 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `request.body_too_large` | 413 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.headers_too_large` | 431 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.invalid` | 400 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.length_required` | 411 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.method_not_allowed` | 405 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.not_acceptable` | 406 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `request.unsupported_media_type` | 415 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `route.not_found` | 404 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `saga.not_parked` | 409 | shared | `src/BuildingBlocks/Lab.Sagas/SagaInstance.cs` |
| `saga.outcome_unknown` | 409 | shared | `src/BuildingBlocks/Lab.Sagas/SagaInstance.cs` |
| `saga.past_pivot` | 409 | shared | `src/BuildingBlocks/Lab.Sagas/SagaInstance.cs` |
| `saga.step.exception` | 500 | shared | `src/BuildingBlocks/Lab.Sagas/SagaOrchestrator.cs` |
| `saga.step.exhausted` | 500 | shared | `src/BuildingBlocks/Lab.Sagas/SagaOrchestrator.cs` |
| `search.invalid_limit` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/MerchantAutocomplete.cs`<br>`src/Services/Accounts/Lab.Accounts.Application/StatementSearch.cs` |
| `search.invalid_offset` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementSearch.cs` |
| `search.invalid_prefix` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/MerchantAutocomplete.cs` |
| `search.invalid_query` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementSearch.cs` |
| `search.suggest_timeout` | 503 | accounts | `src/Services/Accounts/Lab.Accounts.Application/MerchantAutocomplete.cs` |
| `search.unavailable` | 503 | accounts | `src/Services/Accounts/Lab.Accounts.Application/StatementSearch.cs` |
| `server.error` | 500 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `server.unavailable` | 503 | shared | `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` |
| `service_saturated` | 503 | shared, transfers | `src/BuildingBlocks/Lab.Web/WriteCapacity.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransferAdmission.cs` |
| `session.expired` | 401 | bff | `src/Services/Bff/Lab.Bff/SessionService.cs` |
| `session.not_revocable` | 422 | identity | `src/Services/Identity/Lab.Identity.Host/IdentityHost.cs` |
| `session.required` | 401 | bff | `src/Services/Bff/Lab.Bff/SessionService.cs` |
| `spending.invalid_month` | 400 | accounts | `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` |
| `stock.negative` | 400 | checkout | `src/Services/Checkout/Lab.Inventory.Host/InventoryService.cs` |
| `stock.not_found` | 404 | checkout | `src/Services/Checkout/Lab.Inventory.Host/InventoryService.cs` |
| `store.outcome_unknown` | - | shared | `src/BuildingBlocks/Lab.SharedKernel/StoreOutcomeUnknownException.cs` |
| `store.unavailable` | - | shared | `src/BuildingBlocks/Lab.SharedKernel/StoreUnavailableException.cs` |
| `stream.too_many` | 429 | shared | `src/BuildingBlocks/Lab.Web/ServerSentEvents.cs` |
| `tenant.currency_not_allowed` | 422 | shared | `src/BuildingBlocks/Lab.Tenancy/TenantCatalog.cs` |
| `tenant.disabled` | 403 | shared | `src/BuildingBlocks/Lab.Tenancy/TenantCatalog.cs` |
| `tenant.forbidden` | 403 | agenttools | `src/Services/AgentTools/Lab.AgentTools.Api/Program.cs` |
| `tenant.not_found` | 404 | identity | `src/Services/Identity/Lab.Identity.Host/IdentityHost.cs` |
| `tenant.unknown` | 403 | shared | `src/BuildingBlocks/Lab.Tenancy/TenantCatalog.cs` |
| `tenant_quota_exceeded` | 429 | shared | `src/BuildingBlocks/Lab.Web/TenantQuota.cs` |
| `tenant_quota_unavailable` | 503 | shared | `src/BuildingBlocks/Lab.Web/TenantQuota.cs` |
| `transfer.forbidden` | 403 | transfers | `src/Services/Transfers/Lab.Transfers.Host/HttpAccountDirectory.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `transfer.invalid` | 400 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `transfer.not_found` | 404 | transfers | `src/Services/Transfers/Lab.Transfers.Application/TransferAttention.cs`<br>`src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` |
| `transfer_queued` | 503 | transfers | `src/Services/Transfers/Lab.Transfers.Host/TransferGate.cs` |
| `webhook.bad_signature` | 401 | shared | `src/BuildingBlocks/Lab.Providers/Payments/PaymentPort.cs`<br>`src/BuildingBlocks/Lab.Providers/Verification/VerificationPort.cs` |
| `webhook.invalid_body` | 400 | ledger | `src/Services/Ledger/Lab.Ledger.Api/PayoutEndpoints.cs` |
| `webhook.invalid_signature` | 401 | ledger | `src/Services/Ledger/Lab.Ledger.Api/PayoutEndpoints.cs` |
| `webhook.malformed` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Payments/PaymentPort.cs`<br>`src/BuildingBlocks/Lab.Providers/Verification/VerificationPort.cs` |
| `webhook.not_configured` | 503 | ledger | `src/Services/Ledger/Lab.Ledger.Api/PayoutEndpoints.cs` |
| `webhook.unsupported_type` | 422 | shared | `src/BuildingBlocks/Lab.Providers/Payments/PaymentPort.cs` |
| `webhook.wrong_subject` | 400 | shared | `src/BuildingBlocks/Lab.Providers/Verification/Onboarding.cs` |
<!-- error-catalog:end -->
