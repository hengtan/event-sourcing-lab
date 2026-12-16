#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
template="${LAB_ENV_TEMPLATE:-$root/.env.example}"
target="${LAB_ENV_FILE:-$root/.env}"

keys=(
  "PRIVACY_MASTER_KEY 32"
  "AUTH_SIGNING_KEY 48"
  "BFF_SESSION_KEY 48"
  "PASSWORD_PEPPER 32"
)

tmp=""
trap '[ -z "$tmp" ] || rm -f "$tmp"' EXIT

command -v openssl >/dev/null || { echo "init-env: openssl is needed to generate the keys" >&2; exit 1; }

created=""
if [ ! -e "$target" ]; then
  [ -f "$template" ] || { echo "init-env: $template not found" >&2; exit 1; }
  tmp="$(mktemp "$target.XXXXXX")"
  cat "$template" > "$tmp"
  chmod 600 "$tmp"
  mv "$tmp" "$target"
  tmp=""
  created="yes"
fi

is_set() {
  awk -v key="$1" -v quote="'" '
    index($0, key "=") == 1 { value = substr($0, length(key) + 2) }
    END {
      gsub(/[[:space:]]/, "", value)
      gsub(/"/, "", value)
      gsub(quote, "", value)
      exit (value == "" ? 1 : 0)
    }
  ' "$target"
}

fill() {
  local key="$1" bytes="$2"
  tmp="$(mktemp "$target.XXXXXX")"
  LAB_INIT_VALUE="$(openssl rand -base64 "$bytes" | tr -d '\n')" awk -v key="$key" '
    index($0, key "=") == 1 { last = NR }
    { line[NR] = $0 }
    END {
      for (i = 1; i <= NR; i++) print (i == last ? key "=" ENVIRON["LAB_INIT_VALUE"] : line[i])
      if (!last) print key "=" ENVIRON["LAB_INIT_VALUE"]
    }
  ' "$target" > "$tmp"
  chmod 600 "$tmp"
  mv "$tmp" "$target"
  tmp=""
}

filled=""
for entry in "${keys[@]}"; do
  read -r key bytes <<< "$entry"
  if ! is_set "$key"; then
    fill "$key" "$bytes"
    filled="${filled:+$filled, }$key"
  fi
done

name="$(basename "$target")"
if [ -n "$created" ]; then
  echo "init-env: created $name from $(basename "$template")${filled:+ with a fresh value for $filled}"
elif [ -n "$filled" ]; then
  echo "init-env: kept $name and added a fresh value for $filled"
else
  echo "init-env: $name already has every key, nothing changed"
fi
