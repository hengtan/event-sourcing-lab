#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
script="$repo/scripts/init-env.sh"
compose="$repo/infra/docker-compose.yml"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT
failures=0
passed=0
current=""
generated="PRIVACY_MASTER_KEY AUTH_SIGNING_KEY BFF_SESSION_KEY PASSWORD_PEPPER"

fail() { echo "FAIL $current: $*" >&2; failures=$((failures + 1)); }
expect_eq() { if [ "$1" != "$2" ]; then fail "$3: expected [$2], got [$1]"; fi; }
expect_grep() { if ! grep -Eq -- "$1" "$2"; then fail "$3: [$1] not found in $(basename "$2")"; fi; }

value() { grep -E "^$1=" "$2" | tail -1 | cut -d= -f2- || true; }
sum() { shasum -a 256 "$1" | cut -d' ' -f1; }
mode() { ls -l "$1" | cut -c1-10; }
bytes() { printf '%s' "$1" | openssl base64 -d -A | wc -c | tr -d ' '; }

run() {
  local dir="$1"
  LAB_ENV_TEMPLATE="${2:-$repo/.env.example}" LAB_ENV_FILE="$dir/.env" bash "$script" > "$dir/out" 2> "$dir/err"
}

silent_about_values() {
  local dir="$1" key secret
  for key in $generated; do
    secret="$(value "$key" "$dir/.env")"
    if [ -n "$secret" ] && grep -Fq -- "$secret" "$dir/out" "$dir/err"; then fail "the output shows the value of $key"; fi
  done
}

scenario() { current="$1"; mkdir -p "$root/$2"; }
done_scenario() { passed=$((passed + 1)); }

scenario "a first run writes .env from the template with four fresh keys" fresh
run "$root/fresh"
expect_eq "$(mode "$root/fresh/.env")" "-rw-------" "only the owner reads the file"
expect_eq "$(bytes "$(value PRIVACY_MASTER_KEY "$root/fresh/.env")")" "32" "PRIVACY_MASTER_KEY size in bytes"
expect_eq "$(bytes "$(value AUTH_SIGNING_KEY "$root/fresh/.env")")" "48" "AUTH_SIGNING_KEY size in bytes"
expect_eq "$(bytes "$(value BFF_SESSION_KEY "$root/fresh/.env")")" "48" "BFF_SESSION_KEY size in bytes"
expect_eq "$(bytes "$(value PASSWORD_PEPPER "$root/fresh/.env")")" "32" "PASSWORD_PEPPER size in bytes"
expect_eq "$(for key in $generated; do value "$key" "$root/fresh/.env"; done | sort -u | wc -l | tr -d ' ')" "4" "the four keys differ from each other"
expect_eq "$(grep -Ev "^($(echo "$generated" | tr ' ' '|'))=" "$root/fresh/.env" | shasum -a 256 | cut -d' ' -f1)" "$(grep -Ev "^($(echo "$generated" | tr ' ' '|'))=" "$repo/.env.example" | shasum -a 256 | cut -d' ' -f1)" "every other line is the template's"
expect_eq "$(wc -l < "$root/fresh/.env" | tr -d ' ')" "$(wc -l < "$repo/.env.example" | tr -d ' ')" "no line is added to or removed from the template"
expect_grep "created \.env from \.env\.example with a fresh value for PRIVACY_MASTER_KEY, AUTH_SIGNING_KEY, BFF_SESSION_KEY, PASSWORD_PEPPER" "$root/fresh/out" "the output names what it generated"
silent_about_values "$root/fresh"
done_scenario

scenario "the file a first run writes has every variable the compose file refuses to start without" fresh
required="$(grep -oE '\$\{[A-Z0-9_]+:\?' "$compose" | sed -e 's/^\${//' -e 's/:?$//' | sort -u)"
if [ "$(echo "$required" | grep -c .)" -lt 4 ]; then fail "expected at least four required variables in infra/docker-compose.yml, found [$required]"; fi
for name in $required; do
  if [ -z "$(value "$name" "$root/fresh/.env")" ]; then fail "$name is required by infra/docker-compose.yml and empty after init"; fi
done
if docker compose version > /dev/null 2>&1; then
  if ! docker compose -f "$compose" --env-file "$root/fresh/.env" --profile "*" config --quiet 2> "$root/fresh/compose.err"; then
    fail "docker compose rejects the file: $(head -1 "$root/fresh/compose.err")"
  fi
else
  echo "SKIP docker compose is not installed, so only the list of required variables was checked"
fi
done_scenario

scenario "a second run changes nothing" fresh
before="$(sum "$root/fresh/.env")"
run "$root/fresh"
expect_eq "$(sum "$root/fresh/.env")" "$before" "the file after the second run"
expect_grep "already has every key, nothing changed" "$root/fresh/out" "the output says so"
done_scenario

scenario "an existing .env keeps its values and only gains the missing ones" partial
{
  echo "PRIVACY_MASTER_KEY=kept-by-the-owner"
  echo "AUTH_SIGNING_KEY="
  echo "BFF_SESSION_KEY=\"\""
  echo "LEDGER_PORT=6001"
  echo "# PASSWORD_PEPPER=commented"
} > "$root/partial/.env"
run "$root/partial"
if [ "$(value PRIVACY_MASTER_KEY "$root/partial/.env")" != "kept-by-the-owner" ]; then fail "a value that was set was replaced"; fi
expect_eq "$(value LEDGER_PORT "$root/partial/.env")" "6001" "a line the script does not own"
expect_grep "^# PASSWORD_PEPPER=commented$" "$root/partial/.env" "a comment that looks like a key"
expect_eq "$(bytes "$(value AUTH_SIGNING_KEY "$root/partial/.env")")" "48" "an empty key is filled"
expect_eq "$(bytes "$(value BFF_SESSION_KEY "$root/partial/.env")")" "48" "a key set to empty quotes is filled"
expect_eq "$(bytes "$(value PASSWORD_PEPPER "$root/partial/.env")")" "32" "a missing key is appended"
expect_eq "$(grep -c "^AUTH_SIGNING_KEY=" "$root/partial/.env")" "1" "a filled key stays on its own line"
expect_eq "$(wc -l < "$root/partial/.env" | tr -d ' ')" "6" "one line is appended and none is lost"
expect_eq "$(mode "$root/partial/.env")" "-rw-------" "only the owner reads the file"
expect_grep "kept \.env and added a fresh value for AUTH_SIGNING_KEY, BFF_SESSION_KEY, PASSWORD_PEPPER$" "$root/partial/out" "the output names only what it added"
silent_about_values "$root/partial"
before="$(sum "$root/partial/.env")"
run "$root/partial"
expect_eq "$(sum "$root/partial/.env")" "$before" "the file after a second run"
done_scenario

scenario "without a template and without a .env it stops and writes nothing" empty
if run "$root/empty" "$root/empty/no-such-template"; then fail "expected a failure"; fi
expect_grep "no-such-template not found" "$root/empty/err" "the error names the missing template"
if [ -e "$root/empty/.env" ]; then fail "a .env was written"; fi
expect_eq "$(find "$root/empty" -name '.env.*' | wc -l | tr -d ' ')" "0" "no temporary file is left behind"
done_scenario

if [ "$failures" -gt 0 ]; then
  echo "init-env: $failures check(s) failed in $((passed)) scenario(s) run" >&2
  exit 1
fi
echo "init-env: $passed scenarios passed"
