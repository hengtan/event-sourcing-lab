#!/usr/bin/env bash
set -euo pipefail

root="$(git rev-parse --show-toplevel)"
cd "$root"

bicep="${BICEP:-bicep}"
if ! command -v "$bicep" >/dev/null 2>&1; then
  echo "bicep CLI not found. Install it or set BICEP=/path/to/bicep" >&2
  exit 2
fi

files=()
while IFS= read -r line; do files+=("$line"); done < <(git ls-files '*.bicep')
if [ "${#files[@]}" -eq 0 ]; then
  echo "no .bicep file in the repository" >&2
  exit 1
fi

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

failed=0
for file in "${files[@]}"; do
  log="$out/$(echo "$file" | tr '/' '_').log"
  if ! "$bicep" build "$file" --outfile "$out/$(basename "$file" .bicep).json" >"$log" 2>&1; then
    failed=1
  fi
  if ! "$bicep" lint "$file" >>"$log" 2>&1; then
    failed=1
  fi
  if grep -E ': (Error|Warning) ' "$log" | grep -v ': Warning use-recent-api-versions:' | sort -u | grep . ; then
    failed=1
  fi
  grep -E ': Warning use-recent-api-versions:' "$log" | sort -u || true
  echo "checked $file"
done

if [ "$failed" -ne 0 ]; then
  echo "bicep check failed" >&2
  exit 1
fi
echo "every .bicep file compiles and passes the linter (${#files[@]} file(s), $("$bicep" --version))"
