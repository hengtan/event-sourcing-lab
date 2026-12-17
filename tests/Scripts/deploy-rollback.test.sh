#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
real_rsync="$(command -v rsync)"
real_python="$(command -v python3)"
real_sed="$(command -v sed)"
real_git="$(command -v git)"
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
if [ -n "${FAKE_SSH_FAIL_MATCH:-}" ] && [[ "$*" == *"$FAKE_SSH_FAIL_MATCH"* ]]; then
  echo "ssh: connect to host darktube port 22: Network is unreachable" >&2
  exit 255
fi
if [ -n "${FAKE_SSH_FAIL_STDIN:-}" ] && [[ "$*" == *"bash -s"* ]]; then
  script=$(mktemp)
  cat > "$script"
  if grep -qF -- "$FAKE_SSH_FAIL_STDIN" "$script"; then
    rm -f "$script"
    echo "ssh: connection to darktube closed" >&2
    exit 255
  fi
  rc=0
  bash -c "$*" < "$script" || rc=$?
  rm -f "$script"
  exit "$rc"
fi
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
  "run list") case "$*" in *"--json headSha "* | *"--json headSha,conclusion "*) echo "$FAKE_RELEASE_SHA" ;; *) echo "4242 $FAKE_RELEASE_SHA" ;; esac ;;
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
      build)
        echo "build started" >> "$state/build.log"
        if [ -n "${FAKE_BUILD_SLOW:-}" ]; then /bin/sleep 30; fi
        [ -z "${FAKE_BUILD_FAIL:-}" ] || { echo "fake build failed after the first image" >&2; exit 1; } ;;
    esac ;;
  exec)
    if [ "$2" = lab-edge ]; then if broken; then exit 1; fi; fi
    exit 0 ;;
  restart) echo "restart $2" >> "$state/docker.log" ;;
  run)
    mounted() { local want="$1" prev=""; for a in "$@"; do if [ "$prev" = -v ]; then case "$a" in *":$want"|*":$want:ro") echo "${a%%:$want*}" ;; esac; fi; prev="$a"; done; }
    case "$*" in
      */smoke/smoke-public.py*)
        smoke=$(mounted /smoke "$@")
        echo "smoke $smoke/smoke-public.py in a container" >> "$state/smoke.log"
        r="$(running)"
        if [ -n "${FAKE_BROKEN_SMOKE:-}" ]; then case "$r" in *"$FAKE_BROKEN_SMOKE"*) echo "FAIL smoke" >&2; exit 1 ;; esac; fi
        echo "smoke ok"; exit 0 ;;
    esac
    if [ -n "${FAKE_DOCKER_RUN_FAIL:-}" ]; then echo "fake docker run failed" >&2; exit 1; fi ;;
  ps)
    case "$*" in
      *com.docker.compose.project=lab*) printf 'svc-%s\n' accounts-api identity transfers bff docs study edge ;;
      *) echo "abc123" ;;
    esac ;;
  inspect)
    case "$*" in
      *com.docker.compose.service*) echo "${*: -1}" | sed 's/^svc-//' ;;
      *ReadonlyRootfs*)
        readonly=true
        if [ -n "${FAKE_UNHARDENED:-}" ]; then case "$(running)" in *"$FAKE_UNHARDENED"*) readonly=false ;; esac; fi
        echo "$readonly [\"ALL\"] null [\"no-new-privileges:true\"] 256 268435456 false" ;;
      *) echo "fake docker: unexpected $*" >&2; exit 1 ;;
    esac ;;
  top) printf 'PID UID\n1 1000\n' ;;
  pull)
    ref="${*: -1}"
    key=$(printf '%s' "${ref##*/}" | tr ':@' '__')
    if [ -n "${FAKE_REGISTRY_DOWN:-}" ]; then echo 'Error response from daemon: Get "https://ghcr.io/v2/": dial tcp: lookup ghcr.io: no such host' >&2; exit 1; fi
    if [ ! -d "$state/registry/$key" ]; then echo "Error response from daemon: manifest unknown" >&2; exit 1; fi
    echo "$ref" >> "$state/pulled"
    if [ -n "${FAKE_HOLD_ON_PULL:-}" ]; then echo "$FAKE_HOLD_ON_PULL" > "$FAKE_HOLD_FILE"; fi
    echo "$ref" ;;
  create)
    key=$(printf '%s' "${2##*/}" | tr ':@' '__')
    mkdir -p "$state/containers"
    id="c$(ls "$state/containers" | wc -l | tr -d ' ')-$$"
    echo "$key" > "$state/containers/$id"
    echo "$id" ;;
  cp)
    id="${2%%:*}"; from="${2#*:}"; from="${from%/.}"
    src="$state/registry/$(cat "$state/containers/$id")$from"
    [ -d "$src" ] || { echo "Error response from daemon: Could not find the file $from in container $id" >&2; exit 1; }
    cp -Rp "$src/." "$3" ;;
  rm) rm -f "$state/containers/${*: -1}" ;;
  rmi) ;;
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
  cat > "$bin/curl" <<'SH'
#!/usr/bin/env bash
url="${*: -1}"
case "$url" in
  */estudo/*|*/estudo/api) printf 401 ;;
  *) printf 200 ;;
esac
SH
  cat > "$bin/npm" <<'SH'
#!/usr/bin/env bash
case "$1" in
  ci) mkdir -p node_modules ;;
  run)
    mkdir -p dist/assets
    echo "${FAKE_CONSOLE:-console}" > dist/index.html
    printf '%s\n' "${VITE_LAB_DEMO_GUIDE_URL:-}" "${VITE_LAB_DEMO_GUIDE_URL_PT:-}" > dist/assets/index.js ;;
esac
SH
  cat > "$bin/pgrep" <<'SH'
#!/usr/bin/env bash
exit 1
SH
  cat > "$bin/git" <<SH
#!/usr/bin/env bash
if [ -n "\${FAKE_PRUNE_FAIL:-}" ] && [ "\${1:-} \${2:-}" = "worktree prune" ]; then echo "fake git: prune failed" >&2; exit 1; fi
exec "$real_git" "\$@"
SH
  cat > "$bin/sed" <<SH
#!/usr/bin/env bash
if [ "\${1:-}" = -i ] && ! "$real_sed" --version >/dev/null 2>&1; then shift; exec "$real_sed" -i '' "\$@"; fi
exec "$real_sed" "\$@"
SH
  if ! command -v flock >/dev/null; then
    cat > "$bin/flock" <<SH
#!/usr/bin/env bash
wait=0; nonblock=0
while [ "\$#" -gt 1 ]; do case "\$1" in -w) wait="\$2"; shift 2 ;; -n) nonblock=1; shift ;; *) shift ;; esac; done
exec "$real_python" -c '
import fcntl, sys, time
fd, wait, nonblock = int(sys.argv[1]), float(sys.argv[2]), sys.argv[3] == "1"
deadline = time.time() + wait
while True:
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        sys.exit(0)
    except OSError:
        if nonblock or time.time() >= deadline:
            sys.exit(1)
        time.sleep(0.2)
' "\$1" "\$wait" "\$nonblock"
SH
  fi
  chmod +x "$bin"/*
}

release_json() {
  local version="$1" out="$2" sha="$3" first=1
  {
    printf '{"commit":"%s","images":{' "$sha"
    for name in accounts identity transfers bff docs study ledger; do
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
  env PATH="$dir/bin:$PATH" LAB_DIR="$dir/srv" LAB_PROXY_DIR="$dir/proxy" LAB_SKIP_WEB=1 LAB_HEALTH_TRIES=2 LAB_WAIT_MINUTES=0 LAB_DIRECT=1 \
    FAKE_STATE="$dir/state" FAKE_RELEASE_SHA="$sha" "$@" bash "$repo/scripts/deploy-vps.sh" > "$dir/out.log" 2>&1 || rc=$?
  echo "$rc"
}

docs_deploy() {
  local dir="$1"; shift
  local rc=0
  env PATH="$dir/bin:$PATH" LAB_DIR="$dir/srv" LAB_PROXY_DIR="$dir/proxy" LAB_HEALTH_TRIES=2 LAB_WAIT_MINUTES=0 \
    FAKE_STATE="$dir/state" DOCS_DEPLOY_SKIP_CHECK=1 "$@" bash "$repo/scripts/deploy-docs-vps.sh" > "$dir/out.log" 2>&1 || rc=$?
  echo "$rc"
}

signal_run() {
  local dir="$1" script="$2" version="$3" marker="$4" sig="$5"; shift 5
  release_json "$version" "$dir/state/release.json" "$sha"
  env PATH="$dir/bin:$PATH" LAB_DIR="$dir/srv" LAB_PROXY_DIR="$dir/proxy" LAB_SKIP_WEB=1 LAB_HEALTH_TRIES=2 LAB_WAIT_MINUTES=0 LAB_DIRECT=1 \
    FAKE_STATE="$dir/state" FAKE_RELEASE_SHA="$sha" DOCS_DEPLOY_SKIP_CHECK=1 "$@" \
    "$real_python" - "$repo/scripts/$script" "$dir/out.log" "$marker" "$sig" <<'PY'
import os, signal, subprocess, sys, time
script, log, marker, sig = sys.argv[1:5]
with open(log, "w") as out:
    p = subprocess.Popen(["bash", script], stdout=out, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True)
    deadline = time.time() + 600
    while time.time() < deadline and p.poll() is None:
        with open(log) as f:
            if marker in f.read():
                break
        time.sleep(0.2)
    time.sleep(2)
    if p.poll() is None:
        os.killpg(p.pid, getattr(signal, "SIG" + sig))
    print(p.wait())
PY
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

scenario "a release that runs a container that is not hardened fails the deploy and rolls back"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B FAKE_UNHARDENED="$b")
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live again"
expect_grep "FAIL accounts-api: writable-root" "$dir/out.log" "the hardening check names the container and the gap"
expect_grep "result=failed-hardening	smoke=fail	images=.*$b" "$dir/srv/releases.log" "failed line"
expect_grep "result=rolled-back	smoke=pass	images=.*$a" "$dir/srv/releases.log" "rolled-back line"
finish "$before"

scenario "a proven release from before the ledger image still becomes the rollback target"
before=$failures
deploy "$dir" A >/dev/null
grep -v '^LAB_IMAGE_LEDGER=' "$dir/srv/images.env" > "$dir/state/images.env" && mv "$dir/state/images.env" "$dir/srv/images.env"
grep -v 'LAB_IMAGE_LEDGER' "$dir/srv/app/deploy/vps/docker-compose.yml" > "$dir/state/compose.yml" && mv "$dir/state/compose.yml" "$dir/srv/app/deploy/vps/docker-compose.yml"
{ cat "$dir/srv/images.env"; printf 'release=%s\n' "$(cat "$dir/srv/release.sha")"; } > "$dir/srv/release.proven"
rc=$(deploy "$dir" B)
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live"
expect_eq "$(target_of "$dir")" "$a" "A, which pins every image its own compose file names, is the rollback target"
expect_no_grep "^LAB_IMAGE_LEDGER=" "$dir/srv/prev/images.env" "the target is the release from before the ledger image"
rc=$(deploy "$dir" A LAB_ROLLBACK=1)
expect_eq "$rc" 0 "LAB_ROLLBACK=1 goes back to it"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live again"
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

scenario "LAB_ROLLBACK=1 whose snapshot of the live release fails changes nothing and exits 1"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
running_before=$(cat "$dir/state/running")
lines_before=$(wc -l < "$dir/srv/releases.log" | tr -d ' ')
rc=$(deploy "$dir" B LAB_ROLLBACK=1 FAKE_BROKEN_HEALTH="$a" FAKE_SSH_FAIL_STDIN="mv running.tmp running")
expect_eq "$rc" 1 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is still live"
expect_eq "$(cat "$dir/state/running")" "$running_before" "the stack was not touched"
expect_eq "$(proven_marker "$dir")" yes "B is still marked as proven"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
expect_eq "$(wc -l < "$dir/srv/releases.log" | tr -d ' ')" "$lines_before" "nothing recorded"
expect_grep "nothing was rolled back and $sha is still live" "$dir/out.log" "message"
expect_no_grep "Roll back from" "$dir/out.log" "the rollback never started"
finish "$before"

scenario "LAB_ROLLBACK=1 stopped by Ctrl-C puts back the release it replaced and exits 2"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
rc=$(signal_run "$dir" deploy-vps.sh B "Roll back from" INT LAB_ROLLBACK=1 FAKE_BROKEN_HEALTH="$a" LAB_HEALTH_TRIES=30 FAKE_REAL_SLEEP=1)
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live again"
expect_eq "$(cat "$dir/state/running")" "transfers=ghcr.io/hengtan/event-sourcing-lab/transfers@sha256:$b override=no" "the stack runs B"
expect_eq "$(proven_marker "$dir")" yes "B is marked as proven again"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the working snapshot is gone once B is back"
expect_eq "$(test -e "$dir/srv/.deploy.lock" && echo yes || echo no)" no "the lock is released"
expect_grep "result=manual-rollback-interrupted	smoke=skipped" "$dir/srv/releases.log" "interrupted line"
expect_grep "result=manual-rollback-undone	smoke=pass	images=.*$b" "$dir/srv/releases.log" "undone line"
expect_grep "LAB_ROLLBACK=1 STOPPED: $sha is live again" "$dir/out.log" "message"
finish "$before"

scenario "a deploy stopped by SIGTERM during the health wait rolls back and exits 2"
before=$failures
deploy "$dir" A >/dev/null
rc=$(signal_run "$dir" deploy-vps.sh B "Start the stack" TERM FAKE_BROKEN_HEALTH="$b" LAB_HEALTH_TRIES=30 FAKE_REAL_SLEEP=1)
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live again"
expect_eq "$(proven_marker "$dir")" yes "A is marked as proven again"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the working snapshot is gone"
expect_grep "result=rolled-back	smoke=pass	images=.*$a" "$dir/srv/releases.log" "rolled-back line"
finish "$before"

scenario "a deploy that stops before the swap and cannot put the files back exits 3, keeps the release it replaced and never promotes it with the wrong files"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B LAB_SKIP_WEB= FAKE_CONSOLE="console of B" >/dev/null
expect_eq "$(cat "$dir/srv/web/index.html")" "console of B" "the console of B is live"
echo "# compose of B" >> "$dir/srv/app/deploy/vps/docker-compose.yml"
echo "# smoke of B" >> "$dir/srv/app/scripts/smoke-public.py"
rc=$(deploy "$dir" C FAKE_PULL_FAIL=1 FAKE_SSH_FAIL_MATCH="WHAT=files" LAB_SKIP_WEB= FAKE_CONSOLE="console of C")
expect_eq "$rc" 3 "failed put-back exit code"
expect_grep "PUT-BACK FAILED" "$dir/out.log" "the failed put-back is reported"
expect_grep "KEPT: the release that was live when this run started, $sha, stays in" "$dir/out.log" "the kept release is announced"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "the digests of B were never swapped"
expect_eq "$(proven_marker "$dir")" no "B with the files of C is not marked as proven"
expect_no_grep "^# compose of B$" "$dir/srv/app/deploy/vps/docker-compose.yml" "the live compose file is the one of C"
expect_eq "$(cat "$dir/srv/web/index.html")" "console of B" "the console of C is synced only after the swap, so the live console is still the one of B"
expect_grep "^# compose of B$" "$dir/srv/running/deploy-vps/docker-compose.yml" "the compose file of B is kept"
rc=$(deploy "$dir" C)
expect_eq "$rc" 1 "the next deploy refuses to overwrite the kept release"
expect_grep "an earlier run kept because it did not finish" "$dir/out.log" "refusal message"
expect_grep "^# compose of B$" "$dir/srv/running/deploy-vps/docker-compose.yml" "the kept release survives the refused deploy"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
rc=$(deploy "$dir" C LAB_RESTORE_KEPT=1)
expect_eq "$rc" 0 "LAB_RESTORE_KEPT=1 exit code"
expect_grep "^# compose of B$" "$dir/srv/app/deploy/vps/docker-compose.yml" "the compose file of B is back"
expect_grep "^# smoke of B$" "$dir/srv/app/scripts/smoke-public.py" "the smoke of B is back"
expect_eq "$(proven_marker "$dir")" yes "B is proven again after its checks"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the kept copy is gone once B is back"
expect_grep "result=kept-restored	smoke=pass	images=.*$b" "$dir/srv/releases.log" "kept-restored line"
rc=$(deploy "$dir" C)
expect_eq "$rc" 0 "the deploy after the restore exit code"
expect_eq "$(target_of "$dir")" "$b" "B is the rollback target after C is proven"
expect_grep "^# compose of B$" "$dir/srv/prev/deploy-vps/docker-compose.yml" "the target keeps the compose file of B"
expect_grep "^# smoke of B$" "$dir/srv/prev/smoke/smoke-public.py" "the target keeps the smoke of B"
finish "$before"

scenario "the release kept after a rollback that could not put it back survives LAB_ROLLBACK=1, and LAB_RESTORE_KEPT=1 brings it back"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
rc=$(deploy "$dir" C FAKE_BROKEN_HEALTH="$c" FAKE_SSH_FAIL_MATCH="SLOT=running WHAT=all")
expect_eq "$rc" 3 "failed rollback exit code"
expect_grep "the release it replaced is not live again: its digests and files could not be put back" "$dir/out.log" "the message says the put-back failed, not the health checks"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$c" "C is still on the server"
expect_eq "$(transfers_of "$dir/srv/running/images.env" 2>/dev/null || echo missing)" "$b" "B is kept"
rc=$(deploy "$dir" C LAB_ROLLBACK=1)
expect_eq "$rc" 1 "LAB_ROLLBACK=1 refuses while B is kept"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$c" "C is still on the server"
expect_eq "$(transfers_of "$dir/srv/running/images.env" 2>/dev/null || echo missing)" "$b" "B is still kept"
rc=$(deploy "$dir" C LAB_RESTORE_KEPT=1)
expect_eq "$rc" 0 "LAB_RESTORE_KEPT=1 exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live again"
expect_eq "$(proven_marker "$dir")" yes "B is marked as proven"
expect_eq "$(target_of "$dir")" "$a" "the rollback target still holds A"
rc=$(deploy "$dir" C LAB_ROLLBACK=1)
expect_eq "$rc" 0 "LAB_ROLLBACK=1 after the restore exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live"
finish "$before"

scenario "LAB_RESTORE_KEPT=1 refuses when nothing is kept, and a kept release that fails its checks stays kept with exit 3"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" A LAB_RESTORE_KEPT=1)
expect_eq "$rc" 1 "nothing kept exit code"
expect_grep "there is no .*/running on the server, so there is nothing to put back" "$dir/out.log" "message"
deploy "$dir" B >/dev/null
deploy "$dir" C FAKE_BROKEN_HEALTH="$c" FAKE_SSH_FAIL_MATCH="SLOT=running WHAT=all" >/dev/null
rc=$(deploy "$dir" C LAB_RESTORE_KEPT=1 FAKE_BROKEN_HEALTH="$b")
expect_eq "$rc" 3 "unhealthy kept release exit code"
expect_grep "LAB_RESTORE_KEPT=1 FAILED" "$dir/out.log" "message"
expect_eq "$(transfers_of "$dir/srv/running/images.env" 2>/dev/null || echo missing)" "$b" "B is still kept"
expect_eq "$(proven_marker "$dir")" no "nothing is marked as proven"
finish "$before"

scenario "a snapshot left by an earlier run is removed when the live release is the same or proven, so it never blocks a deploy"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B FAKE_BROKEN_HEALTH="sha256:")
expect_eq "$rc" 3 "both broken exit code"
expect_eq "$(test -d "$dir/srv/running" && echo yes || echo no)" yes "the snapshot of A is kept"
rc=$(deploy "$dir" C)
expect_eq "$rc" 0 "the next deploy is not blocked by a copy of the live release"
expect_grep "it holds the same digests and files as the live release" "$dir/out.log" "message"
deploy "$dir" B >/dev/null
expect_eq "$(target_of "$dir")" "$c" "C is the rollback target"
cp -Rp "$dir/srv/prev" "$dir/srv/running"
rc=$(deploy "$dir" A)
expect_eq "$rc" 0 "the next deploy is not blocked by a stale copy while the live release is proven"
expect_grep "the live release passed its health checks and smoke, so nothing needs it" "$dir/out.log" "message"
expect_eq "$(target_of "$dir")" "$b" "B, the proven release A replaced, is the rollback target"
finish "$before"

scenario "a failed first deploy by digest over a stack built on the server rolls back to that stack and exits 2"
before=$failures
rc=$(deploy "$dir" A LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1)
expect_eq "$rc" 0 "build on the server exit code"
echo "# compose of the stack built on the server" >> "$dir/srv/app/deploy/vps/docker-compose.yml"
rc=$(deploy "$dir" C FAKE_BROKEN_HEALTH="$c")
expect_eq "$rc" 2 "exit code"
expect_eq "$(test -f "$dir/srv/images.env" && echo yes || echo no)" no "images.env is gone, so compose starts the images built on the server"
expect_eq "$(cat "$dir/state/running")" "transfers=none override=no" "the stack runs the images built on the server"
expect_grep "^# compose of the stack built on the server$" "$dir/srv/app/deploy/vps/docker-compose.yml" "its compose file is back"
expect_eq "$(proven_marker "$dir")" yes "the stack built on the server is proven again"
expect_eq "$(target_of "$dir")" none "it never becomes the rollback target"
expect_grep "result=rolled-back	smoke=pass	images=none, built on the server" "$dir/srv/releases.log" "rolled-back line"
expect_grep "starts again from its lab/\*:local images" "$dir/out.log" "message"
finish "$before"

scenario "a failed build on the server over a stack built on the server exits 3 instead of claiming a rollback"
before=$failures
deploy "$dir" A LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1 >/dev/null
rc=$(deploy "$dir" A LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1 FAKE_BROKEN_HEALTH="transfers=none")
expect_eq "$rc" 3 "exit code"
expect_grep "this deploy rebuilt the lab/\*:local images that stack ran" "$dir/out.log" "message"
expect_no_grep "result=rollback-failed" "$dir/srv/releases.log" "no rollback was attempted"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "the useless snapshot is gone"
finish "$before"

scenario "LAB_REHEARSE_BROKEN=1 after a docs deploy refuses and says why"
before=$failures
deploy "$dir" A >/dev/null
sed -i.bak '/^LAB_IMAGE_DOCS=/d; /^LAB_IMAGE_STUDY=/d' "$dir/srv/images.env"
rm -f "$dir/srv/images.env.bak"
rc=$(deploy "$dir" A LAB_REHEARSE_BROKEN=1)
expect_eq "$rc" 1 "exit code"
expect_grep "a docs deploy changed it" "$dir/out.log" "message"
finish "$before"

scenario "a docs deploy takes the proven mark away, and one whose rollback cannot put the compose file back exits 3"
before=$failures
deploy "$dir" A >/dev/null
deploy "$dir" B >/dev/null
echo "# compose of B" >> "$dir/srv/app/deploy/vps/docker-compose.yml"
rc=$(docs_deploy "$dir" FAKE_DOCKER_RUN_FAIL=1)
expect_eq "$rc" 1 "clean docs rollback exit code"
expect_grep "^# compose of B$" "$dir/srv/app/deploy/vps/docker-compose.yml" "the compose file of B is back"
expect_grep "result=docs-rolled-back" "$dir/srv/releases.log" "docs-rolled-back line"
expect_eq "$(proven_marker "$dir")" no "a release a docs deploy touched is not proven"
rc=$(docs_deploy "$dir" FAKE_DOCKER_RUN_FAIL=1 FAKE_SSH_FAIL_MATCH="Caddyfile $dir/srv/app/deploy")
expect_eq "$rc" 3 "incomplete docs rollback exit code"
expect_grep "DOCS ROLLBACK INCOMPLETE: could not put back the Caddyfile and the compose file" "$dir/out.log" "message"
expect_grep "result=docs-rollback-failed" "$dir/srv/releases.log" "docs-rollback-failed line"
expect_no_grep "^# compose of B$" "$dir/srv/app/deploy/vps/docker-compose.yml" "the compose file of the docs deploy stayed"
rc=$(deploy "$dir" C)
expect_eq "$rc" 0 "the next deploy exit code"
expect_eq "$(target_of "$dir")" "$a" "B with the compose file of the docs deploy never becomes the rollback target"
expect_grep "rollback target unchanged" "$dir/out.log" "message"
finish "$before"

scenario "a docs deploy whose log line cannot be written still exits 0 and says so"
before=$failures
deploy "$dir" A >/dev/null
rm -f "$dir/srv/releases.log"
mkdir -p "$dir/srv/releases.log"
rc=$(docs_deploy "$dir")
expect_eq "$rc" 0 "exit code"
expect_grep "the line could not be appended to .*releases.log" "$dir/out.log" "message"
expect_no_grep "^LAB_IMAGE_DOCS=" "$dir/srv/images.env" "docs runs the image built on the server"
expect_eq "$(proven_marker "$dir")" no "the release it changed is no longer proven"
finish "$before"

scenario "a docs deploy stopped by SIGTERM rolls back"
before=$failures
deploy "$dir" A >/dev/null
echo "# compose of A" >> "$dir/srv/app/deploy/vps/docker-compose.yml"
rc=$(signal_run "$dir" deploy-docs-vps.sh A "Start only docs, study and the edge" TERM FAKE_BROKEN_HEALTH="$a" LAB_HEALTH_TRIES=30 FAKE_REAL_SLEEP=1)
expect_eq "$rc" 143 "exit code"
expect_grep "^# compose of A$" "$dir/srv/app/deploy/vps/docker-compose.yml" "the compose file of A is back"
expect_grep "result=docs-rolled-back" "$dir/srv/releases.log" "docs-rolled-back line"
expect_eq "$(test -e "$dir/srv/.deploy.lock" && echo yes || echo no)" no "the lock is released"
finish "$before"

scenario "a build on the server that fails partway leaves the stack it replaced unproven, and a later failed deploy by digest refuses to roll back to it"
before=$failures
rc=$(deploy "$dir" A LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1)
expect_eq "$rc" 0 "first build on the server exit code"
expect_eq "$(proven_marker "$dir")" yes "the stack built on the server is proven"
expect_eq "$(test -e "$dir/srv/local-images.rebuilt" && echo yes || echo no)" no "a proven build clears the rebuilt mark"
echo "# compose of A built on the server" >> "$dir/srv/app/deploy/vps/docker-compose.yml"
rc=$(deploy "$dir" B LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1 FAKE_BUILD_FAIL=1)
expect_eq "$rc" 1 "failed build exit code"
expect_grep "^# compose of A built on the server$" "$dir/srv/app/deploy/vps/docker-compose.yml" "the compose file of A is back"
expect_grep "the build on the server stopped partway" "$dir/out.log" "build message"
expect_no_grep "stopped before the stack was touched" "$dir/out.log" "a started build never counts as untouched"
expect_eq "$(proven_marker "$dir")" no "A is not proven again over images the build may have retagged"
expect_eq "$(test -e "$dir/srv/local-images.rebuilt" && echo yes || echo no)" yes "the server records that lab/*:local was rebuilt"
expect_eq "$(test -e "$dir/srv/running" && echo yes || echo no)" no "no snapshot is kept for a stack that cannot come back"
rc=$(deploy "$dir" C FAKE_BROKEN_HEALTH="$c")
expect_eq "$rc" 3 "failed deploy by digest exit code"
expect_grep "an earlier LAB_BUILD_ON_VPS=1 build that did not finish has rebuilt lab/\*:local" "$dir/out.log" "refusal message"
expect_no_grep "ROLLED BACK" "$dir/out.log" "no rollback is claimed"
expect_no_grep "result=rolled-back" "$dir/srv/releases.log" "no rolled-back line"
expect_eq "$(proven_marker "$dir")" no "nothing is marked as proven"
rc=$(deploy "$dir" A LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1)
expect_eq "$rc" 0 "a build on the server that passes exit code"
expect_eq "$(test -e "$dir/srv/local-images.rebuilt" && echo yes || echo no)" no "a proven build clears the rebuilt mark again"
rc=$(deploy "$dir" C FAKE_BROKEN_HEALTH="$c")
expect_eq "$rc" 2 "once a build is proven, a failed deploy by digest rolls back to it again"
expect_grep "result=rolled-back	smoke=pass	images=none, built on the server" "$dir/srv/releases.log" "rolled-back line"
finish "$before"

scenario "a build on the server that fails partway over a stack changed by a docs deploy makes a later failed deploy by digest refuse to roll back to it"
before=$failures
deploy "$dir" A >/dev/null
sed -i.bak '/^LAB_IMAGE_DOCS=/d; /^LAB_IMAGE_STUDY=/d' "$dir/srv/images.env"
rm -f "$dir/srv/images.env.bak" "$dir/srv/release.proven"
rc=$(deploy "$dir" B LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1 FAKE_BUILD_FAIL=1)
expect_eq "$rc" 1 "failed build exit code"
expect_eq "$(test -e "$dir/srv/local-images.rebuilt" && echo yes || echo no)" yes "the server records that lab/*:local was rebuilt"
rc=$(deploy "$dir" C FAKE_BROKEN_HEALTH="$c")
expect_eq "$rc" 3 "failed deploy by digest exit code"
expect_grep "an earlier LAB_BUILD_ON_VPS=1 build that did not finish has rebuilt lab/\*:local" "$dir/out.log" "refusal message"
expect_no_grep "ROLLED BACK" "$dir/out.log" "no rollback is claimed"
expect_no_grep "result=rolled-back" "$dir/srv/releases.log" "no rolled-back line"
expect_eq "$(proven_marker "$dir")" no "nothing is marked as proven"
finish "$before"

scenario "a build on the server over a stack changed by a docs deploy that then fails exits 3 instead of claiming a rollback"
before=$failures
deploy "$dir" A >/dev/null
sed -i.bak '/^LAB_IMAGE_DOCS=/d; /^LAB_IMAGE_STUDY=/d' "$dir/srv/images.env"
rm -f "$dir/srv/images.env.bak" "$dir/srv/release.proven"
rc=$(deploy "$dir" B LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1 FAKE_BROKEN_HEALTH="transfers=none")
expect_eq "$rc" 3 "exit code"
expect_grep "this deploy rebuilt the lab/\*:local images that stack ran" "$dir/out.log" "message"
expect_no_grep "ROLLED BACK" "$dir/out.log" "no rollback is claimed"
expect_no_grep "result=rolled-back" "$dir/srv/releases.log" "no rolled-back line"
expect_eq "$(proven_marker "$dir")" no "nothing is marked as proven"
finish "$before"

scenario "a build on the server stopped by Ctrl-C leaves the stack unproven and marked as rebuilt"
before=$failures
deploy "$dir" A LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1 >/dev/null
rc=$(signal_run "$dir" deploy-vps.sh B "build the images on the server" INT LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1 FAKE_BUILD_SLOW=1)
expect_eq "$rc" 130 "exit code"
expect_grep "build started" "$dir/state/build.log" "the build had started"
expect_grep "the build on the server stopped partway" "$dir/out.log" "build message"
expect_eq "$(proven_marker "$dir")" no "the stack is not proven again"
expect_eq "$(test -e "$dir/srv/local-images.rebuilt" && echo yes || echo no)" yes "the rebuilt mark stays"
expect_eq "$(test -e "$dir/srv/.deploy.lock" && echo yes || echo no)" no "the lock is released"
finish "$before"

scenario "LAB_RESTORE_KEPT=1 refuses a kept stack built on the server once lab/*:local was rebuilt"
before=$failures
deploy "$dir" A LAB_BUILD_ON_VPS=1 LAB_ALLOW_DIRTY=1 >/dev/null
mkdir -p "$dir/srv/running/deploy-vps"
cp -R "$dir/srv/app/deploy/vps/." "$dir/srv/running/deploy-vps/"
echo "unfinished build" > "$dir/srv/local-images.rebuilt"
: > "$dir/state/docker.log"
rc=$(deploy "$dir" A LAB_RESTORE_KEPT=1)
expect_eq "$rc" 1 "exit code"
expect_grep "has rebuilt the lab/\*:local images since it was proven" "$dir/out.log" "message"
expect_eq "$(test -d "$dir/srv/running" && echo yes || echo no)" yes "the kept stack stays for a person"
expect_no_grep "compose up" "$dir/state/docker.log" "nothing was started"
finish "$before"

scenario "a failed prune of the release checkout does not hide the exit code of a rollback"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B FAKE_BROKEN_HEALTH="$b" FAKE_PRUNE_FAIL=1)
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live again"
finish "$before"

scenario "a promotion that cannot reach the server says not to restore the older release it kept"
before=$failures
deploy "$dir" A >/dev/null
rc=$(deploy "$dir" B FAKE_SSH_FAIL_STDIN="mv running prev" FAKE_SSH_FAIL_MATCH="rm -rf $dir/srv/running")
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$b" "B is live"
expect_grep "do not run LAB_RESTORE_KEPT=1, which would put that older release back over this good one" "$dir/out.log" "message"
finish "$before"

up="$root/upstream.git"
up_git() { env GIT_DIR="$up" GIT_INDEX_FILE="$root/upstream.index" GIT_AUTHOR_NAME=lab GIT_AUTHOR_EMAIL=lab@example.test GIT_COMMITTER_NAME=lab GIT_COMMITTER_EMAIL=lab@example.test "$real_git" "$@"; }
"$real_git" init --quiet --bare "$up"
GIT_WORK_TREE="$repo" up_git add -A
up_tree="$(up_git write-tree)"
old_sha="$(up_git commit-tree "$up_tree" -m "an older release")"
main_sha="$(up_git commit-tree "$up_tree" -p "$old_sha" -m "the release under test")"
side_sha="$(up_git commit-tree "$up_tree" -p "$old_sha" -m "a commit that never reached main")"
up_git update-ref refs/heads/main "$main_sha"
up_git update-ref refs/heads/side "$side_sha"
hook_sum="$(shasum -a 256 "$repo/scripts/vps/deploy-hook" | cut -d' ' -f1)"

publish() {
  local dir="$1" commit="$2" version="$3" at console first=1 name
  at="$dir/state/registry/release_promoted-$commit/release"
  rm -rf "$at"
  mkdir -p "$at/deploy" "$at/scripts"
  cp -Rp "$repo/deploy/vps" "$at/deploy/vps"
  cp -p "$repo/scripts/seed-demo.py" "$repo/scripts/smoke-public.py" "$repo/scripts/smoke-public.sh" "$at/scripts/"
  {
    printf '{"commit":"%s","run_id":4242,"images":{' "$commit"
    for name in accounts identity transfers bff docs study ledger console; do
      [ "$first" = 1 ] || printf ','
      first=0
      printf '"%s":"%s/%s@sha256:%s"' "$name" "${FAKE_PREFIX:-ghcr.io/hengtan/event-sourcing-lab}" "$name" "$(digest "$name-$version")"
    done
    printf '}}\n'
  } > "$at/release.json"
  console="$dir/state/registry/console_sha256_$(digest "console-$version")/dist"
  mkdir -p "$console"
  echo "console $version" > "$console/index.html"
}

hook_scenario() {
  scenario "$1"
  env PATH="$dir/bin:$PATH" LAB_DIR="$dir/srv" LAB_PROXY_DIR="$dir/proxy" FAKE_STATE="$dir/state" \
    bash "$repo/scripts/deploy-vps.sh" install-hook > "$dir/install.log" 2>&1 || fail "install-hook failed"
  printf 'LAB_GIT_URL=%s\nLAB_FLOCK_SECONDS=1\nLAB_HEALTH_TRIES=2\nLAB_WAIT_MINUTES=0\n' "$up" >> "$dir/srv/bin/deploy-hook.conf"
  "$real_git" clone --quiet --bare --local "$up" "$dir/srv/repo.git"
  : > "$dir/state/docker.log"
}

manual_deploy() {
  local dir="$1" version="$2"; shift 2
  publish "$dir" "$main_sha" "$version"
  local rc=0
  env PATH="$dir/bin:$PATH" LAB_DIR="$dir/srv" LAB_PROXY_DIR="$dir/proxy" FAKE_STATE="$dir/state" FAKE_RELEASE_SHA="$main_sha" \
    "$@" bash "$repo/scripts/deploy-vps.sh" > "$dir/out.log" 2>&1 < /dev/null || rc=$?
  echo "$rc"
}

forced() {
  local dir="$1" request="$2"; shift 2
  local rc=0
  env PATH="$dir/bin:$PATH" FAKE_STATE="$dir/state" SSH_ORIGINAL_COMMAND="$request" "$@" \
    bash "$dir/srv/bin/deploy-hook" > "$dir/out.log" 2>&1 < /dev/null || rc=$?
  echo "$rc"
}

ship() {
  local dir="$1" commit="$2" version="$3"; shift 3
  publish "$dir" "$commit" "$version"
  forced "$dir" "deploy $commit" "$@"
}

untouched() {
  expect_no_grep "compose up" "$dir/state/docker.log" "no container was started"
  expect_eq "$(cat "$dir/srv/release.sha" 2>/dev/null || echo none)" "$1" "the running release did not change"
}

hook_scenario "the manual path hands the promoted commit to the hook, which fetches its release and runs deploy-vps.sh of that commit on the server"
before=$failures
rc=$(manual_deploy "$dir" A)
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "live digest from the promoted release image"
expect_eq "$(cat "$dir/srv/release.sha")" "$main_sha" "release.sha"
expect_eq "$(proven_marker "$dir")" yes "the live release is marked as proven"
expect_eq "$(cat "$dir/srv/app/.lab-release-commit")" "$main_sha" "app/ holds the export of the release commit"
expect_eq "$(cat "$dir/srv/web/index.html")" "console A" "the console comes from the console image the release pins"
expect_grep "release_promoted-$main_sha|release:promoted-$main_sha" "$dir/state/pulled" "the server pulled the promoted release image itself"
expect_grep "smoke .*/scripts/smoke-public.py in a container" "$dir/state/smoke.log" "the public smoke runs on the server as part of the deploy"
expect_grep "deploying the files of $main_sha from the tree the deploy hook exported" "$dir/out.log" "the deploy output streams back to the caller"
expect_grep "^commit: $main_sha$" "$dir/out.log" "the manual path ends with the hook status"
expect_grep "^hook sha256: $hook_sum$" "$dir/out.log" "status shows the checksum of the installed hook"
expect_no_grep "HOOK DRIFT" "$dir/out.log" "no drift right after install-hook"
expect_eq "$(test -e "$dir/srv/src/$main_sha" && echo yes || echo no)" no "the exported tree is removed"
expect_eq "$(test -e "$dir/srv/src/$main_sha.release" && echo yes || echo no)" no "the fetched release is removed"
expect_eq "$(cat "$dir"/srv/logs/*.rc)" 0 "the server keeps the exit code next to the log"
finish "$before"

hook_scenario "through the forced command a release that fails its health checks rolls back by digest and exits 2"
before=$failures
rc=$(ship "$dir" "$main_sha" A)
expect_eq "$rc" 0 "A goes live"
rc=$(ship "$dir" "$main_sha" B FAKE_BROKEN_HEALTH="$b")
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live again"
expect_eq "$(cat "$dir/srv/web/index.html")" "console A" "the console of A is back"
expect_grep "ROLLED BACK" "$dir/out.log" "rollback message"
expect_grep "exit 2 \(1 failed before the swap, 2 rolled back, 3 needs a person" "$dir/out.log" "the hook says what the code means"
finish "$before"

hook_scenario "a smoke that fails inside the deploy fails it and rolls back, running the smoke of the previous release"
before=$failures
ship "$dir" "$main_sha" A >/dev/null
: > "$dir/state/smoke.log"
rc=$(ship "$dir" "$main_sha" B FAKE_BROKEN_SMOKE="$b")
expect_eq "$rc" 2 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is live again"
expect_grep "prev-smoke/smoke-public.py in a container" "$dir/state/smoke.log" "the rollback smoke is the one of the previous release"
expect_grep "failed-smoke" "$dir/srv/releases.log" "the failed smoke is in the release log"
finish "$before"

hook_scenario "the hook refuses anything but deploy with one full sha, or status, with exit 64"
before=$failures
publish "$dir" "$main_sha" A
for request in "" "id" "sh -c id" "deploy" "deploy ${main_sha:0:12}" "deploy $(printf '%s' "$main_sha" | tr 'a-f' 'A-F')" "deploy $main_sha extra" "deploy $main_sha;id" "status now" "rollback $main_sha" "deploy $main_sha"$'\n'"id" "status"$'\n'"id" "deploy $main_sha"$'\r'; do
  rc=$(forced "$dir" "$request")
  expect_eq "$rc" 64 "exit code for [$request]"
done
expect_grep "refused: this key runs only 'deploy <full 40-character commit sha>' or 'status'" "$dir/out.log" "message"
untouched none
expect_eq "$(test -e "$dir/state/pulled" && echo yes || echo no)" no "nothing was pulled"
finish "$before"

hook_scenario "the hook refuses a commit that is not on main with exit 65"
before=$failures
rc=$(ship "$dir" "$side_sha" A)
expect_eq "$rc" 65 "exit code for a commit off main, even with a release image"
expect_grep "not on main: $side_sha" "$dir/out.log" "message"
nowhere="$(digest nowhere | cut -c1-40)"
rc=$(ship "$dir" "$nowhere" A)
expect_eq "$rc" 65 "exit code for a commit that does not exist"
untouched none
expect_eq "$(test -e "$dir/state/pulled" && echo yes || echo no)" no "nothing was pulled"
finish "$before"

hook_scenario "the hook refuses a commit CI never promoted with exit 66, and a release it cannot trust with exit 1"
before=$failures
rc=$(forced "$dir" "deploy $main_sha")
expect_eq "$rc" 66 "exit code without a promoted release image"
expect_grep "not promoted: CI promoted no release image for $main_sha" "$dir/out.log" "message"
publish "$dir" "$main_sha" A
rc=$(forced "$dir" "deploy $main_sha" FAKE_REGISTRY_DOWN=1)
expect_eq "$rc" 1 "exit code when the registry cannot be reached"
expect_grep "could not fetch the promoted release of $main_sha" "$dir/out.log" "message"
FAKE_PREFIX=ghcr.io/someone-else publish "$dir" "$main_sha" A
rc=$(forced "$dir" "deploy $main_sha")
expect_eq "$rc" 1 "exit code for a release that pins images outside the lab's registry"
expect_grep "is not pinned by digest under ghcr.io/hengtan/event-sourcing-lab" "$dir/out.log" "message"
publish "$dir" "$main_sha" A
"$real_sed" "s/\"commit\":\"$main_sha\"/\"commit\":\"$old_sha\"/" "$dir/state/registry/release_promoted-$main_sha/release/release.json" > "$dir/state/other.json"
mv "$dir/state/other.json" "$dir/state/registry/release_promoted-$main_sha/release/release.json"
rc=$(forced "$dir" "deploy $main_sha")
expect_eq "$rc" 1 "exit code for a release image whose release.json names another commit"
expect_grep "release.json is for commit" "$dir/out.log" "message"
untouched none
expect_eq "$(ls "$dir/srv/src" | wc -l | tr -d ' ')" 0 "nothing is left in the export directory"
finish "$before"

hook_scenario "the hook skips a commit older than the running one with exit 0 and changes nothing"
before=$failures
rc=$(ship "$dir" "$main_sha" A)
expect_eq "$rc" 0 "the newer release goes live"
: > "$dir/state/docker.log"
rc=$(ship "$dir" "$old_sha" B)
expect_eq "$rc" 0 "exit code"
expect_grep "older than the running release: $old_sha is an ancestor of $main_sha" "$dir/out.log" "message"
untouched "$main_sha"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is still live"
echo "$main_sha-built-on-server" > "$dir/srv/release.sha"
rc=$(ship "$dir" "$old_sha" B)
expect_eq "$rc" 0 "exit code over a stack built on the server from a newer commit"
expect_grep "older than the running release" "$dir/out.log" "the -built-on-server suffix is understood"
untouched "$main_sha-built-on-server"
finish "$before"

hook_scenario "the hook refuses while the server is on hold with exit 78"
before=$failures
echo "investigating" > "$dir/srv/HOLD"
rc=$(ship "$dir" "$main_sha" A)
expect_eq "$rc" 78 "exit code"
expect_grep "on hold: .*HOLD exists \(investigating\)" "$dir/out.log" "message"
untouched none
finish "$before"

hook_scenario "a HOLD placed while a deploy waits for the kernel lock or fetches its release stops it with exit 78"
before=$failures
echo "LAB_FLOCK_SECONDS=30" >> "$dir/srv/bin/deploy-hook.conf"
publish "$dir" "$main_sha" A
"$real_python" -c '
import fcntl, sys, time
f = open(sys.argv[1], "a")
fcntl.flock(f, fcntl.LOCK_EX)
open(sys.argv[2], "w").close()
time.sleep(30)
' "$dir/srv/deploy.flock" "$dir/state/locked" &
holder=$!
for _ in $(seq 1 50); do [ -e "$dir/state/locked" ] && break; /bin/sleep 0.1; done
rc=0
env PATH="$dir/bin:$PATH" FAKE_STATE="$dir/state" SSH_ORIGINAL_COMMAND="deploy $main_sha" \
  bash "$dir/srv/bin/deploy-hook" > "$dir/out.log" 2>&1 < /dev/null &
waiter=$!
/bin/sleep 1
echo "investigating the queued run" > "$dir/srv/HOLD"
kill "$holder" 2>/dev/null || true
wait "$holder" 2>/dev/null || true
wait "$waiter" || rc=$?
expect_eq "$rc" 78 "exit code for a HOLD placed while the deploy waited for the lock"
expect_grep "on hold: .*HOLD exists \(investigating the queued run\)" "$dir/out.log" "message"
expect_eq "$(test -e "$dir/state/pulled" && echo yes || echo no)" no "nothing was pulled"
untouched none
rm -f "$dir/srv/HOLD"
rc=$(forced "$dir" "deploy $main_sha" FAKE_HOLD_ON_PULL="pulled, then held" FAKE_HOLD_FILE="$dir/srv/HOLD")
expect_eq "$rc" 78 "exit code for a HOLD placed while the hook fetched the release"
expect_grep "on hold: .*HOLD exists \(pulled, then held\)" "$dir/out.log" "message"
untouched none
expect_eq "$(ls "$dir/srv/src" | wc -l | tr -d ' ')" 0 "nothing is left in the export directory"
finish "$before"

hook_scenario "a deploy waits for the kernel lock and gives up with exit 75 while another one holds it"
before=$failures
"$real_python" -c '
import fcntl, sys, time
f = open(sys.argv[1], "a")
fcntl.flock(f, fcntl.LOCK_EX)
open(sys.argv[2], "w").close()
time.sleep(20)
' "$dir/srv/deploy.flock" "$dir/state/locked" &
holder=$!
for _ in $(seq 1 50); do [ -e "$dir/state/locked" ] && break; /bin/sleep 0.1; done
rc=$(ship "$dir" "$main_sha" A)
expect_eq "$rc" 75 "exit code"
expect_grep "lock busy: another deploy held .*deploy.flock" "$dir/out.log" "message"
rc=$(forced "$dir" "status")
expect_grep "^deploy running: yes$" "$dir/out.log" "status sees the deploy that holds the lock"
kill "$holder" 2>/dev/null || true
wait "$holder" 2>/dev/null || true
untouched none
rc=$(ship "$dir" "$main_sha" A)
expect_eq "$rc" 0 "the next deploy takes the lock once it is free"
finish "$before"

hook_scenario "the forced command ignores the operator switches, so the key can only deploy a promoted release"
before=$failures
rc=$(ship "$dir" "$main_sha" A LAB_ROLLBACK=1 LAB_RESTORE_KEPT=1 LAB_BUILD_ON_VPS=1 LAB_REHEARSE_BROKEN=1 LAB_SKIP_WEB=1 LAB_ALLOW_TAG_FALLBACK=1 LAB_DIR=/nowhere LAB_SSH=elsewhere LAB_RELEASE_DIR=/nowhere)
expect_eq "$rc" 0 "exit code"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "the promoted digests went live"
expect_eq "$(cat "$dir/srv/web/index.html" 2>/dev/null || echo none)" "console A" "LAB_SKIP_WEB was ignored"
expect_no_grep "compose build" "$dir/state/docker.log" "LAB_BUILD_ON_VPS was ignored"
expect_no_grep "Roll back to the rollback target" "$dir/out.log" "LAB_ROLLBACK was ignored"
finish "$before"

hook_scenario "status reports the running commit, its proof, the last release line and the installed hook, and shows drift"
before=$failures
rc=$(forced "$dir" "status")
expect_eq "$rc" 0 "exit code before any deploy"
expect_grep "^commit: none$" "$dir/out.log" "no commit yet"
ship "$dir" "$main_sha" A >/dev/null
rc=$(forced "$dir" "status")
expect_grep "^commit: $main_sha$" "$dir/out.log" "running commit"
expect_grep "^proven: yes$" "$dir/out.log" "proof"
expect_grep "^hold: no$" "$dir/out.log" "hold"
expect_grep "^deploy running: no$" "$dir/out.log" "no deploy running"
expect_grep "^last release: .*commit=$main_sha.*result=ok" "$dir/out.log" "last line of releases.log"
expect_grep "^hook sha256: $hook_sum$" "$dir/out.log" "hook checksum"
echo "# changed by hand" >> "$dir/srv/bin/deploy-hook"
env PATH="$dir/bin:$PATH" LAB_DIR="$dir/srv" FAKE_STATE="$dir/state" bash "$repo/scripts/deploy-vps.sh" status > "$dir/out.log" 2>&1 || true
expect_grep "HOOK DRIFT: the hook on the server" "$dir/out.log" "a hook that differs from the tree is called out"
finish "$before"

hook_scenario "the manual path refuses when no hook is installed, and the server mode refuses a release the hook did not fetch"
before=$failures
rm -f "$dir/srv/bin/deploy-hook"
rc=$(manual_deploy "$dir" A)
expect_eq "$rc" 1 "exit code without a hook"
expect_grep "scripts/deploy-vps.sh install-hook" "$dir/out.log" "message"
rc=0
env PATH="$dir/bin:$PATH" LAB_SSH=local LAB_DIR="$dir/srv" FAKE_STATE="$dir/state" LAB_RELEASE="$main_sha" \
  bash "$repo/scripts/deploy-vps.sh" > "$dir/out.log" 2>&1 || rc=$?
expect_eq "$rc" 1 "exit code on the server without a fetched release"
expect_grep "on the server this script deploys only a release the deploy hook fetched" "$dir/out.log" "message without a fetched release"
mkdir -p "$dir/state/fetched"
cp "$dir/state/registry/release_promoted-$main_sha/release/release.json" "$dir/state/fetched/release.json"
rc=0
env PATH="$dir/bin:$PATH" LAB_SSH=local LAB_DIR="$dir/srv" FAKE_STATE="$dir/state" LAB_RELEASE="$main_sha" LAB_RELEASE_DIR="$dir/state/fetched" LAB_BUILD_ON_VPS=1 \
  bash "$repo/scripts/deploy-vps.sh" > "$dir/out.log" 2>&1 || rc=$?
expect_eq "$rc" 1 "exit code for a build on the server in server mode"
expect_grep "LAB_BUILD_ON_VPS runs from a workstation" "$dir/out.log" "message for a build on the server"
rc=0
env PATH="$dir/bin:$PATH" LAB_SSH=local LAB_DIR="$dir/srv" FAKE_STATE="$dir/state" LAB_RELEASE="$main_sha" LAB_RELEASE_DIR="$dir/state/fetched" \
  bash "$repo/scripts/deploy-vps.sh" > "$dir/out.log" 2>&1 || rc=$?
expect_eq "$rc" 1 "exit code from a tree that is not the hook's export"
expect_grep "is not the export of $main_sha" "$dir/out.log" "message"
untouched none
finish "$before"

hook_scenario "a deploy lock left by a process that is gone from this server is cleared, a live one is not"
before=$failures
mkdir -p "$dir/srv/.deploy.lock"
echo "deploy-hook $old_sha from $(hostname -s) pid 999999 since 2026-01-01T00:00:00Z" > "$dir/srv/.deploy.lock/owner"
rc=$(ship "$dir" "$main_sha" A)
expect_eq "$rc" 0 "exit code"
expect_grep "removed a stale deploy lock: its owner ran on this server and its process is gone" "$dir/out.log" "message"
mkdir -p "$dir/srv/.deploy.lock"
echo "deploy-vps from $(hostname -s) pid $$ since 2026-01-01T00:00:00Z" > "$dir/srv/.deploy.lock/owner"
rc=$(ship "$dir" "$main_sha" B)
expect_eq "$rc" 1 "exit code while a live process holds it"
expect_grep "another deploy holds" "$dir/out.log" "message"
mkdir -p "$dir/srv/.deploy.lock"
echo "deploy-vps from another-workstation pid 999999 since 2026-01-01T00:00:00Z" > "$dir/srv/.deploy.lock/owner"
rc=$(ship "$dir" "$main_sha" B)
expect_eq "$rc" 1 "exit code while a workstation holds it"
expect_eq "$(transfers_of "$dir/srv/images.env")" "$a" "A is still live"
rm -rf "$dir/srv/.deploy.lock"
finish "$before"

hook_scenario "a deploy keeps running and records its exit code when the SSH session that started it hangs up"
before=$failures
publish "$dir" "$main_sha" A
env PATH="$dir/bin:$PATH" FAKE_STATE="$dir/state" SSH_ORIGINAL_COMMAND="deploy $main_sha" \
  "$real_python" - "$dir/srv/bin/deploy-hook" "$dir/out.log" <<'PY'
import os, signal, subprocess, sys, time
hook, log = sys.argv[1:3]
with open(log, "w") as out:
    p = subprocess.Popen(["bash", hook], stdout=out, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True)
    deadline = time.time() + 120
    while time.time() < deadline and p.poll() is None:
        with open(log) as f:
            if "Preflight" in f.read():
                break
        time.sleep(0.1)
    os.killpg(p.pid, signal.SIGHUP)
    p.wait()
PY
for _ in $(seq 1 600); do ls "$dir"/srv/logs/*.rc >/dev/null 2>&1 && break; /bin/sleep 0.2; done
expect_eq "$(cat "$dir"/srv/logs/*.rc 2>/dev/null || echo missing)" 0 "the detached deploy finished with exit 0"
expect_eq "$(cat "$dir/srv/release.sha" 2>/dev/null || echo none)" "$main_sha" "the release went live"
expect_eq "$(proven_marker "$dir")" yes "and passed its health checks and smoke"
finish "$before"

echo
if [ "$failures" -ne 0 ]; then
  echo "$failures check(s) failed, $passed scenario(s) passed" >&2
  exit 1
fi
echo "$passed scenarios passed"
