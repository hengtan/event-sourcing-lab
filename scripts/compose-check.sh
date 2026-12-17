#!/usr/bin/env bash
set -euo pipefail

root="$(git rev-parse --show-toplevel)"
cd "$root"

check() {
  local file="$1" name output
  shift
  while IFS= read -r name; do
    export "$name=compose-check"
  done < <(grep -oE '\$\{[A-Z_][A-Z0-9_]*:?\?' "$file" | sed -E 's/^\$\{//; s/:?\?$//' | sort -u)
  if ! output="$(docker compose -f "$file" "$@" --profile '*' config --quiet 2>&1)"; then
    echo "$output" >&2
    echo "compose-check: $file does not resolve" >&2
    return 1
  fi
  if grep -q 'variable is not set' <<< "$output"; then
    echo "$output" >&2
    echo "compose-check: $file reads a variable that has no default and is not declared. Give it a default, make it required with \${NAME:?reason} or list it in .env.example." >&2
    return 1
  fi
  echo "compose-check: $file resolves"
}

( check infra/docker-compose.yml --env-file .env.example )
( check deploy/vps/docker-compose.yml )
