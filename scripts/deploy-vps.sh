#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/vps/lib.sh

work=$(mktemp -d)
images_file="$work/images.env"
src=""
commit=""
phase=""
gate=""
rehearse="${LAB_REHEARSE_BROKEN:-}"
swapped_at=""

on_exit() {
  local rc=$?
  if [ "$rc" -ne 0 ] && [ -n "$LAB_LOCK_HELD" ]; then
    case "$phase" in
      synced)
        echo "the deploy stopped before the stack was touched, putting the compose file, Caddyfile, console and smoke of the running release back. The rollback target did not move." >&2
        release_restore running files >&2 || true ;;
      started)
        rc=0
        rollback_release "$gate" "$commit" "$(previous_smoke running "$work/prev-smoke" "$PWD/scripts/smoke-public.sh")" "$swapped_at" || rc=$?
        if [ "$gate" = rehearsal-not-broken ] && [ "$rc" -eq 2 ]; then
          echo "the rehearsal override did not break the release, so the rehearsal proved nothing. The previous release is back." >&2
          rc=1
        fi ;;
    esac
  fi
  if [ -n "$LAB_LOCK_HELD" ]; then
    if [ -n "$rehearse" ]; then remote "rm -f $LAB_REHEARSAL_OVERRIDE" || true; fi
    if [ -n "$LAB_SNAPSHOT_TAKEN" ] && [ "$rc" -ne 3 ]; then remote "rm -rf $LAB_DIR/running" || true; fi
  fi
  release_lock
  if [ -n "$src" ] && [ "$src" != "$PWD" ]; then
    git worktree remove --force "$src" >/dev/null 2>&1 || true
    git worktree prune
  fi
  rm -rf "$work"
  exit "$rc"
}
trap on_exit EXIT

if [ -n "${LAB_ROLLBACK:-}" ]; then
  if [ -n "$rehearse" ] || [ -n "${LAB_BUILD_ON_VPS:-}" ]; then
    echo "LAB_ROLLBACK=1 runs alone, without LAB_REHEARSE_BROKEN or LAB_BUILD_ON_VPS" >&2
    exit 1
  fi
  say "Take the deploy lock on the server (shared with scripts/deploy-docs-vps.sh)"
  acquire_lock deploy-vps-rollback "${LAB_WAIT_MINUTES:-20}"
  say "Roll back to the rollback target ($LAB_DIR/prev) on demand"
  rc=0
  rollback_on_demand "$work" "$PWD/scripts/smoke-public.sh" || rc=$?
  exit "$rc"
fi

if [ -n "$rehearse" ] && [ -n "${LAB_BUILD_ON_VPS:-}" ]; then
  echo "LAB_REHEARSE_BROKEN=1 rehearses the digest path only, so it does not run with LAB_BUILD_ON_VPS" >&2
  exit 1
fi

if [ -z "${LAB_BUILD_ON_VPS:-}" ]; then
  say "Resolve the release CI promoted (LAB_RELEASE=${LAB_RELEASE:-latest green main})"
  resolve_release "$images_file"
  say "Check out the release commit, so the console, the compose file, the Caddyfile and the seed come from it and not from this working tree"
  commit=$(cat "$images_file.sha")
  release_checkout "$commit" "$work/src"
  src="$work/src"
else
  say "Emergency path: build on the server from the current HEAD"
  head=$(git rev-parse HEAD)
  commit="$head-built-on-server"
  if [ -z "$(git status --porcelain)" ]; then
    release_checkout "$head" "$work/src"
    src="$work/src"
  elif [ -n "${LAB_ALLOW_DIRTY:-}" ]; then
    echo "LAB_ALLOW_DIRTY=1: deploying this working tree as it is, uncommitted and untracked files included, on top of $head"
    src="$PWD"
  else
    git status --short >&2
    echo "the working tree is not clean, so the server would run files that are in no commit. Commit or stash them, or set LAB_ALLOW_DIRTY=1 to deploy the tree as it is." >&2
    exit 1
  fi
fi

say "Take the deploy lock on the server (shared with scripts/deploy-docs-vps.sh)"
acquire_lock deploy-vps "${LAB_WAIT_MINUTES:-20}"

if [ -n "$rehearse" ]; then
  say "Rehearsal: the release must be the one already live, so nothing but the broken override changes"
  if ! remote "cat $LAB_DIR/images.env 2>/dev/null" | diff -u - "$images_file"; then
    echo "LAB_REHEARSE_BROKEN=1 redeploys only the release that is live now. Set LAB_RELEASE to the commit in $LAB_DIR/release.sha on the server." >&2
    exit 1
  fi
  echo "release $commit is the live one, the rehearsal will break it on purpose and the rollback must bring it back"
fi

say "Preflight"
remote "free -m | awk '/^Mem:/{print \"available MB:\", \$7}'"
available=$(remote "free -m | awk '/^Mem:/{print \$7}'")
if [ "$available" -lt "$LAB_MIN_AVAILABLE_MB" ] && [ -z "$(remote "docker ps -q -f name=lab-edge")" ]; then
  echo "only ${available} MB available, the lab needs about ${LAB_MIN_AVAILABLE_MB} MB of headroom. Stopping." >&2
  exit 1
fi
remote "docker network inspect web >/dev/null && mkdir -p $LAB_DIR/web $LAB_DIR/app"

say "Keep the running release in $LAB_DIR/running, so a failed deploy puts it back. The rollback target ($LAB_DIR/prev) moves only after this release passes its health checks and smoke"
release_snapshot
phase=synced

if [ -z "${LAB_SKIP_WEB:-}" ]; then
  say "Build the console (commerce screens off, the checkout services are not deployed)"
  "$src/scripts/vps/build-console.sh"
fi

say "Sync the sources and the console"
rsync -az --delete --exclude .git --exclude node_modules --exclude bin --exclude obj --exclude dist --exclude .env --exclude infra/data --exclude test-results --exclude docs-site/build --exclude .docusaurus --exclude .idea --exclude .k8s "$src/" "$LAB_SSH:$LAB_DIR/app/"
if [ -z "${LAB_SKIP_WEB:-}" ]; then rsync -az --delete "$src/clients/web/dist/" "$LAB_SSH:$LAB_DIR/web/"; fi

say "Secrets and settings (generated once on the server, never in git)"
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
ensure DEMO_PASSWORD "lab-$(openssl rand -hex 6)"
REMOTE
ensure_study_auth

if [ -z "${LAB_BUILD_ON_VPS:-}" ]; then
  say "Pull the images by digest, nothing is built on the server ($LAB_DIR/images.env changes only after the pull succeeded)"
  remote "umask 077; cat > $LAB_DIR/images.env.new" < "$images_file"
  if ! pull_images "$LAB_DIR/images.env.new" accounts-api identity transfers bff docs study; then
    remote "rm -f $LAB_DIR/images.env.new"
    exit 1
  fi
  phase=started
  gate=start
  swapped_at=$SECONDS
  remote "rm -f $LAB_DIR/release.proven && mv -f $LAB_DIR/images.env.new $LAB_DIR/images.env && printf '%s\\n' $commit > $LAB_DIR/release.sha"

  if [ -n "$rehearse" ]; then
    say "Rehearsal: start the stack with transfers listening on a port nothing calls, so its health and readiness fail through the edge"
    remote "cat > $LAB_REHEARSAL_OVERRIDE" <<'YAML'
services:
  transfers:
    environment:
      ASPNETCORE_URLS: http://+:8081
YAML
    compose "-f docker-compose.yml -f $LAB_REHEARSAL_OVERRIDE up -d --remove-orphans --no-build"
  else
    say "Start the stack"
    compose "up -d --remove-orphans --no-build"
  fi
else
  say "Emergency path: build the images on the server (one at a time, lowest priority, so the other apps are not starved)"
  remote "cd $LAB_DIR/app/deploy/vps && COMPOSE_PARALLEL_LIMIT=1 nice -n 19 ionice -c3 docker compose --env-file $LAB_DIR/.env -p lab build"
  phase=started
  gate=start
  swapped_at=$SECONDS
  remote "rm -f $LAB_DIR/release.proven $LAB_DIR/images.env && printf '%s\\n' $commit > $LAB_DIR/release.sha"

  say "Start the stack"
  compose "up -d --remove-orphans"
fi
edge_refresh
gate=health
wait_healthy

gate=seed
say "Seed the demo customers (first deploy or after a reset)"
if [ -z "$(remote "test -f $LAB_DIR/.seeded && echo yes || true")" ]; then
  echo "Accounts and Identity go into seed mode (internal network only, relaxed limits) for the length of the seed"
  seed_env="LAB_SEED_CLOCK=true ACCOUNTS_WRITE_PERMIT=5000 ACCOUNTS_GLOBAL_PERMIT=20000 IDENTITY_REGISTER_PERMIT=50 IDENTITY_LOGIN_PERMIT=200 IDENTITY_GLOBAL_PERMIT=2000 IDENTITY_CONFIRM_PERMIT=100"
  remote "$(images_env)cd $LAB_DIR/app/deploy/vps && $seed_env docker compose --env-file $LAB_DIR/.env -p lab up -d --no-build --force-recreate accounts-api identity"
  wait_healthy
  remote "set -a; . $LAB_DIR/.env; set +a; docker run --rm --network lab_internal -e DEMO_PASSWORD -e AUTH_SIGNING_KEY -v $LAB_DIR/app/scripts/seed-demo.py:/seed.py:ro python:3.12-alpine python -u /seed.py"
  echo "Back to normal mode: seed clock off, production limits"
  compose "up -d --force-recreate accounts-api identity"
  wait_healthy
  remote "set -a; . $LAB_DIR/.env; set +a; docker run --rm --network lab_internal -e DEMO_PASSWORD -e SEED_VERIFY=1 -v $LAB_DIR/app/scripts/seed-demo.py:/seed.py:ro python:3.12-alpine python -u /seed.py"
  remote "touch $LAB_DIR/.seeded"
else
  echo "already seeded"
fi

gate=proxy
say "Route the public host through the existing proxy (backup, validate, reload, rollback on failure)"
caddy_apply add

gate=smoke
say "Smoke against https://$LAB_HOST"
release_smoke "$src/scripts/smoke-public.sh"

if [ -n "$rehearse" ]; then
  gate=rehearsal-not-broken
  exit 1
fi
phase=done
say "Mark the release as proven and make the release it replaced the rollback target ($LAB_DIR/prev)"
if ! release_promote; then
  echo "release $commit is live and its smoke passed, but $LAB_DIR/release.proven and the rollback target could not be updated, so LAB_ROLLBACK=1 still goes to the target it had before this deploy" >&2
fi
say "Record the release on the server ($LAB_DIR/releases.log, append only)"
if ! release_log ok pass "$commit"; then
  echo "release $commit is live and its smoke passed, but its line could not be appended to $LAB_DIR/releases.log. Add it by hand; the release itself is fine." >&2
fi
