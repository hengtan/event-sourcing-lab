#!/usr/bin/env bash
set -euo pipefail

LAB_SSH="${LAB_SSH:-darktube}"
LAB_HOST="${LAB_HOST:-lab.mocktstudio.com}"
LAB_DIR="${LAB_DIR:-/srv/lab}"
LAB_PROXY_DIR="${LAB_PROXY_DIR:-/srv/proxy}"
LAB_MIN_AVAILABLE_MB="${LAB_MIN_AVAILABLE_MB:-7000}"
LAB_REPO="${LAB_REPO:-hengtan/event-sourcing-lab}"
LAB_SMOKE_IMAGE="${LAB_SMOKE_IMAGE:-python:3.12-alpine}"
LAB_DEPLOY_IMAGES=(accounts identity transfers bff docs study ledger)

remote() {
  if [ "$LAB_SSH" = local ]; then bash -c "$*"; else ssh -o ConnectTimeout=15 "$LAB_SSH" "$@"; fi
}
on_host() { if [ "$LAB_SSH" = local ]; then printf '%s' "$1"; else printf '%s:%s' "$LAB_SSH" "$1"; fi; }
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
LAB_STALE_OWNER=""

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
      busy)
        if lock_is_stale; then
          echo "removed a stale deploy lock: its owner ran on this server and its process is gone ($LAB_STALE_OWNER)"
          continue
        fi ;;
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

lock_is_stale() {
  local state
  state=$(remote "LAB_LOCK=$LAB_LOCK bash -s" <<'REMOTE'
owner=$(cat "$LAB_LOCK/owner" 2>/dev/null || true)
host=$(printf '%s\n' "$owner" | sed -n 's/.* from \([^ ]*\) pid \([0-9][0-9]*\) since .*/\1/p')
pid=$(printf '%s\n' "$owner" | sed -n 's/.* from \([^ ]*\) pid \([0-9][0-9]*\) since .*/\2/p')
if [ -n "$host" ] && [ -n "$pid" ] && [ "$host" = "$(hostname -s 2>/dev/null || echo unknown)" ] && ! kill -0 "$pid" 2>/dev/null && [ ! -d "/proc/$pid" ]; then
  rm -rf "$LAB_LOCK" && printf 'stale %s\n' "$owner"
fi
REMOTE
) || state=""
  case "$state" in
    stale*) LAB_STALE_OWNER=${state#stale }; return 0 ;;
    *) return 1 ;;
  esac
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

release_images_from_json() {
  local json="$1" sha="$2" out="$3"
  python3 - "$json" "$sha" "$out" "${LAB_DEPLOY_IMAGES[@]}" <<'PY' || return 1
import json, sys
path, sha, out, names = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4:]
try:
    data = json.load(open(path))
except (OSError, ValueError) as error:
    sys.exit(f"release.json could not be read: {error}")
if not isinstance(data, dict) or data.get("commit") != sha:
    sys.exit(f"release.json is not for {sha}")
images = data.get("images") if isinstance(data.get("images"), dict) else {}
with open(out, "w") as f:
    for name in names:
        ref = images.get(name, "")
        f.write(f"LAB_IMAGE_{name.upper()}={ref if isinstance(ref, str) else ''}\n")
PY
}

# GitHub's status=success filter leaves out a run that only passed when one of its jobs was re-run, so every query below filters the
# runs on their conclusion instead: a release that went green on a second attempt is still the latest green main.
resolve_release_commit() {
  local sha
  command -v gh >/dev/null || { echo "gh is required to find the release CI promoted" >&2; return 1; }
  if [ -n "${LAB_RELEASE:-}" ]; then
    sha=$(gh api "repos/$LAB_REPO/commits/$LAB_RELEASE" --jq .sha) || return 1
  else
    sha=$(gh run list -R "$LAB_REPO" --workflow ci.yml --branch main --event push --limit 50 --json headSha,conclusion --jq '[.[] | select(.conclusion == "success")][0].headSha // empty') || return 1
  fi
  if ! [[ "$sha" =~ ^[0-9a-f]{40}$ ]]; then
    echo "no successful CI run on main for ${LAB_RELEASE:-the latest commit}, so there is no promoted release to deploy" >&2
    return 1
  fi
  printf '%s\n' "$sha"
}

release_pinned_check() {
  local out="$1" sha="$2"
  if grep -Evq '^LAB_IMAGE_[A-Z]+=ghcr\.io/[a-z0-9._/-]+@sha256:[0-9a-f]{64}$' "$out" || [ "$(wc -l < "$out")" -ne "${#LAB_DEPLOY_IMAGES[@]}" ]; then
    echo "could not pin every image of release $sha by digest:" >&2
    cat "$out" >&2
    return 1
  fi
}

resolve_release() {
  local out="$1" sha run dir prefix name digest
  rm -f "$out.sha"
  if [ -n "${LAB_RELEASE_DIR:-}" ]; then
    sha="${LAB_RELEASE:-}"
    echo "release $sha from the promoted release image the deploy hook fetched ($LAB_RELEASE_DIR)"
    release_images_from_json "$LAB_RELEASE_DIR/release.json" "$sha" "$out" || return 1
    release_pinned_check "$out" "$sha" || return 1
    cat "$out"
    printf '%s\n' "$sha" > "$out.sha"
    return 0
  fi
  command -v gh >/dev/null || { echo "gh is required to find the release CI promoted (or set LAB_BUILD_ON_VPS=1)" >&2; return 1; }
  if [ -n "${LAB_RELEASE:-}" ]; then
    sha=$(gh api "repos/$LAB_REPO/commits/$LAB_RELEASE" --jq .sha)
    run=$(gh run list -R "$LAB_REPO" --workflow ci.yml --branch main --event push --commit "$sha" --limit 20 --json databaseId,conclusion --jq '[.[] | select(.conclusion == "success")][0].databaseId // empty')
  else
    read -r run sha < <(gh run list -R "$LAB_REPO" --workflow ci.yml --branch main --event push --limit 50 --json databaseId,headSha,conclusion --jq '[.[] | select(.conclusion == "success")][0] // empty | "\(.databaseId) \(.headSha)"') || true
  fi
  if [ -z "${run:-}" ] || [ -z "${sha:-}" ]; then
    echo "no successful CI run on main for ${LAB_RELEASE:-the latest commit}, so there is no promoted release to deploy" >&2
    return 1
  fi
  echo "release $sha from CI run $run"
  dir=$(mktemp -d)
  : > "$out"
  if gh run download "$run" -R "$LAB_REPO" -n release -D "$dir" >/dev/null 2>&1; then
    release_images_from_json "$dir/release.json" "$sha" "$out" || { echo "release.json of run $run is not for $sha" >&2; return 1; }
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
  release_pinned_check "$out" "$sha" || return 1
  cat "$out"
  printf '%s\n' "$sha" > "$out.sha"
}

verify_release_signatures() {
  local file="$1" ref
  local refs=()
  if [ -n "${LAB_SKIP_SIGNATURE_CHECK:-}" ]; then
    echo "SIGNATURE CHECK SKIPPED: LAB_SKIP_SIGNATURE_CHECK=1, so the signatures of these images were NOT verified on this deploy" >&2
    return 0
  fi
  [ -s "$file.sha" ] || { echo "$file.sha is missing, so there is no commit to check the signatures against" >&2; return 1; }
  while IFS= read -r ref; do refs+=("$ref"); done < <(cut -d= -f2- "$file")
  [ "${#refs[@]}" -gt 0 ] || { echo "$file lists no image, so there is nothing to verify" >&2; return 1; }
  "$(dirname "${BASH_SOURCE[0]}")/../verify-signatures.sh" --optional --repo "$LAB_REPO" --ref refs/heads/main --sha "$(cat "$file.sha")" "${refs[@]}"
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
LAB_SNAPSHOT_DONE=""
LAB_RESTORE_FAILURE=""

read -r -d '' LAB_SERVER_LIB <<'REMOTE' || true
set -euo pipefail
cd "$LAB_DIR"
fingerprint() {
  if [ -f "$1/images.env" ]; then cat "$1/images.env"; fi
  printf 'release=%s\n' "$(cat "$1/release.sha" 2>/dev/null || true)"
}
pinned() {
  local name names="$LAB_IMAGE_NAMES" compose="$1/deploy-vps/docker-compose.yml"
  [ -f "$1/images.env" ] || return 1
  if [ -f "$compose" ]; then names=$(grep -o 'LAB_IMAGE_[A-Z]*' "$compose" | sed 's/^LAB_IMAGE_//' | sort -u); fi
  [ -n "$names" ] || return 1
  for name in $names; do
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
slot_kind() {
  if [ ! -d "$1" ]; then echo missing
  elif [ -f "$1/images.env" ] && pinned "$1"; then echo digests
  elif [ -f "$1/images.env" ] && [ -f local-images.rebuilt ]; then echo mixed-rebuilt
  elif [ -f "$1/images.env" ]; then echo mixed
  elif [ -f "$1/deploy-vps/docker-compose.yml" ] && [ -f local-images.rebuilt ]; then echo built-rebuilt
  elif [ -f "$1/deploy-vps/docker-compose.yml" ]; then echo built
  else echo none
  fi
}
same_tree() {
  if [ ! -e "$1" ] && [ ! -e "$2" ]; then return 0; fi
  [ -e "$1" ] && [ -e "$2" ] && diff -rq "$1" "$2" >/dev/null 2>&1
}
same_as_live() {
  [ "$(fingerprint "$1")" = "$(fingerprint .)" ] \
    && same_tree "$1/deploy-vps" app/deploy/vps \
    && same_tree "$1/web" web \
    && same_tree "$1/smoke/smoke-public.py" app/scripts/smoke-public.py \
    && same_tree "$1/smoke/smoke-public.sh" app/scripts/smoke-public.sh
}
REMOTE

on_server() {
  local names
  names=$(printf '%s ' "${LAB_DEPLOY_IMAGES[@]}" | tr '[:lower:]' '[:upper:]')
  { printf '%s\n' "$LAB_SERVER_LIB"; cat; } | remote "LAB_DIR=$LAB_DIR LAB_SSH=$LAB_SSH LAB_IMAGE_NAMES='${names% }' $* bash -s"
}

release_slot_kind() {
  on_server SLOT="$1" <<'REMOTE'
slot_kind "$SLOT"
REMOTE
}

release_snapshot() {
  on_server <<'REMOTE' || return 1
recover_target
if [ -d running ]; then
  if proven; then
    echo "removed the $LAB_DIR/running an earlier run left ($(commit_of running)): the live release passed its health checks and smoke, so nothing needs it"
  elif same_as_live running; then
    echo "removed the $LAB_DIR/running an earlier run left: it holds the same digests and files as the live release"
  elif [ "$(slot_kind running)" = none ]; then
    echo "removed the $LAB_DIR/running an earlier run left: it holds no release to go back to"
  else
    echo "$LAB_DIR/running holds $(commit_of running), which an earlier run kept because it did not finish, and the live release ($(commit_of .)) is neither the same nor marked as proven. Nothing was changed. Put the kept release back with LAB_RESTORE_KEPT=1 scripts/deploy-vps.sh, or, once you are sure nobody needs it, remove it with: ssh $LAB_SSH rm -rf $LAB_DIR/running" >&2
    exit 1
  fi
  rm -rf running
fi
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
mv running.tmp running
case "$(slot_kind running)" in
  digests) digests="digests in images.env" ;;
  built) digests="no images.env, the stack was built on the server and its lab/*:local images are what a rollback starts again" ;;
  built-rebuilt) digests="no images.env, the stack was built on the server, but a LAB_BUILD_ON_VPS=1 build ($(cat local-images.rebuilt)) has rebuilt lab/*:local since that stack was proven, so a rollback to it refuses" ;;
  mixed) digests="an images.env that does not pin every image (a docs deploy changed it), so a rollback starts the images it leaves out again from lab/*:local" ;;
  mixed-rebuilt) digests="an images.env that does not pin every image (a docs deploy changed it), but a LAB_BUILD_ON_VPS=1 build ($(cat local-images.rebuilt)) has rebuilt lab/*:local since that stack was proven, so a rollback to it refuses" ;;
  *) digests="no images.env and no compose file, nothing deployed yet" ;;
esac
if [ -f running/proven ]; then state="proven by its health checks and smoke"; else state="not proven by a health check and smoke"; fi
echo "running release kept in $LAB_DIR/running: $(commit_of running), $digests, $state"
if [ -d prev ]; then echo "rollback target ($LAB_DIR/prev): $(commit_of prev)"; else echo "rollback target ($LAB_DIR/prev): none yet"; fi
REMOTE
  LAB_SNAPSHOT_TAKEN=1
}

release_unprove() {
  remote "rm -f $LAB_DIR/release.proven"
}

release_restore() {
  local slot="$1" what="${2:-all}"
  on_server SLOT="$slot" WHAT="$what" <<'REMOTE'
if [ ! -d "$SLOT" ]; then echo "there is no $LAB_DIR/$SLOT on the server, so there is nothing to put back" >&2; exit 1; fi
if [ "$WHAT" = all ]; then
  case "$(slot_kind "$SLOT")" in
    digests|mixed)
      rm -f release.proven
      cp -p "$SLOT/images.env" images.env.restore
      mv -f images.env.restore images.env ;;
    built)
      rm -f release.proven images.env ;;
    built-rebuilt|mixed-rebuilt)
      echo "$LAB_DIR/$SLOT holds a stack that runs images built on the server, but a LAB_BUILD_ON_VPS=1 build ($(cat local-images.rebuilt)) has rebuilt the lab/*:local images since that stack was proven, so starting it again would run other images. Nothing was put back" >&2
      exit 1 ;;
    *)
      echo "$LAB_DIR/$SLOT has neither an images.env nor a compose file, so there is no release to go back to" >&2
      exit 1 ;;
  esac
  if [ -f "$SLOT/release.sha" ]; then cp -p "$SLOT/release.sha" release.sha; else rm -f release.sha; fi
fi
if [ -d "$SLOT/deploy-vps" ]; then mkdir -p app/deploy/vps; rsync -a --delete "$SLOT/deploy-vps/" app/deploy/vps/; fi
if [ -d "$SLOT/web" ]; then mkdir -p web; rsync -a --delete "$SLOT/web/" web/; fi
if [ -d "$SLOT/smoke" ]; then mkdir -p app/scripts; cp -p "$SLOT"/smoke/* app/scripts/; fi
rm -f rehearse-broken.yml
if [ "$WHAT" = all ]; then
  if [ -f images.env ]; then how="the digests"; else how="the stack built on the server"; fi
  echo "restored $how of $(commit_of .) with its compose file, Caddyfile, console and smoke from $LAB_DIR/$SLOT"
elif [ "$WHAT" = files-unproven ]; then
  echo "put back the compose file, Caddyfile, console and smoke of the running release, $(commit_of .), which stays unproven"
else
  if [ -f "$SLOT/proven" ] && [ "$(cat "$SLOT/proven")" = "$(fingerprint .)" ]; then
    cp -p "$SLOT/proven" release.proven.tmp
    mv -f release.proven.tmp release.proven
  fi
  echo "put back the compose file, Caddyfile, console and smoke of the running release, $(commit_of .)"
fi
REMOTE
}

release_mark_proven() {
  on_server <<'REMOTE'
mark_proven
REMOTE
}

release_mark_rebuilding() {
  on_server COMMIT="$1" <<'REMOTE'
printf '%s since %s\n' "$COMMIT" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > local-images.rebuilt.tmp
mv -f local-images.rebuilt.tmp local-images.rebuilt
REMOTE
}

release_promote() {
  on_server <<'REMOTE'
mark_proven
if [ ! -f images.env ] && [ -f local-images.rebuilt ]; then
  rm -f local-images.rebuilt
  echo "the lab/*:local images are the ones this proven stack runs, so a later rollback may start it again"
fi
recover_target
if [ -d prev ]; then target="$(commit_of prev)"; else target="none yet"; fi
if [ ! -d running ]; then
  why="left no snapshot in $LAB_DIR/running"
elif ! pinned running; then
  why="was not pinned by digest for every image (nothing deployed yet, a stack built on the server, or one changed by a docs deploy)"
elif [ ! -f running/proven ]; then
  why="was not marked as proven when this deploy started: it failed its health checks or smoke, a docs deploy or a put-back that failed left it unchecked, or an older script deployed it"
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
  if [ "$LAB_SSH" = local ]; then
    LAB_URL="https://$LAB_HOST" DEMO_PASSWORD="$password" docker run --rm --network host -e LAB_URL -e DEMO_PASSWORD \
      -v "$(cd "$(dirname "$script")" && pwd):/smoke:ro" "$LAB_SMOKE_IMAGE" python -u /smoke/smoke-public.py
    return
  fi
  LAB_URL="https://$LAB_HOST" DEMO_PASSWORD="$password" "$script"
}

kept_commit() {
  remote "cat $LAB_DIR/running/release.sha 2>/dev/null || echo 'an unknown commit'" || echo "an unknown commit"
}

restore_release() {
  local slot="$1" smoke="$2" result="$3" failed="$4" commit
  LAB_RESTORE_FAILURE=""
  if ! release_restore "$slot" all; then
    LAB_RESTORE_FAILURE="its digests and files could not be put back from $LAB_DIR/$slot"
    release_log "$failed" skipped unknown || true
    return 3
  fi
  if ! compose "up -d --remove-orphans --no-build"; then echo "compose could not start the release kept in $LAB_DIR/$slot" >&2; fi
  edge_refresh || true
  commit=$(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo unknown") || commit=unknown
  if ! wait_healthy; then
    LAB_RESTORE_FAILURE="it is back on the server, but its services did not become healthy"
    release_log "$failed" skipped "$commit" || true
    return 3
  fi
  if ! release_smoke "$smoke"; then
    LAB_RESTORE_FAILURE="it is back and healthy, but its smoke failed"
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
  local gate="$1" commit="$2" smoke="$3" swapped_at="${4:-$SECONDS}" built_here="${5:-}" started=$SECONDS outcome=fail kind
  if [ "$gate" = health ]; then outcome=skipped; fi
  if [ "$gate" = rehearsal-not-broken ]; then outcome=pass; fi
  release_log "failed-$gate" "$outcome" "$commit" || true
  kind=$(release_slot_kind running) || kind=""
  if { [ "$kind" = built-rebuilt ] || [ "$kind" = mixed-rebuilt ]; } && [ -z "$built_here" ]; then
    echo "release $commit failed at the $gate gate. The stack it replaced runs images built on the server, but an earlier LAB_BUILD_ON_VPS=1 build that did not finish has rebuilt lab/*:local since that stack was proven ($(remote "cat $LAB_DIR/local-images.rebuilt" 2>/dev/null || echo 'when is unknown')), so starting it again would run other images and there is nothing to roll back to. It is still running, broken; LAB_BUILD_ON_VPS=1 from a good commit, or a deploy by digest, brings the lab back." >&2
    LAB_SNAPSHOT_DONE=1
    return 3
  fi
  case "$kind" in
    digests)
      echo "release $commit failed at the $gate gate, rolling back to the digests of the release it replaced" >&2 ;;
    built|built-rebuilt)
      if [ -n "$built_here" ]; then
        echo "release $commit failed at the $gate gate. The stack it replaced was built on the server too, and this deploy rebuilt the lab/*:local images that stack ran, so there is nothing to roll back to. It is still running, broken; LAB_BUILD_ON_VPS=1 from a good commit, or a deploy by digest, brings the lab back." >&2
        LAB_SNAPSHOT_DONE=1
        return 3
      fi
      echo "release $commit failed at the $gate gate, rolling back to the stack it replaced, which was built on the server and starts again from its lab/*:local images" >&2 ;;
    mixed|mixed-rebuilt)
      if [ -n "$built_here" ]; then
        echo "release $commit failed at the $gate gate. The stack it replaced did not pin every image by digest (a docs deploy changed it), so the images it left out ran from lab/*:local, and this deploy rebuilt the lab/*:local images that stack ran, so there is nothing to roll back to. It is still running, broken; LAB_BUILD_ON_VPS=1 from a good commit, or a deploy by digest, brings the lab back." >&2
        LAB_SNAPSHOT_DONE=1
        return 3
      fi
      echo "release $commit failed at the $gate gate, rolling back to the stack it replaced, which a docs deploy changed: the digests it pins come back and the images it leaves out start again from lab/*:local" >&2 ;;
    none|missing)
      echo "release $commit failed at the $gate gate and there is no previous release on the server to roll back to ($LAB_DIR/running holds none, so nothing ran before it). It is still running, broken." >&2
      LAB_SNAPSHOT_DONE=1
      return 3 ;;
    *)
      echo "release $commit failed at the $gate gate, and $LAB_SSH could not be reached to read the release it replaced, so nothing was rolled back. The failed release may still be running." >&2
      return 3 ;;
  esac
  if restore_release running "$smoke" rolled-back rollback-failed; then
    LAB_SNAPSHOT_DONE=1
    echo "ROLLED BACK: release $commit failed at the $gate gate, the previous release $(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo '(commit unknown)'" || echo '(commit unknown)') is live again and its smoke passed. The lab ran the failed release for $((SECONDS - swapped_at)) s, from the swap of images.env to the passing smoke of the previous release; the rollback itself took $((SECONDS - started)) s. The rollback target did not move." >&2
    return 2
  fi
  echo "ROLLBACK FAILED: release $commit failed at the $gate gate and the release it replaced is not live again: $LAB_RESTORE_FAILURE. The lab needs a person now." >&2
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

rollback_target_ready() {
  local state
  state=$(rollback_target_state) || state=""
  case "$state" in
    ready) return 0 ;;
    none)
      echo "LAB_ROLLBACK=1: there is no rollback target ($LAB_DIR/prev) on the server, so there is nothing to roll back to. A target exists only after a release replaces a proven one and passes its own health checks and smoke." >&2 ;;
    unpinned)
      echo "LAB_ROLLBACK=1: $LAB_DIR/prev does not pin every image by digest, so there is nothing safe to roll back to" >&2 ;;
    same)
      echo "LAB_ROLLBACK=1: the rollback target is the release that is live now (a LAB_ROLLBACK=1 already went back to it), so a rollback would change nothing. Deploy the release you want with LAB_RELEASE=<commit> instead." >&2 ;;
    *)
      echo "LAB_ROLLBACK=1: could not read the rollback target on $LAB_SSH" >&2 ;;
  esac
  return 1
}

file_sha256() {
  if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi
}

install_hook() {
  local hook="scripts/vps/deploy-hook"
  say "Install the deploy hook in $LAB_DIR/bin on $LAB_SSH (only a workstation does this, never a deploy)"
  remote "mkdir -p $LAB_DIR/bin $LAB_DIR/logs && cat > $LAB_DIR/bin/deploy-hook.new && chmod 755 $LAB_DIR/bin/deploy-hook.new" < "$hook"
  printf 'LAB_DIR=%q\nLAB_REPO=%q\nLAB_HOST=%q\nLAB_PROXY_DIR=%q\n' "$LAB_DIR" "$LAB_REPO" "$LAB_HOST" "$LAB_PROXY_DIR" \
    | remote "cat > $LAB_DIR/bin/deploy-hook.conf.new && chmod 644 $LAB_DIR/bin/deploy-hook.conf.new"
  remote "mv -f $LAB_DIR/bin/deploy-hook.conf.new $LAB_DIR/bin/deploy-hook.conf && mv -f $LAB_DIR/bin/deploy-hook.new $LAB_DIR/bin/deploy-hook"
  echo "deploy hook installed: $LAB_DIR/bin/deploy-hook (sha256 $(file_sha256 "$hook"))"
  echo "the Actions key goes into the deploy user's authorized_keys with exactly this prefix, or it gets a shell:"
  echo "  restrict,command=\"$LAB_DIR/bin/deploy-hook\" ssh-ed25519 AAAA... lab-deploy"
}

hook_status() {
  local out installed local_sum
  if ! out=$(remote "$LAB_DIR/bin/deploy-hook status"); then
    echo "could not ask the deploy hook on $LAB_SSH for its status. Is it installed? scripts/deploy-vps.sh install-hook" >&2
    return 1
  fi
  printf '%s\n' "$out"
  installed=$(printf '%s\n' "$out" | sed -n 's/^hook sha256: //p')
  local_sum=$(file_sha256 scripts/vps/deploy-hook)
  if [ "$installed" != "$local_sum" ]; then
    echo "HOOK DRIFT: the hook on the server (sha256 $installed) is not scripts/vps/deploy-hook of this tree ($local_sum). If this tree is main, reinstall it with: scripts/deploy-vps.sh install-hook" >&2
  fi
}
ensure_secrets() {
  remote "LAB_DIR=$LAB_DIR bash -s" <<'REMOTE'
set -euo pipefail
env_file="$LAB_DIR/.env"
touch "$env_file"; chmod 600 "$env_file"
ensure() { grep -q "^$1=" "$env_file" || printf '%s=%s\n' "$1" "$2" >> "$env_file"; }
ensure AUTH_SIGNING_KEY "$(openssl rand -base64 48 | tr -d '\n')"
ensure BFF_SESSION_KEY "$(openssl rand -base64 48 | tr -d '\n')"
ensure PASSWORD_PEPPER "$(openssl rand -base64 32 | tr -d '\n')"
ensure ADMIN_API_KEY "$(openssl rand -hex 24)"
ensure POSTGRES_PASSWORD "$(openssl rand -hex 24)"
ensure LEDGER_APP_PASSWORD "$(openssl rand -hex 24)"
ensure DEMO_PASSWORD "lab-$(openssl rand -hex 6)"
REMOTE
}

seed_demo() {
  if [ -z "$(remote "test -f $LAB_DIR/.seeded && echo yes || true")" ]; then
    echo "Accounts and Identity go into seed mode (internal network only, relaxed limits) for the length of the seed"
    local seed_env="LAB_SEED_CLOCK=true ACCOUNTS_WRITE_PERMIT=5000 ACCOUNTS_GLOBAL_PERMIT=20000 IDENTITY_REGISTER_PERMIT=50 IDENTITY_LOGIN_PERMIT=200 IDENTITY_GLOBAL_PERMIT=2000 IDENTITY_CONFIRM_PERMIT=100"
    remote "$(images_env)cd $LAB_DIR/app/deploy/vps && $seed_env docker compose --env-file $LAB_DIR/.env -p lab up -d --no-build --force-recreate accounts-api identity"
    wait_healthy
    remote "set -a; . $LAB_DIR/.env; set +a; ${SEED_DAYS:+SEED_DAYS=$SEED_DAYS }docker run --rm --network lab_internal -e DEMO_PASSWORD -e AUTH_SIGNING_KEY -e SEED_DAYS -v $LAB_DIR/app/scripts/seed-demo.py:/seed.py:ro python:3.12-alpine python -u /seed.py"
    echo "Back to normal mode: seed clock off, production limits"
    compose "up -d --force-recreate accounts-api identity"
    wait_healthy
    remote "set -a; . $LAB_DIR/.env; set +a; docker run --rm --network lab_internal -e DEMO_PASSWORD -e SEED_VERIFY=1 -v $LAB_DIR/app/scripts/seed-demo.py:/seed.py:ro python:3.12-alpine python -u /seed.py"
    remote "touch $LAB_DIR/.seeded"
  else
    echo "already seeded"
  fi
}

hardening_check() {
  remote "ONLY='$*' bash -s" <<'REMOTE'
set -euo pipefail
ids=$(docker ps -q --filter label=com.docker.compose.project=lab)
if [ -z "$ids" ]; then echo "no container of the lab project is running" >&2; exit 1; fi
bad=0
seen=""
for id in $ids; do
  name=$(docker inspect -f '{{index .Config.Labels "com.docker.compose.service"}}' "$id")
  if [ -n "$ONLY" ] && ! printf '%s\n' $ONLY | grep -qx "$name"; then continue; fi
  seen="$seen $name"
  read -r readonly capdrop capadd nnp pids memory privileged < <(docker inspect -f '{{.HostConfig.ReadonlyRootfs}} {{json .HostConfig.CapDrop}} {{json .HostConfig.CapAdd}} {{json .HostConfig.SecurityOpt}} {{.HostConfig.PidsLimit}} {{.HostConfig.Memory}} {{.HostConfig.Privileged}}' "$id")
  uids=$(docker top "$id" -eo pid,uid | awk 'NR > 1 { print $2 }' | sort -u | tr '\n' ' ' | sed 's/ $//')
  problems=""
  [ "$readonly" = true ] || problems="$problems writable-root"
  [ "$capdrop" = '["ALL"]' ] || problems="$problems capabilities"
  case "$capadd" in null|'[]') kept=none ;; '["NET_BIND_SERVICE"]'|'["CAP_NET_BIND_SERVICE"]') kept=NET_BIND_SERVICE ;; *) kept="$capadd"; problems="$problems cap-add" ;; esac
  case "$nnp" in *no-new-privileges:true*) ;; *) problems="$problems new-privileges" ;; esac
  [ "${pids:-0}" -gt 0 ] 2>/dev/null || problems="$problems no-pids-limit"
  [ "${memory:-0}" -gt 0 ] 2>/dev/null || problems="$problems no-memory-limit"
  [ "$privileged" = false ] || problems="$problems privileged"
  if [ -z "$uids" ] || printf '%s\n' $uids | grep -qx 0; then problems="$problems root-process"; fi
  if [ -n "$problems" ]; then
    echo "FAIL $name:$problems (cap_add: $capadd, uids: ${uids:-none})" >&2
    bad=1
  else
    echo "ok   $name read-only, cap_drop ALL, cap_add $kept, no-new-privileges, pids $pids, memory $((memory / 1048576)) MB, uids $uids"
  fi
done
for want in $ONLY; do
  case " $seen " in *" $want "*) ;; *) echo "FAIL $want: no running container" >&2; bad=1 ;; esac
done
exit "$bad"
REMOTE
}

edge_mounts_readable() {
  remote "LAB_DIR=$LAB_DIR bash -s" <<'REMOTE'
set -euo pipefail
web="$LAB_DIR/web"
caddyfile="$LAB_DIR/app/deploy/vps/edge/Caddyfile"
mkdir -p "$web"
chmod -R o+rX "$web"
chmod o+r "$caddyfile"
left=$(find "$web" "$caddyfile" \( -type f ! -perm -o+r \) -o \( -type d ! -perm -o+rx \) | head -5)
if [ -n "$left" ]; then
  echo "the edge runs as uid 65534 and cannot read: $left" >&2
  exit 1
fi
echo "the console and the edge Caddyfile are readable by the edge user (uid 65534)"
REMOTE
}
