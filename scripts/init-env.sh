#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
template="${LAB_ENV_TEMPLATE:-$root/.env.example}"
target="${LAB_ENV_FILE:-$root/.env}"
name="$(basename "$target")"

keys=(
  "PRIVACY_MASTER_KEY 32"
  "AUTH_SIGNING_KEY 48"
  "BFF_SESSION_KEY 48"
  "PASSWORD_PEPPER 32"
)

draft=""
next=""
trap 'rm -f ${draft:+"$draft"} ${next:+"$next"}' EXIT

stop() { echo "init-env: $*" >&2; exit 1; }

command -v openssl >/dev/null || stop "openssl is needed to generate the keys"

hops=0
while [ -L "$target" ]; do
  hops=$((hops + 1))
  [ "$hops" -le 40 ] || stop "$name is a symbolic link that never reaches a file"
  link="$(readlink "$target")"
  case "$link" in
    /*) target="$link" ;;
    *) target="$(dirname "$target")/$link" ;;
  esac
done

created=""
origin="$target"
if [ ! -e "$target" ]; then
  [ -f "$template" ] || stop "$template not found"
  origin="$template"
  created="yes"
fi

draft="$(mktemp "$target.XXXXXX")"
chmod 600 "$draft"
cat "$origin" > "$draft"

assigns='
  function assigns(text, key,    pattern) {
    pattern = "^[ \t]*(export[ \t]+)?" key "[ \t]*[=:]"
    if (!match(text, pattern)) return 0
    head = substr(text, 1, RLENGTH - 1)
    sub(key "[ \t]*$", "", head)
    rest = substr(text, RLENGTH + 1)
    return 1
  }
'

is_set() {
  awk -v key="$1" -v quote="'" "$assigns"'
    assigns($0, key) { value = rest }
    END {
      opening = value
      sub(/^[[:space:]]+/, "", opening)
      mark = substr(opening, 1, 1)
      if (mark == "\"" || mark == quote) {
        value = substr(opening, 2)
        closing = index(value, mark)
        if (closing) value = substr(value, 1, closing - 1)
      } else {
        sub(/[[:space:]]#.*$/, "", value)
      }
      gsub(/[[:space:]]/, "", value)
      exit (value == "" ? 1 : 0)
    }
  ' "$draft"
}

generate() {
  local key="$1" bytes="$2" value
  value="$(openssl rand -base64 "$bytes")" || stop "openssl could not generate $key, nothing was written"
  value="${value//$'\n'/}"
  [ "${#value}" -eq $(((bytes + 2) / 3 * 4)) ] || stop "openssl returned a value of the wrong size for $key, nothing was written"
  printf '%s' "$value"
}

fill() {
  local key="$1" value="$2"
  next="$(mktemp "$target.XXXXXX")"
  chmod 600 "$next"
  LAB_INIT_VALUE="$value" awk -v key="$key" "$assigns"'
    assigns($0, key) { last = NR; lead = head }
    { line[NR] = $0 }
    END {
      for (i = 1; i <= NR; i++) print (i == last ? lead key "=" ENVIRON["LAB_INIT_VALUE"] : line[i])
      if (!last) print key "=" ENVIRON["LAB_INIT_VALUE"]
    }
  ' "$draft" > "$next"
  mv "$next" "$draft"
  next=""
}

filled=""
for entry in "${keys[@]}"; do
  read -r key bytes <<< "$entry"
  if ! is_set "$key"; then
    value="$(generate "$key" "$bytes")"
    fill "$key" "$value"
    filled="${filled:+$filled, }$key"
  fi
done

if [ -n "$created" ] || [ -n "$filled" ]; then
  mv "$draft" "$target"
  draft=""
else
  chmod 600 "$target"
fi

if [ -n "$created" ]; then
  echo "init-env: created $name from $(basename "$template")${filled:+ with a fresh value for $filled}"
elif [ -n "$filled" ]; then
  echo "init-env: kept $name and added a fresh value for $filled"
else
  echo "init-env: $name already has every key, nothing changed"
fi
