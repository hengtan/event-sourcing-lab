<img src="../assets/icons/projection.svg" width="56" align="right" alt="">

# Contrato para o front React

Aqui está tudo o que o time do React precisa saber para consumir o backend sem ler uma linha de C#: de onde vem o contrato, como usar o client TypeScript e quais regras a tela precisa respeitar. O backend foi feito para ser consumido por qualquer front.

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

O contrato segue estas regras:
- Nenhum documento fixa um servidor, então o front escolhe a URL base por ambiente.
- Toda operação aceita o header opcional `X-Correlation-Id`.
- Toda escrita que exige idempotência declara `Idempotency-Key` como header **obrigatório**, então um client gerado já sabe enviar.
- `make openapi` regenera os arquivos com os serviços no ar. Um teste do Accounts quebra o build se o arquivo versionado ficar diferente do que a API publica, e o CI faz o mesmo para os outros serviços.

## 2. O client TypeScript

Os tipos ficam versionados em [`clients/typescript`](../clients/typescript) e são gerados dos contratos com `openapi-typescript` (versão fixada, com lockfile). O front importa o pacote ou copia a pasta `src`.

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
make smoke      # chama todas as operações dos contratos pelo client, contra os serviços no ar
make audit      # confere os contratos (regras abaixo)
```

### O que garante que nada ficou de fora

| Verificação | O que prova |
|-------------|-------------|
| `make openapi` em modo estrito (CI) | Os 8 serviços publicam o documento, e um serviço que falha reprova o build em vez de ser pulado |
| `scripts/audit-contracts.py` | Toda operação tem `operationId` único, resposta 2xx tipada, resposta `default` com `application/problem+json`, o header de correlação, `Idempotency-Key` (ou `reference` obrigatório) nos POST e `X-Admin-Key` nas rotas admin. A exceção são os POST que já se repetem sem efeito dobrado, listados em `NATURALLY_IDEMPOTENT`: cadastro, login e sessão, confirmação de e-mail, pedido e confirmação de troca de senha (o token vale uma vez só) e a conclusão do upload de KYC, que devolve o mesmo documento na segunda chamada |
| `git diff --exit-code` nos contratos e nos tipos | Nenhum endpoint mudou sem o contrato e o client acompanharem |
| `make smoke` | Todas as operações dos contratos (85 hoje) são chamadas pelo client tipado e voltam com o status esperado, e a checagem falha se uma operação do contrato ficar sem chamada |
| Testes de CORS | Os 8 serviços respondem o preflight da origem do front, expõem `X-Correlation-Id` e recusam outra origem |

### O que ainda não existe, e o front precisa saber

- Não há endpoints de listagem, então não dá para listar contas, pedidos ou transferências, só consultar por id. Uma tela de "meus pedidos" precisa de `GET /customers/{id}/orders`, que ainda não foi construído.
- Não há autenticação: nenhuma rota de negócio exige identidade, e só as rotas admin exigem a chave `X-Admin-Key`.
- O erro `default` é um schema inline, e o tipo nomeado `ProblemDetails` só existe onde o serviço já declarava um erro. Por isso o client exporta a interface `Problem` e `errorCode()` para o front tratar todos os erros do mesmo jeito.
- O `/health` não está no contrato, porque serve ao balanceador e ao monitoramento, não ao front.

## 3. Regras que o front precisa respeitar

### Idempotency-Key
- Gere **um UUID por intenção do usuário**, quando ele clica em "Transferir", não a cada tentativa de rede.
- Reenvie a **mesma** chave em qualquer retry, e o servidor devolve o primeiro resultado sem repetir o efeito.
- Mesma chave com corpo diferente devolve `422` com `title: idempotency.key_reuse`: a chave é amarrada ao conteúdo.
- A resposta repetida traz o header `Idempotency-Replayed: true` (exposto no CORS e declarado nas respostas 2xx do contrato), enquanto a primeira execução não o traz. A tela usa isso para dizer "já recebemos este pedido". O registro é durável no Mongo e sobrevive a um restart da API.
- Em `POST /orders` e `POST /transfers` a chave é um GUID e vira o id do recurso, então guarde-a: é com ela que você consulta depois.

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

Ramifique sempre pelo `title`, que é o código estável do erro. O `detail` é texto para humano e pode mudar, e o `status` segue esta regra:

| Status | Quando |
|---|---|
| 400 | Entrada inválida ou header obrigatório ausente |
| 404 | Recurso não existe |
| 409 | Conflito de concorrência, recurso já existe ou `idempotency.in_progress` (a mesma chave ainda está sendo processada), e vale tentar de novo em instantes |
| 422 | Regra de negócio, por exemplo saldo insuficiente, ou chave reutilizada com outro corpo |
| 503 | O serviço está no limite (`service_saturated`), o event store não respondeu uma leitura a tempo (`store.unavailable`) ou não confirmou uma escrita a tempo (`store.outcome_unknown`). Em todos os casos, repita a mesma requisição com a mesma `Idempotency-Key` depois do `Retry-After`. Com `store.outcome_unknown` a escrita pode já ter entrado, então nunca troque a chave: no depósito, no saque e na compra no cartão do Accounts, a repetição com a mesma chave nunca aplica duas vezes; nas outras escritas, confira o recurso antes de mandar um pedido novo para a mesma intenção |

Os erros que o próprio framework responde, antes de chegar ao handler, seguem o mesmo formato e também trazem um código estável no `title`. Assim o front trata um token vencido ou um corpo malformado do mesmo jeito que trata uma regra de negócio:

| Status | `title` | Quando |
|---|---|---|
| 400 | `request.invalid` | O corpo JSON ou um parâmetro não bate com o que a operação recebe |
| 401 | `auth.unauthenticated` | Token ausente, vencido, revogado ou inválido, ou `X-Admin-Key` errada. O header `WWW-Authenticate` continua na resposta |
| 403 | `auth.forbidden` | O token é válido, mas o papel não permite a operação |
| 404 | `route.not_found` | Nenhuma operação responde nesse caminho |
| 405 | `request.method_not_allowed` | O caminho existe, mas não aceita esse método. O header `Allow` lista os que aceita |
| 415 | `request.unsupported_media_type` | O corpo não veio como `application/json` |

Um status sem código próprio ganha `http.{status}`, por exemplo `http.410`. O middleware fica em `src/BuildingBlocks/Lab.Web/FrameworkProblems.cs` e só escreve o documento quando a resposta saiu sem corpo e sem `Content-Type`, por isso um erro que o serviço já escreveu mantém o próprio código. O BFF repassa o status e o corpo do serviço exatamente como chegaram. A prova está em `FrameworkProblemsTests` e em `ProxyTests`.

Cada recurso tem o seu código de 404: `aggregate.not_found` (conta), `transfer.not_found`, `order.not_found`, `payment.not_found`, `invoice.not_found`, `fraud_flag.not_found`, `stock.not_found` e `projection.not_found`.

Para pedidos, um 404 em pagamento ou nota fiscal logo depois do `POST /orders` não é erro: é o serviço ainda não ter processado, ou nunca vir a processar (pedido cancelado por falta de estoque não gera pagamento nem nota). Trate como "ainda não" e consulte de novo até o pedido chegar a `Completed` ou `Cancelled`. Já o 404 de `/flags/{orderId}` é ambíguo, porque pode significar "sem alerta de fraude" ou "ainda não analisado", e o contrato não permite distinguir. Quando o servidor não tem chave admin configurada, `/admin/projections/{name}/rebuild` e `/admin/reconciliation` respondem 404 `route.not_found`, igual a um caminho que não existe, e isso é de propósito, para a rota não revelar que existe. A única exceção ao `problem+json` é o 400 que o Kestrel devolve antes de a aplicação rodar, quando a linha do pedido ou um header vem malformado (um `X-Correlation-Id` com caractere de controle, por exemplo): esse sai sem corpo, porque nenhum middleware chega a vê-lo.

### Consistência eventual
O sistema é assíncrono de verdade, por isso o front precisa distinguir dois tipos de resposta:

| Resposta | Significa | O que o front faz |
|---|---|---|
| `200` ou `201` | O comando foi aplicado e a resposta vem do event store | Mostra o resultado |
| `202` | Aceito, e o trabalho continua em segundo plano | Consulta o recurso até ficar em estado final |

- `POST /orders` e `POST /transfers` devolvem `202`, então consulte `GET /orders/{id}` ou `GET /transfers/{id}` a cada 1 a 2 segundos.
- Os estados finais de transferência são `Completed`, `Compensated` ou `NeedsAttention`, e os de pedido são `Completed` ou `Cancelled`.
- Depois de uma escrita no Accounts, leia por `GET /accounts/{id}/ledger`, que vem do event store e reflete a escrita na hora. `GET /accounts/{id}` e `/statement` vêm da projeção no Mongo e podem estar alguns milissegundos atrás.
- `Cancelled` e `Compensated` são resultados normais, não falhas do sistema, e a tela deve mostrá-los assim.

### Correlation id
Gere um id por ação do usuário e envie em `X-Correlation-Id`, e a resposta devolve o mesmo valor. Mostre esse id na tela de erro, porque com ele o suporte acha o caminho completo nos serviços.

### CORS
Todo serviço aceita, sem configuração, a origem `http://localhost:5173` (o servidor de desenvolvimento do Vite). Para outra origem, defina `FRONT_ORIGIN` no `.env` ou `Cors__Origins__0` no ambiente do serviço, sabendo que uma origem configurada substitui a padrão. O header `X-Correlation-Id` e o `Location` são expostos ao navegador.

## 4. Dados pessoais
`DELETE /customers/{customerId}/personal-data` no Orders apaga a chave do cliente, e daí em diante o e-mail aparece como `[erased]` em qualquer resposta. O front deve tratar esse valor como "dado removido" e não como erro.

## Extrato: o que o front precisa saber

- O `kind` de cada linha é um destes: `account-opened`, `deposit`, `withdrawal`, `card-purchase`, `transfer-out`. O contrato os declara como texto livre, então um tipo novo no backend chega ao front sem aviso, e nesse caso a tela mostra o nome cru do tipo.
- `merchant` só vem preenchido nas linhas `card-purchase` e é `null` nas demais. Extratos construídos antes desse campo existir só o ganham depois de reconstruir a projeção `accounts-read-model` (tela Oficina).
- O `amount` já vem com sinal (saque, compra no cartão e transferência saem negativos), então não aplique o sinal de novo.

## Transferência e pedido: o que o front precisa saber

- `history` da transferência é uma lista de textos. Cada item é `passo:estado` (`debit-source:done`, `credit-destination:failed`, `debit-source:compensated`) e o último é o marcador final sem dois pontos (`completed` ou `compensated`). Os passos são `debit-source`, `credit-destination` e `notify-participants`, e o contrato declara tudo como texto livre.
- O `failureReason` é texto do servidor, escrito em inglês e com ids dentro, por isso não o mostre direto: mapeie para uma frase sua.
- `reason` do pedido cancelado tem o formato `out_of_stock:<sku>` ou `payment_declined:<motivo>`.
- Cada serviço do checkout guarda a sua visão do pedido: `GET /payments/{orderId}`, `/invoices/{orderId}`, `/notifications/{orderId}` e `/flags/{orderId}`. Um `404` significa "ainda não reagiu" (ou, no antifraude, "sem alerta"), não erro, e um pedido cancelado nunca tem pagamento nem nota.
- `PUT /stock/{sku}` recebe `{ "available": n }`, não `quantity`, e sem estoque todo pedido novo é cancelado. Só a equipe (`operator` ou `admin`) repõe estoque: um cliente recebe 403, e o console mostra "Só a equipe de operação pode repor o estoque.".
