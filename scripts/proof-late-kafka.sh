#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

C="docker compose -f infra/docker-compose.yml --env-file .env"
SERVICES="orders inventory payments invoices antifraud notifications"
HEAD_START="${HEAD_START:-60}"

$C --profile core --profile saga --profile checkout stop connect kafka-ui kafka >/dev/null
echo "kafka stopped"

$C --profile core --profile saga --profile checkout up -d --build --no-deps --force-recreate $SERVICES >/dev/null
echo "checkout services recreated while kafka is down; waiting ${HEAD_START}s"
sleep "$HEAD_START"

for s in $SERVICES; do
  state=$(docker inspect -f '{{.State.Status}}' "event-sourcing-lab-${s}-1")
  [ "$state" = "running" ] || { echo "FAIL $s is $state while kafka is down"; exit 1; }
done
echo "all six still running without kafka"

$C --profile saga up -d kafka >/dev/null
until [ "$(docker inspect -f '{{.State.Health.Status}}' event-sourcing-lab-kafka-1)" = "healthy" ]; do sleep 2; done
echo "kafka healthy; no service was restarted"

set -a; . ./.env; set +a
cd clients/typescript
started=$(date +%s)
for attempt in 1 2 3 4; do
  if npm run smoke > /tmp/proof-late-kafka-smoke.log 2>&1; then
    echo "smoke passed on attempt ${attempt}, $(( $(date +%s) - started ))s after kafka was healthy"
    tail -1 /tmp/proof-late-kafka-smoke.log
    exit 0
  fi
done
echo "FAIL smoke never passed without restarting the services"
tail -8 /tmp/proof-late-kafka-smoke.log
exit 1
