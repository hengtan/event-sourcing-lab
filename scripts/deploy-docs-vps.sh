#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/vps/lib.sh

HOSTS=(mocktstudio.com grana.mocktstudio.com lab.mocktstudio.com)
WAIT_MINUTES="${LAB_WAIT_MINUTES:-20}"
STAMP="$(date +%Y%m%d%H%M%S)"
COMMIT="$(git rev-parse HEAD)-docs"
BACKUP="$LAB_DIR/backups/docs-$STAMP"

codes() {
  for h in "${HOSTS[@]}"; do printf '%s %s\n' "$h" "$(curl -s -o /dev/null -m 15 -w '%{http_code}' "https://$h/" || echo 000)"; done
}

busy() { remote "pgrep -af 'deploy-vps|docker build|docker pull|dotnet publish|docker compose.* build|docker compose.* pull' | grep -v pgrep || true"; }

ROLLBACK_ARMED=""
on_exit() {
  local rc=$?
  if [ "$rc" -ne 0 ] && [ -n "$ROLLBACK_ARMED" ]; then
    if ! rollback; then rc=3; fi
  fi
  release_lock
  exit "$rc"
}
trap on_exit EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

say "Take the deploy lock on the server (shared with scripts/deploy-vps.sh, so a digest deploy and this one never overlap)"
acquire_lock deploy-docs-vps "$WAIT_MINUTES"

say "Is anything else building or pulling on the server?"
waited=0
while [ -n "$(busy)" ]; do
  if [ "$waited" -ge "$WAIT_MINUTES" ]; then echo "still busy after $WAIT_MINUTES minutes, not deploying:" >&2; busy >&2; exit 1; fi
  echo "busy, waiting a minute:"; busy | cut -c1-160
  sleep 60; waited=$((waited + 1))
done
echo "nothing else is deploying"

say "HTTP codes before"
codes | tee /tmp/docs-codes-before.txt

say "Check the public site locally (sources acknowledged, content guard, parity, build)"
if [ -z "${DOCS_DEPLOY_SKIP_CHECK:-}" ]; then make docs-public-check; else echo "skipped by DOCS_DEPLOY_SKIP_CHECK"; fi

say "Back up the edge Caddyfile and the compose file on the server"
remote "mkdir -p $BACKUP && cp -p $LAB_DIR/app/deploy/vps/edge/Caddyfile $BACKUP/Caddyfile && cp -p $LAB_DIR/app/deploy/vps/docker-compose.yml $BACKUP/docker-compose.yml && if [ -f $LAB_DIR/images.env ]; then cp -p $LAB_DIR/images.env $BACKUP/images.env; fi && echo backup in $BACKUP"

rollback() {
  local missed=""
  echo "rolling back the edge and the docs containers" >&2
  remote "cp -p $BACKUP/Caddyfile $LAB_DIR/app/deploy/vps/edge/Caddyfile && cp -p $BACKUP/docker-compose.yml $LAB_DIR/app/deploy/vps/docker-compose.yml" || missed="the Caddyfile and the compose file"
  remote "if [ -f $BACKUP/images.env ]; then cp -p $BACKUP/images.env $LAB_DIR/images.env; fi" || missed="${missed:+$missed, }images.env"
  compose "up -d --no-deps --remove-orphans edge docs study" || missed="${missed:+$missed, }the edge, docs and study containers"
  remote "docker restart lab-edge" || missed="${missed:+$missed, }the restart of the edge"
  codes >&2 || true
  if [ -n "$missed" ]; then
    echo "DOCS ROLLBACK INCOMPLETE: could not put back $missed. The backup is in $BACKUP on $LAB_SSH. The live release is not marked as proven, so no deploy makes it the rollback target, and the lab needs a person now." >&2
    release_log docs-rollback-failed fail "$COMMIT" >&2 || true
    return 1
  fi
  release_log docs-rolled-back fail "$COMMIT" >&2 || true
}
ROLLBACK_ARMED=1

say "The live release stops counting as proven: this deploy changes its compose file, Caddyfile and images.env, and only a deploy by digest that passes its health checks and smoke proves a release again"
remote "rm -f $LAB_DIR/release.proven"

say "Sync only what the docs need"
sync_dir() {
  local dir="$1"; shift
  rsync -az --delete "$@" "$dir/" "$LAB_SSH:$LAB_DIR/app/$dir/"
}
EXCLUDES=(--exclude node_modules --exclude .DS_Store --exclude test-results --exclude playwright-report --exclude .venv)
remote "mkdir -p $LAB_DIR/app/docs-public $LAB_DIR/app/docs-site $LAB_DIR/app/docs $LAB_DIR/app/contracts $LAB_DIR/app/tools/docs-visual/icones"
sync_dir docs-public "${EXCLUDES[@]}" --exclude /dist
sync_dir docs-site "${EXCLUDES[@]}" --exclude /build --exclude /.docusaurus --exclude /.generated
sync_dir docs "${EXCLUDES[@]}"
sync_dir contracts "${EXCLUDES[@]}"
sync_dir tools/docs-visual/icones "${EXCLUDES[@]}"
rsync -az deploy/vps/docker-compose.yml "$LAB_SSH:$LAB_DIR/app/deploy/vps/docker-compose.yml"
rsync -az deploy/vps/edge/Caddyfile "$LAB_SSH:$LAB_DIR/app/deploy/vps/edge/Caddyfile"
rsync -az scripts/vps/lib.sh "$LAB_SSH:$LAB_DIR/app/scripts/vps/lib.sh"

say "Study credentials (created once, only in $LAB_DIR/.env, never printed)"
ensure_study_auth

say "Validate the new edge Caddyfile before anything restarts"
if ! out=$(remote "set -a; . $LAB_DIR/.env; set +a; docker run --rm -e STUDY_BASIC_AUTH_USER -e STUDY_BASIC_AUTH_HASH -v $LAB_DIR/app/deploy/vps/edge/Caddyfile:/etc/caddy/Caddyfile:ro caddy:2-alpine caddy validate --config /etc/caddy/Caddyfile" 2>&1); then
  echo "$out" | tail -8 >&2; echo "the new edge Caddyfile is invalid, nothing was restarted" >&2; exit 1
fi
echo "edge Caddyfile is valid"

say "Build only the two docs images, lowest priority"
remote "cd $LAB_DIR/app/deploy/vps && COMPOSE_PARALLEL_LIMIT=1 nice -n 19 ionice -c3 docker compose --env-file $LAB_DIR/.env -p lab build docs study"
remote "if [ -f $LAB_DIR/images.env ]; then sed -i '/^LAB_IMAGE_DOCS=/d; /^LAB_IMAGE_STUDY=/d' $LAB_DIR/images.env; fi"

say "Start only docs, study and the edge"
edge_mounts_readable
compose "up -d --no-deps docs study"
compose "up -d --no-deps edge"
edge_refresh
wait_healthy

say "The three recreated containers run hardened"
hardening_check docs study edge

say "HTTP codes after"
codes | tee /tmp/docs-codes-after.txt
if ! diff -u /tmp/docs-codes-before.txt /tmp/docs-codes-after.txt; then echo "an HTTP code changed, rolling back" >&2; exit 1; fi

say "Checks from outside"
base="https://$LAB_HOST"
check() { local want="$1" got; shift; got="$(curl -s -o /dev/null -m 20 -w '%{http_code}' "$@")"; printf '%s %s (want %s)\n' "$got" "${*: -1}" "$want"; [ "$got" = "$want" ]; }
check 200 "$base/docs/en/"
check 200 "$base/docs/pt/"
check 200 "$base/docs/en/reference/"
check 401 "$base/estudo/"
check 401 "$base/estudo/api"
check 200 "$base/"
ROLLBACK_ARMED=""
if ! release_log docs-ok pass "$COMMIT"; then
  echo "the docs are deployed and their checks passed, but the line could not be appended to $LAB_DIR/releases.log. Add it by hand; the deploy itself is fine." >&2
fi
echo "docs deployed. Backup of the previous edge files: $BACKUP"
