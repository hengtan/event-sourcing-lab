#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
real_rsync="$(command -v rsync)"
real_python="$(command -v python3)"
root="$(mktemp -d)"
trap 'rm -rf "$root"; git -C "$repo" worktree prune' EXIT
failures=0
passed=0

fail() { echo "FAIL $current: $*" >&2; failures=$((failures + 1)); }
expect_eq() { if [ "$1" != "$2" ]; then fail "$3: expected [$2], got [$1]"; fi; }
expect_grep() { if ! grep -Eq -- "$1" "$2"; then fail "$3: [$1] not found in $2"; echo "---- $2" >&2; cat "$2" >&2 || true; fi; }
expect_no_grep() { if grep -Eq -- "$1" "$2"; then fail "$3: [$1] found in $2"; fi; }

digest() { printf '%s' "$1" | shasum -a 256 | cut -d' ' -f1; }

make_fakes() {
  local bin="$1"
  mkdir -p "$bin"
  cat > "$bin/ssh" <<'SH'
#!/usr/bin/env bash
while [ "$#" -gt 0 ]; do
  case "$1" in
    -o) shift 2 ;;
    *) shift; break ;;
  esac
done
exec bash -c "$*"
SH
  cat > "$bin/rsync" <<SH
#!/usr/bin/env bash
args=()
for a in "\$@"; do args+=("\${a#darktube:}"); done
exec "$real_rsync" "\${args[@]}"
SH
  cat > "$bin/free" <<'SH'
#!/usr/bin/env bash
echo "              total        used        free      shared  buff/cache   available"
echo "Mem:          16000        2000       10000           0        4000       12000"
SH
  cat > "$bin/ionice" <<'SH'
#!/usr/bin/env bash
while [ "$#" -gt 0 ]; do case "$1" in -c*) shift ;; *) break ;; esac; done
exec "$@"
SH
  cat > "$bin/sleep" <<'SH'
#!/usr/bin/env bash
if [ -n "${FAKE_REAL_SLEEP:-}" ]; then exec /bin/sleep 1; fi
exit 0
SH
  cat > "$bin/gh" <<'SH'
#!/usr/bin/env bash
case "$1 $2" in
  "run list") echo "4242 $FAKE_RELEASE_SHA" ;;
  "run download")
    while [ "$#" -gt 0 ]; do if [ "$1" = -D ]; then dir="$2"; fi; shift; done
    cp "$FAKE_STATE/release.json" "$dir/release.json" ;;
  *) echo "fake gh: unexpected $*" >&2; exit 1 ;;
esac
SH
  cat > "$bin/docker" <<'SH'
#!/usr/bin/env bash
state="$FAKE_STATE"
running() { cat "$state/running" 2>/dev/null || true; }
broken() {
  local r; r="$(running)"
  if [ -z "${FAKE_IGNORE_OVERRIDE:-}" ]; then case "$r" in *override=yes*) return 0 ;; esac; fi
  [ -n "${FAKE_BROKEN_HEALTH:-}" ] && case "$r" in *"$FAKE_BROKEN_HEALTH"*) return 0 ;; esac
  return 1
}
case "$1" in
  compose)
    shift
    override=no; sub=""
    while [ "$#" -gt 0 ]; do
      case "$1" in
        --project-directory|--env-file|-p) shift 2 ;;
        -f) case "$2" in *rehearse-broken.yml) override=yes ;; esac; shift 2 ;;
        up|pull|ps|build) sub="$1"; shift; break ;;
        *) shift ;;
      esac
    done
    echo "compose $sub override=$override transfers=${LAB_IMAGE_TRANSFERS:-none}" >> "$state/docker.log"
    case "$sub" in
      up) echo "transfers=${LAB_IMAGE_TRANSFERS:-none} override=$override" > "$state/running" ;;
      pull) [ -z "${FAKE_PULL_FAIL:-}" ] || { echo "pull failed" >&2; exit 1; } ;;
    esac ;;
  exec)
    if [ "$2" = lab-edge ]; then if broken; then exit 1; fi; fi
    exit 0 ;;
  restart) echo "restart $2" >> "$state/docker.log" ;;
  ps) echo "abc123" ;;
  network) exit 0 ;;
  *) echo "fake docker: unexpected $*" >&2; exit 1 ;;
esac
SH
  cat > "$bin/python3" <<SH
#!/usr/bin/env bash
case "\${1:-}" in
  *smoke-public.py)
    echo "smoke \$1" >> "\$FAKE_STATE/smoke.log"
    r="\$(cat "\$FAKE_STATE/running" 2>/dev/null || true)"
    if [ -n "\${FAKE_BROKEN_SMOKE:-}" ]; then case "\$r" in *"\$FAKE_BROKEN_SMOKE"*) echo "FAIL smoke" >&2; exit 1 ;; esac; fi
    echo "smoke ok"; exit 0 ;;
esac
exec "$real_python" "\$@"
SH
  chmod +x "$bin"/*
}

release_json() {
  local version="$1" out="$2" sha="$3" first=1
  {
    printf '{"commit":"%s","images":{' "$sha"
    for name in accounts identity transfers bff docs study; do
      [ "$first" = 1 ] || printf ','
      first=0
      printf '"%s":"ghcr.io/hengtan/event-sourcing-lab/%s@sha256:%s"' "$name" "$name" "$(digest "$name-$version")"
    done
    printf '}}\n'
  } > "$out"
}

new_server() {
  local dir="$1"
  mkdir -p "$dir/srv" "$dir/proxy" "$dir/state"
  printf 'STUDY_BASIC_AUTH_HASH=x\nSTUDY_BASIC_AUTH_USER=study\n' > "$dir/srv/.env"
  touch "$dir/srv/.seeded"
  printf '# >>> lab (managed by scripts/deploy-vps.sh)\n' > "$dir/proxy/Caddyfile"
}

deploy() {
  local dir="$1" version="$2"; shift 2
  release_json "$version" "$dir/state/release.json" "$sha"
  local rc=0
  env PATH="$dir/bin:$PATH" LAB_DIR="$dir/srv" LAB_PROXY_DIR="$dir/proxy" LAB_SKIP_WEB=1 LAB_HEALTH_TRIES=2 LAB_WAIT_MINUTES=0 \
    FAKE_STATE="$dir/state" FAKE_RELEASE_SHA="$sha" "$@" bash "$repo/scripts/deploy-vps.sh" > "$dir/out.log" 2>&1 || rc=$?
  echo "$rc"
}

transfers_of() { grep '^LAB_IMAGE_TRANSFERS=' "$1" | sed 's/.*@sha256://'; }
target_of() { if [ -f "$1/srv/prev/images.env" ]; then transfers_of "$1/srv/prev/images.env"; else echo none; fi; }
proven_marker() { test -f "$1/srv/release.proven" && echo yes || echo no; }

scenario_count=0
scenario() {
  current="$1"
  scenario_count=$((scenario_count + 1))
  dir="$root/s$scenario_count"
  new_server "$dir"
  make_fakes "$dir/bin"
}

finish() {
  if [ "$failures" -eq "$1" ]; then passed=$((passed + 1)); echo "ok   $current"; else echo "---- deploy output of $current" >&2; cat "$dir/out.log" >&2 || true; fi
}

sha="$(git -C "$repo" rev-parse HEAD)"
a="$(digest transfers-A)"
b="$(digest transfers-B)"
c="$(digest transfers-C)"

scenario "a healthy release goes live and is recorded"
before=$failures
rc=$(deploy "$dir" A)
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "live digest"
expect_eq "$(cat "$dir/srv/release.sha")" "$sha" "release.sha"
expect_eq "$(target_of "$dir")" none "first deploy has no rollback target"
expect_eq "$(proven_marker "$dir")" yes "the live release is marked as proven"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the working snapshot is gone"
expect_grep "commit=$sha	result=ok	smoke=pass	images=.*$a" "$dir/srv/releases.log" "release log"
finish "$before"

scenario "a release that fails health rolls back to the previous digests and exits 2"
before=$failures
deploy "$dir" A >/dev/null
echo "previous console" > "$dir/srv/web/index.html"
inode_before=$(ls -id "$dir/srv/web" | awk '{print $1}')
rc=$(deploy "$dir" B FAKE_BROKEN_HEALTH="$b")
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "digest after rollback"
expect_eq "$(target_of "$dir")" none "a failed release never creates a rollback target"
expect_eq "$(proven_marker "$dir")" yes "the restored release is marked as proven again"
expect_eq "$(cat "$dir/state/running")" "transfers=ghcr.io/hengtan/event-sourcing-lab/transfers@sha256:$a override=no" "running after rollback"
expect_eq "$(cat "$dir/srv/web/index.html")" "previous console" "console restored"
expect_eq "$(ls -id "$dir/srv/web" | awk '{print $1}')" "$inode_before" "console directory keeps its inode for the edge bind mount"
expect_grep "result=failed-health	smoke=skipped	images=.*$b" "$dir/srv/releases.log" "failed line"
expect_grep "result=rolled-back	smoke=pass	images=.*$a" "$dir/srv/releases.log" "rolled-back line"
expect_eq "$(wc -l < "$dir/srv/releases.log" | tr -d ' ')" 3 "append only: ok, failed, rolled back"
expect_grep "ROLLED BACK: release $sha failed at the health gate" "$dir/out.log" "message"
finish "$before"

scenario "a release that fails the smoke rolls back and the rollback runs the previous smoke"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B FAKE_BROKEN_SMOKE="$b")
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "digest after rollback"
expect_grep "result=failed-smoke	smoke=fail	images=.*$b" "$dir/srv/releases.log" "failed line"
expect_grep "result=rolled-back	smoke=pass" "$dir/srv/releases.log" "rolled-back line"
expect_grep "prev-smoke/smoke-public.py" "$dir/state/smoke.log" "rollback smoke comes from the previous release"
finish "$before"

scenario "a failed first release has nothing to roll back to and exits 3"
before=$failures
rc=$(deploy "$dir" B FAKE_BROKEN_HEALTH="$b")
expect_eq "$rc" 3 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "the broken release is still the one on the server"
expect_grep "result=failed-health" "$dir/srv/releases.log" "failed line"
expect_no_grep "rolled-back" "$dir/srv/releases.log" "no rollback recorded"
expect_grep "no previous release on the server" "$dir/out.log" "message"
finish "$before"

scenario "when the previous release is broken too the rollback fails and exits 3"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B FAKE_BROKEN_HEALTH="sha256:")
expect_eq "$rc" 3 "exit code"
expect_grep "result=rollback-failed	smoke=skipped	images=.*$a" "$dir/srv/releases.log" "rollback-failed line"
expect_grep "ROLLBACK FAILED" "$dir/out.log" "message"
finish "$before"

scenario "a failed pull leaves the running release and puts the previous files back"
before=$failures
deploy "$dir" A >/dev/null
echo "# compose file of the previous release" >> "$dir/srv/app/deploy/vps/docker-compose.yml"
running_before=$(cat "$dir/state/running")
rc=$(deploy "$dir" B FAKE_PULL_FAIL=1)
expect_eq "$rc" 1 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "images.env untouched"
expect_eq "$(cat "$dir/state/running")" "$running_before" "stack untouched"
expect_grep "^# compose file of the previous release" "$dir/srv/app/deploy/vps/docker-compose.yml" "previous compose file back"
expect_eq "$(grep -c 'result=' "$dir/srv/releases.log")" 1 "nothing recorded for a release that never started"
finish "$before"

scenario "deploy A then deploy B makes A the rollback target only once B is proven"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B)
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live"
expect_eq "$(target_of "$dir")" "$a" "A is the rollback target"
expect_eq "$(cat "$dir/srv/prev/release.sha" 2>/dev/null || echo missing)" "$sha" "the target keeps the commit of A"
expect_eq "$(test -f "$dir/srv/prev/deploy-vps/docker-compose.yml" && echo yes || echo no)" yes "the target keeps the compose file of A"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the working snapshot is gone"
expect_grep "rollback target: $sha" "$dir/out.log" "message"
finish "$before"

scenario "a deploy that fails before the swap keeps the rollback target, so LAB_ROLLBACK=1 still brings A back"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
echo "# smoke of B" >> "$dir/srv/app/scripts/smoke-public.py"
rc=$(deploy "$dir" C FAKE_PULL_FAIL=1)
expect_eq "$rc" 1 "failed pull exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is still live"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
expect_eq "$(proven_marker "$dir")" yes "B is still marked as proven"
expect_grep "^# smoke of B$" "$dir/srv/app/scripts/smoke-public.py" "the smoke of B is back with its compose file"
rc=$(deploy "$dir" C)
expect_eq "$rc" 0 "the next deploy exit code"
expect_grep "^# smoke of B$" "$dir/srv/prev/smoke/smoke-public.py" "the new target keeps the smoke of B, not the one of the failed release"
expect_eq "$(target_of "$dir")" "$b" "B is the rollback target after C is proven"
finish "$before"

scenario "a failed pull never moves the rollback target, even when LAB_ROLLBACK=1 comes right after it"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
deploy "$dir" C FAKE_PULL_FAIL=1 >/dev/null
rc=$(deploy "$dir" C LAB_ROLLBACK=1)
expect_eq "$rc" 0 "rollback exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live after LAB_ROLLBACK=1"
expect_grep "result=manual-rollback	smoke=pass	images=.*$a" "$dir/srv/releases.log" "manual rollback line"
finish "$before"

scenario "an automatic rollback keeps the rollback target, so LAB_ROLLBACK=1 afterwards goes one release further back and a second one refuses"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
rc=$(deploy "$dir" C FAKE_BROKEN_HEALTH="$c")
expect_eq "$rc" 2 "automatic rollback exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live again"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
rc=$(deploy "$dir" C LAB_ROLLBACK=1)
expect_eq "$rc" 0 "on-demand rollback exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live"
rc=$(deploy "$dir" C LAB_ROLLBACK=1)
expect_eq "$rc" 1 "second on-demand rollback exit code"
expect_grep "a rollback would change nothing" "$dir/out.log" "message"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is still live"
finish "$before"

scenario "a failed first release never becomes the rollback target"
before=$failures
rc=$(deploy "$dir" B FAKE_BROKEN_HEALTH="$b")
expect_eq "$rc" 3 "broken first release exit code"
expect_eq "$(proven_marker "$dir")" no "the broken release is not marked as proven"
rc=$(deploy "$dir" C)
expect_eq "$rc" 0 "next release exit code"
expect_eq "$(target_of "$dir")" none "the broken release is not a rollback target"
expect_grep "rollback target unchanged" "$dir/out.log" "message"
rc=$(deploy "$dir" C LAB_ROLLBACK=1)
expect_eq "$rc" 1 "rollback exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$c" "C is still live"
expect_grep "nothing to roll back to" "$dir/out.log" "message"
finish "$before"

scenario "redeploying the live release keeps the rollback target"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
rc=$(deploy "$dir" B)
expect_eq "$rc" 0 "exit code"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
expect_grep "rollback target unchanged" "$dir/out.log" "message"
finish "$before"

scenario "a release built on the server or changed by a docs deploy never becomes the rollback target"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1)
expect_eq "$rc" 0 "emergency build exit code"
expect_eq "$(test -f "$dir/srv/images.env" && echo yes || echo no)" no "no images.env for a stack built on the server"
expect_eq "$(target_of "$dir")" "$a" "A is the rollback target"
rc=$(deploy "$dir" B)
expect_eq "$rc" 0 "digest deploy exit code"
expect_eq "$(target_of "$dir")" "$a" "the stack built on the server did not replace A as the target"
sed -i.bak '/^LAB_IMAGE_DOCS=/d; /^LAB_IMAGE_STUDY=/d' "$dir/srv/images.env"
rm -f "$dir/srv/images.env.bak"
rc=$(deploy "$dir" C FAKE_BROKEN_HEALTH="$c")
expect_eq "$rc" 2 "a failed deploy rolls back to the release changed by the docs deploy"
expect_eq "$(proven_marker "$dir")" yes "that release passed its smoke again and is marked as proven"
rc=$(deploy "$dir" C)
expect_eq "$rc" 0 "deploy after a docs deploy exit code"
expect_eq "$(target_of "$dir")" "$a" "the release changed by the docs deploy did not replace A as the target, proven or not"
rc=$(deploy "$dir" C LAB_ROLLBACK=1)
expect_eq "$rc" 0 "rollback exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live"
finish "$before"

scenario "a failed on-demand rollback puts the release it replaced back and exits 2"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
rc=$(deploy "$dir" B LAB_ROLLBACK=1 FAKE_BROKEN_HEALTH="$a")
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live again"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
expect_eq "$(proven_marker "$dir")" yes "B is marked as proven again"
expect_grep "result=manual-rollback-failed	smoke=skipped	images=.*$a" "$dir/srv/releases.log" "failed rollback line"
expect_grep "result=manual-rollback-undone	smoke=pass	images=.*$b" "$dir/srv/releases.log" "undone line"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the working snapshot is gone"
finish "$before"

scenario "an on-demand rollback whose target and replaced release both fail exits 3 and keeps the snapshot"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
rc=$(deploy "$dir" B LAB_ROLLBACK=1 FAKE_BROKEN_HEALTH="sha256:")
expect_eq "$rc" 3 "exit code"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
expect_eq "$(transfers_of "$dir/srv/running/images.env" 2>/dev/null || echo missing)" "$b" "the snapshot of B is kept for a person"
expect_eq "$(proven_marker "$dir")" no "the unhealthy release is not marked as proven"
expect_grep "needs a person" "$dir/out.log" "message"
finish "$before"

scenario "an interrupted promotion leaves the old rollback target in place"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
expect_eq "$(target_of "$dir")" "$a" "A is the rollback target before the interruption"
if [ -d "$dir/srv/prev" ]; then mv "$dir/srv/prev" "$dir/srv/prev.old"; fi
rc=$(deploy "$dir" B LAB_ROLLBACK=1)
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live"
expect_eq "$(test -e "$dir/srv/prev.old" && echo yes || echo no)" no "the moved target was put back"
finish "$before"

scenario "LAB_ROLLBACK=1 puts the previous release back on demand"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live"
rc=$(deploy "$dir" B LAB_ROLLBACK=1)
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live again"
expect_grep "result=manual-rollback	smoke=pass	images=.*$a" "$dir/srv/releases.log" "manual rollback line"
expect_eq "$(target_of "$dir")" "$a" "the rollback target is not moved by the rollback"
expect_eq "$(proven_marker "$dir")" yes "A is marked as proven"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the working snapshot is gone"
finish "$before"

scenario "LAB_ROLLBACK=1 without a previous release refuses"
before=$failures
rc=$(deploy "$dir" A LAB_ROLLBACK=1)
expect_eq "$rc" 1 "exit code"
expect_grep "nothing to roll back to" "$dir/out.log" "message"
finish "$before"

scenario "LAB_REHEARSE_BROKEN=1 breaks the live release through an override and the rollback brings it back"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" A LAB_REHEARSE_BROKEN=1)
expect_eq "$rc" 2 "exit code"
expect_grep "compose up override=yes" "$dir/state/docker.log" "the rehearsal started with the override"
expect_eq "$(tail -n 1 "$dir/state/docker.log" | grep -c 'override=no' || true)" 1 "the rollback started without it"
expect_eq "$(test -f "$dir/srv/rehearse-broken.yml" && echo yes || echo no)" no "override removed"
expect_grep "result=failed-health" "$dir/srv/releases.log" "failed line"
expect_grep "result=rolled-back	smoke=pass	images=.*$a" "$dir/srv/releases.log" "rolled-back line"
finish "$before"

scenario "a rehearsal whose override breaks nothing still rolls back and exits 1"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" A LAB_REHEARSE_BROKEN=1 FAKE_IGNORE_OVERRIDE=1)
expect_eq "$rc" 1 "exit code"
expect_grep "result=failed-rehearsal-not-broken	smoke=pass" "$dir/srv/releases.log" "failed line"
expect_grep "result=rolled-back	smoke=pass" "$dir/srv/releases.log" "rolled-back line"
expect_eq "$(tail -n 1 "$dir/state/docker.log" | grep -c 'override=no' || true)" 1 "running without the override"
expect_grep "the rehearsal proved nothing" "$dir/out.log" "message"
expect_eq "$(target_of "$dir")" none "a rehearsal never creates a rollback target"
expect_eq "$(proven_marker "$dir")" yes "the live release is marked as proven again"
finish "$before"

scenario "LAB_REHEARSE_BROKEN=1 refuses a release that is not the live one"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B LAB_REHEARSE_BROKEN=1)
expect_eq "$rc" 1 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "nothing changed"
expect_grep "redeploys only the release that is live now" "$dir/out.log" "message"
finish "$before"

scenario "a rehearsal keeps the real rollback target, so LAB_ROLLBACK=1 afterwards still brings the release before it back"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
rc=$(deploy "$dir" B LAB_REHEARSE_BROKEN=1)
expect_eq "$rc" 2 "rehearsal exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live again after the rehearsal"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
expect_eq "$(cat "$dir/srv/prev/release.sha" 2>/dev/null || echo missing)" "$sha" "prev keeps the files of A"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the rehearsal snapshot is gone"
rc=$(deploy "$dir" B LAB_ROLLBACK=1)
expect_eq "$rc" 0 "rollback exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live after LAB_ROLLBACK=1"
expect_grep "result=manual-rollback	smoke=pass	images=.*$a" "$dir/srv/releases.log" "manual rollback line"
finish "$before"

scenario "LAB_ROLLBACK=1 after an automatic rollback of the second release refuses, because no proven release ran before the first one"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B FAKE_BROKEN_HEALTH="$b" >/dev/null
lines_before=$(wc -l < "$dir/srv/releases.log" | tr -d ' ')
rc=$(deploy "$dir" B LAB_ROLLBACK=1)
expect_eq "$rc" 1 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is still live"
expect_grep "nothing to roll back to" "$dir/out.log" "message"
expect_no_grep "rolled back on demand" "$dir/out.log" "no success claimed"
expect_eq "$(wc -l < "$dir/srv/releases.log" | tr -d ' ')" "$lines_before" "nothing recorded"
finish "$before"

scenario "a second LAB_ROLLBACK=1 refuses instead of reporting a rollback that changed nothing"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
deploy "$dir" B LAB_ROLLBACK=1 >/dev/null
rc=$(deploy "$dir" B LAB_ROLLBACK=1)
expect_eq "$rc" 1 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is still live"
expect_grep "a rollback would change nothing" "$dir/out.log" "message"
expect_eq "$(grep -c 'result=manual-rollback' "$dir/srv/releases.log")" 1 "one manual rollback recorded"
finish "$before"

scenario "the recovery message counts from the swap of images.env, not from the start of the rollback"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B FAKE_BROKEN_HEALTH="$b" FAKE_REAL_SLEEP=1)
expect_eq "$rc" 2 "exit code"
expect_grep "ran the failed release for [0-9]+ s, from the swap of images.env" "$dir/out.log" "message"
outage=$(sed -nE 's/.*ran the failed release for ([0-9]+) s.*/\1/p' "$dir/out.log")
rollback=$(sed -nE 's/.*the rollback itself took ([0-9]+) s.*/\1/p' "$dir/out.log")
if [ -z "$outage" ] || [ -z "$rollback" ] || [ "$outage" -lt 2 ] || [ "$outage" -le "$rollback" ]; then
  fail "outage [$outage] must cover the two failed health waits (2 s) and exceed the rollback [$rollback]"
fi
finish "$before"

scenario "the rollback runs the smoke wrapper of the previous release, not the one in the operator's tree"
before=$failures
deploy "$dir" A >/dev/null
printf '#!/usr/bin/env bash\necho "kept wrapper" >> "$FAKE_STATE/smoke.log"\nexec python3 "$(dirname "$0")/smoke-public.py" "$@"\n' > "$dir/srv/app/scripts/smoke-public.sh"
rc=$(deploy "$dir" B FAKE_BROKEN_SMOKE="$b")
expect_eq "$rc" 2 "exit code"
expect_grep "^kept wrapper$" "$dir/state/smoke.log" "wrapper of the previous release"
finish "$before"

scenario "a failed pull on a stack built on the server still puts the previous files back"
before=$failures
mkdir -p "$dir/srv/app/deploy/vps"
echo "# compose file of the stack built on the server" > "$dir/srv/app/deploy/vps/docker-compose.yml"
rc=$(deploy "$dir" B FAKE_PULL_FAIL=1)
expect_eq "$rc" 1 "exit code"
expect_eq "$(test -f "$dir/srv/images.env" && echo yes || echo no)" no "images.env still absent"
expect_eq "$(cat "$dir/srv/app/deploy/vps/docker-compose.yml")" "# compose file of the stack built on the server" "previous compose file back"
finish "$before"

scenario "a healthy release whose log line cannot be written still exits 0 and says so"
before=$failures
mkdir -p "$dir/srv/releases.log"
rc=$(deploy "$dir" A)
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live"
expect_grep "could not be appended to .*releases.log" "$dir/out.log" "message"
finish "$before"

echo
if [ "$failures" -ne 0 ]; then
  echo "$failures check(s) failed, $passed scenario(s) passed" >&2
  exit 1
fi
echo "$passed scenarios passed"
