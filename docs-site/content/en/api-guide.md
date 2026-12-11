# API guide

Each service publishes its own OpenAPI contract at `/openapi/v1.json`, and `make openapi` saves it under `contracts/openapi/`. The [interactive reference](/api) shows those contracts with descriptions in English and Portuguese and executable examples. This page shows the full path with `curl` and with the TypeScript client.

## Rules that apply to the whole API

- Bearer token authentication, obtained from `POST /sessions` on the identity service. The access token lasts 5 minutes by default.
- Every write that moves money requires the `Idempotency-Key` header. Repeating the call with the same key returns the first result, with the `Idempotency-Replayed: true` header.
- Errors are problem documents (RFC 9457). The `title` field carries the stable code, for example `account.insufficient_funds`. Branch on it, never on the text.
- On `429` and `503`, wait the time in the `Retry-After` header.
- The account endpoints take numeric amounts in the account currency. The examples below use BRL.

## From the terminal, with curl

With the local stack up (`make up-services`, `make up-transfers`, `make up-ledger`), the ports are the ones in `.env.example`. The variables below point at them.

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

Registration answers `202` the same way for a new and for an existing e-mail, on purpose. In the local setup the confirmation e-mail lands in Mailpit.

```bash test
for i in $(seq 1 30); do
  MSG=$(curl -fsS "$MAILPIT/api/v1/search?query=to:$EMAIL" | jq -r '.messages[0].ID // empty')
  [ -n "$MSG" ] && break
  sleep 1
done
TOKEN=$(curl -fsS "$MAILPIT/api/v1/message/$MSG" | jq -r .Text | grep -oE 'token=[A-Za-z0-9_-]{43}' | cut -d= -f2)
curl -fsS -X POST "$IDENTITY/customers/confirm" -H 'Content-Type: application/json' -d "{\"token\":\"$TOKEN\"}"
```

Now login returns the access token and the refresh token.

```bash test
SESSION=$(curl -fsS -X POST "$IDENTITY/sessions" -H 'Content-Type: application/json' \
  -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}")
ACCESS=$(echo "$SESSION" | jq -r .accessToken)
REFRESH=$(echo "$SESSION" | jq -r .refreshToken)
CUSTOMER=$(echo "$SESSION" | jq -r .customerId)
curl -fsS -X POST "$IDENTITY/sessions/refresh" -H 'Content-Type: application/json' -d "{\"refreshToken\":\"$REFRESH\"}" | jq -r .tokenType
```

Each exchange at `/sessions/refresh` spends the refresh token you used and returns a new pair. Presenting a spent token revokes the whole family.

Open two accounts, deposit and transfer. The transfer is a saga: the `202` answer says it started, and the final state is read from `GET /transfers/{id}` or from the stream.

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

## From the TypeScript client

The client in `clients/typescript` is generated from the same contracts, so the types follow the API. It uses the account created above, passed through environment variables.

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

## Trying it without writing code

In the [interactive reference](/api), pick a service, open an operation and use the test button. On the public demo the calls go through the BFF and use the browser session. To call a local service, paste the access token from the login into the authentication field.
