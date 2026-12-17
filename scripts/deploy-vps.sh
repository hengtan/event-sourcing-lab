#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/vps/lib.sh

case "${1:-}" in
  install-hook) install_hook; exit 0 ;;
  status) hook_status; exit $? ;;
  "") ;;
  *) echo "usage: scripts/deploy-vps.sh [install-hook | status]" >&2; exit 64 ;;
esac

work=$(mktemp -d)
images_file="$work/images.env"
src=""
console_dist=""
commit=""
phase=""
gate=""
rehearse="${LAB_REHEARSE_BROKEN:-}"
swapped_at=""
current=""
target=""

on_exit() {
  local rc=$?
  if [ "$rc" -ne 0 ] && [ -n "$LAB_LOCK_HELD" ]; then
    case "$phase" in
      synced)
        if release_restore running files >&2; then
          echo "the deploy stopped before the stack was touched, so the compose file, Caddyfile, console and smoke of the running release are back. The rollback target did not move." >&2
          LAB_SNAPSHOT_DONE=1
        else
          echo "PUT-BACK FAILED: the deploy stopped before the stack was touched, but the compose file, Caddyfile, console and smoke of the running release could not be put back, so the server holds files of $commit next to the containers of the release before it. That release is no longer marked as proven, so it cannot become the rollback target. The lab needs a person now." >&2
          rc=3
        fi ;;
      building)
        if release_restore running files-unproven >&2; then
          echo "the build on the server stopped partway, so the compose file, Caddyfile, console and smoke of the running release are back and its containers still run the images they started with. The build may have retagged some lab/*:local images already, and one stopped by Ctrl-C can keep running on the server, so that release stays unproven and $LAB_DIR/local-images.rebuilt makes any rollback to the stack built on the server refuse until a LAB_BUILD_ON_VPS=1 deploy is proven. The rollback target did not move." >&2
          LAB_SNAPSHOT_DONE=1
        else
          echo "PUT-BACK FAILED: the build on the server stopped partway and the compose file, Caddyfile, console and smoke of the running release could not be put back. That release is not proven and $LAB_DIR/local-images.rebuilt makes any rollback to a stack built on the server refuse. The lab needs a person now." >&2
          rc=3
        fi ;;
      started)
        rc=0
        rollback_release "$gate" "$commit" "$(previous_smoke running "$work/prev-smoke" "$PWD/scripts/smoke-public.sh")" "$swapped_at" "${LAB_BUILD_ON_VPS:-}" || rc=$?
        if [ "$gate" = rehearsal-not-broken ] && [ "$rc" -eq 2 ]; then
          echo "the rehearsal override did not break the release, so the rehearsal proved nothing. The previous release is back." >&2
          rc=1
        fi ;;
      rolling-back)
        release_log manual-rollback-interrupted skipped "$target" || true
        echo "LAB_ROLLBACK=1 stopped before $target passed its health checks and smoke, putting back $current" >&2
        if restore_release running "$(previous_smoke running "$work/running-smoke" "$PWD/scripts/smoke-public.sh")" manual-rollback-undone rollback-failed; then
          echo "LAB_ROLLBACK=1 STOPPED: $current is live again and its smoke passed. The rollback target did not move." >&2
          LAB_SNAPSHOT_DONE=1
          rc=2
        else
          echo "LAB_ROLLBACK=1 STOPPED and $current is not live again: $LAB_RESTORE_FAILURE. The lab needs a person now." >&2
          rc=3
        fi ;;
      putting-back)
        echo "LAB_ROLLBACK=1 stopped while it was putting $current back. The lab needs a person now." >&2
        rc=3 ;;
      restoring-kept)
        echo "LAB_RESTORE_KEPT=1 stopped before the kept release passed its health checks and smoke. It is still kept in $LAB_DIR/running; run LAB_RESTORE_KEPT=1 again once the cause is fixed." >&2
        rc=3 ;;
    esac
  fi
  if [ -n "$LAB_LOCK_HELD" ]; then
    if [ -n "$rehearse" ]; then remote "rm -f $LAB_REHEARSAL_OVERRIDE" || true; fi
    if [ -n "$LAB_SNAPSHOT_TAKEN" ]; then
      if [ -n "$LAB_SNAPSHOT_DONE" ]; then
        remote "rm -rf $LAB_DIR/running" || echo "could not remove $LAB_DIR/running on $LAB_SSH, remove it by hand: ssh $LAB_SSH rm -rf $LAB_DIR/running" >&2
      else
        echo "KEPT: the release that was live when this run started, $(kept_commit), stays in $LAB_DIR/running. Once the cause is fixed, LAB_RESTORE_KEPT=1 scripts/deploy-vps.sh puts it back and checks it. Until then, a deploy or a LAB_ROLLBACK=1 refuses to overwrite it while the live release differs from it and is not proven." >&2
      fi
    fi
  fi
  release_lock
  if [ -n "$src" ] && [ "$src" != "$PWD" ]; then
    git worktree remove --force "$src" >/dev/null 2>&1 || true
    git worktree prune || true
  fi
  rm -rf "$work"
  exit "$rc"
}
trap on_exit EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

if [ -n "${LAB_RESTORE_KEPT:-}" ]; then
  if [ -n "${LAB_ROLLBACK:-}" ] || [ -n "$rehearse" ] || [ -n "${LAB_BUILD_ON_VPS:-}" ]; then
    echo "LAB_RESTORE_KEPT=1 runs alone, without LAB_ROLLBACK, LAB_REHEARSE_BROKEN or LAB_BUILD_ON_VPS" >&2
    exit 1
  fi
  say "Take the deploy lock on the server (shared with scripts/deploy-docs-vps.sh)"
  acquire_lock deploy-vps-restore-kept "${LAB_WAIT_MINUTES:-20}"
  say "Put back the release kept in $LAB_DIR/running"
  kind=$(release_slot_kind running) || kind=""
  case "$kind" in
    digests|built|mixed) ;;
    built-rebuilt|mixed-rebuilt)
      echo "LAB_RESTORE_KEPT=1: $LAB_DIR/running holds a stack that runs images built on the server, but a LAB_BUILD_ON_VPS=1 build has rebuilt the lab/*:local images since it was proven ($LAB_DIR/local-images.rebuilt), so starting it again would run other images. Nothing was changed; LAB_BUILD_ON_VPS=1 from a good commit, or a deploy by digest, brings the lab back." >&2
      exit 1 ;;
    missing)
      echo "LAB_RESTORE_KEPT=1: there is no $LAB_DIR/running on the server, so there is nothing to put back" >&2
      exit 1 ;;
    none)
      echo "LAB_RESTORE_KEPT=1: $LAB_DIR/running has neither an images.env nor a compose file, so there is no release to put back. Remove it with: ssh $LAB_SSH rm -rf $LAB_DIR/running" >&2
      exit 1 ;;
    *)
      echo "LAB_RESTORE_KEPT=1: could not read $LAB_DIR/running on $LAB_SSH, nothing was changed" >&2
      exit 1 ;;
  esac
  kept=$(kept_commit)
  phase=restoring-kept
  if restore_release running "$(previous_smoke running "$work/kept-smoke" "$PWD/scripts/smoke-public.sh")" kept-restored kept-restore-failed; then
    phase=""
    remote "rm -rf $LAB_DIR/running" || echo "could not remove $LAB_DIR/running on $LAB_SSH, remove it by hand: ssh $LAB_SSH rm -rf $LAB_DIR/running" >&2
    echo "the kept release $kept is live again and its smoke passed. The rollback target did not move."
    exit 0
  fi
  phase=""
  echo "LAB_RESTORE_KEPT=1 FAILED: the kept release $kept is not live again: $LAB_RESTORE_FAILURE. It stays in $LAB_DIR/running, and the lab needs a person now." >&2
  exit 3
fi

if [ -n "${LAB_ROLLBACK:-}" ]; then
  if [ -n "$rehearse" ] || [ -n "${LAB_BUILD_ON_VPS:-}" ]; then
    echo "LAB_ROLLBACK=1 runs alone, without LAB_REHEARSE_BROKEN or LAB_BUILD_ON_VPS" >&2
    exit 1
  fi
  say "Take the deploy lock on the server (shared with scripts/deploy-docs-vps.sh)"
  acquire_lock deploy-vps-rollback "${LAB_WAIT_MINUTES:-20}"
  say "Roll back to the rollback target ($LAB_DIR/prev) on demand"
  if ! rollback_target_ready; then exit 1; fi
  if ! current=$(remote "cat $LAB_DIR/release.sha 2>/dev/null || echo unknown") || ! target=$(remote "cat $LAB_DIR/prev/release.sha 2>/dev/null || echo unknown"); then
    echo "LAB_ROLLBACK=1: could not read the live release and the rollback target on $LAB_SSH, so nothing was rolled back" >&2
    exit 1
  fi
  say "Keep the live release ($current) in $LAB_DIR/running, so a rollback that fails can put it back"
  if ! release_snapshot; then
    echo "LAB_ROLLBACK=1: the live release could not be kept in $LAB_DIR/running, so nothing was rolled back and $current is still live" >&2
    exit 1
  fi
  phase=rolling-back
  say "Roll back from $current to the rollback target $target"
  if restore_release prev "$(previous_smoke prev "$work/prev-smoke" "$PWD/scripts/smoke-public.sh")" manual-rollback manual-rollback-failed; then
    phase=""
    LAB_SNAPSHOT_DONE=1
    echo "rolled back on demand: $target is live and its smoke passed. The rollback target stays $target, so another LAB_ROLLBACK=1 refuses until a new release is proven."
    exit 0
  fi
  target_failure=$LAB_RESTORE_FAILURE
  phase=putting-back
  echo "the rollback target $target is not live: $target_failure. Putting back $current" >&2
  if restore_release running "$(previous_smoke running "$work/running-smoke" "$PWD/scripts/smoke-public.sh")" manual-rollback-undone rollback-failed; then
    phase=""
    LAB_SNAPSHOT_DONE=1
    echo "LAB_ROLLBACK=1 FAILED: the rollback target $target is not live ($target_failure), so $current is live again and its smoke passed. The rollback target did not move." >&2
    exit 2
  fi
  phase=""
  echo "LAB_ROLLBACK=1 FAILED: the rollback target $target is not live ($target_failure), and $current is not live again either ($LAB_RESTORE_FAILURE). The lab needs a person now." >&2
  exit 3
fi

if [ -n "$rehearse" ] && [ -n "${LAB_BUILD_ON_VPS:-}" ]; then
  echo "LAB_REHEARSE_BROKEN=1 rehearses the digest path only, so it does not run with LAB_BUILD_ON_VPS" >&2
  exit 1
fi

if [ "$LAB_SSH" = local ] && { [ -n "${LAB_BUILD_ON_VPS:-}" ] || [ -z "${LAB_RELEASE_DIR:-}" ]; }; then
  echo "on the server this script deploys only a release the deploy hook fetched (LAB_RELEASE and LAB_RELEASE_DIR from scripts/vps/deploy-hook); LAB_BUILD_ON_VPS runs from a workstation" >&2
  exit 1
fi

if [ "$LAB_SSH" != local ] && [ -z "${LAB_DIRECT:-}" ] && [ -z "$rehearse" ] && [ -z "${LAB_BUILD_ON_VPS:-}" ]; then
  say "Find the commit CI promoted (LAB_RELEASE=${LAB_RELEASE:-latest green main})"
  commit=$(resolve_release_commit)
  say "Hand $commit to the deploy hook on $LAB_SSH, which checks it, fetches its promoted release and runs scripts/deploy-vps.sh of that commit on the server"
  if [ -z "$(remote "test -x $LAB_DIR/bin/deploy-hook && echo yes || true")" ]; then
    echo "there is no deploy hook at $LAB_DIR/bin/deploy-hook on $LAB_SSH. Install it once with: scripts/deploy-vps.sh install-hook" >&2
    exit 1
  fi
  rc=0
  remote "$LAB_DIR/bin/deploy-hook deploy $commit" < /dev/null || rc=$?
  say "What the server runs now"
  hook_status || true
  exit "$rc"
fi

if [ -z "${LAB_BUILD_ON_VPS:-}" ]; then
  say "Resolve the release CI promoted (LAB_RELEASE=${LAB_RELEASE:-latest green main})"
  resolve_release "$images_file"
  say "Verify that every image of the release was signed by CI on main for that commit and carries its SBOM (skipped, and said so, without cosign here)"
  verify_release_signatures "$images_file"
  commit=$(cat "$images_file.sha")
  if [ "$LAB_SSH" = local ]; then
    if [ "$(cat .lab-release-commit 2>/dev/null || true)" != "$commit" ]; then
      echo "this tree is not the export of $commit the deploy hook makes, so it does not deploy it" >&2
      exit 1
    fi
    echo "deploying the files of $commit from the tree the deploy hook exported"
    src="$PWD"
  else
    say "Check out the release commit, so the console, the compose file, the Caddyfile and the seed come from it and not from this working tree"
    release_checkout "$commit" "$work/src"
    src="$work/src"
  fi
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

ledger_migrate=""
if grep -q '^  ledger-migrate:' "$src/deploy/vps/docker-compose.yml"; then ledger_migrate=ledger-migrate; fi

say "Take the deploy lock on the server (shared with scripts/deploy-docs-vps.sh)"
if [ "$LAB_SSH" = local ]; then lock_owner="deploy-hook $commit"; else lock_owner=deploy-vps; fi
acquire_lock "$lock_owner" "${LAB_WAIT_MINUTES:-20}"

if [ -n "$rehearse" ]; then
  say "Rehearsal: the release must be the one already live, so nothing but the broken override changes"
  live_images=$(remote "cat $LAB_DIR/images.env 2>/dev/null || true")
  if [ "$live_images" != "$(cat "$images_file")" ]; then
    diff -u <(printf '%s\n' "$live_images") "$images_file" >&2 || true
    if [ -z "$live_images" ]; then
      echo "LAB_REHEARSE_BROKEN=1 redeploys only a release that is live by digest, and the live stack has no $LAB_DIR/images.env (it was built on the server). Deploy a release by digest first, then rehearse it." >&2
    elif ! grep -q '^LAB_IMAGE_DOCS=' <<<"$live_images"; then
      echo "LAB_REHEARSE_BROKEN=1 redeploys only the release that is live now, byte for byte, and a docs deploy changed it: $LAB_DIR/images.env no longer pins docs and study. Deploy a release by digest first, then rehearse it." >&2
    else
      echo "LAB_REHEARSE_BROKEN=1 redeploys only the release that is live now. Set LAB_RELEASE to the commit in $LAB_DIR/release.sha on the server." >&2
    fi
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
say "The running release stops counting as proven until this deploy passes, or until its files are put back"
release_unprove

if [ -z "${LAB_SKIP_WEB:-}" ]; then
  say "Build the console (commerce screens off, the checkout services are not deployed)"
  if [ "$LAB_SSH" = local ]; then
    echo "on the server the console comes from the console image the release pins, already in $LAB_RELEASE_DIR/web"
    console_dist="$LAB_RELEASE_DIR/web"
  else
    "$src/scripts/vps/build-console.sh"
    console_dist="$src/clients/web/dist"
  fi
fi

say "Sync the sources (the console follows only after the stack is swapped)"
rsync -az --delete --exclude .git --exclude node_modules --exclude bin --exclude obj --exclude dist --exclude .env --exclude infra/data --exclude test-results --exclude docs-site/build --exclude .docusaurus --exclude .idea --exclude .k8s "$src/" "$(on_host "$LAB_DIR/app/")"

say "Secrets and settings (generated once on the server, never in git)"
ensure_secrets
ensure_study_auth

say "The edge runs as uid 65534, so the console and its Caddyfile must be readable by others"
edge_mounts_readable

if [ -z "${LAB_BUILD_ON_VPS:-}" ]; then
  say "Pull the images by digest, nothing is built on the server ($LAB_DIR/images.env changes only after the pull succeeded)"
  remote "umask 077; cat > $LAB_DIR/images.env.new" < "$images_file"
  if ! pull_images "$LAB_DIR/images.env.new" accounts-api identity transfers bff docs study $ledger_migrate; then
    remote "rm -f $LAB_DIR/images.env.new"
    exit 1
  fi
  phase=started
  gate=start
  swapped_at=$SECONDS
  remote "rm -f $LAB_DIR/release.proven && mv -f $LAB_DIR/images.env.new $LAB_DIR/images.env && printf '%s\\n' $commit > $LAB_DIR/release.sha"
else
  say "Emergency path: build the images on the server (one at a time, lowest priority, so the other apps are not starved)"
  release_mark_rebuilding "$commit"
  phase=building
  remote "cd $LAB_DIR/app/deploy/vps && COMPOSE_PARALLEL_LIMIT=1 nice -n 19 ionice -c3 docker compose --env-file $LAB_DIR/.env -p lab --profile migrate build"
  phase=started
  gate=start
  swapped_at=$SECONDS
  remote "rm -f $LAB_DIR/release.proven $LAB_DIR/images.env && printf '%s\\n' $commit > $LAB_DIR/release.sha"
fi

if [ -z "${LAB_SKIP_WEB:-}" ]; then
  say "Console: new chunks first, then the pages that point at them; the previous release's chunks stay for tabs opened before this deploy"
  if [ -d "$console_dist/assets" ]; then
    (cd "$console_dist/assets" && find . -type f | sed 's|^\./||' | sort) > "$work/console-assets"
    rsync -az "$console_dist/assets/" "$(on_host "$LAB_DIR/web/assets/")"
    rsync -az --delete --exclude /assets/ "$console_dist/" "$(on_host "$LAB_DIR/web/")"
    rsync -az "$work/console-assets" "$(on_host "$LAB_DIR/console-assets.new")"
    remote "bash -s -- $LAB_DIR/web/assets $LAB_DIR/console-assets" < "$src/scripts/vps/prune-console-assets.sh"
  else
    echo "this console has no assets folder, so there are no chunks to keep or prune"
    rsync -az --delete --exclude /assets/ "$console_dist/" "$(on_host "$LAB_DIR/web/")"
  fi
fi
say "The edge runs as uid 65534, so the console and its Caddyfile must be readable by others"
edge_mounts_readable

if [ -n "$rehearse" ]; then
  say "Rehearsal: start the stack with transfers listening on a port nothing calls, so its health and readiness fail through the edge"
  remote "cat > $LAB_REHEARSAL_OVERRIDE" <<'YAML'
services:
  transfers:
    environment:
      ASPNETCORE_URLS: http://+:8081
YAML
  compose "-f docker-compose.yml -f $LAB_REHEARSAL_OVERRIDE up -d --remove-orphans --no-build"
elif [ -z "${LAB_BUILD_ON_VPS:-}" ]; then
  say "Start the stack"
  compose "up -d --remove-orphans --no-build"
else
  say "Start the stack"
  compose "up -d --remove-orphans"
fi
edge_refresh
gate=health
wait_healthy

gate=hardening
say "Every container runs hardened: read-only root, every capability dropped (only NET_BIND_SERVICE kept, in the three Caddy), no new privileges, limits, no root process"
hardening_check

if [ -n "$ledger_migrate" ]; then
  gate=ledger-migrate
  say "Split the ledger database roles: the migration owner keeps the tables and triggers, ledger_app gets only what the Ledger uses (one transaction, idempotent, every row kept)"
  compose "--profile migrate run --rm -T ledger-migrate"
  say "Compare every ledger balance with the sum of its postings, per tenant (read only, as ledger_app)"
  compose "--profile migrate run --rm -T ledger-migrate verify" || echo "ledger verify did not come back clean (exit 2 is drift, 1 is a failed run): read the lines above before trusting the book" >&2
fi

gate=seed
say "Seed the demo customers (first deploy or after a reset)"
seed_demo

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
LAB_SNAPSHOT_DONE=1
say "Mark the release as proven and make the release it replaced the rollback target ($LAB_DIR/prev)"
if ! release_promote; then
  echo "release $commit is live and its smoke passed, but $LAB_DIR/release.proven and the rollback target could not be updated, so LAB_ROLLBACK=1 still goes to the target it had before this deploy. If $LAB_DIR/running is still on the server after this run, it holds the release $commit replaced: remove it by hand (ssh $LAB_SSH rm -rf $LAB_DIR/running) and do not run LAB_RESTORE_KEPT=1, which would put that older release back over this good one" >&2
fi
say "Record the release on the server ($LAB_DIR/releases.log, append only)"
if ! release_log ok pass "$commit"; then
  echo "release $commit is live and its smoke passed, but its line could not be appended to $LAB_DIR/releases.log. Add it by hand; the release itself is fine." >&2
fi
