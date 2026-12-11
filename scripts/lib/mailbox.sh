#!/usr/bin/env bash

confirmation_token() {
  python3 - "${MAILPIT_URL:-http://localhost:8025}" "$1" <<'PY'
import json, re, sys, urllib.parse, urllib.request

base, email = sys.argv[1].rstrip("/"), sys.argv[2]
query = urllib.parse.urlencode({"query": f"to:{email}"})
listing = json.load(urllib.request.urlopen(f"{base}/api/v1/search?{query}", timeout=5))
for entry in listing.get("messages") or []:
    message = json.load(urllib.request.urlopen(f"{base}/api/v1/message/{entry['ID']}", timeout=5))
    found = re.search(r"[?&]token=([A-Za-z0-9_-]{43})", message.get("Text") or "")
    if found:
        print(found.group(1))
        break
PY
}

confirm_email() {
  local identity="$1" email="$2" token=""
  for _ in $(seq 1 40); do
    token=$(confirmation_token "$email" 2>/dev/null || true)
    [ -n "$token" ] && break
    sleep 0.5
  done
  if [ -z "$token" ]; then
    echo "no confirmation e-mail for $email reached the mailbox (is Mailpit up at ${MAILPIT_URL:-http://localhost:8025}?)" >&2
    return 1
  fi
  curl -fsS -o /dev/null -X POST "$identity/customers/confirm" -H "Content-Type: application/json" -d "{\"token\":\"$token\"}"
}
