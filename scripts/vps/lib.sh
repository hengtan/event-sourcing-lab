#!/usr/bin/env bash
set -euo pipefail

LAB_SSH="${LAB_SSH:-darktube}"
LAB_HOST="${LAB_HOST:-lab.mocktstudio.com}"
LAB_DIR="${LAB_DIR:-/srv/lab}"
LAB_PROXY_DIR="${LAB_PROXY_DIR:-/srv/proxy}"
LAB_MIN_AVAILABLE_MB="${LAB_MIN_AVAILABLE_MB:-7000}"
LAB_REPO="${LAB_REPO:-hengtan/event-sourcing-lab}"
LAB_DEPLOY_IMAGES=(accounts identity transfers bff docs study)

remote() { ssh -o ConnectTimeout=15 "$LAB_SSH" "$@"; }
say() { printf '\n== %s\n' "$*"; }

images_env() {
  local file="${1:-$LAB_DIR/images.env}"
  printf 'if [ -f %s ]; then set -a; . %s; set +a; fi; ' "$file" "$file"
}

compose_with() {
  local file="$1"; shift
  remote "$(images_env "$file")cd $LAB_DIR/app/deploy/vps && docker compose --project-directory $LAB_DIR/app/deploy/vps --env-file $LAB_DIR/.env -p lab $*"
}

compose() { compose_with "$LAB_DIR/images.env" "$@"; }

LAB_LOCK="$LAB_DIR/.deploy.lock"
LAB_LOCK_HELD=""

acquire_lock() {
  local who="$1" minutes="${2:-0}" waited=0 state owner
  owner="$who from $(hostname -s 2>/dev/null || echo unknown) pid $$ since $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  while :; do
    state=$(remote "mkdir -p $LAB_DIR && if mkdir $LAB_LOCK 2>/dev/null; then echo acquired; else echo busy; fi") || state=""
    case "$state" in
      acquired)
        printf '%s\n' "$owner" | remote "cat > $LAB_LOCK/owner"
        LAB_LOCK_HELD=1
        echo "deploy lock taken ($LAB_LOCK)"
        return 0 ;;
      busy) ;;
      *) echo "could not reach $LAB_SSH to take the deploy lock" >&2; return 1 ;;
    esac
    if [ "$waited" -ge "$minutes" ]; then
      echo "another deploy holds $LAB_LOCK: $(remote "cat $LAB_LOCK/owner 2>/dev/null || echo owner unknown")" >&2
      echo "if no deploy is running, remove the stale lock with: ssh $LAB_SSH rm -rf $LAB_LOCK" >&2
      return 1
    fi
    echo "another deploy holds the lock, waiting a minute: $(remote "cat $LAB_LOCK/owner 2>/dev/null || true")"
    sleep 60; waited=$((waited + 1))
  done
}

release_lock() {
  if [ -n "$LAB_LOCK_HELD" ]; then
    remote "rm -rf $LAB_LOCK" || echo "could not remove $LAB_LOCK on $LAB_SSH, remove it by hand" >&2
    LAB_LOCK_HELD=""
  fi
}

release_checkout() {
  local sha="$1" dir="$2"
  if ! git cat-file -e "$sha^{commit}" 2>/dev/null; then
    git fetch --quiet origin "$sha"
  fi
  git cat-file -e "$sha^{commit}"
  git worktree add --detach --quiet "$dir" "$sha"
  echo "deploying the files of $sha from a clean checkout in $dir"
}

resolve_release() {
  local out="$1" sha run dir prefix name ref digest
  rm -f "$out.sha"
  command -v gh >/dev/null || { echo "gh is required to find the release CI promoted (or set LAB_BUILD_ON_VPS=1)" >&2; return 1; }
  if [ -n "${LAB_RELEASE:-}" ]; then
    sha=$(gh api "repos/$LAB_REPO/commits/$LAB_RELEASE" --jq .sha)
    run=$(gh run list -R "$LAB_REPO" --workflow ci.yml --branch main --event push --status success --commit "$sha" --limit 1 --json databaseId --jq '.[0].databaseId // empty')
  else
    read -r run sha < <(gh run list -R "$LAB_REPO" --workflow ci.yml --branch main --event push --status success --limit 1 --json databaseId,headSha --jq '.[0] // empty | "\(.databaseId) \(.headSha)"') || true
  fi
  if [ -z "${run:-}" ] || [ -z "${sha:-}" ]; then
    echo "no successful CI run on main for ${LAB_RELEASE:-the latest commit}, so there is no promoted release to deploy" >&2
    return 1
  fi
  echo "release $sha from CI run $run"
  dir=$(mktemp -d)
  : > "$out"
  if gh run download "$run" -R "$LAB_REPO" -n release -D "$dir" >/dev/null 2>&1; then
    jq -e --arg sha "$sha" '.commit == $sha' "$dir/release.json" >/dev/null || { echo "release.json of run $run is not for $sha" >&2; return 1; }
    for name in "${LAB_DEPLOY_IMAGES[@]}"; do
      ref=$(jq -r --arg n "$name" '.images[$n] // empty' "$dir/release.json")
      printf 'LAB_IMAGE_%s=%s\n' "$(echo "$name" | tr '[:lower:]' '[:upper:]')" "$ref" >> "$out"
    done
  elif [ -z "${LAB_ALLOW_TAG_FALLBACK:-}" ]; then
    rm -rf "$dir"
    cat >&2 <<MSG
could not read release.json from CI run $run (expired after the 90 days GitHub keeps artifacts, older than promote, or gh could not
download it), so the tested digests are unknown. Not deploying. Deploy a newer release, or set LAB_ALLOW_TAG_FALLBACK=1 to read the
digests the sha-$sha tags point at now: those tags can be moved (a re-run of that CI run rebuilds and pushes them again), so the
images may not be the ones CI tested.
MSG
    return 1
  else
    echo "LAB_ALLOW_TAG_FALLBACK=1: run $run has no readable release.json, reading the digests the sha-$sha tags point at now (a moved tag is not caught)"
    prefix="ghcr.io/$(echo "$LAB_REPO" | tr '[:upper:]' '[:lower:]')"
    for name in "${LAB_DEPLOY_IMAGES[@]}"; do
      digest=$(docker buildx imagetools inspect "$prefix/$name:sha-$sha" --format '{{json .Manifest}}' | jq -r .digest)
      printf 'LAB_IMAGE_%s=%s\n' "$(echo "$name" | tr '[:lower:]' '[:upper:]')" "$prefix/$name@$digest" >> "$out"
    done
  fi
  rm -rf "$dir"
  if grep -Evq '^LAB_IMAGE_[A-Z]+=ghcr\.io/[a-z0-9._/-]+@sha256:[0-9a-f]{64}$' "$out" || [ "$(wc -l < "$out")" -ne "${#LAB_DEPLOY_IMAGES[@]}" ]; then
    echo "could not pin every image of release $sha by digest:" >&2
    cat "$out" >&2
    return 1
  fi
  cat "$out"
  printf '%s\n' "$sha" > "$out.sha"
}

pull_images() {
  local file="$1" log; shift
  if log=$(compose_with "$file" "pull --quiet ${*}" 2>&1); then return 0; fi
  tail -5 <<<"$log" >&2
  if grep -Eqi 'denied|unauthorized|authentication required|forbidden' <<<"$log"; then
    cat >&2 <<MSG
The VPS could not pull the images from GHCR anonymously, which means the packages are private. Pick one:
  1. Make the packages public: on GitHub, open each package of the repository (Packages, then Package settings) and change the
     visibility to public. Nothing else changes on the server.
  2. Keep them private and log the VPS in once with a token that has only read:packages:
     ssh $LAB_SSH 'docker login ghcr.io -u <github user> --password-stdin' and paste the token on stdin.
Then run the deploy again. LAB_BUILD_ON_VPS=1 builds on the server instead, as an emergency path.
MSG
  fi
  return 1
}

caddy_block() {
  cat <<BLOCK
# >>> lab (managed by scripts/deploy-vps.sh)
$LAB_HOST {
    reverse_proxy lab-edge:80 {
        flush_interval -1
        transport http {
            response_header_timeout 0
            dial_timeout 5s
        }
    }
}
# <<< lab
BLOCK
}

caddy_apply() {
  local mode="$1"
  remote "LAB_PROXY_DIR=$LAB_PROXY_DIR MODE=$mode BLOCK='$(caddy_block | base64 | tr -d '\n')' bash -s" <<'REMOTE'
set -euo pipefail
file="$LAB_PROXY_DIR/Caddyfile"
backup="$file.bak-lab-$(date +%Y%m%d%H%M%S)"
has=$(grep -c '^# >>> lab (managed' "$file" || true)
if [ "$MODE" = add ] && [ "$has" != 0 ]; then echo "caddy block already present"; exit 0; fi
if [ "$MODE" = remove ] && [ "$has" = 0 ]; then echo "caddy block not present"; exit 0; fi
cp -p "$file" "$backup"
if [ "$MODE" = add ]; then
  { printf '\n'; echo "$BLOCK" | base64 -d; } >> "$file"
else
  python3 - "$file" <<'PY'
import re, sys
p = sys.argv[1]
s = open(p).read()
s = re.sub(r"\n?# >>> lab \(managed.*?# <<< lab\n", "\n", s, flags=re.S)
open(p, "w").write(s)
PY
fi
if docker exec proxy-caddy caddy validate --config /etc/caddy/Caddyfile >/tmp/lab-caddy-validate.log 2>&1 && docker exec proxy-caddy caddy reload --config /etc/caddy/Caddyfile >>/tmp/lab-caddy-validate.log 2>&1; then
  echo "caddy $MODE ok (backup $backup)"
else
  cat /tmp/lab-caddy-validate.log
  cp -p "$backup" "$file"
  docker exec proxy-caddy caddy reload --config /etc/caddy/Caddyfile || true
  echo "caddy $MODE failed, Caddyfile rolled back" >&2
  exit 1
fi
REMOTE
}

ensure_study_auth() {
  remote "LAB_DIR=$LAB_DIR bash -s" <<'REMOTE'
set -euo pipefail
env_file="$LAB_DIR/.env"
touch "$env_file"; chmod 600 "$env_file"
if ! grep -q '^STUDY_BASIC_AUTH_HASH=' "$env_file"; then
  pw="$(openssl rand -base64 48 | tr -dc 'A-Za-z0-9' | head -c 28)"
  hash="$(PW="$pw" docker run --rm -e PW caddy:2-alpine sh -c 'caddy hash-password --plaintext "$PW"')"
  grep -q '^STUDY_BASIC_AUTH_USER=' "$env_file" || printf '%s=%s\n' STUDY_BASIC_AUTH_USER study >> "$env_file"
  sed -i '/^STUDY_BASIC_AUTH_PASSWORD=/d' "$env_file"
  printf 'STUDY_BASIC_AUTH_PASSWORD=%s\n' "$pw" >> "$env_file"
  printf "STUDY_BASIC_AUTH_HASH='%s'\n" "$hash" >> "$env_file"
  echo "study credentials created (variables STUDY_BASIC_AUTH_USER, STUDY_BASIC_AUTH_PASSWORD, STUDY_BASIC_AUTH_HASH in $env_file)"
else
  echo "study credentials already present"
fi
REMOTE
}

edge_health() {
  remote "docker exec lab-edge sh -c 'for s in bff identity accounts-api transfers; do wget -qO- -T 3 http://\$s:8080/health >/dev/null || exit 1; done; wget -qO /dev/null -T 3 http://docs:8080/docs/en/ || exit 1; wget -qO /dev/null -T 3 http://study:8080/estudo/ || exit 1'"
}

wait_healthy() {
  local tries=${1:-${LAB_HEALTH_TRIES:-90}}
  for _ in $(seq 1 "$tries"); do
    if edge_health 2>/dev/null; then echo "all services healthy"; return 0; fi
    sleep 3
  done
  echo "services did not become healthy in time" >&2
  compose ps >&2 || true
  return 1
}

edge_refresh() {
  remote "LAB_DIR=$LAB_DIR bash -s" <<'REMOTE'
set -euo pipefail
now=$(sha256sum "$LAB_DIR/app/deploy/vps/edge/Caddyfile" | cut -d' ' -f1)
if [ "$now" != "$(cat "$LAB_DIR/.edge-hash" 2>/dev/null || true)" ]; then
  docker restart lab-edge >/dev/null
  echo "$now" > "$LAB_DIR/.edge-hash"
  echo "edge restarted for a new Caddyfile (the file is bind-mounted, a reload would read the old inode)"
fi
REMOTE
}

LAB_REHEARSAL_OVERRIDE="$LAB_DIR/rehearse-broken.yml"
LAB_SNAPSHOT_TAKEN=""

read -r -d '' LAB_SERVER_LIB <<'REMOTE' || true
set -euo pipefail
cd "$LAB_DIR"
fingerprint() {
  if [ -f "$1/images.env" ]; then cat "$1/images.env"; fi
  printf 'release=%s\n' "$(cat "$1/release.sha" 2>/dev/null || true)"
}
pinned() {
  local name
  [ -f "$1/images.env" ] || return 1
  for name in $LAB_IMAGE_NAMES; do
    grep -Eq "^LAB_IMAGE_$name=[^[:space:]]+@sha256:[0-9a-f]{64}\$" "$1/images.env" || return 1
  done
}
commit_of() { cat "$1/release.sha" 2>/dev/null || echo "an unknown commit"; }
proven() { [ -f release.proven ] && [ "$(cat release.proven)" = "$(fingerprint .)" ]; }
mark_proven() { fingerprint . > release.proven.tmp; mv -f release.proven.tmp release.proven; }
recover_target() {
  if [ ! -d prev ] && [ -d prev.old ]; then
    mv prev.old prev
    echo "put $LAB_DIR/prev back: an interrupted deploy had moved it aside before the new target was in place" >&2
  fi
  rm -rf prev.old
}
REMOTE

on_server() {
  local names
  names=$(printf '%s ' "${LAB_DEPLOY_IMAGES[@]}" | tr '[:lower:]' '[:upper:]')
  { printf '%s\n' "$LAB_SERVER_LIB"; cat; } | remote "LAB_DIR=$LAB_DIR LAB_IMAGE_NAMES='${names% }' $* bash -s"
}

release_snapshot() {
  LAB_SNAPSHOT_TAKEN=1
  on_server <<'REMOTE'
recover_target
rm -rf running.tmp
mkdir -p running.tmp
if [ -f images.env ]; then cp -p images.env running.tmp/images.env; fi
if [ -f release.sha ]; then cp -p release.sha running.tmp/release.sha; fi
if proven; then cp -p release.proven running.tmp/proven; fi
if [ -d app/deploy/vps ]; then mkdir -p running.tmp/deploy-vps; rsync -a app/deploy/vps/ running.tmp/deploy-vps/; fi
if [ -d web ]; then mkdir -p running.tmp/web; rsync -a web/ running.tmp/web/; fi
for f in smoke-public.py smoke-public.sh; do
  if [ -f "app/scripts/$f" ]; then mkdir -p running.tmp/smoke; cp -p "app/scripts/$f" "running.tmp/smoke/$f"; fi
done
rm -rf running
mv running.tmp running
if [ -f running/images.env ]; then digests="digests in images.env"; else digests="no images.env (nothing deployed yet, or the stack was built on the server), so no digests to go back to"; fi
if [ -f running/proven ]; then state="proven by its health checks and smoke"; else state="not proven by a health check and smoke"; fi
echo "running release kept in $LAB_DIR/running: $(commit_of running), $digests, $state"
if [ -d prev ]; then echo "rollback target ($LAB_DIR/prev): $(commit_of prev)"; else echo "rollback target ($LAB_DIR/prev): none yet"; fi
REMOTE
}

release_restore() {
  local slot="$1" what="${2:-all}"
  on_server SLOT="$slot" WHAT="$what" <<'REMOTE'
if [ ! -d "$SLOT" ]; then echo "there is no $LAB_DIR/$SLOT on the server, so there is nothing to put back" >&2; exit 1; fi
if [ "$WHAT" = all ]; then
  if [ ! -f "$SLOT/images.env" ]; then echo "$LAB_DIR/$SLOT has no images.env, so there are no digests to go back to" >&2; exit 1; fi
  rm -f release.proven
  cp -p "$SLOT/images.env" images.env.restore
  mv -f images.env.restore images.env
  if [ -f "$SLOT/release.sha" ]; then cp -p "$SLOT/release.sha" release.sha; else rm -f release.sha; fi
fi
if [ -d "$SLOT/deploy-vps" ]; then mkdir -p app/deploy/vps; rsync -a --delete "$SLOT/deploy-vps/" app/deploy/vps/; fi
if [ -d "$SLOT/web" ]; then mkdir -p web; rsync -a --delete "$SLOT/web/" web/; fi
if [ -d "$SLOT/smoke" ]; then mkdir -p app/scripts; cp -p "$SLOT"/smoke/* app/scripts/; fi
rm -f rehearse-broken.yml
if [ "$WHAT" = all ]; then
  echo "restored the digests of $(commit_of .) with its compose file, Caddyfile, console and smoke from $LAB_DIR/$SLOT"
else
  echo "put back the compose file, Caddyfile, console and smoke of the running release, $(commit_of .)"
fi
REMOTE
}

release_mark_proven() {
  on_server <<'REMOTE'
mark_proven
REMOTE
}

release_promote() {
  on_server <<'REMOTE'
mark_proven
recover_target
if [ -d prev ]; then target="$(commit_of prev)"; else target="none yet"; fi
if [ ! -d running ]; then
  why="left no snapshot in $LAB_DIR/running"
elif ! pinned running; then
  why="was not pinned by digest for every image (nothing deployed yet, a stack built on the server, or one changed by a docs deploy)"
elif [ ! -f running/proven ]; then
  why="had not passed its health checks and smoke"
elif [ "$(fingerprint running)" = "$(fingerprint .)" ]; then
  why="is this same release"
else
  rm -rf prev.old
  if [ -d prev ]; then mv prev prev.old; fi
  mv running prev
  rm -rf prev.old
  echo "rollback target: $(commit_of prev), the proven release this one replaced. LAB_ROLLBACK=1 goes back to it"
  exit 0
fi
rm -rf running
echo "rollback target unchanged ($target): the release this one replaced $why"
REMOTE
}

release_log() {
  local result="$1" smoke="$2" commit="${3:-unknown}"
  remote "LAB_DIR=$LAB_DIR RESULT='$result' SMOKE='$smoke' COMMIT='$commit' bash -s" <<'REMOTE'
set -euo pipefail
cd "$LAB_DIR"
images=$(grep -E '^LAB_IMAGE_[A-Z]+=' images.env 2>/dev/null | tr '\n' ' ' | sed 's/ $//' || true)
printf '%s\tcommit=%s\tresult=%s\tsmoke=%s\timages=%s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$COMMIT" "$RESULT" "$SMOKE" "${images:-none, built on the server}" >> releases.log
tail -n 1 releases.log
REMOTE
}

previous_smoke() {
  local slot="$1" dir="$2" fallback="$3" kept="$LAB_DIR/$1/smoke"
  mkdir -p "$dir"
  if [ -n "$(remote "test -f $kept/smoke-public.py && echo yes || true")" ] && remote "cat $kept/smoke-public.py" > "$dir/smoke-public.py"; then
    if [ -z "$(remote "test -f $kept/smoke-public.sh && echo yes || true")" ] || ! remote "cat $kept/smoke-public.sh" > "$dir/smoke-public.sh"; then
      cp "$(dirname "$fallback")/smoke-public.sh" "$dir/smoke-public.sh"
    fi
    chmod +x "$dir/smoke-public.sh"
    echo "$dir/smoke-public.sh"
  else
    echo "$fallback"
  fi
}

release_smoke() {
  local script="$1" password
  password=$(remote "grep '^DEMO_PASSWORD=' $LAB_DIR/.env | cut -d= -f2-") || return 1
  LAB_URL="https://$LAB_HOST" DEMO_PASSWORD="$password" "$script"
}

restore_release() {
  local slot="$1" smoke="$2" result="$3" failed="$4" commit
  if ! release_restore "$slot" all; then
    release_log "$failed" skipped unknown || true
    return 3
  fi
  if ! compose "up -d --remove-orphans --no-build"; then echo "compose could not start the release kept in $LAB_DIR/$slot" >&2; fi
  edge_refresh || true
  commit=$(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo unknown")
  if ! wait_healthy; then
    release_log "$failed" skipped "$commit" || true
    return 3
  fi
  if ! release_smoke "$smoke"; then
    release_log "$failed" fail "$commit" || true
    return 3
  fi
  if ! release_mark_proven; then
    echo "release $commit is back and its smoke passed, but $LAB_DIR/release.proven could not be written, so the next deploy will not make it the rollback target" >&2
  fi
  release_log "$result" pass "$commit" || true
  return 0
}

rollback_release() {
  local gate="$1" commit="$2" smoke="$3" swapped_at="${4:-$SECONDS}" started=$SECONDS outcome=fail
  if [ "$gate" = health ]; then outcome=skipped; fi
  if [ "$gate" = rehearsal-not-broken ]; then outcome=pass; fi
  release_log "failed-$gate" "$outcome" "$commit" || true
  if [ -z "$(remote "test -f $LAB_DIR/running/images.env && echo yes || true")" ]; then
    echo "release $commit failed at the $gate gate and there is no previous release on the server to roll back to (nothing ran before it, or the stack it replaced was built on the server). It is still running, broken." >&2
    return 3
  fi
  echo "release $commit failed at the $gate gate, rolling back to the digests of the release it replaced" >&2
  if restore_release running "$smoke" rolled-back rollback-failed; then
    echo "ROLLED BACK: release $commit failed at the $gate gate, the previous release $(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo '(commit unknown)'") is live again and its smoke passed. The lab ran the failed release for $((SECONDS - swapped_at)) s, from the swap of images.env to the passing smoke of the previous release; the rollback itself took $((SECONDS - started)) s. The rollback target did not move." >&2
    return 2
  fi
  echo "ROLLBACK FAILED: release $commit failed at the $gate gate and the previous release did not come back healthy either. The lab needs a person now; the files and digests of the previous release are kept in $LAB_DIR/running." >&2
  return 3
}

rollback_target_state() {
  on_server <<'REMOTE'
recover_target
if [ ! -d prev ]; then echo none
elif ! pinned prev; then echo unpinned
elif [ "$(fingerprint prev)" = "$(fingerprint .)" ]; then echo same
else echo ready
fi
REMOTE
}

rollback_on_demand() {
  local work="$1" fallback="$2" state current target
  state=$(rollback_target_state) || state=""
  case "$state" in
    none)
      echo "LAB_ROLLBACK=1: there is no rollback target ($LAB_DIR/prev) on the server, so there is nothing to roll back to. A target exists only after a release replaces a proven one and passes its own health checks and smoke." >&2
      return 1 ;;
    unpinned)
      echo "LAB_ROLLBACK=1: $LAB_DIR/prev does not pin every image by digest, so there is nothing safe to roll back to" >&2
      return 1 ;;
    same)
      echo "LAB_ROLLBACK=1: the rollback target is the release that is live now (a LAB_ROLLBACK=1 already went back to it), so a rollback would change nothing. Deploy the release you want with LAB_RELEASE=<commit> instead." >&2
      return 1 ;;
    ready) ;;
    *)
      echo "LAB_ROLLBACK=1: could not read the rollback target on $LAB_SSH" >&2
      return 1 ;;
  esac
  current=$(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo unknown")
  target=$(remote "cat $LAB_DIR/prev/release.sha 2>/dev/null || echo unknown")
  say "Keep the live release ($current) in $LAB_DIR/running, so a rollback that fails can put it back"
  release_snapshot
  say "Roll back from $current to the rollback target $target"
  if restore_release prev "$(previous_smoke prev "$work/prev-smoke" "$fallback")" manual-rollback manual-rollback-failed; then
    echo "rolled back on demand: $target is live and its smoke passed. The rollback target stays $target, so another LAB_ROLLBACK=1 refuses until a new release is proven."
    return 0
  fi
  echo "the rollback target $target did not pass its health checks and smoke, putting back $current" >&2
  if restore_release running "$(previous_smoke running "$work/running-smoke" "$fallback")" manual-rollback-undone rollback-failed; then
    echo "LAB_ROLLBACK=1 FAILED: $target did not come back healthy, so $current is live again and its smoke passed. The rollback target did not move." >&2
    return 2
  fi
  echo "LAB_ROLLBACK=1 FAILED: neither $target nor $current came back healthy. The lab needs a person now; the release that was live is kept in $LAB_DIR/running." >&2
  return 3
}
