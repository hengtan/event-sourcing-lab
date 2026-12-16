#!/usr/bin/env bash
set -euo pipefail

ACCOUNTS="${ACCOUNTS_URL:-http://localhost:5080}"
IDENTITY="${IDENTITY_URL:-http://localhost:5088}"
PASSWORD="${DEMO_PASSWORD:-demo-password-123}"

. "$(dirname "$0")/lib/mailbox.sh"
. "$(dirname "$0")/lib/demo-customers.sh"

json() { python3 -c "import sys,json;d=json.load(sys.stdin);print(d$1)"; }
key() { python3 -c "import sys,uuid;print(uuid.uuid5(uuid.NAMESPACE_URL, 'lab-demo-seed/' + sys.argv[1]))" "$1"; }

post() {
  local url="$1" token="$2" key="$3" body="$4"
  curl -sf -X POST "$url" -H "Authorization: Bearer $token" -H "Idempotency-Key: $key" -H "Content-Type: application/json" -d "$body"
}

sign_in() {
  local reply status=""
  for _ in 1 2 3 4 5 6 7 8; do
    reply=$(curl -s -w '\n%{http_code}' -X POST "$IDENTITY/sessions" -H "Content-Type: application/json" \
      -d "{\"email\":\"$1\",\"password\":\"$PASSWORD\"}" || true)
    status="${reply##*$'\n'}"
    [ "$status" = 429 ] || break
    rate_limited_wait
  done
  if [ "$status" = 200 ]; then echo "${reply%$'\n'*}"; fi
}

account_in() {
  curl -sf "$ACCOUNTS/accounts" -H "Authorization: Bearer $1" |
    python3 -c "import sys,json;print(next((a['accountId'] for a in json.load(sys.stdin)['accounts'] if a['currency']==sys.argv[1]),''))" "$2"
}

seed_customer() {
  local email="$1" tenant="$2" currency="$3"
  local login token holder account
  login=$(sign_in "$email")
  if [ -z "$login" ]; then
    curl -sf -o /dev/null -X POST "$IDENTITY/customers" -H "Content-Type: application/json" -d "{\"email\":\"$email\",\"password\":\"$PASSWORD\",\"tenant\":\"$tenant\"}"
    if confirm_email "$IDENTITY" "$email"; then
      login=$(sign_in "$email")
    fi
    if [ -z "$login" ]; then
      echo "$email could not be confirmed and signed in, so nothing was written for it. If the demo banks were seeded before, DEMO_PASSWORD must be the password they were seeded with." >&2
      return 1
    fi
  fi
  token=$(echo "$login" | json "['accessToken']")
  holder=$(echo "$login" | json "['customerId']")
  account=$(account_in "$token" "$currency")
  if [ -n "$account" ]; then
    echo "  $tenant  $email  $account  already seeded, nothing written"
    return 0
  fi
  account=$(post "$ACCOUNTS/accounts" "$token" "$(key "$email/open")" "{\"holderId\":\"$holder\",\"currency\":\"$currency\"}" | json "['accountId']")
  post "$ACCOUNTS/accounts/$account/deposits" "$token" "$(key "$email/1")" '{"amount":4200}' >/dev/null
  post "$ACCOUNTS/accounts/$account/card-purchases" "$token" "$(key "$email/2")" '{"amount":86.4,"merchant":"Corner Coffee"}' >/dev/null
  post "$ACCOUNTS/accounts/$account/card-purchases" "$token" "$(key "$email/3")" '{"amount":312.9,"merchant":"City Market"}' >/dev/null
  post "$ACCOUNTS/accounts/$account/withdrawals" "$token" "$(key "$email/4")" '{"amount":200}' >/dev/null
  post "$ACCOUNTS/accounts/$account/deposits" "$token" "$(key "$email/5")" '{"amount":950.5}' >/dev/null
  echo "  $tenant  $email  $account  seeded"
}

echo "Seeding the demo banks (password: $PASSWORD)"
for customer in "${DEMO_CUSTOMERS[@]}"; do
  seed_customer $customer
done
echo "Done. Sign in at http://localhost:5173 with any of the e-mails above."
