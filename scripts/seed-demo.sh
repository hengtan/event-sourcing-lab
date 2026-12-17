#!/usr/bin/env bash
set -euo pipefail

ACCOUNTS="${ACCOUNTS_URL:-http://localhost:5080}"
IDENTITY="${IDENTITY_URL:-http://localhost:5088}"
PASSWORD="${DEMO_PASSWORD:-demo-password-123}"

. "$(dirname "$0")/lib/mailbox.sh"
. "$(dirname "$0")/lib/demo-customers.sh"

POSTINGS=(
  'deposits {"amount":4200}'
  'card-purchases {"amount":86.4,"merchant":"Corner Coffee"}'
  'card-purchases {"amount":312.9,"merchant":"City Market"}'
  'withdrawals {"amount":200}'
  'deposits {"amount":950.5}'
)

json() { python3 -c "import sys,json;d=json.load(sys.stdin);print(d$1)"; }
key() { python3 -c "import sys,uuid;print(uuid.uuid5(uuid.NAMESPACE_URL, 'lab-demo-seed/' + sys.argv[1]))" "$1"; }

call() {
  local what="$1"
  shift
  if ! curl -sSf "$@"; then
    echo "$what failed, so the seed stopped there. Running it again finishes what is missing." >&2
    return 1
  fi
}

post() {
  local what="$1" url="$2" token="$3" key="$4" body="$5"
  call "$what" -X POST "$url" -H "Authorization: Bearer $token" -H "Idempotency-Key: $key" -H "Content-Type: application/json" -d "$body"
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
  case "$status" in
    200) echo "${reply%$'\n'*}" ;;
    401) ;;
    429)
      echo "signing in as $1 was still rate limited after 8 tries, so nothing was registered or written for it. Wait a minute and run it again." >&2
      return 1 ;;
    *)
      echo "signing in as $1 at $IDENTITY/sessions returned $status, so nothing was registered or written for it" >&2
      return 1 ;;
  esac
}

account_in() {
  call "listing the accounts of $1" "$ACCOUNTS/accounts" -H "Authorization: Bearer $2" |
    python3 -c "import sys,json;print(next((a['accountId'] for a in json.load(sys.stdin)['accounts'] if a['currency']==sys.argv[1]),''))" "$3"
}

postings_written() {
  call "reading the ledger of $1" "$ACCOUNTS/accounts/$2/ledger" -H "Authorization: Bearer $3" | json "['version']"
}

seed_customer() {
  local email="$1" tenant="$2" currency="$3"
  local login token holder account written step kind body
  login=$(sign_in "$email")
  if [ -z "$login" ]; then
    call "registering $email" -o /dev/null -X POST "$IDENTITY/customers" -H "Content-Type: application/json" \
      -d "{\"email\":\"$email\",\"password\":\"$PASSWORD\",\"tenant\":\"$tenant\"}"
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
  account=$(account_in "$email" "$token" "$currency")
  if [ -z "$account" ]; then
    account=$(post "opening the $currency account of $email" "$ACCOUNTS/accounts" "$token" "$(key "$email/open")" \
      "{\"holderId\":\"$holder\",\"currency\":\"$currency\"}" | json "['accountId']")
  fi
  written=$(postings_written "$email" "$account" "$token")
  if [ "$written" -ge "${#POSTINGS[@]}" ]; then
    echo "  $tenant  $email  $account  already seeded, nothing written"
    return 0
  fi
  for step in $(seq $((written + 1)) "${#POSTINGS[@]}"); do
    kind="${POSTINGS[step - 1]%% *}"
    body="${POSTINGS[step - 1]#* }"
    post "posting entry $step of ${#POSTINGS[@]} ($kind) for $email" "$ACCOUNTS/accounts/$account/$kind" "$token" "$(key "$email/$step")" "$body" >/dev/null
  done
  if [ "$written" -eq 0 ]; then
    echo "  $tenant  $email  $account  seeded"
  else
    echo "  $tenant  $email  $account  seeded (entries $((written + 1)) to ${#POSTINGS[@]} were missing)"
  fi
}

echo "Seeding the demo banks (password: $PASSWORD)"
for customer in "${DEMO_CUSTOMERS[@]}"; do
  seed_customer $customer
done
echo "Done. Sign in at http://localhost:5173 with any of the e-mails above."
