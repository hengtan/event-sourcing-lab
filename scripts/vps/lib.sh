#!/usr/bin/env bash
set -euo pipefail

LAB_SSH="${LAB_SSH:-darktube}"
LAB_HOST="${LAB_HOST:-lab.mocktstudio.com}"
LAB_DIR="${LAB_DIR:-/srv/lab}"
LAB_PROXY_DIR="${LAB_PROXY_DIR:-/srv/proxy}"
LAB_MIN_AVAILABLE_MB="${LAB_MIN_AVAILABLE_MB:-7000}"
LAB_REPO="${LAB_REPO:-hengtan/event-sourcing-lab}"
LAB_DEPLOY_IMAGES=(accounts identity transfers bff docs study ledger)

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

# GitHub's status=success filter leaves out a run that only passed when one of its jobs was re-run, so the runs are filtered on their
# conclusion here instead: a release that went green on a second attempt is still the latest green main.
resolve_release() {
  local out="$1" sha run dir prefix name ref digest
  rm -f "$out.sha"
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
  local tries=${1:-90}
  for _ in $(seq 1 "$tries"); do
    if edge_health 2>/dev/null; then echo "all services healthy"; return 0; fi
    sleep 3
  done
  echo "services did not become healthy in time" >&2
  compose ps >&2 || true
  return 1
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
