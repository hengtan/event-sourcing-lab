#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
here=tests/contract
root=..

if [ -f "$root/.env" ]; then set -a; . "$root/.env"; set +a; fi

if [ ! -x "$here/.venv/bin/schemathesis" ]; then
  python3 -m venv "$here/.venv"
  "$here/.venv/bin/pip" install -q -r "$here/requirements.txt"
fi

tokens=$(node "$here/tokens.mjs")
customer=$(echo "$tokens" | jq -r .customer)
operator=$(echo "$tokens" | jq -r .operator)
admin=${ADMIN_API_KEY:-dev-admin-key}
examples=${CONTRACT_MAX_EXAMPLES:-25}
out=${CONTRACT_OUT:-/tmp/docs-contract}
seed=${CONTRACT_SEED:-20261211}
mkdir -p "$out"

services=${CONTRACT_SERVICES:-"identity accounts transfers ledger orders inventory payments invoices notifications antifraud bff"}
failed=0
for service in $services; do
  port=$(jq -r ".servicePorts.$service" content/manifest.json)
  token=$customer
  [ "$service" = "ledger" ] && token=$operator
  [ "$service" = "inventory" ] && token=$operator
  excludes=()
  case "$service" in
    accounts) excludes=(--exclude-operation-id streamAccount) ;;
    transfers) excludes=(--exclude-operation-id streamTransfer) ;;
  esac
  echo "== $service (port $port)"
  "$here/.venv/bin/schemathesis" run "$root/contracts/openapi/$service.json" \
      --url "http://localhost:$port" \
      -H "Authorization: Bearer $token" -H "X-Admin-Key: $admin" \
      --checks all --max-examples "$examples" --workers 1 --seed "$seed" --no-color \
      ${excludes[@]+"${excludes[@]}"} > "$out/$service.txt" 2>&1 || true
  grep -E "test cases|generated|failures in|passed in" "$out/$service.txt" | tail -2 | sed 's/^/   /'
  if ! python3 "$here/ratchet.py" "$service" "$out/$service.txt" "$here/known-findings.json"; then
    failed=1
    grep -vE "NotOpenSSLWarning|warnings.warn" "$out/$service.txt" | head -70 | sed 's/^/   | /'
  fi
done
exit $failed
