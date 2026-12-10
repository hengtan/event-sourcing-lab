#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."

LEDGER="${LEDGER_URL:-http://localhost:5089}"
AGENTS="${AGENTS_URL:-http://localhost:5092}"
TENANT="${DEMO_TENANT:-uk}"
CCY="${DEMO_CURRENCY:-GBP}"

if [ -z "${AUTH_SIGNING_KEY:-}" ] && [ -f .env ]; then
  AUTH_SIGNING_KEY="$(grep -E '^AUTH_SIGNING_KEY=' .env | head -1 | cut -d= -f2-)"
fi
: "${AUTH_SIGNING_KEY:?AUTH_SIGNING_KEY is not set (copy .env.example to .env and run make key)}"
export AUTH_SIGNING_KEY

uuid() { python3 -c 'import uuid;print(uuid.uuid4())'; }
pick() { python3 -c "import sys,json;d=json.load(sys.stdin);print(d$1)"; }
step() { printf '\n\033[1m%s\033[0m\n' "$1"; }
show() { printf '  %-30s %s\n' "$1" "$2"; }

mint() {
  python3 - "$@" <<'PY'
import base64, hashlib, hmac, json, os, sys, time, uuid
sub, role, tenant, minutes = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4])
b = lambda x: base64.urlsafe_b64encode(x).rstrip(b"=")
now = int(time.time())
head = b(json.dumps({"alg": "HS256", "typ": "JWT"}, separators=(",", ":")).encode())
claims = {"sub": sub, "role": role, "jti": uuid.uuid4().hex, "iss": "lab-identity", "aud": "lab", "iat": now, "nbf": now, "exp": now + minutes * 60}
if tenant:
    claims["tenant"] = tenant
body = b(json.dumps(claims, separators=(",", ":")).encode())
sig = b(hmac.new(os.environ["AUTH_SIGNING_KEY"].encode(), head + b"." + body, hashlib.sha256).digest())
print((head + b"." + body + b"." + sig).decode())
PY
}

call() {
  local method="$1" url="$2" token="$3" body="${4:-}"
  local args=(-sS -X "$method" "$url" -H "Authorization: Bearer $token" -H "Content-Type: application/json")
  if [ "$method" = POST ]; then args+=(-H "Idempotency-Key: $(uuid)"); fi
  if [ -n "$body" ]; then args+=(-d "$body"); fi
  curl "${args[@]}"
}

CUSTOMER="$(uuid)"
CUST_TOKEN="$(mint "$CUSTOMER" customer "$TENANT" 30)"
STAFF_TOKEN="$(mint "demo-operator" operator "$TENANT" 30)"
MERCHANT="Corner Coffee"

step "1. Fund the wallet from an external bank (GBP 1,000.00)"
FUND="$(call POST "$LEDGER/wallets/fund" "$STAFF_TOKEN" "{\"customerId\":\"$CUSTOMER\",\"currency\":\"$CCY\",\"amountMinor\":100000}")"
show "wallet balance (minor)" "$(echo "$FUND" | pick "['balanceMinor']")"

step "2. Term deposit: principal locked, merchant reward paid upfront"
DEP="$(call POST "$LEDGER/deposits" "$CUST_TOKEN" "{\"customerId\":\"$CUSTOMER\",\"currency\":\"$CCY\",\"principalMinor\":60000,\"termDays\":90,\"rewardBasisPoints\":250,\"merchant\":\"$MERCHANT\"}")"
DEP_ID="$(echo "$DEP" | pick "['depositId']")"
show "deposit status" "$(echo "$DEP" | pick "['status']")"
show "principal / reward (minor)" "$(echo "$DEP" | pick "['principalMinor']") / $(echo "$DEP" | pick "['rewardMinor']")"
show "deposit id" "$DEP_ID"

step "3. Card payment: authorize, capture, settle"
CARD="$(call POST "$LEDGER/card-payments" "$CUST_TOKEN" "{\"customerId\":\"$CUSTOMER\",\"currency\":\"$CCY\",\"amountMinor\":4500,\"merchant\":\"$MERCHANT\"}")"
CARD_ID="$(echo "$CARD" | pick "['paymentId']")"
show "after authorize" "$(echo "$CARD" | pick "['status']")"
show "after capture" "$(call POST "$LEDGER/card-payments/$CARD_ID/capture" "$STAFF_TOKEN" '{"amountMinor":4500}' | pick "['status']")"
show "after settle" "$(call POST "$LEDGER/card-payments/$CARD_ID/settle" "$STAFF_TOKEN" | pick "['status']")"

step "4. Reconcile against the bank statement"
RECON="$(call POST "$LEDGER/ops/reconciliations" "$STAFF_TOKEN" "{\"currency\":\"$CCY\"}")"
echo "$RECON" | python3 -c "import sys,json;d=json.load(sys.stdin);[print('  %-30s %s' % (k, d[k])) for k in d if not isinstance(d[k], (list, dict))]"

step "5. The books balance (trial balance)"
call GET "$LEDGER/ledger/trial-balance" "$STAFF_TOKEN" | python3 -c "import sys,json;d=json.load(sys.stdin);[print('  %-30s %s' % (k, d[k])) for k in d if not isinstance(d[k], (list, dict))]"

step "6. An agent reads the wallet over MCP with a read-only scope"
AGENT="$(call POST "$AGENTS/agent-tokens" "$STAFF_TOKEN" "{\"agentId\":\"demo-agent\",\"tenant\":\"$TENANT\",\"scopes\":[\"ledger:balance:read\"],\"ttlMinutes\":10}" | pick "['token']")"
rpc() { curl -sS -X POST "$AGENTS/mcp" -H "Authorization: Bearer $AGENT" -H "Content-Type: application/json" -d "$1"; }
tool_payload() {
  python3 -c "import sys,json;print(json.dumps({'jsonrpc':'2.0','id':1,'method':'tools/call','params':{'name':sys.argv[1],'arguments':{'customerId':sys.argv[2],'currency':sys.argv[3]}}}))" "$1" "$CUSTOMER" "$CCY"
}
summary() {
  python3 -c "
import sys, json
d = json.load(sys.stdin)
if 'error' in d:
    print('refused: ' + d['error']['message'])
else:
    r = d['result']
    text = r['content'][0]['text']
    if r.get('isError'):
        print('refused: ' + text[:90])
    else:
        body = json.loads(text)
        print('balanceMinor=%s heldMinor=%s depositedMinor=%s' % (body['balanceMinor'], body['heldMinor'], body['depositedMinor']))
"
}
show "tools offered" "$(rpc '{"jsonrpc":"2.0","id":1,"method":"tools/list"}' | python3 -c "import sys,json;print([t['name'] for t in json.load(sys.stdin)['result']['tools']])")"
show "get_wallet_balance" "$(rpc "$(tool_payload get_wallet_balance)" | summary)"
show "get_wallet_statement" "$(rpc "$(tool_payload get_wallet_statement)" | summary)"
show "audit chain intact" "$(call GET "$AGENTS/agent-audit" "$STAFF_TOKEN" | pick "['chainIntact']")"

printf '\nDone. Tenant %s, customer %s.\n' "$TENANT" "$CUSTOMER"
