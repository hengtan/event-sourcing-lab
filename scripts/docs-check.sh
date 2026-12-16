#!/usr/bin/env bash
set -euo pipefail

mode="${1:-}"
root="$(git rev-parse --show-toplevel)"
cd "$root"

if ! command -v node >/dev/null 2>&1; then
  echo "docs-check: node is not installed, so the fingerprints of the public pages cannot be checked. Install Node 22 and run again." >&2
  exit 1
fi

case "$mode" in
  "")
    node docs-public/build/sources.mjs check
    ;;
  --staged)
    snapshot="$(mktemp -d)"
    trap 'rm -rf "$snapshot"' EXIT
    if [ -n "${GIT_INDEX_FILE:-}" ] && [ "${GIT_INDEX_FILE#/}" = "$GIT_INDEX_FILE" ]; then
      export GIT_INDEX_FILE="$root/$GIT_INDEX_FILE"
    fi
    git checkout-index --all --prefix="$snapshot/"
    GIT_DIR="$(git rev-parse --absolute-git-dir)" GIT_WORK_TREE="$snapshot" node "$snapshot/docs-public/build/sources.mjs" check || {
      echo "docs-check: this is the staged content, which is what the commit would hold. After make docs-public-ack, stage docs-public/sources.lock.json together with the sources it records." >&2
      exit 1
    }
    ;;
  *)
    echo "usage: docs-check.sh [--staged]" >&2
    exit 2
    ;;
esac
