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
LAB_SNAPSHOT=prev

release_snapshot() {
  remote "LAB_DIR=$LAB_DIR SLOT=$LAB_SNAPSHOT bash -s" <<'REMOTE'
set -euo pipefail
cd "$LAB_DIR"
rm -rf "$SLOT.tmp"
mkdir -p "$SLOT.tmp"
if [ -f release.sha ]; then cp -p release.sha "$SLOT.tmp/release.sha"; fi
if [ -d app/deploy/vps ]; then mkdir -p "$SLOT.tmp/deploy-vps"; rsync -a app/deploy/vps/ "$SLOT.tmp/deploy-vps/"; fi
if [ -d web ]; then mkdir -p "$SLOT.tmp/web"; rsync -a web/ "$SLOT.tmp/web/"; fi
for f in smoke-public.py smoke-public.sh; do
  if [ -f "app/scripts/$f" ]; then mkdir -p "$SLOT.tmp/smoke"; cp -p "app/scripts/$f" "$SLOT.tmp/smoke/$f"; fi
done
rm -rf "$SLOT"
mv "$SLOT.tmp" "$SLOT"
if [ ! -f images.env ]; then
  rm -f "images.env.$SLOT"
  echo "no images.env on the server (first deploy, or the running stack was built on the server), so this release has no digests to roll back to. Its compose file, Caddyfile and console are kept in $LAB_DIR/$SLOT, in case the deploy stops before the stack changes"
  exit 0
fi
cp -p images.env "images.env.$SLOT"
echo "previous release kept: images.env.$SLOT ($(cat "$SLOT/release.sha" 2>/dev/null || echo commit unknown)), with its compose file, Caddyfile, console and smoke in $LAB_DIR/$SLOT"
REMOTE
}

release_restore() {
  local what="${1:-all}"
  remote "LAB_DIR=$LAB_DIR SLOT=$LAB_SNAPSHOT WHAT=$what bash -s" <<'REMOTE'
set -euo pipefail
cd "$LAB_DIR"
if [ "$WHAT" = all ]; then
  if [ ! -f "images.env.$SLOT" ]; then echo "there is no images.env.$SLOT on the server, so there is no previous release to restore" >&2; exit 1; fi
  cp -p "images.env.$SLOT" images.env
  if [ -f "$SLOT/release.sha" ]; then cp -p "$SLOT/release.sha" release.sha; else rm -f release.sha; fi
elif [ ! -d "$SLOT" ]; then
  echo "there is no $LAB_DIR/$SLOT on the server, so there are no files of the previous release to put back" >&2
  exit 1
fi
if [ -d "$SLOT/deploy-vps" ]; then mkdir -p app/deploy/vps; rsync -a --delete "$SLOT/deploy-vps/" app/deploy/vps/; fi
if [ -d "$SLOT/web" ]; then mkdir -p web; rsync -a --delete "$SLOT/web/" web/; fi
rm -f rehearse-broken.yml
if [ "$WHAT" = all ]; then
  echo "restored the digests of $(cat release.sha 2>/dev/null || echo 'the previous release') and its compose file, Caddyfile and console"
else
  echo "put back the compose file, Caddyfile and console of the running release"
fi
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
  local dir="$1" fallback="$2" kept="$LAB_DIR/$LAB_SNAPSHOT/smoke"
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

restore_previous_release() {
  local smoke="$1" result="$2" failed="$3" commit
  if ! release_restore; then
    release_log "$failed" skipped unknown || true
    return 3
  fi
  if ! compose "up -d --remove-orphans --no-build"; then echo "compose could not start the previous release" >&2; fi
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
  release_log "$result" pass "$commit" || true
  return 0
}

rollback_release() {
  local gate="$1" commit="$2" smoke="$3" swapped_at="${4:-$SECONDS}" started=$SECONDS outcome=fail
  if [ "$gate" = health ]; then outcome=skipped; fi
  if [ "$gate" = rehearsal-not-broken ]; then outcome=pass; fi
  release_log "failed-$gate" "$outcome" "$commit" || true
  if [ -z "$(remote "test -f $LAB_DIR/images.env.$LAB_SNAPSHOT && echo yes || true")" ]; then
    echo "release $commit failed at the $gate gate and there is no previous release on the server to roll back to. It is still running, broken." >&2
    return 3
  fi
  echo "release $commit failed at the $gate gate, rolling back to the previous digests" >&2
  if restore_previous_release "$smoke" rolled-back rollback-failed; then
    echo "ROLLED BACK: release $commit failed at the $gate gate, the previous release $(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo '(commit unknown)'") is live again and its smoke passed. The lab ran the failed release for $((SECONDS - swapped_at)) s, from the swap of images.env to the passing smoke of the previous release; the rollback itself took $((SECONDS - started)) s." >&2
    return 2
  fi
  echo "ROLLBACK FAILED: release $commit failed at the $gate gate and the previous release did not come back healthy either. The lab needs a person now." >&2
  return 3
}

rollback_on_demand() {
  local smoke="$1" current
  if [ -z "$(remote "test -f $LAB_DIR/images.env.prev && echo yes || true")" ]; then
    echo "LAB_ROLLBACK=1: there is no images.env.prev on the server, so there is nothing to roll back to" >&2
    return 1
  fi
  if [ -n "$(remote "cmp -s $LAB_DIR/images.env.prev $LAB_DIR/images.env && echo same || true")" ]; then
    echo "LAB_ROLLBACK=1: images.env.prev holds the same digests as the live images.env (an automatic or on-demand rollback already went back, or the previous release is the one running), so a rollback would change nothing. Deploy the release you want with LAB_RELEASE=<commit> instead." >&2
    return 1
  fi
  current=$(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo unknown")
  echo "LAB_ROLLBACK=1: replacing release $current with the previous one"
  if restore_previous_release "$smoke" manual-rollback manual-rollback-failed; then
    echo "rolled back on demand: $(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo 'the previous release'") is live and its smoke passed"
    return 0
  fi
  echo "the on-demand rollback did not come back healthy. The lab needs a person now." >&2
  return 3
}
