#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
started=$(date +%s)
CONSOLE="${CONSOLE_URL:-http://localhost:5173}"
DEMO_PASSWORD="${DEMO_PASSWORD:-demo-password-123}"
export MAILPIT_URL="${MAILPIT_URL:-http://localhost:${MAILPIT_UI_PORT:-8025}}"
STATE=.lab
mkdir -p "$STATE"

step() { printf '\n[%3ss] %s\n' "$(( $(date +%s) - started ))" "$1"; }

wait_for() {
  local name="$1" url="$2" seconds="$3"
  local deadline=$(( $(date +%s) + seconds ))
  until curl -fs -o /dev/null "$url"; do
    if [ "$(date +%s)" -ge "$deadline" ]; then
      echo "$name did not answer at $url within ${seconds}s. See: make logs, or docker compose -f infra/docker-compose.yml ps" >&2
      exit 1
    fi
    sleep 2
  done
}

. scripts/lib/demo-customers.sh

step "Writing .env with fresh secrets (an existing value is never replaced)"
python3 scripts/onboarding.py bootstrap

step "Checking the tools and the secrets"
python3 scripts/onboarding.py doctor

step "Starting the infrastructure and every service the console calls"
make up-infra
make up-checkout up-transfers up-ledger
for service in accounts:5080 orders:5081 inventory:5082 payments:5083 invoices:5084 notifications:5085 antifraud:5086 \
  transfers:5087 identity:5088 ledger:5089 fakebank:5090 bff:5094; do
  wait_for "${service%%:*}" "http://localhost:${service##*:}/health" 300
done
wait_for mailpit "$MAILPIT_URL/api/v1/info" 120

if curl -fs -o /dev/null "$CONSOLE/"; then
  step "The console is already running at $CONSOLE"
else
  step "Installing the console and starting it in the background"
  [ -d clients/typescript/node_modules ] || (cd clients/typescript && npm ci --no-audit --no-fund)
  [ -d clients/web/node_modules ] || (cd clients/web && npm ci --no-audit --no-fund)
  (cd clients/web && exec nohup ./node_modules/.bin/vite) > "$STATE/web.log" 2>&1 &
  echo $! > "$STATE/web.pid"
  wait_for console "$CONSOLE/" 120
fi

step "Seeding the demo banks: a customer that already has an account is left as it is"
DEMO_PASSWORD="$DEMO_PASSWORD" bash scripts/seed-demo.sh

step "Signing in as every demo customer through the console, as the browser does"
if ! verify_console_sign_ins "$CONSOLE" "$DEMO_PASSWORD"; then
  echo "The lab is not ready: every demo customer has to sign in. Run make lab again, or see make logs." >&2
  exit 1
fi

elapsed=$(( $(date +%s) - started ))
echo "$elapsed" > "$STATE/ready-seconds"
if [ -z "${CI:-}" ] && [ -z "${LAB_NO_OPEN:-}" ]; then
  if command -v open >/dev/null; then open "$CONSOLE"; elif command -v xdg-open >/dev/null; then xdg-open "$CONSOLE" >/dev/null 2>&1 || true; fi
fi
printf '\nThe lab is ready in %ss. Console: %s\nSign in as ana@uk.demo.test, bruno@us.demo.test or carla@br.demo.test, password %s.\n' \
  "$elapsed" "$CONSOLE" "$DEMO_PASSWORD"
echo "Stop the console with make lab-stop and the containers with make down."
