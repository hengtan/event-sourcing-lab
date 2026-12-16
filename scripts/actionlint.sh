#!/usr/bin/env bash
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(git rev-parse --show-toplevel)"
cd "$root"

user="$(id -u):$(id -g)"
image="rhysd/actionlint:1.7.12@sha256:b1934ee5f1c509618f2508e6eb47ee0d3520686341fec936f3b79331f9315667"

docker run --rm --network none --user "$user" -v "$root:/repo:ro" -w /repo "$image" -color
echo "actionlint: every workflow passes, shellcheck over each run block included"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir "$work/scripts"
python3 "$here/action-scripts.py" "$root" "$work/scripts" > "$work/list"

files=()
while IFS= read -r file; do
  files+=("$file")
done < "$work/list"

if [ "${#files[@]}" -eq 0 ]; then
  echo "actionlint: no composite action script to check"
  exit 0
fi

docker run --rm --network none --user "$user" -v "$work/scripts:/scripts:ro" -w /scripts --entrypoint shellcheck "$image" --norc --shell=bash --color=always "${files[@]}"
echo "actionlint: ${#files[@]} composite action scripts pass shellcheck"
