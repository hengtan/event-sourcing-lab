# Provedores externos: KYC, Open Banking e pagamentos

Este documento mostra como o lab conversa com os provedores de que uma fintech depende (verificação de identidade, leitura de contas bancárias, cobrança em cartão e o banco parceiro por onde o dinheiro sai) e o que, disso tudo, está provado por teste. Cada provedor entra por uma porta em `Lab.Providers`. Toda porta tem um provedor falso que roda sempre, um adaptador para o sandbox de verdade e uma suíte de contrato que vale para os dois, por isso trocar o falso pelo real não muda o resto do código.

| Porta | Falso (sempre roda) | Adaptador real | Sandbox |
|---|---|---|---|
| `IVerificationProvider` (KYC e KYB) | `FakeVerificationProvider` | nenhum | não existe: não há conta num provedor de identidade |
| `IAccountAggregator` (Open Banking) | `FakeAggregator`, no formato do Plaid | `PlaidAggregator` | opcional, `PLAID_CLIENT_ID` e `PLAID_SECRET` |
| `IPaymentProcessor` (cartões) | `FakePaymentProcessor`, no formato do Stripe | `StripePaymentProcessor` | opcional, `STRIPE_TEST_SECRET_KEY` (só `sk_test_`) |

## Onboarding como máquina de estado

`Onboarding` é um registro puro e guarda as regras que o provedor não decide:

```
Draft ──submit──> UnderReview ──approved──> Approved ──activate──> Active
                      │  ▲
              needs_info  └─ info provided
                      ▼
                  NeedsInfo        UnderReview ──rejected──> Rejected (final)
```

- Nenhuma conta abre antes da aprovação, já que `Activate` só sai de `Approved`.
- A rejeição é final: uma aprovação que chega depois fica registrada como ignorada e não reabre nada.
- Um evento atrasado não faz o estado voltar. Se um `NeedsInfo` chega depois de `Approved`, ele vai para o histórico e o estado continua o mesmo.
- O mesmo evento aplicado duas vezes não muda nada, porque a deduplicação é por id de evento.
- Uma empresa precisa de ao menos um beneficiário final (KYB).
- O webhook chega assinado com o mesmo esquema do banco (`t=...,v1=...`, HMAC-SHA256 sobre `{t}.{corpo}`, 5 minutos de tolerância e vários `v1` durante a rotação), e a assinatura é conferida antes de o corpo ser lido.

O provedor falso decide pelo final do documento: `000` rejeita, `111` pede comprovante de endereço, `222` fica pendente até alguém decidir, `333` pede os beneficiários (só empresa) e qualquer outro final aprova.

## Como se prova

1. Há um contrato por porta, escrito uma vez só. O de agregação tem 5 verificações: token de link, token público de uso único, contas em unidades menores com moeda, sincronização por cursor sem repetir transação e token inválido recusado. O de pagamento também tem 5: a cobrança ecoa o pedido, a mesma referência devolve o mesmo pagamento, cartão recusado vira falha com código, a mesma referência com outro valor é recusada e o estorno é idempotente e limitado ao valor pago. As duas suítes rodam sempre no falso e, quando há chave, no sandbox.
2. Os adaptadores são testados contra respostas no formato documentado. No Stripe, a referência vai como `Idempotency-Key`, cartão recusado (402) vira pagamento falho, chave reutilizada (400 `idempotency_error`) vira recusa, e 5xx ou rede caída viram "indisponível". No Plaid, o sinal é invertido (o Plaid reporta saída como positivo), os valores decimais são convertidos para unidades menores e há nova tentativa em `PRODUCT_NOT_READY`.
3. Os webhooks de pagamento cobrem assinatura válida, corpo alterado, segredo errado, cabeçalho ausente, timestamp velho, rotação de segredo, tipo de evento não tratado e corpo malformado com assinatura válida.
4. No teste de mutação, quebrei de propósito a regra de estado final, a idempotência do falso, o sinal do Plaid e a checagem de assinatura, e cada quebra fez algum teste falhar.
5. Na arquitetura, `Lab.Providers` não conhece broker, banco, serviço nem framework web.

```bash
dotnet test tests/Unit/Lab.Providers.Tests                       # 43 passam, 10 pulados (sandbox)
PLAID_CLIENT_ID=... PLAID_SECRET=... dotnet test tests/Unit/Lab.Providers.Tests
STRIPE_TEST_SECRET_KEY=sk_test_... dotnet test tests/Unit/Lab.Providers.Tests
```

## Banco por tenant

O dinheiro sai pela porta `IBankingProvider` (em `Lab.Banking`), e cada tenant pode falar com um banco parceiro diferente: o tenant `uk` com um banco, o tenant `us` com outro, cada um no seu protocolo. O Ledger pergunta a `IBankingProviderRegistry` qual é o banco do tenant e, a partir daí, só conversa com a porta. Por isso o domínio (`Lab.Ledger.Domain`) não precisou mudar.

### Três formas de configurar, e nada no meio

| Configuração | Comportamento |
|---|---|
| Nada em `Bank` | Nenhum banco. O saque é aceito, o dinheiro fica retido e espera um banco (como antes) |
| Só `Bank:BaseUrl` | Um banco para todos os tenants, escolhido de propósito (como antes) |
| `Bank:Providers:{nome}` e `Bank:Tenants:{tenant}={nome}` | Um banco por tenant. Tenant sem rota não tem banco |

```
Bank__Providers__bank-a__Adapter=transfers-v1
Bank__Providers__bank-a__BaseUrl=https://bank-a.example
Bank__Providers__bank-a__ApiKey=...
Bank__Providers__bank-a__WebhookSecret=...
Bank__Providers__bank-a__TimeoutSeconds=10
Bank__Providers__bank-a__RetryAttempts=4
Bank__Providers__bank-a__RetryBaseMs=200
Bank__Providers__bank-a__BreakAfter=5
Bank__Providers__bank-a__BreakSeconds=30
Bank__Providers__bank-a__MaxConcurrency=64
Bank__Providers__bank-b__Adapter=payments-v2
Bank__Providers__bank-b__BaseUrl=https://bank-b.example
Bank__Tenants__uk=bank-a
Bank__Tenants__us=bank-b
```

- Cada provedor tem o seu próprio cliente HTTP, timeout, retry, disjuntor e bulkhead. O disjuntor se chama `bank:{nome}`, e o bulkhead limita quantas chamadas daquele provedor ficam em andamento (`MaxConcurrency`); quando enche, ele recusa na hora em vez de enfileirar. Como o bulkhead envolve o adaptador por fora, essa recusa não passa pelo disjuntor.
- A falha é fechada. Um tenant sem rota recebe `422 payout.bank_not_configured` antes de qualquer dinheiro ser retido, e nada vai para banco nenhum. Se um saque que já existia perde a rota, ele recebe o mesmo erro no `advance` e o dinheiro continua retido, enquanto a conciliação desse tenant responde `422 bank.not_configured`. Não existe rota padrão, ou seja, um tenant nunca usa o banco de outro.
- Erro de configuração impede a subida. Uma rota para um provedor que não existe, um adaptador desconhecido, um `BaseUrl` que não é http nem https, uma `ApiKey` vazia, um número que não é inteiro positivo, um tenant fora do catálogo de tenants ou `Bank:BaseUrl` misturado com `Bank:Providers` fazem o Ledger não subir, e a mensagem diz qual chave está errada.
- Cada provedor tem o seu webhook. O banco manda para `POST /webhooks/bank/{nome}`, assinado com o segredo daquele provedor, e o evento só vale para um saque cujo tenant está roteado para ele. Caso contrário, a resposta é 200 com `applied: false` e `payout.wrong_bank`, e o dinheiro fica onde está. A chave de idempotência do evento leva o nome do provedor, então dois bancos com o mesmo id de evento não se confundem. A rota antiga `POST /webhooks/bank` continua valendo para o modo de um banco só.

### Dois adaptadores

| Adaptador | Protocolo |
|---|---|
| `transfers-v1` (`HttpBankingProvider`) | `POST /transfers`, `X-Api-Key`, status `pending`, `settled`, `failed`, erro `{ "code": "bank.x" }` |
| `payments-v2` (`PaymentsV2BankingProvider`) | `POST /v2/payments`, `Authorization: Bearer`, valor como `{ "minor", "currency" }`, estados `accepted`, `booked`, `rejected`, erro `{ "error": { "reason": "x" } }` |

O FakeBank fala os dois protocolos sobre o mesmo motor e com as mesmas falhas programáveis. Os dois adaptadores compartilham `BankHttp`, que transforma rede caída, timeout, 5xx, 408, 429 e disjuntor aberto em `BankUnavailableException`.

### Como adicionar um banco novo

1. Escreva o adaptador: uma classe em `src/Services/Ledger/Lab.Ledger.Infrastructure` que implementa `IBankingProvider` e traduz o protocolo do banco. Ela cria a transferência usando a nossa referência como chave de idempotência, consulta pela referência (desconhecida devolve `null`) e lê o extrato em unidade menor. Uma recusa definitiva vira `BankRejectedException` com um código `bank.*`, e tudo o que pode ter sido processado vira `BankUnavailableException`. Use `BankHttp.GuardAsync` e `BankHttp.SendAsync` para herdar retry, disjuntor e a classificação dos erros.
2. Dê um nome ao adaptador com uma constante `Adapter` na classe e acrescente esse nome a `BankConfiguration.Adapters` e ao `switch` de `BankProviderRuntime.Create`. Se a autenticação não for `X-Api-Key`, ajuste o cliente em `AddRoutedBanks`.
3. Configure um bloco `Bank:Providers:{nome}` com `Adapter`, `BaseUrl`, `ApiKey`, `WebhookSecret` e as políticas, e um `Bank:Tenants:{tenant}={nome}` para cada tenant que passa a usar esse banco. O tenant precisa existir no catálogo de tenants.
4. Inclua o tenant e o provedor no contrato, na configuração de `TenantBankLab.Settings` em `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs`. A suíte `BankingContractTests` roda as 7 promessas da porta contra todo tenant configurado, pela mesma rota de registro que o Ledger usa.
5. Aponte o webhook. Se o banco assina como o FakeBank, basta apontar para `/webhooks/bank/{nome}`; se o formato do webhook for outro, você também vai precisar de um tradutor de webhook (veja o que não está provado).

Domínio, comandos, handlers, saga, razão e contratos HTTP ficam como estão.

### Como se prova

```bash
dotnet test tests/Unit/Lab.Ledger.Tests --filter BankRoutingTests                         # 23 passam
dotnet test tests/Integration/Lab.Ledger.IntegrationTests --filter "TenantBankTests|BankingContractTests"   # 21 passam
```

- Na resolução (unidade), o mapa leva cada tenant ao seu provedor sem diferenciar maiúsculas, e um tenant sem rota, vazio ou em branco lança `BankNotConfiguredException`. As 10 configurações erradas testadas param a subida e citam a chave, cada provedor lê o próprio timeout, retry, disjuntor e bulkhead, e dois tenants resolvem para duas instâncias com disjuntores e bulkheads distintos.
- No isolamento (unidade), com o banco A respondendo 503, o disjuntor de A abre depois de 2 chamadas enquanto o de B continua fechado e respondendo. Com A pendurado, o bulkhead de A enche (2 de 2) e a terceira chamada é recusada na hora; B continua respondendo e o disjuntor de A não abre.
- Com dois hosts reais por HTTP (integração), rodam dois FakeBanks e um Ledger. O saque de `uk` chega só ao banco A, em GBP, e o de `us` só ao banco B, em USD, e cada um liquida pelo seu webhook. Com o banco A sempre em 503, `uk` faz 3 chamadas e para (disjuntor aberto, dinheiro retido) enquanto 4 saques de `us` liquidam no banco B. Já o tenant `br`, que não tem banco, recebe 422 com o saldo intacto, nada retido e zero chamadas aos dois bancos. Um webhook assinado pelo banco A para um saque de `us` não liquida nada, e o segredo de A usado na rota de B dá 401. A conciliação de cada tenant lê o extrato do próprio banco, e uma rota para um provedor inexistente impede o Ledger de subir.
- No contrato (integração), as mesmas 7 verificações rodam em `transfers-v1` e `payments-v2`: a transferência ecoa o pedido em unidade menor, a mesma referência devolve a mesma transferência, a mesma referência com outro valor é recusada, destino fechado é recusa definitiva, a consulta por referência funciona e a referência desconhecida volta como `null`, a linha do extrato traz valor e moeda, e 5xx conta como indisponível. Uma verificação a mais garante que os dois adaptadores estão cobertos.
- No teste de mutação, fazer o tenant sem rota cair no primeiro provedor derrubou 4 testes de unidade e 1 de integração, e um disjuntor compartilhado entre provedores derrubou 3 de unidade e 1 de integração. Depois voltei o código.

## O que não está provado

- O banco por tenant nunca rodou com banco real. Os dois protocolos são do FakeBank, e o `payments-v2` foi desenhado para ser diferente do `transfers-v1`, não copiado de um banco existente.
- Webhook em outro formato ainda não é suportado. Os dois provedores mandam o webhook no mesmo formato e com o mesmo esquema de assinatura, então um banco com outro formato precisa de um tradutor que ainda não existe.
- A troca de banco de um tenant com saques em andamento não foi tratada. Se `Bank:Tenants:uk` muda de provedor, o webhook do banco antigo para um saque já enviado a ele passa a ser recusado como `payout.wrong_bank`, e a conciliação lê o extrato do banco novo. Não há migração nem teste disso.
- A configuração não muda em tempo de execução: rotas e provedores são lidos na subida, e qualquer mudança exige reiniciar o Ledger.
- Não há métrica nem alerta por provedor para disjuntor aberto ou bulkhead cheio.
- A demo e os contêineres continuam no modo de um banco só (`docker-compose` e k8s), de modo que o modo por tenant só roda nos testes.
- Os sandboxes nunca rodaram. Os 10 testes de sandbox estão pulados por falta de chave, e os adaptadores do Plaid e do Stripe foram escritos a partir da documentação pública e conferidos só contra respostas no formato documentado. Se o provedor mudou o formato, ou se alguma suposição minha estiver errada, isso só vai aparecer no primeiro run com chave.
- Não há provedor de KYC real. O contrato de verificação existe só para o falso, e Persona, Onfido e similares têm formatos e prazos próprios.
- Não há API nem tela. A máquina de estado e as portas são bibliotecas: não existe endpoint de onboarding, tela de revisão de KYC nem persistência, e o estado vive na memória dos testes.
- O Plaid Link no navegador não foi construído. Esse é o fluxo real em que o cliente entra no próprio banco, feito no front; o sandbox contorna isso criando o token público direto.
- 3-D Secure e ações do cliente ficaram de fora: `RequiresAction` existe no tipo, mas nenhum teste o exercita.
- O webhook do Plaid (atualização de transações) não foi implementado, só a sincronização por cursor.
- Disputas, repasses e conciliação com o Stripe também não existem.
