#!/usr/bin/env bash
set -euo pipefail

ACCOUNTS=http://localhost:5080
ORDERS=http://localhost:5081
INVENTORY=http://localhost:5082
NOTIFICATIONS=http://localhost:5085
TRANSFERS=http://localhost:5087
PSQL="docker exec event-sourcing-lab-postgres-1 psql -U lab -tA"
JSON="content-type: application/json"

uuid() { python3 -c 'import uuid; print(uuid.uuid4())'; }
field() { python3 -c "import sys,json; d=json.load(sys.stdin); print(d$1)"; }
step() { printf '\n\033[1m%s\033[0m\n' "$1"; }
show() { printf '  %-34s %s\n' "$1" "$2"; }

wait_for() {
  local url="$1" expr="$2" want="$3"
  for _ in $(seq 1 40); do
    [ "$(curl -fsS "$url" | field "$expr")" = "$want" ] && return 0
    sleep 1
  done
  echo "timeout waiting for $url to reach $want" >&2
  return 1
}

step "1. Event sourcing: a conta e a soma dos eventos"
ACC=$(curl -fsS -X POST $ACCOUNTS/accounts -H "$JSON" -H "Idempotency-Key: $(uuid)" \
  -d "{\"holderId\":\"$(uuid)\",\"currency\":\"BRL\"}" | field "['accountId']")
KEY=$(uuid)
curl -fsS -o /dev/null -X POST $ACCOUNTS/accounts/$ACC/deposits -H "$JSON" -H "Idempotency-Key: $(uuid)" -d '{"amount":1000}'
curl -fsS -o /dev/null -X POST $ACCOUNTS/accounts/$ACC/withdrawals -H "$JSON" -H "Idempotency-Key: $KEY" -d '{"amount":150}'
show "saldo depois de 1000 - 150:" "$(curl -fsS $ACCOUNTS/accounts/$ACC/ledger | field "['balance']")"
curl -fsS -o /dev/null -X POST $ACCOUNTS/accounts/$ACC/withdrawals -H "$JSON" -H "Idempotency-Key: $KEY" -d '{"amount":150}'
show "mesma Idempotency-Key de novo:" "$(curl -fsS $ACCOUNTS/accounts/$ACC/ledger | field "['balance']") (nao debitou duas vezes)"
show "extrato (linhas):" "$(curl -fsS $ACCOUNTS/accounts/$ACC/statement | field "['lines'].__len__()")"

step "2. Saga orquestrada: transferencia com compensacao"
SRC=$ACC
DST=$(curl -fsS -X POST $ACCOUNTS/accounts -H "$JSON" -H "Idempotency-Key: $(uuid)" \
  -d "{\"holderId\":\"$(uuid)\",\"currency\":\"BRL\"}" | field "['accountId']")
T1=$(uuid)
curl -fsS -o /dev/null -X POST $TRANSFERS/transfers -H "$JSON" -H "Idempotency-Key: $T1" -H "X-Correlation-Id: demo-transfer" \
  -d "{\"fromAccountId\":\"$SRC\",\"toAccountId\":\"$DST\",\"amount\":200}"
wait_for $TRANSFERS/transfers/$T1 "['status']" Completed
show "transferencia 200 para conta nova:" "Completed"
show "origem / destino:" "$(curl -fsS $ACCOUNTS/accounts/$SRC/ledger | field "['balance']") / $(curl -fsS $ACCOUNTS/accounts/$DST/ledger | field "['balance']")"
T2=$(uuid)
curl -fsS -o /dev/null -X POST $TRANSFERS/transfers -H "$JSON" -H "Idempotency-Key: $T2" \
  -d "{\"fromAccountId\":\"$SRC\",\"toAccountId\":\"$(uuid)\",\"amount\":100}"
wait_for $TRANSFERS/transfers/$T2 "['status']" Compensated
show "destino que nao existe:" "Compensated"
show "origem depois do estorno:" "$(curl -fsS $ACCOUNTS/accounts/$SRC/ledger | field "['balance']") (o debito foi devolvido)"
show "historico da saga:" "$(curl -fsS $TRANSFERS/transfers/$T2 | field "['history']")"
show "correlation id gravado na saga:" "$($PSQL -d transfers -c "select correlation_id from sagas where id='$T1'")"

step "3. Coreografia: checkout entre 6 servicos, so por eventos"
curl -fsS -o /dev/null -X PUT $INVENTORY/stock/demo-sku -H "$JSON" -d '{"available":1}'
CUSTOMER=$(uuid)
place() {
  local id; id=$(uuid)
  curl -fsS -o /dev/null -X POST $ORDERS/orders -H "$JSON" -H "Idempotency-Key: $id" -H "X-Correlation-Id: ${2:-}" \
    -d "{\"customerId\":\"$CUSTOMER\",\"customerEmail\":\"ana@example.com\",\"lines\":[{\"sku\":\"demo-sku\",\"quantity\":1,\"unitPrice\":50}]}"
  echo "$id"
}
O1=$(place x demo-checkout)
wait_for $ORDERS/orders/$O1 "['status']" Completed
show "1o pedido (tinha estoque):" "Completed"
O2=$(place x demo-checkout-2)
wait_for $ORDERS/orders/$O2 "['status']" Cancelled
show "2o pedido (sem estoque):" "Cancelled, motivo $(curl -fsS $ORDERS/orders/$O2 | field "['reason']")"
for db in orders inventory payments invoices; do
  show "correlation id no outbox de $db:" "$($PSQL -d $db -c "select string_agg(distinct correlation_id, ',') from outbox where correlation_id like 'demo-checkout'")"
done

step "4. Crypto-shredding: apagar o cliente apaga o e-mail em todo lugar"
sleep 2
show "e-mail na API:" "$(curl -fsS $NOTIFICATIONS/notifications/$O1 | field "[0]['recipient']")"
show "e-mail na tabela de pedidos:" "$($PSQL -d orders -c "select substr(customer_email,1,20) || '...' from orders where id='$O1'")"
curl -fsS -o /dev/null -X DELETE $ORDERS/customers/$CUSTOMER/personal-data
show "depois de DELETE personal-data:" "$(curl -fsS $NOTIFICATIONS/notifications/$O1 | field "[0]['recipient']")"
show "o pedido continua:" "$(curl -fsS $ORDERS/orders/$O1 | field "['status']")"

printf '\nFim do demo.\n'
