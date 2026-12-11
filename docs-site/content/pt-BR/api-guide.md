# Guia da API

Cada serviço publica o próprio contrato OpenAPI em `/openapi/v1.json`, e o `make openapi` o grava em `contracts/openapi/`. A [referência interativa](/api) mostra esses contratos com descrições em português e em inglês e exemplos executáveis. Esta página mostra o caminho completo por `curl` e pelo cliente TypeScript.

## Regras que valem para toda a API

- Autenticação por token Bearer, obtido em `POST /sessions` no serviço de identidade. O token de acesso dura 5 minutos por padrão.
- Toda escrita que move dinheiro exige o cabeçalho `Idempotency-Key`. Repetir a chamada com a mesma chave devolve o primeiro resultado, com o cabeçalho `Idempotency-Replayed: true`.
- Erros são documentos de problema (RFC 9457). O campo `title` traz o código estável, por exemplo `account.insufficient_funds`. Decida o tratamento por ele, nunca pelo texto.
- Em `429` e `503`, espere o tempo do cabeçalho `Retry-After`.
- Os endpoints de conta aceitam valores numéricos na moeda da conta. Os exemplos abaixo usam BRL.

## Pelo terminal, com curl

Com a pilha local de pé (`make up-services`, `make up-transfers`, `make up-ledger`), as portas são as de `.env.example`. As variáveis abaixo apontam para elas.

```bash test
IDENTITY=${IDENTITY:-http://localhost:5088}
ACCOUNTS=${ACCOUNTS:-http://localhost:5080}
TRANSFERS=${TRANSFERS:-http://localhost:5087}
MAILPIT=${MAILPIT:-http://localhost:8025}
EMAIL="ana-$RANDOM$RANDOM@example.com"
PASSWORD="correct horse battery staple"
curl -fsS -X POST "$IDENTITY/customers" -H 'Content-Type: application/json' \
  -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}"
```

O cadastro responde `202` igual para um e-mail novo e para um já existente, de propósito. No ambiente local o e-mail de confirmação cai no Mailpit.

```bash test
for i in $(seq 1 30); do
  MSG=$(curl -fsS "$MAILPIT/api/v1/search?query=to:$EMAIL" | jq -r '.messages[0].ID // empty')
  [ -n "$MSG" ] && break
  sleep 1
done
TOKEN=$(curl -fsS "$MAILPIT/api/v1/message/$MSG" | jq -r .Text | grep -oE 'token=[A-Za-z0-9_-]{43}' | cut -d= -f2)
curl -fsS -X POST "$IDENTITY/customers/confirm" -H 'Content-Type: application/json' -d "{\"token\":\"$TOKEN\"}"
```

Agora o login devolve o token de acesso e o refresh token.

```bash test
SESSION=$(curl -fsS -X POST "$IDENTITY/sessions" -H 'Content-Type: application/json' \
  -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}")
ACCESS=$(echo "$SESSION" | jq -r .accessToken)
REFRESH=$(echo "$SESSION" | jq -r .refreshToken)
CUSTOMER=$(echo "$SESSION" | jq -r .customerId)
curl -fsS -X POST "$IDENTITY/sessions/refresh" -H 'Content-Type: application/json' -d "{\"refreshToken\":\"$REFRESH\"}" | jq -r .tokenType
```

Cada troca em `/sessions/refresh` gasta o refresh token usado e devolve um par novo. Apresentar um token já gasto revoga a família inteira.

Abra duas contas, deposite e transfira. A transferência é uma saga: a resposta `202` diz que ela começou, e o estado final se lê em `GET /transfers/{id}` ou pelo stream.

```bash test
open_account() {
  curl -fsS -X POST "$ACCOUNTS/accounts" -H "Authorization: Bearer $ACCESS" \
    -H "Idempotency-Key: $(uuidgen)" -H 'Content-Type: application/json' \
    -d "{\"holderId\":\"$CUSTOMER\",\"currency\":\"BRL\"}" | jq -r .accountId
}
FROM=$(open_account)
TO=$(open_account)
curl -fsS -X POST "$ACCOUNTS/accounts/$FROM/deposits" -H "Authorization: Bearer $ACCESS" \
  -H "Idempotency-Key: $(uuidgen)" -H 'Content-Type: application/json' -d '{"amount":1000}' | jq -r .balance
curl -fsS -X POST "$TRANSFERS/transfers" -H "Authorization: Bearer $ACCESS" \
  -H "Idempotency-Key: $(uuidgen)" -H 'Content-Type: application/json' \
  -d "{\"fromAccountId\":\"$FROM\",\"toAccountId\":\"$TO\",\"amount\":250}" | jq -r .status
```

## Pelo cliente TypeScript

O cliente em `clients/typescript` é gerado dos mesmos contratos, então os tipos acompanham a API. Ele usa a conta criada acima, passada por variáveis de ambiente.

```ts test
import { createLabClient, newIdempotencyKey } from "@lab/api-client";

const session: { token?: string } = {};
const lab = createLabClient({}, { token: () => session.token });

const login = await lab.identity.POST("/sessions", { body: { email: process.env.EMAIL!, password: process.env.PASSWORD! } });
session.token = login.data!.accessToken;

const opened = await lab.accounts.POST("/accounts", {
  params: { header: { "Idempotency-Key": newIdempotencyKey() } },
  body: { holderId: login.data!.customerId, currency: "BRL" },
});
const ledger = await lab.accounts.GET("/accounts/{id}/ledger", {
  params: { path: { id: opened.data!.accountId }, header: {} },
});
console.log(ledger.data!.balance);
```

## Testar sem escrever código

Na [referência interativa](/api), escolha um serviço, abra uma operação e use o botão de teste. Na demo pública as chamadas passam pelo BFF e usam a sessão do navegador. Para chamar um serviço local, cole o token de acesso do login no campo de autenticação.
