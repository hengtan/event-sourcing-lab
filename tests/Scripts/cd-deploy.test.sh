#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT
failures=0
passed=0
current=""

fail() { echo "FAIL $current: $*" >&2; failures=$((failures + 1)); }
expect_eq() { if [ "$1" != "$2" ]; then fail "$3: expected [$2], got [$1]"; fi; }
expect_grep() { if ! grep -Fq -- "$1" "$2"; then fail "$3: [$1] not found in $2"; fi; }
expect_no_grep() { if grep -Fq -- "$1" "$2"; then fail "$3: [$1] found in $2"; fi; }

work="$root/repo"
mkdir -p "$work/scripts/vps"
cp "$repo/scripts/cd-deploy.sh" "$work/scripts/cd-deploy.sh"
cp "$repo/scripts/vps/deploy-hook" "$work/scripts/vps/deploy-hook"
g() { git -C "$work" -c user.name=cd -c user.email=cd@example.invalid -c commit.gpgsign=false -c core.hooksPath=/dev/null "$@"; }
g init --quiet
g add -A
g commit --quiet -m older
older="$(g rev-parse HEAD)"
g commit --quiet --allow-empty -m deployed
sha="$(g rev-parse HEAD)"
g commit --quiet --allow-empty -m newer
newer="$(g rev-parse HEAD)"
if command -v sha256sum >/dev/null; then hook_sum="$(sha256sum "$work/scripts/vps/deploy-hook" | cut -d' ' -f1)"; else hook_sum="$(shasum -a 256 "$work/scripts/vps/deploy-hook" | cut -d' ' -f1)"; fi

host="vps.example.invalid"
pinned="$host ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeHostKeyForTestsOnlyNotARealKey000"
fake_key="FAKE TEST KEY, NOT A REAL ONE"

bin="$root/bin"
mkdir -p "$bin"
cat > "$bin/ssh" <<'SH'
#!/usr/bin/env bash
state="$FAKE_STATE"
printf '%s\n' "$*" >> "$state/ssh.args"
key="" known=""
args=("$@")
for ((i = 0; i < ${#args[@]}; i++)); do
  case "${args[$i]}" in
    -i) key="${args[$((i + 1))]}" ;;
    UserKnownHostsFile=*) known="${args[$i]#UserKnownHostsFile=}" ;;
  esac
done
printf '%s\n' "$key" >> "$state/key.paths"
if [ -n "$key" ] && [ -f "$key" ]; then
  stat -c '%a' "$key" 2>/dev/null >> "$state/key.modes" || stat -f '%Lp' "$key" >> "$state/key.modes"
  cat "$key" >> "$state/key.seen"
fi
if [ -n "$known" ] && [ -f "$known" ]; then cat "$known" >> "$state/known.seen"; fi
request="${args[$((${#args[@]} - 1))]}"
printf '%s\n' "$request" >> "$state/requests"
case "$request" in
  deploy\ *)
    [ ! -f "$state/deploy.out" ] || cat "$state/deploy.out"
    exit "$(cat "$state/deploy.rc" 2>/dev/null || echo 0)"
    ;;
  status)
    [ ! -f "$state/status.out" ] || cat "$state/status.out"
    exit "$(cat "$state/status.rc" 2>/dev/null || echo 0)"
    ;;
esac
echo "fake ssh: unexpected request [$request]" >&2
exit 99
SH
chmod +x "$bin/ssh"

scenario() {
  current="$1"
  dir="$root/s$((passed + failures + 1))-$RANDOM"
  mkdir -p "$dir/tmp"
  export FAKE_STATE="$dir"
  : > "$dir/summary"
  before=$failures
}
finish() {
  if [ "$failures" -eq "$before" ]; then passed=$((passed + 1)); echo "ok   $current"; else echo "---- output of $current" >&2; cat "$dir/out.log" >&2 || true; fi
}
status_says() {
  printf 'commit: %s\nproven: %s\nrollback target: none\nhold: no\ndeploy running: no\nlast release: none\nhook sha256: %s\n' "$1" "$2" "${3:-$hook_sum}" > "$dir/status.out"
}
deploy_cd() {
  local rc=0
  env -i PATH="$bin:/usr/bin:/bin:/usr/sbin:/sbin" HOME="$dir" FAKE_STATE="$dir" RUNNER_TEMP="$dir/tmp" GITHUB_STEP_SUMMARY="$dir/summary" \
    LAB_CD_SHA="${CD_SHA-$sha}" LAB_CD_TARGET="${CD_TARGET-deploy@$host}" LAB_CD_KEY="${CD_KEY-$fake_key}" LAB_CD_KNOWN_HOSTS="${CD_KNOWN-$pinned}" \
    bash "$work/scripts/cd-deploy.sh" > "$dir/out.log" 2>&1 || rc=$?
  echo "$rc"
}
no_key_left() { expect_eq "$(find "$dir/tmp" -mindepth 1 | wc -l | tr -d ' ')" 0 "the key and the pinned host key are removed when the script ends"; }

scenario "a healthy deploy asks deploy <sha>, then status, over a pinned host key, and ends green"
status_says "$sha" yes
rc=$(deploy_cd)
expect_eq "$rc" 0 "exit code"
expect_eq "$(cat "$dir/requests")" "$(printf 'deploy %s\nstatus' "$sha")" "the only requests are deploy <sha> and status, in that order"
for option in "-F /dev/null" "-o IdentitiesOnly=yes" "-o IdentityAgent=none" "-o BatchMode=yes" "-o StrictHostKeyChecking=yes" "-o GlobalKnownHostsFile=/dev/null" "-o UpdateHostKeys=no" "-- deploy@$host deploy $sha"; do
  expect_grep "$option" "$dir/ssh.args" "ssh option $option"
done
expect_grep "UserKnownHostsFile=$dir/tmp/" "$dir/ssh.args" "the pinned host key file is the only known_hosts"
expect_eq "$(sort -u "$dir/known.seen")" "$pinned" "ssh trusts only the pinned host key line"
expect_eq "$(sort -u "$dir/key.seen")" "$fake_key" "ssh gets the key from the secret"
expect_eq "$(sort -u "$dir/key.modes")" 600 "the key file is readable only by its owner"
expect_grep "::notice title=Deployed::" "$dir/out.log" "notice"
expect_grep "Result: **Deployed**" "$dir/summary" "summary"
expect_no_grep "$fake_key" "$dir/out.log" "the key never reaches the log"
expect_no_grep "Hook drift" "$dir/out.log" "no drift warning when the hook is the one on main"
no_key_left
finish

for case in "1|Stopped before the swap" "2|Rolled back" "3|Needs a person" "64|Request rejected" "65|Not on main" "66|Not promoted" "75|Lock busy" "78|On hold" "255|SSH failed" "9|Deploy failed"; do
  code="${case%%|*}" title="${case#*|}"
  scenario "hook exit $code is reported as $title, the run fails with $code and status is never asked"
  echo "$code" > "$dir/deploy.rc"
  echo "server log line for exit $code" > "$dir/deploy.out"
  rc=$(deploy_cd)
  expect_eq "$rc" "$code" "exit code"
  expect_grep "::error title=$title::" "$dir/out.log" "annotation"
  expect_grep "server log line for exit $code" "$dir/out.log" "the server log is passed through"
  expect_grep "Result: **$title**" "$dir/summary" "summary"
  expect_eq "$(cat "$dir/requests")" "deploy $sha" "only the deploy request was sent"
  no_key_left
  finish
done

for bad in "${sha:0:12}" "$(printf '%s' "$sha" | tr 'a-f' 'A-F')" "$sha;id" "$sha status" "" "$sha
status"; do
  scenario "an invalid commit [$(printf '%s' "$bad" | tr '\n' '/')] is rejected with 64 before any ssh"
  rc=$(CD_SHA="$bad" deploy_cd)
  expect_eq "$rc" 64 "exit code"
  expect_grep "::error title=Invalid commit::" "$dir/out.log" "annotation"
  expect_eq "$(cat "$dir/requests" 2>/dev/null || true)" "" "ssh was never called"
  finish
done

for missing in CD_KEY CD_KNOWN CD_TARGET; do
  scenario "an empty $missing stops the run before any ssh and names the secret"
  rc=$(eval "$missing= deploy_cd")
  expect_eq "$rc" 1 "exit code"
  expect_grep "::error title=Setup incomplete::" "$dir/out.log" "annotation"
  case "$missing" in CD_KEY) name=VPS_DEPLOY_KEY ;; CD_KNOWN) name=VPS_KNOWN_HOSTS ;; *) name=VPS_TARGET ;; esac
  expect_grep "$name" "$dir/out.log" "the missing secret is named"
  expect_eq "$(cat "$dir/requests" 2>/dev/null || true)" "" "ssh was never called"
  finish
done

for target in "-oProxyCommand=sh@x" "deploy@$host -p 2222" "$host" "deploy@$host;id" "root@-$host"; do
  scenario "a target [$target] that is not plain user@host is rejected before any ssh"
  rc=$(CD_TARGET="$target" deploy_cd)
  expect_eq "$rc" 1 "exit code"
  expect_grep "VPS_TARGET has to be user@host" "$dir/out.log" "message"
  expect_eq "$(cat "$dir/requests" 2>/dev/null || true)" "" "ssh was never called"
  finish
done

for known in "* ssh-ed25519 AAAA" "@cert-authority $host ssh-ed25519 AAAA" "other.example.invalid ssh-ed25519 AAAA" "$host" "!$host,$host ssh-ed25519 AAAA" "vps.*.invalid ssh-ed25519 AAAA"; do
  scenario "a known_hosts [$known] that does not pin the target's host key is rejected before any ssh"
  rc=$(CD_KNOWN="$known" deploy_cd)
  expect_eq "$rc" 1 "exit code"
  expect_grep "::error title=Setup incomplete::VPS_KNOWN_HOSTS" "$dir/out.log" "message"
  expect_eq "$(cat "$dir/requests" 2>/dev/null || true)" "" "ssh was never called"
  finish
done

scenario "a known_hosts with comments, CRLF line ends and the target among several names is accepted"
status_says "$sha" yes
rc=$(CD_KNOWN="$(printf '# pinned on the server\r\n%s,203.0.113.7 ssh-ed25519 AAAAC3Nza\r\n' "$host")" deploy_cd)
expect_eq "$rc" 0 "exit code"
expect_no_grep $'\r' "$dir/known.seen" "carriage returns are dropped"
finish

scenario "a deploy that ends 0 while the server reports the commit unproven fails"
status_says "$sha" no
rc=$(deploy_cd)
expect_eq "$rc" 1 "exit code"
expect_grep "::error title=Not confirmed::the server runs $sha but has not marked it proven" "$dir/out.log" "message"
finish

scenario "a deploy that ends 0 while status fails is not confirmed"
status_says "$sha" yes
echo 255 > "$dir/status.rc"
rc=$(deploy_cd)
expect_eq "$rc" 1 "exit code"
expect_grep "::error title=Not confirmed::" "$dir/out.log" "message"
no_key_left
finish

scenario "a commit the hook skipped as older than a newer live release that contains it ends green"
echo "older than the running release: $sha is an ancestor of $newer, which runs now, so it is not deployed. Nothing changed." > "$dir/deploy.out"
status_says "$newer" yes
rc=$(deploy_cd)
expect_eq "$rc" 0 "exit code"
expect_grep "::notice title=Already newer::" "$dir/out.log" "notice"
finish

scenario "a newer live release does not excuse a deploy the hook did not report as skipped"
status_says "$newer" yes
rc=$(deploy_cd)
expect_eq "$rc" 1 "exit code"
expect_grep "::error title=Not confirmed::" "$dir/out.log" "message"
finish

scenario "a server that reports an older commit after the deploy fails, even when the hook said skipped"
echo "older than the running release: whatever" > "$dir/deploy.out"
status_says "$older" yes
rc=$(deploy_cd)
expect_eq "$rc" 1 "exit code"
expect_grep "reports commit [$older]" "$dir/out.log" "message"
finish

scenario "a hook on the server that is not the one on main is reported as drift, without failing the deploy"
status_says "$sha" yes "0000000000000000000000000000000000000000000000000000000000000000"
rc=$(deploy_cd)
expect_eq "$rc" 0 "exit code"
expect_grep "::warning title=Hook drift::" "$dir/out.log" "warning"
expect_grep "scripts/deploy-vps.sh install-hook" "$dir/summary" "the summary says how to fix it"
finish

echo "cd deploy: $passed passed, $failures failed"
[ "$failures" -eq 0 ]
