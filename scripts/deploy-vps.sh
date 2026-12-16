#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/vps/lib.sh

work=$(mktemp -d)
images_file="$work/images.env"
src=""
cleanup() {
  release_lock
  if [ -n "$src" ] && [ "$src" != "$PWD" ]; then
    git worktree remove --force "$src" >/dev/null 2>&1 || true
    git worktree prune
  fi
  rm -rf "$work"
}
trap cleanup EXIT

if [ -z "${LAB_BUILD_ON_VPS:-}" ]; then
  say "Resolve the release CI promoted (LAB_RELEASE=${LAB_RELEASE:-latest green main})"
  resolve_release "$images_file"
  say "Check out the release commit, so the console, the compose file, the Caddyfile and the seed come from it and not from this working tree"
  release_checkout "$(cat "$images_file.sha")" "$work/src"
  src="$work/src"
else
  say "Emergency path: build on the server from the current HEAD"
  head=$(git rev-parse HEAD)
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

ledger_migrate=""
if grep -q '^  ledger-migrate:' "$src/deploy/vps/docker-compose.yml"; then ledger_migrate=ledger-migrate; fi

say "Take the deploy lock on the server (shared with scripts/deploy-docs-vps.sh)"
acquire_lock deploy-vps "${LAB_WAIT_MINUTES:-20}"

say "Preflight"
remote "free -m | awk '/^Mem:/{print \"available MB:\", \$7}'"
available=$(remote "free -m | awk '/^Mem:/{print \$7}'")
if [ "$available" -lt "$LAB_MIN_AVAILABLE_MB" ] && [ -z "$(remote "docker ps -q -f name=lab-edge")" ]; then
  echo "only ${available} MB available, the lab needs about ${LAB_MIN_AVAILABLE_MB} MB of headroom. Stopping." >&2
  exit 1
fi
remote "docker network inspect web >/dev/null && mkdir -p $LAB_DIR/web $LAB_DIR/app"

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
ensure LEDGER_APP_PASSWORD "$(openssl rand -hex 24)"
ensure DEMO_PASSWORD "lab-$(openssl rand -hex 6)"
REMOTE
ensure_study_auth

if [ -z "${LAB_BUILD_ON_VPS:-}" ]; then
  say "Pull the images by digest, nothing is built on the server ($LAB_DIR/images.env changes only after the pull succeeded)"
  remote "umask 077; cat > $LAB_DIR/images.env.new" < "$images_file"
  if ! pull_images "$LAB_DIR/images.env.new" accounts-api identity transfers bff docs study $ledger_migrate; then
    remote "rm -f $LAB_DIR/images.env.new"
    exit 1
  fi
  remote "mv -f $LAB_DIR/images.env.new $LAB_DIR/images.env"

  say "Start the stack"
  compose "up -d --remove-orphans --no-build"
else
  say "Emergency path: build the images on the server (one at a time, lowest priority, so the other apps are not starved)"
  remote "cd $LAB_DIR/app/deploy/vps && COMPOSE_PARALLEL_LIMIT=1 nice -n 19 ionice -c3 docker compose --env-file $LAB_DIR/.env -p lab --profile migrate build"
  remote "rm -f $LAB_DIR/images.env"

  say "Start the stack"
  compose "up -d --remove-orphans"
fi
remote "LAB_DIR=$LAB_DIR bash -s" <<'REMOTE'
set -euo pipefail
now=$(sha256sum "$LAB_DIR/app/deploy/vps/edge/Caddyfile" | cut -d' ' -f1)
if [ "$now" != "$(cat "$LAB_DIR/.edge-hash" 2>/dev/null || true)" ]; then
  docker restart lab-edge >/dev/null
  echo "$now" > "$LAB_DIR/.edge-hash"
  echo "edge restarted for a new Caddyfile"
fi
REMOTE
wait_healthy

if [ -n "$ledger_migrate" ]; then
  say "Split the ledger database roles: the migration owner keeps the tables and triggers, ledger_app gets only what the Ledger uses (one transaction, idempotent, every row kept)"
  compose "--profile migrate run --rm -T ledger-migrate"
  say "Compare every ledger balance with the sum of its postings, per tenant (read only, as ledger_app)"
  compose "--profile migrate run --rm -T ledger-migrate verify" || echo "ledger verify did not come back clean (exit 2 is drift, 1 is a failed run): read the lines above before trusting the book" >&2
fi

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

say "Route the public host through the existing proxy (backup, validate, reload, rollback on failure)"
caddy_apply add

say "Smoke against https://$LAB_HOST"
password=$(remote "grep '^DEMO_PASSWORD=' $LAB_DIR/.env | cut -d= -f2-")
LAB_URL="https://$LAB_HOST" DEMO_PASSWORD="$password" "$src/scripts/smoke-public.sh"
