#!/usr/bin/env bash
set -euo pipefail

usage() {
  echo "usage: $0 <assets-dir> <release-list>" >&2
  echo "  <assets-dir>          the console's assets folder, already holding the new release on top of the old files" >&2
  echo "  <release-list>.new    the file names of the release just synced, one per line" >&2
  echo "  <release-list>        the names of the release before it, kept so open tabs can still fetch their screens" >&2
  exit 2
}

[ $# -eq 2 ] || usage
assets=$1
list=$2
[ -d "$assets" ] || { echo "no assets folder at $assets" >&2; exit 1; }
[ -f "$list.new" ] || { echo "no list of the new release at $list.new" >&2; exit 1; }

if [ ! -f "$list" ]; then
  mv -f "$list.new" "$list"
  echo "first release with a list: nothing removed, the files already there stay until the next deploy"
  exit 0
fi

if [ "$(grep -v '^$' "$list.new" | sort -u)" = "$(grep -v '^$' "$list" | sort -u)" ]; then
  rm -f "$list.new"
  echo "same files as the release already recorded: nothing removed, and the release before it stays for the tabs still open on it"
  exit 0
fi

keep=$(mktemp)
trap 'rm -f "$keep"' EXIT
cat "$list.new" "$list" | grep -v '^$' | sort -u > "$keep"

removed=0
while IFS= read -r -d '' file; do
  name=${file#"$assets"/}
  if ! grep -qxF -- "$name" "$keep"; then
    rm -f -- "$file"
    removed=$((removed + 1))
  fi
done < <(find "$assets" -type f -print0)
find "$assets" -mindepth 1 -type d -empty -delete

mv -f "$list.new" "$list"
echo "kept the current and the previous release, removed $removed older files"
