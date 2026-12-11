#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/vps/lib.sh
[ "${1:-}" = "--yes" ] || { echo "this deletes the lab and its data on $LAB_SSH. Run again with --yes" >&2; exit 2; }
say "Remove the proxy block"
caddy_apply remove
say "Remove the stack"
compose "down -v --rmi local" || true
remote "rm -rf $LAB_DIR"
echo "lab removed"
