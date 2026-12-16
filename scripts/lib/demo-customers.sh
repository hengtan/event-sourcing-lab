#!/usr/bin/env bash

DEMO_CUSTOMERS=(
  "ana@uk.demo.test uk GBP"
  "bruno@us.demo.test us USD"
  "carla@br.demo.test br BRL"
)

rate_limited_wait() {
  echo "  Identity is rate limiting sign-ins, so this waits ${LAB_RETRY_SECONDS:-10}s and tries again" >&2
  sleep "${LAB_RETRY_SECONDS:-10}"
}

console_sign_in() {
  local console="$1" email="$2" password="$3" status=""
  for _ in 1 2 3 4 5 6 7 8; do
    status=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$console/bff/session" \
      -H "Content-Type: application/json" -H "Origin: $console" -H "X-Lab-Csrf: 1" \
      -d "{\"email\":\"$email\",\"password\":\"$password\"}" || true)
    [ "$status" = 429 ] || break
    rate_limited_wait
  done
  echo "$status"
}

verify_console_sign_ins() {
  local console="$1" password="$2" customer email status failed=0
  for customer in "${DEMO_CUSTOMERS[@]}"; do
    email="${customer%% *}"
    status=$(console_sign_in "$console" "$email" "$password")
    if [ "$status" = 200 ]; then
      echo "  $email signs in through the console"
    else
      echo "signing in as $email through $console/bff/session returned $status instead of 200" >&2
      failed=1
    fi
  done
  return "$failed"
}
