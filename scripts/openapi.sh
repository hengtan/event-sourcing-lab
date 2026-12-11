#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

services=(accounts:5080 orders:5081 inventory:5082 payments:5083 invoices:5084 notifications:5085 antifraud:5086 transfers:5087 identity:5088 ledger:5089 bff:5094)
mkdir -p contracts/openapi
skipped=0

for entry in "${services[@]}"; do
  name="${entry%%:*}"
  port="${entry##*:}"
  if ! curl -fsS --max-time 5 "http://localhost:${port}/openapi/v1.json" -o "/tmp/lab-openapi-${name}.json"; then
    echo "skip ${name}: no valid answer on port ${port}" >&2
    skipped=$((skipped + 1))
    continue
  fi
  python3 -c 'import json,sys; print(json.dumps(json.load(open(sys.argv[1])), indent=2, sort_keys=True))' \
    "/tmp/lab-openapi-${name}.json" > "contracts/openapi/${name}.json"
  rm -f "/tmp/lab-openapi-${name}.json"
  echo "contracts/openapi/${name}.json"
done

if [ "${OPENAPI_STRICT:-0}" = "1" ] && [ "$skipped" -gt 0 ]; then
  echo "strict mode: ${skipped} service(s) did not publish a contract" >&2
  exit 1
fi
