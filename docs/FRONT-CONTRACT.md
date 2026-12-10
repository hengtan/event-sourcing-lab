<img src="../assets/icons/projection.svg" width="56" align="right" alt="">

# Contrato para o front React

O backend foi feito para ser consumido por qualquer front. Este documento é tudo o que o time do React precisa saber, sem ler uma linha de C#.

## 1. De onde vem o contrato

Cada serviço publica o próprio OpenAPI em `/openapi/v1.json`. Os arquivos versionados ficam em [`contracts/openapi/`](../contracts/openapi):

| Serviço | Arquivo | Porta local |
|---|---|---|
| Accounts | `accounts.json` | 5080 |
| Orders | `orders.json` | 5081 |
| Inventory | `inventory.json` | 5082 |
| Payments | `payments.json` | 5083 |
| Invoices | `invoices.json` | 5084 |
| Notifications | `notifications.json` | 5085 |
| Antifraud | `antifraud.json` | 5086 |
| Transfers | `transfers.json` | 5087 |

Regras do contrato:
- Nenhum documento fixa um servidor. O front escolhe a URL base por ambiente.
- Toda operação aceita o header opcional `X-Correlation-Id`.
- Toda escrita que exige idempotência declara `Idempotency-Key` como header **obrigatório**, então um client gerado já sabe enviar.
- `make openapi` regenera os arquivos com os serviços no ar. Um teste do Accounts quebra o build se o arquivo versionado ficar diferente do que a API publica, e o CI faz o mesmo para os outros serviços.

## 2. O client TypeScript

Os tipos ficam versionados em [`clients/typescript`](../clients/typescript), gerados dos contratos com `openapi-typescript` (versão fixada, com lockfile). O front importa o pacote, ou copia a pasta `src`.

```ts
import { createLabClient, newIdempotencyKey, errorCode } from "@lab/api-client";

const lab = createLabClient({ accounts: "https://api.exemplo.com/accounts" });

const { data, error, response } = await lab.accounts.POST("/accounts/{id}/deposits", {
  params: { path: { id }, header: { "Idempotency-Key": newIdempotencyKey() } },
  body: { amount: 100 },
});
if (response.status === 422) console.log(errorCode(error)); // "account.insufficient_funds"
```

O compilador exige o `Idempotency-Key` onde o contrato o exige, e `reference` é opcional nos pedidos. Os `operationId` (`openAccount`, `deposit`, `authorizeCardPurchase`...) são estáveis: renomear um é mudança de contrato.

```bash
make client     # npm ci, gera os tipos e compila
make smoke      # chama as 22 operações pelo client, contra os serviços no ar
make audit      # confere os contratos (regras abaixo)
```

### O que garante que nada ficou de fora

| Verificação | O que prova |
|-------------|-------------|
| `make openapi` em modo estrito (CI) | Os 8 serviços publicam o documento. Um serviço que falha reprova o build em vez de ser pulado |
| `scripts/audit-contracts.py` | Toda operação tem `operationId` único, resposta 2xx tipada, resposta `default` com `application/problem+json`, o header de correlação, `Idempotency-Key` (ou `reference` obrigatório) nos POST e `X-Admin-Key` nas rotas admin |
| `git diff --exit-code` nos contratos e nos tipos | Nenhum endpoint mudou sem o contrato e o client acompanharem |
| `make smoke` | As 22 operações foram chamadas pelo client tipado e voltaram com o status esperado. Falha se uma operação do contrato ficar sem chamada |
| Testes de CORS | Os 8 serviços respondem o preflight da origem do front, expõem `X-Correlation-Id` e recusam outra origem |

### O que ainda não existe, e o front precisa saber

- **Não há endpoints de listagem.** Não dá para listar contas, pedidos ou transferências, só consultar por id. Uma tela de "meus pedidos" precisa de `GET /customers/{id}/orders`, que ainda não foi construído.
- **Não há autenticação.** Nenhuma rota de negócio exige identidade. Só as rotas admin exigem a chave `X-Admin-Key`.
- **O erro `default` é um schema inline.** O tipo nomeado `ProblemDetails` só existe onde o serviço já declarava um erro. O client exporta a interface `Problem` e `errorCode()` para o front tratar todos os erros do mesmo jeito.
- **`/health` não está no contrato.** É para balanceador e monitoramento, não para o front.

## 3. Regras que o front precisa respeitar

### Idempotency-Key
- Gere **um UUID por intenção do usuário**, quando ele clica em "Transferir", não a cada tentativa de rede.
- Reenvie a **mesma** chave em qualquer retry. O servidor devolve o primeiro resultado e não repete o efeito.
- Mesma chave com corpo diferente devolve `422` com `title: idempotency.key_reuse`: a chave é amarrada ao conteúdo.
- A resposta repetida traz o header `Idempotency-Replayed: true` (exposto no CORS e declarado nas respostas 2xx do contrato). A primeira execução não o traz. A tela usa isso para dizer "já recebemos este pedido". O registro é durável no Mongo e sobrevive a um restart da API.
- Em `POST /orders` e `POST /transfers` a chave é um GUID e vira o id do recurso. Guarde-a: ela é o id para consultar depois.

### Erros
Todo erro é `application/problem+json`:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.5",
  "title": "aggregate.not_found",
  "status": 404,
  "detail": "Account '563bdc67-...' was not found.",
  "traceId": "00-763851b9..."
}
```

**Ramifique pelo `title`.** Ele é o código estável do erro. O `detail` é texto para humano e pode mudar. O `status` segue a regra:

| Status | Quando |
|---|---|
| 400 | Entrada inválida ou header obrigatório ausente |
| 404 | Recurso não existe |
| 409 | Conflito de concorrência, recurso já existe ou `idempotency.in_progress` (a mesma chave ainda está sendo processada). Vale tentar de novo em instantes |
| 422 | Regra de negócio, por exemplo saldo insuficiente, ou chave reutilizada com outro corpo |

Os códigos de 404, um por recurso: `aggregate.not_found` (conta), `transfer.not_found`, `order.not_found`, `payment.not_found`, `invoice.not_found`, `fraud_flag.not_found`, `stock.not_found` e `projection.not_found`.

Para pedidos, um 404 em pagamento ou nota fiscal logo depois do `POST /orders` não é erro: é o serviço ainda não ter processado, ou nunca vir a processar (pedido cancelado por falta de estoque não gera pagamento nem nota). Trate como "ainda não" e consulte de novo até o pedido chegar a `Completed` ou `Cancelled`. O 404 de `/flags/{orderId}` é ambíguo: significa "sem alerta de fraude" ou "ainda não analisado", e o contrato não permite distinguir. A única exceção ao `problem+json` é o 404 sem corpo de `/admin/projections/{name}/rebuild` quando o servidor não tem chave admin configurada, de propósito, para a rota não revelar que existe.

### Consistência eventual
O sistema é assíncrono de verdade. O front precisa distinguir dois tipos de resposta:

| Resposta | Significa | O que o front faz |
|---|---|---|
| `200` ou `201` | O comando foi aplicado e a resposta vem do event store | Mostra o resultado |
| `202` | Aceito. O trabalho continua em segundo plano | Consulta o recurso até ficar em estado final |

- `POST /orders` e `POST /transfers` devolvem `202`. Consulte `GET /orders/{id}` ou `GET /transfers/{id}` a cada 1 a 2 segundos.
- Estados finais de transferência: `Completed`, `Compensated` ou `NeedsAttention`. Estados finais de pedido: `Completed` ou `Cancelled`.
- Depois de uma escrita no Accounts, leia por `GET /accounts/{id}/ledger`, que vem do event store e reflete a escrita na hora. `GET /accounts/{id}` e `/statement` vêm da projeção no Mongo e podem estar alguns milissegundos atrás.
- `Cancelled` e `Compensated` são resultados normais, não falhas do sistema. Mostre como tal.

### Correlation id
Gere um id por ação do usuário e envie em `X-Correlation-Id`. A resposta devolve o mesmo valor. Mostre-o na tela de erro: com ele o suporte acha o caminho completo nos serviços.

### CORS
Todo serviço aceita, sem configuração, a origem `http://localhost:5173` (o servidor de desenvolvimento do Vite). Para outra origem, defina `FRONT_ORIGIN` no `.env`, ou `Cors__Origins__0` no ambiente do serviço. Uma origem configurada substitui a padrão. O header `X-Correlation-Id` e o `Location` são expostos ao navegador.

## 4. Dados pessoais
`DELETE /customers/{customerId}/personal-data` no Orders apaga a chave do cliente. Depois disso, o e-mail aparece como `[erased]` em qualquer resposta. O front deve tratar esse valor como "dado removido" e não como erro.

## Extrato: o que o front precisa saber

- `kind` de cada linha é um destes: `account-opened`, `deposit`, `withdrawal`, `card-purchase`, `transfer-out`. O contrato os declara como texto livre, então um tipo novo no backend chega ao front sem aviso. A tela cai no nome cru do tipo.
- `merchant` só vem preenchido nas linhas `card-purchase` e é `null` nas demais. Extratos construídos antes desse campo existir só o ganham depois de reconstruir a projeção `accounts-read-model` (tela Oficina).
- `amount` já vem com sinal: saque, compra no cartão e transferência saem negativos. Não aplique o sinal de novo.

## Transferência e pedido: o que o front precisa saber

- `history` da transferência é uma lista de textos. Cada item é `passo:estado` (`debit-source:done`, `credit-destination:failed`, `debit-source:compensated`) e o último é o marcador final sem dois pontos (`completed` ou `compensated`). Os passos são `debit-source`, `credit-destination` e `notify-participants`. O contrato declara tudo como texto livre.
- `failureReason` é texto do servidor, escrito em inglês e com ids dentro. Não mostre direto: mapeie para uma frase sua.
- `reason` do pedido cancelado tem o formato `out_of_stock:<sku>` ou `payment_declined:<motivo>`.
- Cada serviço do checkout guarda a sua visão do pedido: `GET /payments/{orderId}`, `/invoices/{orderId}`, `/notifications/{orderId}` e `/flags/{orderId}`. `404` significa "ainda não reagiu" (ou, no antifraude, "sem alerta"), não erro. Um pedido cancelado nunca tem pagamento nem nota.
- `PUT /stock/{sku}` recebe `{ "available": n }`, não `quantity`. Sem estoque, todo pedido novo é cancelado.
