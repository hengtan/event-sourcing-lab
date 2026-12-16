#!/usr/bin/env bash
set -euo pipefail

ACCOUNTS=http://localhost:5080
ORDERS=http://localhost:5081
INVENTORY=http://localhost:5082
NOTIFICATIONS=http://localhost:5085
TRANSFERS=http://localhost:5087
IDENTITY=http://localhost:5088
PSQL="docker exec event-sourcing-lab-postgres-1 psql -U lab -tA"
JSON="content-type: application/json"
. "$(dirname "$0")/lib/mailbox.sh"

if [ -z "${AUTH_SIGNING_KEY:-}" ] && [ -f .env ]; then
  AUTH_SIGNING_KEY="$(grep -E '^AUTH_SIGNING_KEY=' .env | head -1 | cut -d= -f2-)"
fi
: "${AUTH_SIGNING_KEY:?AUTH_SIGNING_KEY is not set (copy .env.example to .env and run make key)}"
export AUTH_SIGNING_KEY

uuid() { python3 -c 'import uuid; print(uuid.uuid4())'; }
staff_token() {
  python3 - <<'PY'
import base64, hashlib, hmac, json, os, time, uuid
b = lambda x: base64.urlsafe_b64encode(x).rstrip(b"=")
now = int(time.time())
head = b(json.dumps({"alg": "HS256", "typ": "JWT"}, separators=(",", ":")).encode())
claims = {"sub": "demo-stock-keeper", "role": "operator", "tenant": "default", "jti": uuid.uuid4().hex, "iss": "lab-identity", "aud": "lab", "iat": now, "nbf": now, "exp": now + 300}
body = b(json.dumps(claims, separators=(",", ":")).encode())
sig = b(hmac.new(os.environ["AUTH_SIGNING_KEY"].encode(), head + b"." + body, hashlib.sha256).digest())
print((head + b"." + body + b"." + sig).decode())
PY
}
field() { python3 -c "import sys,json; d=json.load(sys.stdin); print(d$1)"; }
step() { printf '\n\033[1m%s\033[0m\n' "$1"; }
show() { printf '  %-34s %s\n' "$1" "$2"; }

wait_for() {
  local url="$1" expr="$2" want="$3"
  for _ in $(seq 1 40); do
    [ "$(curl -fsS -H "$AUTH" "$url" | field "$expr")" = "$want" ] && return 0
    sleep 1
  done
  echo "timeout waiting for $url to reach $want" >&2
  return 1
}

step "0. Identidade: cadastro, login e token (todo o resto exige o token)"
EMAIL="demo-$(uuid | cut -c1-8)@example.com"
PASSWORD="demo $(uuid)"
curl -fsS -o /dev/null -X POST $IDENTITY/customers -H "$JSON" -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}"
confirm_email "$IDENTITY" "$EMAIL"
SESSION=$(curl -fsS -X POST $IDENTITY/sessions -H "$JSON" -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}")
CUSTOMER=$(echo "$SESSION" | field "['customerId']")
TOKEN=$(echo "$SESSION" | field "['accessToken']")
AUTH="authorization: Bearer $TOKEN"
show "sem token:" "HTTP $(curl -s -o /dev/null -w '%{http_code}' $ACCOUNTS/accounts/$(uuid)/ledger)"
show "com token (conta inexistente):" "HTTP $(curl -s -o /dev/null -w '%{http_code}' -H "$AUTH" $ACCOUNTS/accounts/$(uuid)/ledger)"

step "1. Event sourcing: a conta e a soma dos eventos"
ACC=$(curl -fsS -H "$AUTH" -X POST $ACCOUNTS/accounts -H "$JSON" -H "Idempotency-Key: $(uuid)" \
  -d "{\"holderId\":\"$CUSTOMER\",\"currency\":\"BRL\"}" | field "['accountId']")
KEY=$(uuid)
curl -fsS -H "$AUTH" -o /dev/null -X POST $ACCOUNTS/accounts/$ACC/deposits -H "$JSON" -H "Idempotency-Key: $(uuid)" -d '{"amount":1000}'
curl -fsS -H "$AUTH" -o /dev/null -X POST $ACCOUNTS/accounts/$ACC/withdrawals -H "$JSON" -H "Idempotency-Key: $KEY" -d '{"amount":150}'
show "saldo depois de 1000 - 150:" "$(curl -fsS -H "$AUTH" $ACCOUNTS/accounts/$ACC/ledger | field "['balance']")"
curl -fsS -H "$AUTH" -o /dev/null -X POST $ACCOUNTS/accounts/$ACC/withdrawals -H "$JSON" -H "Idempotency-Key: $KEY" -d '{"amount":150}'
show "mesma Idempotency-Key de novo:" "$(curl -fsS -H "$AUTH" $ACCOUNTS/accounts/$ACC/ledger | field "['balance']") (nao debitou duas vezes)"
show "extrato (linhas):" "$(curl -fsS -H "$AUTH" $ACCOUNTS/accounts/$ACC/statement | field "['lines'].__len__()")"

step "2. Saga orquestrada: transferencia com compensacao"
SRC=$ACC
DST=$(curl -fsS -H "$AUTH" -X POST $ACCOUNTS/accounts -H "$JSON" -H "Idempotency-Key: $(uuid)" \
  -d "{\"holderId\":\"$CUSTOMER\",\"currency\":\"BRL\"}" | field "['accountId']")
T1=$(curl -fsS -H "$AUTH" -X POST $TRANSFERS/transfers -H "$JSON" -H "Idempotency-Key: $(uuid)" -H "X-Correlation-Id: demo-transfer" \
  -d "{\"fromAccountId\":\"$SRC\",\"toAccountId\":\"$DST\",\"amount\":200}" | field "['transferId']")
wait_for $TRANSFERS/transfers/$T1 "['status']" Completed
show "transferencia 200 para conta nova:" "Completed"
show "origem / destino:" "$(curl -fsS -H "$AUTH" $ACCOUNTS/accounts/$SRC/ledger | field "['balance']") / $(curl -fsS -H "$AUTH" $ACCOUNTS/accounts/$DST/ledger | field "['balance']")"
T2=$(curl -fsS -H "$AUTH" -X POST $TRANSFERS/transfers -H "$JSON" -H "Idempotency-Key: $(uuid)" \
  -d "{\"fromAccountId\":\"$SRC\",\"toAccountId\":\"$(uuid)\",\"amount\":100}" | field "['transferId']")
wait_for $TRANSFERS/transfers/$T2 "['status']" Compensated
show "destino que nao existe:" "Compensated"
show "origem depois do estorno:" "$(curl -fsS -H "$AUTH" $ACCOUNTS/accounts/$SRC/ledger | field "['balance']") (o debito foi devolvido)"
show "historico da saga:" "$(curl -fsS -H "$AUTH" $TRANSFERS/transfers/$T2 | field "['history']")"
show "correlation id gravado na saga:" "$($PSQL -d transfers -c "select correlation_id from sagas where id='$T1'")"

step "3. Coreografia: checkout entre 6 servicos, so por eventos"
show "estoque com token de cliente:" "HTTP $(curl -s -o /dev/null -w '%{http_code}' -H "$AUTH" -X PUT $INVENTORY/stock/demo-sku -H "$JSON" -d '{"available":1}') (so a equipe repoe estoque)"
curl -fsS -o /dev/null -H "authorization: Bearer $(staff_token)" -X PUT $INVENTORY/stock/demo-sku -H "$JSON" -d '{"available":1}'
place() {
  local id; id=$(uuid)
  curl -fsS -H "$AUTH" -o /dev/null -X POST $ORDERS/orders -H "$JSON" -H "Idempotency-Key: $id" -H "X-Correlation-Id: ${2:-}" \
    -d "{\"customerId\":\"$CUSTOMER\",\"customerEmail\":\"ana@example.com\",\"lines\":[{\"sku\":\"demo-sku\",\"quantity\":1,\"unitPrice\":50}]}"
  echo "$id"
}
O1=$(place x demo-checkout)
wait_for $ORDERS/orders/$O1 "['status']" Completed
show "1o pedido (tinha estoque):" "Completed"
O2=$(place x demo-checkout-2)
wait_for $ORDERS/orders/$O2 "['status']" Cancelled
show "2o pedido (sem estoque):" "Cancelled, motivo $(curl -fsS -H "$AUTH" $ORDERS/orders/$O2 | field "['reason']")"
for db in orders inventory payments invoices; do
  show "correlation id no outbox de $db:" "$($PSQL -d $db -c "select string_agg(distinct correlation_id, ',') from outbox where correlation_id like 'demo-checkout'")"
done

step "4. Crypto-shredding: apagar o cliente apaga o e-mail em todo lugar"
sleep 2
show "e-mail na API:" "$(curl -fsS -H "$AUTH" $NOTIFICATIONS/notifications/$O1 | field "[0]['recipient']")"
show "e-mail na tabela de pedidos:" "$($PSQL -d orders -c "select substr(customer_email,1,20) || '...' from orders where id='$O1'")"
curl -fsS -H "$AUTH" -o /dev/null -X DELETE $ORDERS/customers/$CUSTOMER/personal-data
show "depois de DELETE personal-data:" "$(curl -fsS -H "$AUTH" $NOTIFICATIONS/notifications/$O1 | field "[0]['recipient']")"
show "o pedido continua:" "$(curl -fsS -H "$AUTH" $ORDERS/orders/$O1 | field "['status']")"

printf '\nFim do demo.\n'
