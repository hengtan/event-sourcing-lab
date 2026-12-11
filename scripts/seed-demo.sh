#!/usr/bin/env bash
set -euo pipefail

ACCOUNTS="${ACCOUNTS_URL:-http://localhost:5080}"
IDENTITY="${IDENTITY_URL:-http://localhost:5088}"
PASSWORD="${DEMO_PASSWORD:-demo-password-123}"

. "$(dirname "$0")/lib/mailbox.sh"

json() { python3 -c "import sys,json;d=json.load(sys.stdin);print(d$1)"; }
key() { python3 -c "import uuid;print(uuid.uuid4())"; }

post() {
  local url="$1" token="$2" body="$3"
  curl -sf -X POST "$url" -H "Authorization: Bearer $token" -H "Idempotency-Key: $(key)" -H "Content-Type: application/json" -d "$body"
}

seed_customer() {
  local email="$1" tenant="$2" currency="$3"
  local login token holder account
  login=$(curl -sf -X POST "$IDENTITY/sessions" -H "Content-Type: application/json" -d "{\"email\":\"$email\",\"password\":\"$PASSWORD\"}" || true)
  if [ -z "$login" ]; then
    curl -sf -o /dev/null -X POST "$IDENTITY/customers" -H "Content-Type: application/json" -d "{\"email\":\"$email\",\"password\":\"$PASSWORD\",\"tenant\":\"$tenant\"}"
    confirm_email "$IDENTITY" "$email"
    login=$(curl -sf -X POST "$IDENTITY/sessions" -H "Content-Type: application/json" -d "{\"email\":\"$email\",\"password\":\"$PASSWORD\"}")
  fi
  token=$(echo "$login" | json "['accessToken']")
  holder=$(echo "$login" | json "['customerId']")
  account=$(post "$ACCOUNTS/accounts" "$token" "{\"holderId\":\"$holder\",\"currency\":\"$currency\"}" | json "['accountId']")
  post "$ACCOUNTS/accounts/$account/deposits" "$token" '{"amount":4200}' >/dev/null
  post "$ACCOUNTS/accounts/$account/card-purchases" "$token" '{"amount":86.4,"merchant":"Corner Coffee"}' >/dev/null
  post "$ACCOUNTS/accounts/$account/card-purchases" "$token" '{"amount":312.9,"merchant":"City Market"}' >/dev/null
  post "$ACCOUNTS/accounts/$account/withdrawals" "$token" '{"amount":200}' >/dev/null
  post "$ACCOUNTS/accounts/$account/deposits" "$token" '{"amount":950.5}' >/dev/null
  echo "  $tenant  $email  $account"
}

echo "Seeding the demo banks (password: $PASSWORD)"
seed_customer "ana@uk.demo.test" uk GBP
seed_customer "bruno@us.demo.test" us USD
seed_customer "carla@br.demo.test" br BRL
echo "Done. Sign in at http://localhost:5173 with any of the e-mails above."
