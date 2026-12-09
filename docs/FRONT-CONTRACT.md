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

## 2. Gerar o client

Qualquer gerador de OpenAPI 3 serve. Com TypeScript:

```bash
npx openapi-typescript contracts/openapi/accounts.json -o src/api/accounts.d.ts
```

Esse comando não foi executado durante a construção do lab. O que foi conferido é que os documentos têm schemas de resposta e os headers corretos.

## 3. Regras que o front precisa respeitar

### Idempotency-Key
- Gere **um UUID por intenção do usuário**, quando ele clica em "Transferir", não a cada tentativa de rede.
- Reenvie a **mesma** chave em qualquer retry. O servidor devolve o primeiro resultado e não repete o efeito.
- Mesma chave com corpo diferente devolve `422` com `title: idempotency.key_reuse`: a chave é amarrada ao conteúdo.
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
Os serviços só aceitam origens configuradas. Em desenvolvimento, defina `Cors__Origins__0=http://localhost:5173` no ambiente de cada serviço. O header `X-Correlation-Id` e o `Location` são expostos ao navegador.

## 4. Dados pessoais
`DELETE /customers/{customerId}/personal-data` no Orders apaga a chave do cliente. Depois disso, o e-mail aparece como `[erased]` em qualquer resposta. O front deve tratar esse valor como "dado removido" e não como erro.
