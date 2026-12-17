#!/usr/bin/env bash
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"

python=python3
if ! python3 -c 'import yaml' 2>/dev/null; then
  venv="$(mktemp -d)/venv"
  python3 -m venv "$venv" >/dev/null
  "$venv/bin/pip" install -q pyyaml==6.0.2
  python="$venv/bin/python"
fi

"$python" scripts/vps-compose-policy.py
"$python" -m unittest discover -s tests/deploy -p 'test_*.py'
