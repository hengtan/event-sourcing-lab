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

broken_openssl() {
  local dir="$1" body="$2"
  mkdir -p "$dir/bin"
  printf '#!/usr/bin/env bash\n%s\n' "$body" > "$dir/bin/openssl"
  chmod +x "$dir/bin/openssl"
}

run_with() {
  local dir="$1"
  PATH="$dir/bin:$PATH" LAB_ENV_TEMPLATE="$repo/.env.example" LAB_ENV_FILE="$dir/.env" bash "$script" > "$dir/out" 2> "$dir/err"
}

leftovers() { find "$1" -maxdepth 1 -name '.env.*' | wc -l | tr -d ' '; }

scenario "when openssl fails it stops, says so and writes no .env" nokeys
broken_openssl "$root/nokeys" "exit 1"
if run_with "$root/nokeys"; then fail "expected a failure"; fi
expect_grep "openssl could not generate PRIVACY_MASTER_KEY, nothing was written" "$root/nokeys/err" "the error names the key it could not generate"
expect_eq "$(cat "$root/nokeys/out")" "" "nothing is reported as created"
if [ -e "$root/nokeys/.env" ]; then fail "a .env was written"; fi
expect_eq "$(leftovers "$root/nokeys")" "0" "no temporary file is left behind"
done_scenario

scenario "when openssl answers with nothing it stops and writes no .env" silent
broken_openssl "$root/silent" "exit 0"
if run_with "$root/silent"; then fail "expected a failure"; fi
expect_grep "openssl returned a value of the wrong size for PRIVACY_MASTER_KEY, nothing was written" "$root/silent/err" "the error names the key that came back wrong"
if [ -e "$root/silent/.env" ]; then fail "a .env was written"; fi
expect_eq "$(leftovers "$root/silent")" "0" "no temporary file is left behind"
done_scenario

scenario "when openssl fails halfway an existing .env stays byte for byte as it was" halfway
real_openssl="$(command -v openssl)"
broken_openssl "$root/halfway" "count=\"\$(cat \"$root/halfway/calls\" 2> /dev/null || echo 0)\"; echo \$((count + 1)) > \"$root/halfway/calls\"; [ \"\$count\" -lt 1 ] || exit 1; exec \"$real_openssl\" \"\$@\""
{
  echo "PRIVACY_MASTER_KEY=kept-by-the-owner"
  echo "AUTH_SIGNING_KEY="
  echo "BFF_SESSION_KEY="
} > "$root/halfway/.env"
chmod 600 "$root/halfway/.env"
before="$(sum "$root/halfway/.env")"
if run_with "$root/halfway"; then fail "expected a failure"; fi
expect_eq "$(cat "$root/halfway/calls")" "2" "openssl was asked for the first missing key and failed on the second"
expect_grep "openssl could not generate BFF_SESSION_KEY, nothing was written" "$root/halfway/err" "the error names the key it could not generate"
expect_eq "$(sum "$root/halfway/.env")" "$before" "the file after the failed run"
expect_eq "$(leftovers "$root/halfway")" "0" "no temporary file is left behind"
done_scenario

scenario "a key followed only by a comment, or by empty quotes and a comment, counts as empty" commented
{
  printf '%s=%s\n' PRIVACY_MASTER_KEY "kept#by-the-owner # a note"
  printf '%s=%s\n' AUTH_SIGNING_KEY "\"\" # fill me in"
  printf '%s=%s\n' BFF_SESSION_KEY "'' # fill me in"
  printf '%s=%s\n' PASSWORD_PEPPER " # fill me in"
} > "$root/commented/.env"
run "$root/commented"
expect_eq "$(bytes "$(value AUTH_SIGNING_KEY "$root/commented/.env")")" "48" "a key with empty double quotes and a comment is filled"
expect_eq "$(bytes "$(value BFF_SESSION_KEY "$root/commented/.env")")" "48" "a key with empty single quotes and a comment is filled"
expect_eq "$(bytes "$(value PASSWORD_PEPPER "$root/commented/.env")")" "32" "a key with only a comment is filled"
expect_eq "$(value PRIVACY_MASTER_KEY "$root/commented/.env")" "kept#by-the-owner # a note" "a value that was set, with its comment"
expect_grep "kept \.env and added a fresh value for AUTH_SIGNING_KEY, BFF_SESSION_KEY, PASSWORD_PEPPER$" "$root/commented/out" "the output names only what it added"
done_scenario

scenario "a .env that is complete but readable by others is closed to the owner" open
run "$root/open"
chmod 644 "$root/open/.env"
before="$(sum "$root/open/.env")"
run "$root/open"
expect_eq "$(mode "$root/open/.env")" "-rw-------" "only the owner reads the file"
expect_eq "$(sum "$root/open/.env")" "$before" "the content is untouched"
expect_grep "already has every key, nothing changed" "$root/open/out" "the output says so"
done_scenario

scenario "a .env that is a symbolic link stays a link and the file behind it gets the keys" linked
mkdir -p "$root/linked/store"
echo "LEDGER_PORT=6001" > "$root/linked/store/real.env"
ln -s "store/real.env" "$root/linked/.env"
run "$root/linked"
if [ ! -L "$root/linked/.env" ]; then fail "the link was replaced by a regular file"; fi
expect_eq "$(readlink "$root/linked/.env")" "store/real.env" "the link still points at the same file"
expect_eq "$(value LEDGER_PORT "$root/linked/store/real.env")" "6001" "a line the script does not own"
expect_eq "$(bytes "$(value BFF_SESSION_KEY "$root/linked/store/real.env")")" "48" "the file behind the link is filled"
expect_eq "$(mode "$root/linked/store/real.env")" "-rw-------" "only the owner reads the file behind the link"
expect_grep "kept \.env and added a fresh value for PRIVACY_MASTER_KEY, AUTH_SIGNING_KEY, BFF_SESSION_KEY, PASSWORD_PEPPER$" "$root/linked/out" "the output names the file the reader asked for"
expect_eq "$(leftovers "$root/linked/store")" "0" "no temporary file is left behind"
done_scenario

have_compose=""
if docker compose version > /dev/null 2>&1; then have_compose="yes"; fi

resolved() {
  local dir="$1" key="$2"
  printf 'services:\n  probe:\n    image: scratch\n' > "$dir/probe.yml"
  docker compose -f "$dir/probe.yml" --env-file "$dir/.env" config --environment 2> /dev/null | grep -E "^$key=" | tail -1 | cut -d= -f2- || true
}

scenario "a value set in any form Compose reads is kept, with export, indentation, spaces or a colon" forms
{
  printf 'export %s=%s\n' PASSWORD_PEPPER "owner-pepper"
  printf '  %s=%s\n' AUTH_SIGNING_KEY "owner-sign"
  printf '%s = %s\n' BFF_SESSION_KEY "owner-bff"
  printf '%s: %s\n' PRIVACY_MASTER_KEY "owner-priv"
} > "$root/forms/.env"
chmod 600 "$root/forms/.env"
before="$(sum "$root/forms/.env")"
run "$root/forms"
expect_eq "$(sum "$root/forms/.env")" "$before" "the file after the run"
expect_eq "$(wc -l < "$root/forms/.env" | tr -d ' ')" "4" "no line is appended"
expect_grep "already has every key, nothing changed" "$root/forms/out" "the output says so"
if [ -n "$have_compose" ]; then
  expect_eq "$(resolved "$root/forms" PASSWORD_PEPPER)" "owner-pepper" "Compose reads the exported value"
  expect_eq "$(resolved "$root/forms" AUTH_SIGNING_KEY)" "owner-sign" "Compose reads the indented value"
  expect_eq "$(resolved "$root/forms" BFF_SESSION_KEY)" "owner-bff" "Compose reads the value with spaces around the sign"
  expect_eq "$(resolved "$root/forms" PRIVACY_MASTER_KEY)" "owner-priv" "Compose reads the value after a colon"
else
  echo "SKIP docker compose is not installed, so what Compose reads from these forms was not checked"
fi
done_scenario

scenario "an empty key in any of those forms is filled on its own line and keeps its export and indentation" emptyforms
{
  printf 'export %s=\n' PASSWORD_PEPPER
  printf '  %s=\n' AUTH_SIGNING_KEY
  printf '%s = \n' BFF_SESSION_KEY
  printf '%s:\n' PRIVACY_MASTER_KEY
  printf '%s_COPY=%s\n' PASSWORD_PEPPER "another-key"
} > "$root/emptyforms/.env"
run "$root/emptyforms"
expect_eq "$(wc -l < "$root/emptyforms/.env" | tr -d ' ')" "5" "no line is appended or lost"
expect_eq "$(bytes "$(grep -E '^export PASSWORD_PEPPER=' "$root/emptyforms/.env" | cut -d= -f2-)")" "32" "the exported key is filled and stays exported"
expect_eq "$(bytes "$(grep -E '^  AUTH_SIGNING_KEY=' "$root/emptyforms/.env" | cut -d= -f2-)")" "48" "the indented key is filled and stays indented"
expect_eq "$(bytes "$(value BFF_SESSION_KEY "$root/emptyforms/.env")")" "48" "the key with spaces around the sign is filled"
expect_eq "$(bytes "$(value PRIVACY_MASTER_KEY "$root/emptyforms/.env")")" "32" "the key with a colon is filled"
expect_eq "$(value PASSWORD_PEPPER_COPY "$root/emptyforms/.env")" "another-key" "a longer name that starts with a key"
expect_grep "kept \.env and added a fresh value for PRIVACY_MASTER_KEY, AUTH_SIGNING_KEY, BFF_SESSION_KEY, PASSWORD_PEPPER$" "$root/emptyforms/out" "the output names what it added"
if [ -n "$have_compose" ]; then
  expect_eq "$(bytes "$(resolved "$root/emptyforms" PASSWORD_PEPPER)")" "32" "Compose reads the exported key that was filled"
  expect_eq "$(bytes "$(resolved "$root/emptyforms" AUTH_SIGNING_KEY)")" "48" "Compose reads the indented key that was filled"
  expect_eq "$(bytes "$(resolved "$root/emptyforms" BFF_SESSION_KEY)")" "48" "Compose reads the key that had spaces around the sign"
  expect_eq "$(bytes "$(resolved "$root/emptyforms" PRIVACY_MASTER_KEY)")" "32" "Compose reads the key that had a colon"
fi
before="$(sum "$root/emptyforms/.env")"
run "$root/emptyforms"
expect_eq "$(sum "$root/emptyforms/.env")" "$before" "the file after a second run"
done_scenario

scenario "when a key appears twice the last line decides, as it does for Compose" twice
{
  printf '%s=\n' PASSWORD_PEPPER
  printf 'export %s=%s\n' PASSWORD_PEPPER "owner-pepper"
  printf '%s=%s\n' AUTH_SIGNING_KEY "owner-sign"
  printf '  %s=\n' AUTH_SIGNING_KEY
} > "$root/twice/.env"
run "$root/twice"
expect_grep "^export PASSWORD_PEPPER=owner-pepper$" "$root/twice/.env" "a value set on the last line of a key is kept"
expect_grep "^PASSWORD_PEPPER=$" "$root/twice/.env" "the earlier empty line of that key is left alone"
expect_grep "^AUTH_SIGNING_KEY=owner-sign$" "$root/twice/.env" "the earlier line of a key whose last line is empty is left alone"
expect_eq "$(bytes "$(grep -E '^  AUTH_SIGNING_KEY=' "$root/twice/.env" | cut -d= -f2-)")" "48" "the empty last line of a key is filled"
expect_grep "kept \.env and added a fresh value for PRIVACY_MASTER_KEY, AUTH_SIGNING_KEY, BFF_SESSION_KEY$" "$root/twice/out" "the output names only what it added"
if [ -n "$have_compose" ]; then
  expect_eq "$(resolved "$root/twice" PASSWORD_PEPPER)" "owner-pepper" "Compose reads the last line too"
fi
done_scenario

if [ "$failures" -gt 0 ]; then
  echo "init-env: $failures check(s) failed in $((passed)) scenario(s) run" >&2
  exit 1
fi
echo "init-env: $passed scenarios passed"
