#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT
failures=0
passed=0
current=""

fail() { echo "FAIL $current: $*" >&2; failures=$((failures + 1)); }
expect_eq() { if [ "$1" != "$2" ]; then fail "$3: expected [$2], got [$1]"; return 1; fi; }

old=1111111111111111111111111111111111111111
rerun=2222222222222222222222222222222222222222
red=3333333333333333333333333333333333333333
prefix="ghcr.io/hengtan/event-sourcing-lab"

bin="$root/bin"
mkdir -p "$bin"
cat > "$root/runs.json" <<JSON
[
  {"databaseId": 300, "headSha": "$red", "conclusion": "failure", "attempt": 3},
  {"databaseId": 200, "headSha": "$rerun", "conclusion": "success", "attempt": 2},
  {"databaseId": 100, "headSha": "$old", "conclusion": "success", "attempt": 1}
]
JSON

cat > "$bin/gh" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
runs="$FAKE_ROOT/runs.json"
args=("$@")
jq_expr="."
status="" commit=""
for ((i = 0; i < ${#args[@]}; i++)); do
  case "${args[$i]}" in
    --jq) jq_expr="${args[$((i + 1))]}" ;;
    --status) status="${args[$((i + 1))]}" ;;
    --commit) commit="${args[$((i + 1))]}" ;;
  esac
done
case "$1 $2" in
  "run list")
    filter='.'
    # GitHub's status=success filter leaves out a run that only passed on a later attempt, which is what this fake reproduces.
    if [ "$status" = success ]; then filter='[.[] | select(.conclusion == "success" and .attempt == 1)]'; fi
    if [ -n "$commit" ]; then filter="$filter | [.[] | select(.headSha == \"$commit\")]"; fi
    jq "$filter" "$runs" | jq -r "$jq_expr" ;;
  "run download")
    run="$3" dir=""
    for ((i = 0; i < ${#args[@]}; i++)); do [ "${args[$i]}" = -D ] && dir="${args[$((i + 1))]}"; done
    sha=$(jq -r --argjson id "$run" '.[] | select(.databaseId == $id) | .headSha' "$runs")
    images=$(for n in accounts identity transfers bff docs study ledger; do printf '"%s":"%s/%s@sha256:%064d",' "$n" "$PREFIX" "$n" "$run"; done)
    printf '{"commit":"%s","images":{%s}}\n' "$sha" "${images%,}" > "$dir/release.json" ;;
  "api repos/hengtan/event-sourcing-lab/commits/"*)
    echo "${2##*/}" ;;
  *) echo "unexpected gh call: $*" >&2; exit 2 ;;
esac
SH
chmod +x "$bin/gh"

resolve() {
  (
    export PATH="$bin:$PATH" FAKE_ROOT="$root" PREFIX="$prefix"
    # shellcheck source=/dev/null
    . "$repo/scripts/vps/lib.sh"
    resolve_release "$root/images.env" >/dev/null
    cat "$root/images.env.sha"
  )
}

current="the latest green main is a run that passed on its second attempt"
expect_eq "$(resolve 2>"$root/err" || true)" "$rerun" "resolved commit" && passed=$((passed + 1))

current="a named release that passed on its second attempt is found"
expect_eq "$(LAB_RELEASE=$rerun resolve 2>"$root/err" || true)" "$rerun" "resolved commit" && passed=$((passed + 1))

current="a named release whose only run failed is refused"
if out=$(LAB_RELEASE=$red resolve 2>"$root/err"); then fail "resolved $out for a red commit"; else passed=$((passed + 1)); fi

resolve_commit() {
  (
    export PATH="$bin:$PATH" FAKE_ROOT="$root" PREFIX="$prefix"
    # shellcheck source=/dev/null
    . "$repo/scripts/vps/lib.sh"
    resolve_release_commit
  )
}

current="the commit the deploy hook is asked for is the latest green main, even when it went green on a re-run"
expect_eq "$(resolve_commit 2>"$root/err" || true)" "$rerun" "resolved commit" && passed=$((passed + 1))

if [ "$failures" -gt 0 ]; then
  echo "resolve-release: $failures problem(s)" >&2
  exit 1
fi
echo "resolve-release: $passed cases pass"
