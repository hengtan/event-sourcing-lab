#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/vps/lib.sh
say "Reset the lab data"
compose "down -v"
remote "rm -f $LAB_DIR/.seeded"
exec scripts/deploy-vps.sh
